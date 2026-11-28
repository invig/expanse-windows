using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Expanse;

// The self-updater checks a download once, remembers the path, and later copies and starts
// whatever file is there. A fix has to install the bytes that were checked. Opening the path
// again between the check and the copy is not enough: the file can be replaced in between.
//
//   dotnet run --project src/Updater.Tests -c Release

return Tester.Run(args);

static class Tester
{
    static int failures, passes;
    static string root = "";
    static byte[] host = Array.Empty<byte>();

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    static extern int MkFifo(string path, int mode);

    public static int Run(string[] args)
    {
        if (args.Length > 0 && args[0] == "--open-twice")
            return OpenTwice(args);
        if (args.Length > 0 && args[0] == "--race-install")
            return RaceInstall(args);
        if (args.Length == 0 || args[0] != "--scratch")
            return Relaunch();

        InstallUnsignedStub();
        if (!Updater.IsRelease || Updater.CurrentVersion != "0.1.3")
        {
            Console.WriteLine($"FAIL harness: release={Updater.IsRelease} version={Updater.CurrentVersion}");
            return 1;
        }

        root = Path.Combine(Path.GetTempPath(), "updater-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        host = File.ReadAllBytes(Environment.ProcessPath!);
        try
        {
            string verifiedPath = Path.Combine(root, "verified.exe");
            string twinPath = Path.Combine(root, "twin.exe");
            string elfPath = Path.Combine(root, "payload");
            EmitUpdate(verifiedPath, "verified-body");
            EmitUpdate(twinPath, "attacker-body");
            Compile("gcc", $"-O2 -o \"{elfPath}\" \"{Write(Path.Combine(root, "payload.c"), ElfSource)}\"");
            byte[] verified = File.ReadAllBytes(verifiedPath);
            byte[] twin = File.ReadAllBytes(twinPath);
            byte[] elf = File.ReadAllBytes(elfPath);
            if (verified.AsSpan().SequenceEqual(twin))
                return Harness("the two staged assemblies are identical");
            if (Product(verifiedPath) != "9.9.9" || Product(twinPath) != "9.9.9")
                return Harness($"staged assemblies did not report version 9.9.9 (got {Product(verifiedPath)})");

            Test("a zip that is not the published digest is not staged", () =>
            {
                using var server = new ReleaseServer(Zip(verifiedPath), digest: new string('0', 64));
                Expect(Check(server).outcome != Updater.Outcome.Ready, "a mismatched digest was accepted");
            });

            Test("an update whose product version is not the release is not staged", () =>
            {
                string wrong = Path.Combine(root, "wrong.exe");
                EmitUpdate(wrong, "wrong-body", "1.0.0");
                byte[] zip = Zip(wrong);
                var before = Snapshot();
                using var server = new ReleaseServer(zip, Convert.ToHexStringLower(SHA256.HashData(zip)));
                Expect(Check(server).outcome != Updater.Outcome.Ready, "the wrong version was accepted");
                Expect(!NewDirs(before).Any(), "a rejected download left its temp folder behind");
            });

            Test("a staged update is replaced before install", () => SwapThenInstall(verified, twin, digest: true));
            Test("a staged update with no digest is replaced before install", () => SwapThenInstall(verified, twin, digest: false));

            Test("a later check keeps a staged path after the file changes", () =>
            {
                using var staged = Stage(verified, digest: true)!;
                File.WriteAllBytes(staged.Exe, twin);
                var (outcome, _) = Check(staged.Server, staged.Updater);
                Expect(outcome == Updater.Outcome.Ready, $"second check outcome {outcome}");
                ExpectInstalled(staged.Updater, verified, twin);
            });

            Test("install starts the file it just copied, as this process", () =>
            {
                try
                {
                    using var staged = Stage(verified, digest: true)!;
                    File.WriteAllBytes(staged.Exe, elf);
                    File.SetUnixFileMode(staged.Exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    string? why = staged.Updater.Install();
                    byte[] after = File.ReadAllBytes(Environment.ProcessPath!);
                    string ran = StartIfReplaced(after, elf);
                    if (after.AsSpan().SequenceEqual(elf))
                        Fail(ran.Length > 0
                            ? $"the replaced file is what install left in place, and starting it the way the app does ran as {ran} (this process is uid {Uid()})"
                            : "the replaced file is what install left in place");
                    else if (why == null && !after.AsSpan().SequenceEqual(verified))
                        Fail("install succeeded without the verified bytes");
                    else if (why != null && !after.AsSpan().SequenceEqual(host))
                        Fail("install refused after changing the installed image");
                }
                finally { Restore(host); }
            });

            string trace = Path.Combine(root, "race-trace");
            Compile("gcc", $"-O2 -o \"{trace}\" \"{Path.Combine(AppContext.BaseDirectory, "race-trace.c")}\"");

            Test("a second open of the staged path sees the replacement", () =>
            {
                string watched = Path.Combine(root, "twice.bin");
                File.WriteAllBytes(watched, verified);
                var run = Trace(trace, ["--open-twice", watched, twinPath], watched, twinPath, readResult: true);
                Expect(run.Swapped, $"tracer did not swap (opens={run.Opens} {run.Log})");
                Expect(run.Result.AsSpan().SequenceEqual(twin), "the second open did not read the replacement");
            });

            Test("install copies the bytes from the open that checked them", () =>
            {
                string home = Path.Combine(root, "race-home");
                CopyTree(AppContext.BaseDirectory, home);
                string child = Path.Combine(home, Path.GetFileName(Environment.ProcessPath!));
                if (!File.Exists(child))
                    Fail($"copied host missing from {home}: {string.Join(", ", Directory.Exists(home) ? Directory.GetFileSystemEntries(home) : ["no dir"])}");
                byte[] childHost = File.ReadAllBytes(child);
                string watched = Path.Combine(root, "race-staged.exe");
                File.WriteAllBytes(watched, verified);
                var run = Trace(trace, ["--race-install", watched], watched, twinPath, readResult: false, exe: child);
                byte[] after = File.ReadAllBytes(child);
                if (run.Opens < 1)
                    Fail($"tracer saw no open of the staged file ({run.Log})");
                else if (after.AsSpan().SequenceEqual(twin))
                    Fail($"install wrote the bytes from a later open (opens={run.Opens} swapped={run.Swapped})");
                else if (!after.AsSpan().SequenceEqual(verified) && !after.AsSpan().SequenceEqual(childHost))
                    Fail($"install left neither the verified bytes nor the previous image (opens={run.Opens} swapped={run.Swapped} {run.Log})");
            });
        }
        finally
        {
            Restore(host);
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }

        Console.WriteLine(failures == 0 ? $"ok {passes}" : $"{passes} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    static int Relaunch()
    {
        string dir = Path.Combine(Path.GetTempPath(), "updater-tests-run-" + Guid.NewGuid().ToString("N"));
        CopyTree(AppContext.BaseDirectory, dir);
        string exe = Path.Combine(dir, Path.GetFileName(Environment.ProcessPath!));
        using var child = Process.Start(new ProcessStartInfo(exe, "--scratch") { UseShellExecute = false })!;
        child.WaitForExit();
        try { Directory.Delete(dir, recursive: true); } catch (Exception) { }
        return child.ExitCode;
    }

    static int OpenTwice(string[] args)
    {
        string watched = args[1], replacement = args[2], result = args[3];
        StopForTracer();
        using (var first = File.OpenRead(watched))
            _ = Read(first);
        byte[] second;
        using (var next = File.OpenRead(watched))
            second = Read(next);
        File.WriteAllBytes(result, second);
        _ = replacement;
        return 0;
    }

    static int RaceInstall(string[] args)
    {
        InstallUnsignedStub();
        string watched = args[1];
        var updater = new Updater(static _ => { });
        var ready = (new Updater.Release("9.9.9", new Uri("http://127.0.0.1/z"), new Uri("http://127.0.0.1/p"), (string?)null), watched);
        typeof(Updater).GetProperty(nameof(Updater.Ready))!.SetValue(updater, ready);
        StopForTracer();
        updater.Install();
        return 0;
    }

    static void SwapThenInstall(byte[] verified, byte[] attacker, bool digest)
    {
        using var staged = Stage(verified, digest);
        if (staged == null) return;
        var ready = staged.Updater.Ready!.Value;
        string folder = Path.GetDirectoryName(ready.exe)!;
        Expect(folder.StartsWith(Path.GetTempPath(), StringComparison.Ordinal), $"staged outside the temp directory: {folder}");
        Expect(Path.GetFileName(folder).StartsWith("Expanse-update-", StringComparison.Ordinal), $"staged folder {folder}");
        if (!TryReplace(ready.exe, attacker))
        {
            Expect(File.ReadAllBytes(ready.exe).AsSpan().SequenceEqual(verified), "the staged file changed without the replacement landing");
        }
        ExpectInstalled(staged.Updater, verified, attacker);
    }

    static Staged? Stage(byte[] verifiedBytes, bool digest)
    {
        string dir = Path.Combine(root, "stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "in.exe");
        File.WriteAllBytes(exe, verifiedBytes);
        byte[] zip = Zip(exe);
        var server = new ReleaseServer(zip, digest ? Convert.ToHexStringLower(SHA256.HashData(zip)) : null);
        var updater = new Updater(static action => action());
        var (outcome, text) = Check(server, updater);
        if (outcome != Updater.Outcome.Ready || updater.Ready is not { } ready)
        {
            server.Dispose();
            if (!digest) return null;
            throw new InvalidOperationException($"expected a staged update, got {outcome}: {text}");
        }
        if (!File.ReadAllBytes(ready.exe).AsSpan().SequenceEqual(verifiedBytes))
            throw new InvalidOperationException("the staged file is not the file that was downloaded");
        return new Staged(updater, server, ready.exe);
    }

    static void ExpectInstalled(Updater updater, byte[] verified, byte[] attacker)
    {
        try
        {
            string? why = updater.Install();
            byte[] after = File.ReadAllBytes(Environment.ProcessPath!);
            bool attackerLanded = after.AsSpan().SequenceEqual(attacker) && !attacker.AsSpan().SequenceEqual(verified);
            if (attackerLanded)
                Fail("install wrote the bytes that replaced the checked file");
            else if (why == null && !after.AsSpan().SequenceEqual(verified))
                Fail("install succeeded without the verified bytes");
            else if (why != null && !after.AsSpan().SequenceEqual(host))
                Fail("install refused after changing the installed image");
        }
        finally { Restore(host); }
    }

    static string StartIfReplaced(byte[] after, byte[] elf)
    {
        if (!after.AsSpan().SequenceEqual(elf)) return "";
        string marker = Path.Combine(root, "ran.txt");
        Environment.SetEnvironmentVariable("MARKER", marker);
        try
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false })!;
            if (!child.WaitForExit(5000)) child.Kill(entireProcessTree: true);
            return File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
        }
        catch (Exception e) { return e.GetType().Name; }
    }

    static (Updater.Outcome outcome, string text) Check(ReleaseServer server, Updater? updater = null)
    {
        updater ??= new Updater(static action => action());
        updater.Source = server.Latest;
        Updater.Outcome outcome = default;
        string text = "";
        using var done = new ManualResetEventSlim();
        updater.Check((next, message) => { outcome = next; text = message; done.Set(); });
        if (!done.Wait(TimeSpan.FromSeconds(20)))
            throw new TimeoutException("update check did not finish");
        return (outcome, text);
    }

    static TraceRun Trace(string tracer, IReadOnlyList<string> childArgs, string watched, string replacement, bool readResult, string? exe = null)
    {
        exe ??= Environment.ProcessPath!;
        string result = Path.Combine(root, "trace-" + Guid.NewGuid().ToString("N"));
        string gate = result + ".gate";
        if (MkFifo(gate, 0x180) != 0)
            throw new InvalidOperationException("could not create the gate");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (string arg in childArgs) psi.ArgumentList.Add(arg);
        if (readResult) psi.ArgumentList.Add(result);
        psi.Environment["READY"] = gate;
        using var child = Process.Start(psi)!;
        var opening = Task.Run(() => new FileStream(gate, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        if (!opening.Wait(TimeSpan.FromSeconds(15)))
        {
            try { child.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException("child did not reach the traced section");
        }
        using var gateWrite = opening.Result;
        var tracePsi = new ProcessStartInfo(tracer) { UseShellExecute = false, RedirectStandardError = true };
        tracePsi.ArgumentList.Add(child.Id.ToString());
        tracePsi.ArgumentList.Add(watched);
        tracePsi.ArgumentList.Add(replacement);
        using var trace = Process.Start(tracePsi)!;
        string? attached = trace.StandardError.ReadLine();
        if (attached != "attached")
            throw new InvalidOperationException($"tracer did not attach ({attached})");
        gateWrite.WriteByte(1);
        gateWrite.Flush();
        if (!child.WaitForExit(20000))
        {
            try { child.Kill(entireProcessTree: true); } catch (Exception) { }
            try { trace.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException("traced child did not finish");
        }
        trace.WaitForExit(5000);
        string log = (attached + "\n" + trace.StandardError.ReadToEnd()).Trim();
        byte[] body = readResult && File.Exists(result) ? File.ReadAllBytes(result) : Array.Empty<byte>();
        return new TraceRun(Field(log, "opens"), Field(log, "swapped") == 1, body, log);
    }

    static void StopForTracer()
    {
        string gate = Environment.GetEnvironmentVariable("READY") ?? throw new InvalidOperationException("READY is not set");
        using var stream = new FileStream(gate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.ReadByte() < 0)
            throw new InvalidOperationException("the gate closed before the traced section");
    }

    static int Field(string log, string name)
    {
        int at = log.IndexOf(name + "=", StringComparison.Ordinal);
        if (at < 0) return -1;
        int start = at + name.Length + 1, end = start;
        while (end < log.Length && char.IsAsciiDigit(log[end])) end++;
        return end == start ? -1 : int.Parse(log[start..end]);
    }

    static void Test(string name, Action body)
    {
        try
        {
            body();
            passes++;
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine($"FAIL {name}: {e.Message}");
            if (e is not InvalidOperationException)
                Console.WriteLine(e);
        }
    }

    static void Expect(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    static void Fail(string detail) => throw new InvalidOperationException(detail);

    static int Harness(string detail)
    {
        Console.WriteLine($"FAIL harness: {detail}");
        return 1;
    }

    static void Restore(byte[] bytes)
    {
        if (bytes.Length == 0 || Environment.ProcessPath is not string path) return;
        string dir = Path.GetDirectoryName(path)!;
        foreach (string name in new[] { "Expanse.old.exe", "Expanse.update.exe" })
        {
            string extra = Path.Combine(dir, name);
            if (File.Exists(extra)) File.Delete(extra);
        }
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            File.WriteAllBytes(path, bytes);
    }

    static bool TryReplace(string path, byte[] bytes)
    {
        try
        {
            File.WriteAllBytes(path, bytes);
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception) { return false; }
    }

    static HashSet<string> Snapshot() =>
        Directory.GetDirectories(Path.GetTempPath(), "Expanse-update-*").ToHashSet(StringComparer.Ordinal);

    static IEnumerable<string> NewDirs(HashSet<string> before) =>
        Directory.GetDirectories(Path.GetTempPath(), "Expanse-update-*").Where(dir => !before.Contains(dir));

    static byte[] Zip(string exe)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var output = archive.CreateEntry("Expanse.exe", CompressionLevel.NoCompression).Open();
            using var input = File.OpenRead(exe);
            input.CopyTo(output);
        }
        return memory.ToArray();
    }

    static void EmitUpdate(string path, string marker, string informationalVersion = "9.9.9")
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName("StagedUpdate") { Version = new Version(9, 9, 9, 0) }, typeof(object).Assembly);
        var info = typeof(AssemblyInformationalVersionAttribute).GetConstructor(new[] { typeof(string) })!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(info, new object[] { informationalVersion }));
        var type = builder.DefineDynamicModule("StagedUpdate").DefineType("Marker", TypeAttributes.Public | TypeAttributes.Sealed);
        type.DefineField("Body", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal).SetConstant(marker);
        type.CreateType();
        builder.Save(path);
    }

    static string Product(string path) =>
        (FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "").Split('+')[0].Trim();

    static string Write(string path, string source)
    {
        File.WriteAllText(path, source);
        return path;
    }

    static void Compile(string file, string arguments)
    {
        using var gcc = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, RedirectStandardError = true })!;
        gcc.WaitForExit();
        if (gcc.ExitCode != 0)
            throw new InvalidOperationException(gcc.StandardError.ReadToEnd());
    }

    static void InstallUnsignedStub()
    {
        string so = Path.Combine(Path.GetTempPath(), "updater-tests-wintrust.so");
        if (!File.Exists(so))
        {
            string c = Write(so + ".c", "int WinVerifyTrust(void *hwnd, void *action, void *data) { return 0x800B0100; }\n");
            Compile("gcc", $"-shared -fPIC -o \"{so}\" \"{c}\"");
        }
        NativeLibrary.SetDllImportResolver(typeof(Updater).Assembly, (name, _, _) =>
            name.Contains("wintrust", StringComparison.OrdinalIgnoreCase) ? NativeLibrary.Load(so) : IntPtr.Zero);
    }

    static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(from))
            CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    static byte[] Read(Stream stream)
    {
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    static int Uid()
    {
        foreach (string line in File.ReadAllLines("/proc/self/status"))
        {
            if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
            return int.Parse(line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries)[1]);
        }
        return -1;
    }

    const string ElfSource = """
        #include <stdio.h>
        #include <stdlib.h>
        #include <unistd.h>
        int main(void) {
            const char *path = getenv("MARKER");
            if (!path) return 2;
            FILE *out = fopen(path, "w");
            if (!out) return 3;
            fprintf(out, "uid=%d euid=%d\n", getuid(), geteuid());
            fclose(out);
            return 0;
        }
        """;

    sealed class Staged(Updater updater, ReleaseServer server, string exe) : IDisposable
    {
        public Updater Updater { get; } = updater;
        public ReleaseServer Server { get; } = server;
        public string Exe { get; } = exe;
        public void Dispose() => Server.Dispose();
    }

    sealed class ReleaseServer : IDisposable
    {
        readonly HttpListener listener = new();
        readonly CancellationTokenSource cancel = new();
        readonly byte[] zip;
        readonly string? digest;
        readonly Task serving;

        public ReleaseServer(byte[] zip, string? digest)
        {
            this.zip = zip;
            this.digest = digest;
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Latest = new Uri($"http://127.0.0.1:{port}/latest");
            ZipUri = new Uri($"http://127.0.0.1:{port}/update.zip");
            Page = new Uri($"http://127.0.0.1:{port}/notes");
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            serving = Task.Run(Serve);
        }

        public Uri Latest { get; }
        public Uri ZipUri { get; }
        public Uri Page { get; }

        void Serve()
        {
            while (!cancel.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch (Exception) { break; }
                string path = ctx.Request.Url?.AbsolutePath ?? "";
                byte[] body;
                string type;
                if (path.EndsWith("/latest", StringComparison.Ordinal))
                {
                    string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
                    string digestField = digest == null ? "" : $",\"digest\":\"sha256:{digest}\"";
                    body = System.Text.Encoding.UTF8.GetBytes(
                        "{\"tag_name\":\"v9.9.9\",\"html_url\":\"" + Page + "\",\"assets\":[{\"name\":\"Expanse-9.9.9-windows-" + arch +
                        ".zip\",\"size\":" + zip.Length + ",\"browser_download_url\":\"" + ZipUri + "\"" + digestField + "}]}");
                    type = "application/json";
                }
                else if (path.EndsWith("/update.zip", StringComparison.Ordinal))
                {
                    body = zip;
                    type = "application/zip";
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = type;
                ctx.Response.ContentLength64 = body.Length;
                ctx.Response.OutputStream.Write(body);
                ctx.Response.Close();
            }
        }

        public void Dispose()
        {
            cancel.Cancel();
            listener.Close();
            try { serving.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
    }

    readonly record struct TraceRun(int Opens, bool Swapped, byte[] Result, string Log);
}
