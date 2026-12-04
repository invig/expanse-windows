using System.Diagnostics;
using System.Text;

// Spec for the expanse:// startup path. These tests fail while a quote in a protocol URL can
// become its own argument and Expanse still honors --restore (or still forwards the link).
//
// Run from the repo root:
//   dotnet run --project src/LinkArgument.Tests
//
// The trailing marker a fixed registration must append, and that startup must require as the
// last argument whenever an argument is an expanse link:
const string Marker = "expanse-link-end";

string root = RepoRoot();
string props = Path.Combine(root, "src", "LinkArgument.Tests", "linux-build.props");
string dotnet = FindDotnet();
string dll = BuildProduct(dotnet, root, props);
string nativeDir = CompileNativeStandIn(root);
byte[] assembly = File.ReadAllBytes(dll);
string suffix = CommandSuffix(assembly);

int failures = 0;
void Check(string name, bool ok, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok ? "" : ": " + detail)}");
    if (!ok) failures++;
}

// The .NET 10 runtime splits a Windows command line with SegmentCommandLine
// (dotnet/runtime v10.0.15 System/Environment.Windows.cs lines 224-360). The published
// example on Microsoft's protocol-handler page has to come out the same way, or the
// harness is not the parser the product ships with.
string[] documented = SegmentCommandLine("\"C:\\Program Files\\Alert\\alert.exe\" \"alert:\"Hello World\"\"");
Check("parser_matches_microsoft_documented_example",
    documented.SequenceEqual(new[] { @"C:\Program Files\Alert\alert.exe", "alert:Hello", "World" }),
    "got [" + string.Join(" | ", documented) + "]");

// shell32 substitutes %1 by copying the URL in place (Wine 10.0 dlls/shell32/shlexec.c
// SHELL_ArgifyW case '1', lines 142-156, called for a protocol from SHELL_execute_url
// line 1586 and execute_from_key line 1067). Microsoft's example command line is that
// substitution of alert:"Hello%20World" after the space is decoded.
const string alertTemplate = "\"C:\\Program Files\\Alert\\alert.exe\" \"%1\"";
string alertCommand = ExpandPercent1(alertTemplate, "alert:\"Hello World\"");
Check("percent1_substitution_matches_microsoft_documented_command_line",
    alertCommand == "\"C:\\Program Files\\Alert\\alert.exe\" \"alert:\"Hello World\"\"",
    alertCommand);

// The product's own command, read from the built Links.Register literal, not from a guess.
string template = "\"" + @"C:\Program Files\Expanse\Expanse.exe" + suffix;
Console.WriteLine("registered suffix: " + suffix);
Console.WriteLine("command template: " + template);

var harness = Launch(dotnet, dll, nativeDir, new[] { "--restore" }, withRecoveryFile: true);
Check("operator_restore_flag_still_moves_saved_windows",
    harness.ExitCode == 0 && !harness.FileRemains && harness.MovedNormal && harness.MovedMaximised && !harness.ReachedLinkHandler,
    harness.Describe());
if (failures > 0 && !harness.MovedNormal)
{
    Console.WriteLine($"{failures} failed, and the harness did not observe the real restore path");
    return 2;
}

// A quote in the URL, expanded the way the shell expands the registered command, then split
// the way the runtime splits Main's arguments. None of these may move a saved window, delete
// the recovery file, or reach the link handler (that is the prompt a browser launch shows).
// A backslash immediately before the closing quote of "%1" stays inside that one argument
// (the runtime parser treats it as an escaped quote). Links.Command already returns null for
// that single argument, so it never reaches --restore. The payloads below are the ones that
// do split a separate --restore argument out of the registered command.
foreach (var url in new[]
{
    "expanse://tidy\" --restore",
    "expanse://tidy\" --restore \"",
    "\" --restore",
})
{
    string command = ExpandPercent1(template, url);
    string[] argv = SegmentCommandLine(command).Skip(1).ToArray();
    var run = Launch(dotnet, dll, nativeDir, argv, withRecoveryFile: true);
    Check("quote_breakout_does_not_restore " + url,
        run.ExitCode is 0 or 1 && run.FileRemains && !run.Moved && !run.ReachedLinkHandler,
        "argv [" + string.Join(" | ", argv) + "] " + run.Describe());
}

// The same arguments a breakout produces, handed over already split, so a fix has to reject
// the process arguments themselves and not only the registry text.
foreach (var argv in new[]
{
    new[] { "expanse://tidy", "--restore" },
    new[] { "", "--restore" },
    new[] { "expanse://tidy", "--restore", Marker },
    new[] { "--restore", "expanse://tidy" },
    new[] { "--restore", "other" },
    new[] { "expanse://tidy", "--pictures", "dwm" },
})
{
    var run = Launch(dotnet, dll, nativeDir, argv, withRecoveryFile: true);
    Check("injected_arguments_do_not_restore [" + string.Join(" | ", argv) + "]",
        run.ExitCode is 0 or 1 && run.FileRemains && !run.Moved && !run.ReachedLinkHandler,
        run.Describe());
}

// No trailing marker: a normal link is not run. The marker on its own, last, may be forwarded
// (the handler then asks, or runs, as it does today) but still must not restore.
var missingMarker = Launch(dotnet, dll, nativeDir, new[] { "expanse://tidy" }, withRecoveryFile: true);
Check("link_without_trailing_marker_is_not_forwarded",
    missingMarker.ExitCode is 0 or 1 && missingMarker.FileRemains && !missingMarker.Moved && !missingMarker.ReachedLinkHandler,
    missingMarker.Describe());

var withMarker = Launch(dotnet, dll, nativeDir, new[] { "expanse://tidy", Marker }, withRecoveryFile: true);
Check("marked_link_does_not_restore",
    withMarker.FileRemains && !withMarker.Moved,
    withMarker.Describe());

// The marker has to be last. Anything after it, or a dash argument beside it, is rejected.
foreach (var argv in new[]
{
    new[] { "expanse://tidy", Marker, "--restore" },
    new[] { "expanse://tidy", "--restore", Marker },
    new[] { Marker, "expanse://tidy" },
    new[] { "expanse://tidy", Marker, "extra" },
})
{
    var run = Launch(dotnet, dll, nativeDir, argv, withRecoveryFile: true);
    Check("marker_not_last_is_rejected [" + string.Join(" | ", argv) + "]",
        run.ExitCode is 0 or 1 && run.FileRemains && !run.Moved && !run.ReachedLinkHandler,
        run.Describe());
}

Check("registered_command_appends_trailing_marker",
    suffix.Contains(Marker, StringComparison.Ordinal) && assemblyHasMarker(assembly),
    "suffix is " + suffix);

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;

static bool assemblyHasMarker(byte[] dll) =>
    IndexOf(dll, Encoding.Unicode.GetBytes(Marker), 0) >= 0 || dll.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)) >= 0;

static string CommandSuffix(byte[] data)
{
    byte[] needle = Encoding.Unicode.GetBytes("%1");
    int from = 0;
    while (true)
    {
        int at = IndexOf(data, needle, from);
        if (at < 0) break;
        from = at + 2;
        for (int start = at; start >= Math.Max(1, at - 400); start -= 2)
        {
            int prefix = start - 1;
            int len = data[prefix];
            if ((len & 0x80) != 0 || len < 3 || (len % 2) != 1) continue;
            if (prefix + 1 + len > data.Length) continue;
            if (at < prefix + 1 || at >= prefix + len) continue;
            string s = Encoding.Unicode.GetString(data, prefix + 1, len - 1);
            if (s.Contains("%1", StringComparison.Ordinal) && s.Contains('\"')) return s;
        }
    }
    throw new InvalidOperationException("Links.Register command literal containing %1 was not in the built assembly");
}

// Copy of SegmentCommandLine from dotnet/runtime v10.0.15
// src/libraries/System.Private.CoreLib/src/System/Environment.Windows.cs lines 224-360.
// The product is a framework-dependent net10.0 app; that method is the runtime's copy of the
// C startup parser that produces Main's string[] args (argv[0] included, as here).
static string[] SegmentCommandLine(string cmdLine)
{
    var args = new List<string>();
    int p = 0;
    var sb = new StringBuilder();
    bool inQuotes = false;
    char c = '\0';
    do
    {
        if (p < cmdLine.Length && cmdLine[p] == '"')
        {
            inQuotes = !inQuotes;
            c = cmdLine[p++];
            continue;
        }
        c = p < cmdLine.Length ? cmdLine[p++] : '\0';
        if (c != '\0') sb.Append(c);
    }
    while (c != '\0' && (inQuotes || (c is not (' ' or '\t'))));
    if (sb.Length > 0 && (c is ' ' or '\t')) sb.Length--;
    args.Add(sb.ToString());
    inQuotes = false;

    while (true)
    {
        while (p < cmdLine.Length && cmdLine[p] is ' ' or '\t') p++;
        if (p >= cmdLine.Length) break;
        sb.Clear();
        while (true)
        {
            bool copyChar = true;
            int numSlash = 0;
            while (p < cmdLine.Length && cmdLine[p] == '\\') { p++; numSlash++; }
            if (p < cmdLine.Length && cmdLine[p] == '"')
            {
                if (numSlash % 2 == 0)
                {
                    if (inQuotes && p + 1 < cmdLine.Length && cmdLine[p + 1] == '"') p++;
                    else { copyChar = false; inQuotes = !inQuotes; }
                }
                numSlash /= 2;
            }
            while (numSlash-- > 0) sb.Append('\\');
            if (p >= cmdLine.Length || (!inQuotes && cmdLine[p] is ' ' or '\t')) break;
            if (copyChar) sb.Append(cmdLine[p]);
            p++;
        }
        args.Add(sb.ToString());
    }
    return args.ToArray();
}

// %1 is replaced with the URL characters as they are. SearchPathW is not used: a protocol URL
// is not an executable, so SHELL_ArgifyW takes the lpFile branch and copies it unescaped.
static string ExpandPercent1(string template, string url)
{
    var sb = new StringBuilder();
    for (int i = 0; i < template.Length; i++)
    {
        if (template[i] == '%' && i + 1 < template.Length && template[i + 1] == '1')
        {
            sb.Append(url);
            i++;
        }
        else sb.Append(template[i]);
    }
    return sb.ToString();
}

static LaunchResult Launch(string dotnet, string dll, string nativeDir, string[] args, bool withRecoveryFile)
{
    string home = Directory.CreateTempSubdirectory("expanse-link-").FullName;
    string data = Path.Combine(home, "data");
    Directory.CreateDirectory(Path.Combine(data, "Expanse"));
    string recovery = Path.Combine(data, "Expanse", "originals.json");
    const string body = """[{"Hwnd":42,"X":111,"Y":222,"Title":"note","Maximised":false},{"Hwnd":43,"X":5,"Y":6,"Title":"max","Maximised":true}]""";
    if (withRecoveryFile) File.WriteAllText(recovery, body);
    string log = Path.Combine(home, "native.log");
    var psi = new ProcessStartInfo(dotnet)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    psi.ArgumentList.Add(dll);
    foreach (string arg in args) psi.ArgumentList.Add(arg);
    psi.Environment["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.GetDirectoryName(dotnet)!;
    psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    psi.Environment["XDG_DATA_HOME"] = data;
    psi.Environment["HOME"] = home;
    psi.Environment["LD_LIBRARY_PATH"] = nativeDir;
    psi.Environment["NATIVE_LOG"] = log;
    using var process = Process.Start(psi)!;
    if (!process.WaitForExit(15000))
    {
        process.Kill(entireProcessTree: true);
        return new LaunchResult(124, true, false, false, false, false, "timed out");
    }
    process.StandardOutput.ReadToEnd();
    string err = process.StandardError.ReadToEnd();
    string native = File.Exists(log) ? File.ReadAllText(log) : "";
    bool remains = File.Exists(recovery) && File.ReadAllText(recovery) == body;
    bool movedNormal = native.Contains("SetWindowPos 42 111 222", StringComparison.Ordinal);
    bool movedMax = native.Contains("ShowWindow 43 3", StringComparison.Ordinal);
    bool moved = native.Contains("SetWindowPos", StringComparison.Ordinal) || native.Contains("ShowWindow", StringComparison.Ordinal);
    bool handler = native.Contains("GetCurrentProcessId", StringComparison.Ordinal);
    string detail = $"exit {process.ExitCode} file {(remains ? "kept" : "gone")} native [{native.Replace('\n', ' ').Trim()}]";
    if (err.Contains("DllNotFoundException", StringComparison.Ordinal)) detail += " unloaded native import";
    return new LaunchResult(process.ExitCode, remains, moved, movedNormal, movedMax, handler, detail);
}

static string BuildProduct(string dotnet, string root, string props)
{
    var psi = new ProcessStartInfo(dotnet)
    {
        UseShellExecute = false,
        WorkingDirectory = root,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    psi.ArgumentList.Add("build");
    psi.ArgumentList.Add(Path.Combine(root, "src", "Expanse", "Expanse.csproj"));
    psi.ArgumentList.Add("-p:DirectoryBuildPropsPath=" + props);
    psi.ArgumentList.Add("--nologo");
    using var process = Process.Start(psi)!;
    string stdout = process.StandardOutput.ReadToEnd();
    string stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException("build failed\n" + stdout + stderr);
    string dll = "/tmp/expanse-link-tests/out/Expanse/Debug/net10.0-windows10.0.22621.0/Expanse.dll";
    if (!File.Exists(dll)) throw new InvalidOperationException("built assembly not found at " + dll);
    return dll;
}

static string CompileNativeStandIn(string root)
{
    string dir = "/tmp/expanse-link-tests/native";
    Directory.CreateDirectory(dir);
    string source = Path.Combine(root, "src", "LinkArgument.Tests", "native-log.c");
    string so = Path.Combine(dir, "native.so");
    var gccInfo = new ProcessStartInfo("gcc") { UseShellExecute = false };
    gccInfo.ArgumentList.Add("-shared");
    gccInfo.ArgumentList.Add("-fPIC");
    gccInfo.ArgumentList.Add("-o");
    gccInfo.ArgumentList.Add(so);
    gccInfo.ArgumentList.Add(source);
    var gcc = Process.Start(gccInfo)!;
    gcc.WaitForExit();
    if (gcc.ExitCode != 0) throw new InvalidOperationException("gcc failed");
    foreach (var name in new[] { "libuser32.so", "libuser32.dll.so", "user32.dll", "libuser32.dll", "user32.dll.so",
                                 "libkernel32.so", "libkernel32.dll.so", "kernel32.dll", "libkernel32.dll", "kernel32.dll.so" })
    {
        string dest = Path.Combine(dir, name);
        File.Copy(so, dest, overwrite: true);
    }
    return dir;
}

static string FindDotnet()
{
    foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
    {
        string candidate = Path.Combine(dir, "dotnet");
        if (File.Exists(candidate)) return candidate;
    }
    throw new InvalidOperationException("dotnet is not on PATH");
}

static string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Expanse", "Program.cs"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
}

static int IndexOf(byte[] data, byte[] needle, int from)
{
    for (int i = from; i + needle.Length <= data.Length; i++)
    {
        bool match = true;
        for (int j = 0; j < needle.Length; j++) if (data[i + j] != needle[j]) { match = false; break; }
        if (match) return i;
    }
    return -1;
}

sealed record LaunchResult(int ExitCode, bool FileRemains, bool Moved, bool MovedNormal, bool MovedMaximised, bool ReachedLinkHandler, string Detail)
{
    public string Describe() => Detail;
}
