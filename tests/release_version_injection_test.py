#!/usr/bin/env python3
"""Spec for the release-script version command injection.

scripts/release.sh reads <Version> from src/Expanse/Expanse.csproj (or $VERSION)
and expands it into the cmd.exe command that scripts/vm.sh run sends to the
Windows build VM. These tests fail while that text can change what the VM runs.

Run:
  python3 tests/release_version_injection_test.py

The Windows OpenSSH server the VM installs (PowerShell/openssh-portable
v10.4.0.0, the release scripts/guest/setup.ps1 selects as releases/latest)
builds the child command line in contrib/win32/win32compat/w32-doexec.c and
contrib/win32/win32compat/misc.c. cmd.exe then parses it. This file follows
those steps. The cmd.exe rules are the ones in Wine 9.0 programs/cmd/wcmdmain.c
(the interpreter exercised to check this harness); Microsoft cmd.exe is what
the VM runs. When wine and mingw are installed, each injected command is also
handed to Wine's cmd.exe through CreateProcessW and the two results must agree.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
import tempfile
import textwrap
import unittest
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
MARK = "INJECTED"


def _openssh_command_line(remote: str) -> str:
    """Command line CreateProcess receives for a non-PTY exec.

    pwd.c set_defaultshell: no DefaultShell registry value, so the shell is
    %SystemRoot%\\System32\\cmd.exe, backslashes, lowercased.
    w32-doexec.c do_exec_windows: shell is quoted; SH_CMD uses /c; the remote
    command is wrapped with sprintf "%s %s \\"%s\\"" and is not escaped.
    posix_spawn_internal passes argv+1, so build_commandline_string sees no
    extra arguments. A path that already starts with a quote is copied back
    out unchanged (misc.c, the path[0] == '\"' branch).
    """
    pw_shell = r"c:\windows\system32\cmd.exe"
    shell = f'"{pw_shell}"'
    posix_cmd_input = f'{shell} /c "{remote}"'
    if not posix_cmd_input.startswith('"'):
        raise AssertionError("shell path must already be quoted")
    return '"' + posix_cmd_input[1:]


def _strip_surrounding_quotes(cmd: str) -> str:
    """WCMD_strip_quotes: drop the first character and the last quote."""
    if not cmd.startswith('"'):
        return cmd
    rest = cmd[1:]
    last = rest.rfind('"')
    if last < 0:
        return rest
    return rest[:last] + rest[last + 1 :]


def _quotes_are_stripped(arg: str) -> bool:
    """Wine 9.0 wcmdmain.c /C handling (opt_s), lines that decide to strip.

    More than two quotes, a special character &<>()@^| between the first pair,
    or no whitespace there, forces the old behavior: strip the outer quotes.
    Exactly one quoted token that is not an existing program does too. The
    release command is not a single program name, so a kept-quote result only
    happens for that one-executable case.
    """
    if '"' not in arg:
        return False
    first = arg.find('"')
    second = arg.find('"', first + 1)
    if second < 0:
        return True
    if '"' in arg[second + 1 :]:
        return True
    specials = set("&<>()@^|")
    saw_space = False
    for ch in arg[first:second]:
        if ch in specials:
            return True
        if ch in " \t":
            saw_space = True
    if not saw_space:
        return True
    return True


def _split_commands(line: str) -> list[str]:
    """Split on unquoted &, &&, |, and ||. ^ escapes the next character.

    Same separators WCMD_ReadAndParseLine treats as command boundaries when
    inQuotes is zero (wcmdmain.c case '&' and case '|').
    """
    commands: list[str] = []
    buf: list[str] = []
    in_quotes = False
    i = 0
    while i < len(line):
        ch = line[i]
        if ch == '"':
            in_quotes = not in_quotes
            buf.append(ch)
            i += 1
            continue
        if ch == "^" and not in_quotes and i + 1 < len(line):
            buf.append(line[i + 1])
            i += 2
            continue
        if ch in "&|" and not in_quotes:
            commands.append("".join(buf))
            buf = []
            if i + 1 < len(line) and line[i + 1] == ch:
                i += 2
            else:
                i += 1
            continue
        buf.append(ch)
        i += 1
    commands.append("".join(buf))
    return commands


def _apply_echo(cmd: str) -> None:
    """Run the echo builtin, including its > redirection, and nothing else."""
    raw = cmd.strip()
    if len(raw) < 4 or raw[:4].lower() != "echo":
        return
    if not raw[4:5].isspace() and not raw[4:5] == ">":
        return
    body = raw[4:].lstrip()
    in_quotes = False
    redir = None
    for i, ch in enumerate(body):
        if ch == '"':
            in_quotes = not in_quotes
        elif ch == ">" and not in_quotes:
            redir = i
            break
    if redir is None:
        return
    text = body[:redir].strip().strip('"')
    path = body[redir + 1 :]
    if path.startswith(">"):
        path = path[1:]
    path = path.strip().strip('"')
    # Cut a trailing unquoted argument that cmd would still echo. The redirect
    # path ends at the first whitespace that is not inside quotes.
    dest_chars: list[str] = []
    q = False
    for ch in path:
        if ch == '"':
            q = not q
            continue
        if ch.isspace() and not q:
            break
        dest_chars.append(ch)
    dest = "".join(dest_chars)
    linux = _windows_path(dest)
    if linux is None:
        return
    linux.parent.mkdir(parents=True, exist_ok=True)
    linux.write_text(text + "\n", encoding="utf-8")


def _windows_path(path: str) -> Path | None:
    lowered = path.replace("/", "\\")
    if lowered.lower().startswith("z:\\"):
        return Path("/") / lowered[3:].replace("\\", "/")
    return None


def execute_remote_command(remote: str) -> None:
    """Apply the OpenSSH wrapping and cmd.exe parsing, then run echo commands.

    Side effects of those echo commands are the injected payload landing.
    """
    cmdline = _openssh_command_line(remote)
    marker = " /c "
    at = cmdline.find(marker)
    if at < 0:
        raise AssertionError(f"no /c in {cmdline!r}")
    argument = cmdline[at + len(marker) :]
    if _quotes_are_stripped(argument):
        argument = _strip_surrounding_quotes(argument)
    for command in _split_commands(argument):
        _apply_echo(command)


PRELOAD_C = r"""
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

/* The first process to open the project file sees CSPROJ_FIRST for every
 * open it does. Every later process sees CSPROJ_REST. A second read between
 * a check and a use is a different process, so it gets the swapped text.
 * The owner pid is stored in CSPROJ_COUNT because each process has its own
 * static data. */
static int (*real_open)(const char *, int, ...);

static const char *replacement(const char *path) {
    const char *count_path, *first, *rest;
    char buf[64];
    ssize_t n;
    int fd;
    pid_t owner;
    struct flock fl;
    if (!path || !strstr(path, "Expanse.csproj"))
        return NULL;
    count_path = getenv("CSPROJ_COUNT");
    first = getenv("CSPROJ_FIRST");
    rest = getenv("CSPROJ_REST");
    if (!count_path || !first || !rest)
        return NULL;
    if (!real_open)
        real_open = dlsym(RTLD_NEXT, "open");
    fd = real_open(count_path, O_RDWR | O_CREAT, 0644);
    if (fd < 0)
        return first;
    memset(&fl, 0, sizeof(fl));
    fl.l_type = F_WRLCK;
    fl.l_whence = SEEK_SET;
    fcntl(fd, F_SETLKW, &fl);
    owner = 0;
    n = read(fd, buf, sizeof(buf) - 1);
    if (n > 0) {
        buf[n] = 0;
        owner = (pid_t)atoi(buf);
    }
    if (owner == 0) {
        int len = snprintf(buf, sizeof(buf), "%d\n", (int)getpid());
        if (lseek(fd, 0, SEEK_SET) == 0 && ftruncate(fd, 0) == 0)
            write(fd, buf, (size_t)len);
        owner = getpid();
    }
    fl.l_type = F_UNLCK;
    fcntl(fd, F_SETLK, &fl);
    close(fd);
    return owner == getpid() ? first : rest;
}

static void log_open(const char *path, const char *rep) {
    const char *log = getenv("CSPROJ_LOG");
    FILE *f;
    if (!log || !rep)
        return;
    f = fopen(log, "a");
    if (!f)
        return;
    fprintf(f, "%d %s -> %s\n", (int)getpid(), path, rep);
    fclose(f);
}

int open(const char *path, int flags, ...) {
    static int (*real_open)(const char *, int, ...) = NULL;
    mode_t mode = 0;
    const char *rep;
    if (!real_open)
        real_open = dlsym(RTLD_NEXT, "open");
    if (flags & O_CREAT) {
        va_list ap;
        va_start(ap, flags);
        mode = (mode_t)va_arg(ap, int);
        va_end(ap);
    }
    rep = replacement(path);
    if (rep) {
        log_open(path, rep);
        path = rep;
    }
    if (flags & O_CREAT)
        return real_open(path, flags, mode);
    return real_open(path, flags);
}

int openat(int dirfd, const char *path, int flags, ...) {
    static int (*real_openat)(int, const char *, int, ...) = NULL;
    mode_t mode = 0;
    const char *rep;
    if (!real_openat)
        real_openat = dlsym(RTLD_NEXT, "openat");
    if (flags & O_CREAT) {
        va_list ap;
        va_start(ap, flags);
        mode = (mode_t)va_arg(ap, int);
        va_end(ap);
    }
    rep = replacement(path);
    if (rep) {
        log_open(path, rep);
        path = rep;
    }
    if (flags & O_CREAT)
        return real_openat(dirfd, path, flags, mode);
    return real_openat(dirfd, path, flags);
}

FILE *fopen(const char *path, const char *mode) {
    static FILE *(*real_fopen)(const char *, const char *) = NULL;
    const char *rep;
    if (!real_fopen)
        real_fopen = dlsym(RTLD_NEXT, "fopen");
    rep = replacement(path);
    if (rep) {
        log_open(path, rep);
        path = rep;
    }
    return real_fopen(path, mode);
}
"""


class ReleaseVersionInjectionTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls._preload = None
        gcc = shutil.which("gcc")
        if not gcc:
            return
        work = Path(tempfile.mkdtemp(prefix="csproj-preload-"))
        src = work / "preload.c"
        so = work / "preload.so"
        src.write_text(PRELOAD_C, encoding="utf-8")
        built = subprocess.run(
            [gcc, "-shared", "-fPIC", "-o", str(so), str(src), "-ldl"],
            capture_output=True,
            text=True,
        )
        if built.returncode == 0:
            cls._preload = so

    def test_ampersand_in_project_version_runs_on_the_build_vm(self) -> None:
        marker = self._marker("amp")
        code = self._run(self._project(self._payload(marker, "&")), marker)
        self._assert_refused(code, marker)

    def test_pipe_in_project_version_runs_on_the_build_vm(self) -> None:
        marker = self._marker("pipe")
        code = self._run(self._project(self._payload(marker, "|")), marker)
        self._assert_refused(code, marker)

    def test_ampersand_in_version_environment_runs_on_the_build_vm(self) -> None:
        marker = self._marker("env")
        code = self._run(
            self._project("0.1.3"),
            marker,
            extra_env={"VERSION": self._payload(marker, "&")},
        )
        self._assert_refused(code, marker)

    def test_publishing_release_reaches_the_same_command(self) -> None:
        marker = self._marker("publish")
        code = self._run(
            self._project(self._payload(marker, "&")),
            marker,
            dry_run=False,
        )
        self._assert_refused(code, marker)

    def test_version_of_digits_and_dots_is_what_the_build_runs(self) -> None:
        for version in ("0.1.3", "10", "1.2.3.4"):
            with self.subTest(version=version):
                marker = self._marker("ok-" + version)
                code = self._run(self._project(version), marker)
                self.assertEqual(code.returncode, 0, code.stderr)
                self.assertFalse(marker.exists())
                runs = [c for c in code.ssh if "dotnet publish" in c]
                self.assertEqual(len(runs), 2, code.ssh)
                for command in runs:
                    self.assertIn(f"-p:Version={version} ", command)
                    self.assertNotIn("&", command.split("-p:Version=", 1)[1].split(" ", 1)[0])

    def test_version_that_is_not_digits_and_dots_is_refused(self) -> None:
        marker = self._marker("beta")
        code = self._run(self._project("1.2.3-beta"), marker)
        self._assert_refused(code, marker)

    def test_reread_of_the_project_file_cannot_change_the_version(self) -> None:
        """A check that reads the file again later must not build the second text.

        The first read is 1.2.3. Every later read is a version with a command
        separator. The build must keep 1.2.3, or stop, and must not run the
        second text.
        """
        if not self._preload:
            self.fail("gcc is required to compile the project-file reread preload")
        marker = self._marker("reread")
        first = self._project("1.2.3")
        rest = self._project(self._payload(marker, "&"))
        code = self._run(first, marker, reread=(first, rest))
        self.assertFalse(marker.exists(), f"second read was executed\n{code.ssh}")
        runs = [c for c in code.ssh if "dotnet publish" in c]
        if code.returncode == 0:
            self.assertTrue(runs, "a digits-and-dots version must still be built")
            for command in runs:
                self.assertIn("-p:Version=1.2.3 ", command)
                self.assertNotIn(MARK, command)
        else:
            self.assertEqual(runs, [], code.ssh)

    def _assert_refused(self, code: "_Run", marker: Path) -> None:
        self.assertFalse(
            marker.exists(),
            "payload ran through the release command:\n" + "\n".join(code.ssh),
        )
        self.assertEqual(code.ssh, [], "build VM was invoked before the version was refused")
        self.assertTrue(code.canary.exists(), "release output was deleted before the version was refused")
        self.assertEqual(code.gh, [], "publish started before the version was refused")
        self.assertNotEqual(code.returncode, 0, "malicious version was accepted")

    def _marker(self, name: str) -> Path:
        directory = Path(self._tmp.name) / "markers"
        directory.mkdir(parents=True, exist_ok=True)
        path = directory / name
        path.unlink(missing_ok=True)
        return path

    def _payload(self, marker: Path, separator: str) -> str:
        windows = "Z:" + str(marker).replace("/", "\\")
        return f"0.1.3{separator}echo {MARK}>{windows}{separator}"

    def _project(self, version: str) -> str:
        return (
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
            "  <PropertyGroup>\n"
            f"    <Version>{version}</Version>\n"
            "  </PropertyGroup>\n"
            "</Project>\n"
        )

    def _run(
        self,
        csproj: str,
        marker: Path,
        extra_env: dict[str, str] | None = None,
        dry_run: bool = True,
        reread: tuple[str, str] | None = None,
    ) -> "_Run":
        root = Path(self._tmp.name) / "tree" / marker.name
        if root.exists():
            shutil.rmtree(root)
        scripts = root / "scripts"
        scripts.mkdir(parents=True)
        project = root / "src" / "Expanse"
        project.mkdir(parents=True)
        shutil.copy(REPO / "scripts" / "release.sh", scripts / "release.sh")
        shutil.copy(REPO / "scripts" / "vm.sh", scripts / "vm.sh")
        os.chmod(scripts / "release.sh", 0o755)
        os.chmod(scripts / "vm.sh", 0o755)
        (project / "Expanse.csproj").write_text(csproj, encoding="utf-8")
        out = root / "artifacts" / "release"
        out.mkdir(parents=True)
        canary = out / "canary"
        canary.write_text("keep", encoding="utf-8")

        stub = root / "stub"
        stub.mkdir()
        ssh_log = root / "ssh.log"
        gh_log = root / "gh.log"
        (stub / "ssh").write_text(
            textwrap.dedent(
                f"""\
                #!/bin/bash
                printf '%s\\n----\\n' "${{@: -1}}" >> {ssh_log}
                cat >/dev/null || true
                exit 0
                """
            ),
            encoding="utf-8",
        )
        (stub / "scp").write_text(
            textwrap.dedent(
                """\
                #!/bin/bash
                dest="${@: -1}"
                mkdir -p "$(dirname "$dest")"
                python3 -c 'import sys, zipfile; z=zipfile.ZipFile(sys.argv[1], "w"); z.writestr("Expanse.exe", b"exe"); z.close()' "$dest"
                exit 0
                """
            ),
            encoding="utf-8",
        )
        (stub / "git").write_text(
            textwrap.dedent(
                """\
                #!/bin/bash
                case "$1" in
                  diff) exit 0 ;;
                  rev-parse) echo deadbeef; exit 0 ;;
                  ls-remote) exit 0 ;;
                  *) exit 0 ;;
                esac
                """
            ),
            encoding="utf-8",
        )
        (stub / "gh").write_text(
            textwrap.dedent(
                f"""\
                #!/bin/bash
                printf '%s\\n' "$*" >> {gh_log}
                exit 0
                """
            ),
            encoding="utf-8",
        )
        for name in ("ssh", "scp", "git", "gh"):
            os.chmod(stub / name, 0o755)

        env = {
            "PATH": f"{stub}:/usr/bin:/bin",
            "HOME": str(root),
            "VM_USER": "release-test",
            "VM_HOST": "127.0.0.1",
            "VM_KEY": str(root / "fake-key"),
            "LANG": "C",
        }
        (root / "fake-key").write_text("not-a-key", encoding="utf-8")
        if dry_run:
            env["DRY_RUN"] = "1"
        if extra_env:
            env.update(extra_env)
        if reread:
            if not self._preload:
                self.fail("preload was not built")
            first, rest = reread
            first_path = root / "first.csproj"
            rest_path = root / "rest.csproj"
            first_path.write_text(first, encoding="utf-8")
            rest_path.write_text(rest, encoding="utf-8")
            env["LD_PRELOAD"] = str(self._preload)
            env["CSPROJ_FIRST"] = str(first_path)
            env["CSPROJ_REST"] = str(rest_path)
            env["CSPROJ_COUNT"] = str(root / "preload.count")
            env["CSPROJ_LOG"] = str(root / "preload.log")

        proc = subprocess.run(
            ["bash", "scripts/release.sh"],
            cwd=root,
            env=env,
            capture_output=True,
            text=True,
        )
        ssh = ssh_log.read_text(encoding="utf-8").split("\n----\n") if ssh_log.exists() else []
        ssh = [part for part in ssh if part]
        for command in ssh:
            if "dotnet publish" in command or "-p:Version=" in command:
                before = marker.exists()
                execute_remote_command(command)
                if shutil.which("wine") and shutil.which("x86_64-w64-mingw32-gcc"):
                    self._agree_with_wine(command, marker, parser_wrote=marker.exists() and not before)
        gh = gh_log.read_text(encoding="utf-8").splitlines() if gh_log.exists() else []
        return _Run(proc.returncode, proc.stdout, proc.stderr, ssh, gh, canary)

    def _agree_with_wine(self, remote: str, marker: Path, parser_wrote: bool) -> None:
        helper = Path(self._tmp.name) / "spawn-cmd.exe"
        if not helper.exists():
            source = Path(self._tmp.name) / "spawn-cmd.c"
            source.write_text(
                textwrap.dedent(
                    r"""
                    #define WIN32_LEAN_AND_MEAN
                    #include <windows.h>
                    #include <stdio.h>
                    int main(int argc, char **argv) {
                        FILE *f; long n; char *utf8; wchar_t *wide; int wlen;
                        STARTUPINFOW si; PROCESS_INFORMATION pi; DWORD code = 1;
                        if (argc != 2) return 2;
                        f = fopen(argv[1], "rb");
                        if (!f) return 3;
                        fseek(f, 0, SEEK_END); n = ftell(f); rewind(f);
                        utf8 = (char *)malloc((size_t)n + 1);
                        if (!utf8 || fread(utf8, 1, (size_t)n, f) != (size_t)n) return 3;
                        utf8[n] = 0; fclose(f);
                        wlen = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, NULL, 0);
                        wide = (wchar_t *)malloc(wlen * sizeof(wchar_t));
                        MultiByteToWideChar(CP_UTF8, 0, utf8, -1, wide, wlen);
                        ZeroMemory(&si, sizeof(si)); si.cb = sizeof(si);
                        ZeroMemory(&pi, sizeof(pi));
                        if (!CreateProcessW(NULL, wide, NULL, NULL, TRUE, 0, NULL, NULL, &si, &pi))
                            return 4;
                        WaitForSingleObject(pi.hProcess, INFINITE);
                        GetExitCodeProcess(pi.hProcess, &code);
                        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
                        return (int)code;
                    }
                    """
                ),
                encoding="utf-8",
            )
            built = subprocess.run(
                ["x86_64-w64-mingw32-gcc", "-O2", "-o", str(helper), str(source)],
                capture_output=True,
                text=True,
            )
            if built.returncode != 0:
                self.fail(built.stderr)
        cmdline_path = Path(self._tmp.name) / "cmdline.txt"
        cmdline_path.write_bytes(_openssh_command_line(remote).encode())
        if parser_wrote and marker.exists():
            marker.unlink()
        existed_before_wine = marker.exists()
        subprocess.run(
            ["wine", str(helper), _wine_path(cmdline_path)],
            capture_output=True,
            text=True,
        )
        wine_wrote = marker.exists() and not existed_before_wine
        if wine_wrote != parser_wrote:
            self.fail(
                "cmd parsing stand-in disagreed with Wine 9.0 cmd.exe: "
                f"parser={parser_wrote} wine={wine_wrote}\n{remote}"
            )
        if parser_wrote and not marker.exists():
            marker.write_text(MARK + "\n", encoding="utf-8")

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="release-version-")
        self.addCleanup(self._tmp.cleanup)


def _wine_path(path: Path) -> str:
    return "Z:" + str(path).replace("/", "\\")


class _Run:
    def __init__(self, returncode, stdout, stderr, ssh, gh, canary):
        self.returncode = returncode
        self.stdout = stdout
        self.stderr = stderr
        self.ssh = ssh
        self.gh = gh
        self.canary = canary


if __name__ == "__main__":
    unittest.main(verbosity=2)
