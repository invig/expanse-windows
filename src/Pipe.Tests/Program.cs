using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

// Commands must not be delivered to a listener that merely bound the predictable
// name "expanse-<user>", and a reply from that listener must not look like success.
// These tests fail while that listener receives the command.
string root = FindRoot();
string rid = OperatingSystem.IsWindows() ? "win-arm64" : "linux-x64";
string pipeName = "expanse-" + Environment.UserName.ToLowerInvariant();
int failures = 0;

InstallHostStub();
string ctl = BuildCtl(root, rid);
string squatter = PublishSquatter(root, rid);

ExpectNotDelivered("expansectl same user", () => RunCtl(ctl, "pick TitleMarkerSameUser"), squatter, pipeName, otherUser: false);
ExpectNotDelivered("expansectl other user", () => RunCtl(ctl, "pick TitleMarkerOtherUser"), squatter, pipeName, otherUser: true);
ExpectNotDelivered("focus link other user", () => ForwardLink("expanse://focus?app=AppMarkerOtherUser"), squatter, pipeName, otherUser: true);
ExpectNotDelivered("expansectl while Expanse's server is retrying", () =>
{
    StartCommandServer();
    return RunCtl(ctl, "pick TitleMarkerServerBusy");
}, squatter, pipeName, otherUser: true);

Console.WriteLine(failures == 0 ? "pass" : $"{failures} failed");
return failures == 0 ? 0 : 1;

void ExpectNotDelivered(string name, Func<Capture> send, string squatterPath, string pipe, bool otherUser)
{
    string output = Path.Combine(Path.GetTempPath(), "expanse-pipe-" + Guid.NewGuid().ToString("N"));
    using var squat = StartSquatter(squatterPath, pipe, output, otherUser);
    if (!WaitFor(output + ".ready", TimeSpan.FromSeconds(15)))
    {
        Fail(name, "listener did not bind the predictable name, so the client was not exercised");
        squat.KillTree();
        return;
    }
    Capture got;
    try { got = send(); }
    catch (Exception e) { got = new Capture(-1, "", e.GetType().Name + ": " + e.Message); }
    string taken = File.Exists(output) ? File.ReadAllText(output) : "";
    squat.KillTree();
    if (!OperatingSystem.IsWindows())
        TryDeleteSocket(pipe);
    bool leaked = taken.Contains("TitleMarker", StringComparison.Ordinal) || taken.Contains("AppMarker", StringComparison.Ordinal) || taken.Contains("pick ", StringComparison.Ordinal) || taken.Contains("focus ", StringComparison.Ordinal);
    bool forged = (got.Stdout + got.Stderr).Contains("INTERCEPTED-REPLY", StringComparison.Ordinal);
    if (!leaked && !forged)
    {
        Console.WriteLine($"pass {name}");
        return;
    }
    Fail(name, $"listener read [{taken.Trim()}]; client exit {got.Exit} stdout [{got.Stdout.Trim()}] stderr [{got.Stderr.Trim()}]");
}

Capture RunCtl(string dll, string args)
{
    var psi = new ProcessStartInfo(Dotnet(), $"exec \"{dll}\" {args}")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    using var p = Process.Start(psi)!;
    if (!p.WaitForExit(8000)) { p.Kill(entireProcessTree: true); return new Capture(-1, "", "timed out"); }
    return new Capture(p.ExitCode, p.StandardOutput.ReadToEnd(), p.StandardError.ReadToEnd());
}

Capture ForwardLink(string link)
{
    var asm = typeof(Expanse.Native.Shell32).Assembly;
    var forward = asm.GetType("Expanse.Links")!.GetMethod("Forward")!;
    try
    {
        bool ok = (bool)forward.Invoke(null, new object[] { link })!;
        return new Capture(ok ? 0 : 1, ok ? "forwarded" : "not forwarded", "");
    }
    catch (TargetInvocationException e)
    {
        return new Capture(-1, "", e.InnerException?.GetType().Name + ": " + e.InnerException?.Message);
    }
}

void StartCommandServer()
{
    var asm = typeof(Expanse.Native.Shell32).Assembly;
    var type = asm.GetType("Expanse.CommandServer")!;
    object server = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { (nint)0 }, null)!;
    type.GetMethod("Start")!.Invoke(server, null);
    Thread.Sleep(500);
}

Process StartSquatter(string path, string pipe, string output, bool otherUser)
{
    string dotnet = Dotnet();
    ProcessStartInfo psi;
    if (otherUser && !OperatingSystem.IsWindows())
    {
        EnsureOtherUser();
        psi = new ProcessStartInfo("sudo", $"-u pipeattacker \"{path}\" \"{pipe}\" \"{output}\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        };
    }
    else
    {
        psi = new ProcessStartInfo(path, $"\"{pipe}\" \"{output}\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        };
    }
    return Process.Start(psi)!;
}

void EnsureOtherUser()
{
    var id = Process.Start(new ProcessStartInfo("id", "pipeattacker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
    id.WaitForExit();
    if (id.ExitCode == 0) return;
    var add = Process.Start(new ProcessStartInfo("sudo", "useradd -M -s /usr/sbin/nologin pipeattacker") { UseShellExecute = false })!;
    add.WaitForExit();
}

string BuildCtl(string repo, string runtime)
{
    Run(Dotnet(), $"build \"{Path.Combine(repo, "src/Ctl/Ctl.csproj")}\" -p:RuntimeIdentifier={runtime} --nologo -v q");
    string dll = Path.Combine(repo, "artifacts", "bin", "Ctl", "debug_" + runtime, "expansectl.dll");
    if (!File.Exists(dll)) throw new FileNotFoundException(dll);
    return dll;
}

string PublishSquatter(string repo, string runtime)
{
    string proj = Path.Combine(repo, "src/Pipe.Tests/Squatter/Squatter.csproj");
    if (!OperatingSystem.IsWindows())
    {
        string outDir = Path.Combine(Path.GetTempPath(), "expanse-pipe-squat");
        Run(Dotnet(), $"publish \"{proj}\" -c Release -r {runtime} --self-contained true -p:TargetFramework=net10.0 -p:RuntimeIdentifier={runtime} -o \"{outDir}\" --nologo -v q");
        foreach (var file in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories))
        {
            var mode = File.GetUnixFileMode(file);
            File.SetUnixFileMode(file, mode | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        var dirMode = File.GetUnixFileMode(outDir);
        File.SetUnixFileMode(outDir, dirMode | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return Path.Combine(outDir, "PipeSquatter");
    }
    Run(Dotnet(), $"build \"{proj}\" -p:RuntimeIdentifier={runtime} --nologo -v q");
    return Path.Combine(repo, "artifacts", "bin", "Squatter", "debug_" + runtime, "PipeSquatter.dll");
}

void InstallHostStub()
{
    if (OperatingSystem.IsWindows()) return;
    string src = Path.Combine(root, "src/Pipe.Tests/hoststub.c");
    string dir = AppContext.BaseDirectory;
    foreach (var (name, define) in new[] { ("kernel32", "KERNEL32"), ("advapi32", "ADVAPI32"), ("user32", "USER32") })
    {
        string so = Path.Combine(dir, $"lib{name}.dll.so");
        var gcc = Process.Start(new ProcessStartInfo("gcc", $"-shared -fPIC -o \"{so}\" \"{src}\" -D{define}") { UseShellExecute = false })!;
        gcc.WaitForExit();
        if (gcc.ExitCode != 0) throw new InvalidOperationException("could not build host stub " + name);
        foreach (var alias in new[] { $"{name}.dll.so", $"lib{name}.dll", $"{name}.dll" })
            File.Copy(so, Path.Combine(dir, alias), overwrite: true);
        NativeLibrary.Load(so);
    }
}

void TryDeleteSocket(string pipe)
{
    try { File.Delete(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe)); } catch { }
    var rm = Process.Start(new ProcessStartInfo("sudo", $"rm -f \"{Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe)}\"") { UseShellExecute = false })!;
    rm.WaitForExit(2000);
}

static bool WaitFor(string path, TimeSpan timeout)
{
    var until = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < until)
    {
        if (File.Exists(path)) return true;
        Thread.Sleep(50);
    }
    return false;
}

void Fail(string name, string detail)
{
    failures++;
    Console.WriteLine($"FAIL {name}: {detail}");
}

static void Run(string file, string args)
{
    var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false })!;
    p.WaitForExit();
    if (p.ExitCode != 0) throw new InvalidOperationException($"{file} {args} exited {p.ExitCode}");
}

static string Dotnet()
{
    string? root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
    if (!string.IsNullOrEmpty(root))
    {
        string candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (File.Exists(candidate)) return candidate;
    }
    return "dotnet";
}

static string FindRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "src", "Ctl", "Ctl.csproj"))) return dir.FullName;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("repo root");
}

sealed record Capture(int Exit, string Stdout, string Stderr);

static class ProcExt
{
    public static void KillTree(this Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }
}
