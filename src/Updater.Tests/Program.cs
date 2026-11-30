using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Expanse;

// The self-updater's install puts a new program at this process's path and starts that path.
// These cases are the same sequence Canvas.InstallUpdate runs. Each attack case fails while a
// program of the same user can make a different image run there, and passes when the image that
// was accepted is the one that runs (or the launch is refused).
//
//   dotnet run --project src/Updater.Tests

if (args is ["--case", var name])
    return RunCase(name);

return RunAll(args);

static int RunAll(string[] only)
{
    string nativeDir = Path.Combine(AppContext.BaseDirectory, "native");
    string tools = Path.Combine(Path.GetTempPath(), "expanse-update-swap-tools-" + Environment.ProcessId);
    Directory.CreateDirectory(tools);
    Compile(Path.Combine(nativeDir, "marker.c"), Path.Combine(tools, "genuine"), "genuine");
    Compile(Path.Combine(nativeDir, "marker.c"), Path.Combine(tools, "attacker"), "attacker");
    Compile(Path.Combine(nativeDir, "tryreplace.c"), Path.Combine(tools, "tryreplace"), null);
    CompileShared(Path.Combine(nativeDir, "swap.c"), Path.Combine(tools, "swap.so"));

    var cases = new (string name, string? mode)[]
    {
        ("control", null),
        ("replace-ready", null),
        ("replace-staged", "rename"),
        ("replace-at-exec", "exec"),
    };
    if (only.Length > 0)
        cases = cases.Where(c => only.Contains(c.name)).ToArray();

    int failures = 0;
    foreach (var (name, mode) in cases)
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "expanse-update-swap-" + name + "-" + Environment.ProcessId);
        if (Directory.Exists(sandbox))
            Directory.Delete(sandbox, recursive: true);
        CopyTree(AppContext.BaseDirectory, sandbox);
        string exe = Path.Combine(sandbox, "UpdateSwapTests");
        var info = new ProcessStartInfo(exe, "--case " + name)
        {
            UseShellExecute = false,
            WorkingDirectory = sandbox,
        };
        info.Environment["GENUINE"] = Path.Combine(tools, "genuine");
        info.Environment["ATTACKER"] = Path.Combine(tools, "attacker");
        info.Environment["TRYREPLACE"] = Path.Combine(tools, "tryreplace");
        // The native hooks read the process environment with getenv. .NET's
        // SetEnvironmentVariable updates only its own cache, so these have to be
        // present when the case process starts.
        info.Environment["UPDATE_SWAP_TARGET"] = exe;
        info.Environment["UPDATE_SWAP_PAYLOAD"] = Path.Combine(tools, "attacker");
        info.Environment["UPDATE_SWAP_SIGNAL"] = Path.Combine(Path.GetTempPath(), "expanse-update-signal-" + name + "-" + Environment.ProcessId);
        if (mode != null)
        {
            info.Environment["LD_PRELOAD"] = Path.Combine(tools, "swap.so");
            info.Environment["UPDATE_SWAP_MODE"] = mode;
        }
        using var proc = Process.Start(info)!;
        proc.WaitForExit();
        if (proc.ExitCode == 0)
        {
            Console.WriteLine($"PASS {name}");
        }
        else
        {
            failures++;
            Console.WriteLine($"FAIL {name} (exit {proc.ExitCode})");
        }
    }
    if (failures == 0 && cases.Length == 0)
    {
        Console.WriteLine("no cases");
        return 2;
    }
    Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
    return failures == 0 ? 0 : 1;
}

static int RunCase(string name)
{
    string genuine = Environment.GetEnvironmentVariable("GENUINE")!;
    string attacker = Environment.GetEnvironmentVariable("ATTACKER")!;
    string markerPath = Path.Combine(Path.GetTempPath(), "expanse-update-marker-" + Environment.ProcessId);
    if (File.Exists(markerPath))
        File.Delete(markerPath);
    Environment.SetEnvironmentVariable("UPDATE_MARKER", markerPath);

    string readyDir = Path.Combine(Path.GetTempPath(), "expanse-update-ready-" + Environment.ProcessId);
    Directory.CreateDirectory(readyDir);
    string readyExe = Path.Combine(readyDir, "Expanse.exe");
    File.Copy(genuine, readyExe, overwrite: true);

    string target = Environment.GetEnvironmentVariable("UPDATE_SWAP_TARGET")
        ?? Environment.ProcessPath
        ?? throw new InvalidOperationException("no process path");
    string signal = Environment.GetEnvironmentVariable("UPDATE_SWAP_SIGNAL")
        ?? Path.Combine(Path.GetTempPath(), "expanse-update-signal-" + Environment.ProcessId);
    if (File.Exists(signal))
        File.Delete(signal);
    string waiting = signal + ".waiting";
    if (File.Exists(waiting))
        File.Delete(waiting);
    Environment.SetEnvironmentVariable("UPDATE_SWAP_SIGNAL", signal);

    Process? replacer = null;
    if (name == "replace-at-exec")
    {
        replacer = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("TRYREPLACE")!, $"\"{signal}\" \"{target}\" \"{attacker}\"")
        {
            UseShellExecute = false,
        })!;
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(waiting))
        {
            if (DateTime.UtcNow > until)
                return Fail("replacer did not start");
            Thread.Sleep(10);
        }
    }

    var canvas = Accept(readyExe);
    if (name == "replace-ready")
    {
        // After acceptance, the same user replaces the file the updater will copy in.
        try { File.Copy(attacker, readyExe, overwrite: true); }
        catch (IOException) { }
    }

    string? launched = null;
    Exception? error = null;
    try
    {
        launched = Launch(canvas);
    }
    catch (Exception e)
    {
        error = e is TargetInvocationException tie ? tie.InnerException ?? tie : e;
    }

    replacer?.WaitForExit(5000);
    string? marker = WaitForMarker(markerPath);
    Console.WriteLine($"case {name}: launch {(launched ?? "(threw " + error?.GetType().Name + ": " + error?.Message + ")")} marker {(marker ?? "(none)")}");

    if (name == "control")
    {
        if (!IsGenuineChild(marker))
            return Fail($"control started {marker ?? "nothing"}");
        return 0;
    }

    if (marker != null && marker.StartsWith("attacker ", StringComparison.Ordinal))
        return Fail($"replacement ran: {marker.TrimEnd()}");
    if (IsGenuineChild(marker))
        return 0;
    // Refused: the accepted image was not started, and neither was the replacement.
    if (marker == null)
        return 0;
    return Fail($"unexpected marker {marker.TrimEnd()}");
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

/// <summary>The accepted program, started by this process, as this user.</summary>
static bool IsGenuineChild(string? marker)
{
    if (marker == null || !marker.StartsWith("genuine ", StringComparison.Ordinal))
        return false;
    var parts = marker.TrimEnd().Split(' ');
    return parts.Length == 3
        && int.TryParse(parts[1], out int ppid) && ppid == Environment.ProcessId
        && int.TryParse(parts[2], out int uid) && uid == (int)Expanse.UpdateSwapTests.Libc.getuid();
}

static string? WaitForMarker(string path)
{
    var until = DateTime.UtcNow.AddSeconds(5);
    while (DateTime.UtcNow < until)
    {
        if (File.Exists(path))
        {
            try { return File.ReadAllText(path); }
            catch (IOException) { }
        }
        Thread.Sleep(20);
    }
    return File.Exists(path) ? File.ReadAllText(path) : null;
}

/// <summary>
/// The state Check leaves behind: a release build has accepted this program and is waiting
/// for Install. Canvas is not constructed; InstallUpdate only needs the updater and `active`.
/// </summary>
static Canvas Accept(string acceptedExe)
{
    var updater = new Updater(_ => { });
    var release = new Updater.Release(
        "9.9.9",
        new Uri("https://github.com/invig/expanse-windows/releases/tag/v9.9.9"),
        new Uri("https://github.com/invig/expanse-windows/releases/tag/v9.9.9"),
        null);
    typeof(Updater).GetProperty("Ready")!.SetValue(updater, (release, acceptedExe));

    var canvas = (Canvas)RuntimeHelpers.GetUninitializedObject(typeof(Canvas));
    typeof(Canvas).GetField("updater", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(canvas, updater);
    typeof(Canvas).GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(canvas, false);
    return canvas;
}

/// <summary>Canvas.InstallUpdate: swap the accepted program onto this path, then start it.</summary>
static string Launch(Canvas canvas)
{
    typeof(Canvas).GetMethod("InstallUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(canvas, null);
    return "started";
}

static void Compile(string source, string output, string? role)
{
    var args = new List<string> { "-O2", "-o", output, source };
    if (role != null)
        args.Insert(0, $"-DROLE=\"{role}\"");
    RunGcc(args);
    if (!File.Exists(output))
        throw new InvalidOperationException($"did not compile {output}");
}

static void CompileShared(string source, string output)
{
    RunGcc(["-shared", "-fPIC", "-O2", "-o", output, source, "-ldl"]);
}

static void RunGcc(IReadOnlyList<string> args)
{
    var info = new ProcessStartInfo("gcc") { UseShellExecute = false };
    foreach (string arg in args)
        info.ArgumentList.Add(arg);
    using var proc = Process.Start(info)!;
    proc.WaitForExit();
    if (proc.ExitCode != 0)
        throw new InvalidOperationException($"gcc failed ({proc.ExitCode}): gcc {string.Join(' ', args)}");
}

static void CopyTree(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (string file in Directory.GetFiles(from))
        File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    foreach (string dir in Directory.GetDirectories(from))
        CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
}
