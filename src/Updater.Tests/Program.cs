using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Expanse;

// The self-updater writes a release under the process temp path (Updater.Download).
// These tests drive Check(), which is what the launch timer calls, and fail while that
// write still lands on a temp path the signed-in user can point somewhere else.
// They pass only when the download neither creates, opens, nor deletes anything there,
// including after a check that looked the same path up and a replacement that landed
// before the create. Run: dotnet run --project src/Updater.Tests

if (args.Contains("--drive"))
    return await Drive();

int failures = 0;
void Fail(string name, string detail)
{
    failures++;
    Console.WriteLine($"FAIL {name}: {detail}");
}
void Pass(string name) => Console.WriteLine($"PASS {name}");

string Root = Path.Combine(Path.GetTempPath(), "expanse-updater-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Root);
string so = Path.Combine(Root, "observe.so");
var compile = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("gcc",
    $"-shared -fPIC -ldl -o \"{so}\" \"{FindObserve()}\"")
{ RedirectStandardError = true })!;
compile.WaitForExit();
if (compile.ExitCode != 0)
{
    Console.WriteLine(compile.StandardError.ReadToEnd());
    return 1;
}

try
{
    await LocalTempIsNotUsed();
    await SymlinkTempIsNotFollowed();
    await UncTempIsNotOpened();
    await StatThenUseDoesNotFollowReplacement();
}
finally
{
    try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
}

Console.WriteLine(failures == 0 ? "updater temp tests passed" : $"{failures} updater temp test(s) failed");
return failures == 0 ? 0 : 1;

string FindObserve()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null)
    {
        string candidate = Path.Combine(dir.FullName, "src", "Updater.Tests", "observe.c");
        if (File.Exists(candidate)) return candidate;
        candidate = Path.Combine(dir.FullName, "observe.c");
        if (File.Exists(candidate)) return candidate;
        dir = dir.Parent;
    }
    throw new FileNotFoundException("observe.c");
}

async Task LocalTempIsNotUsed()
{
    const string name = "LocalTempIsNotUsed";
    string temp = Path.Combine(Root, "local-temp");
    Directory.CreateDirectory(temp);
    var touch = await RunDrive(name, temp, watch: [temp]);
    if (touch.Touched) Fail(name, "update check used the temp directory: " + touch.Detail);
    else if (!touch.SawRelease) Fail(name, "update check never reached the newer release (" + touch.Detail + ")");
    else Pass(name);
}

async Task SymlinkTempIsNotFollowed()
{
    const string name = "SymlinkTempIsNotFollowed";
    string outside = Path.Combine(Root, "symlink-outside");
    string link = Path.Combine(Root, "symlink-temp");
    Directory.CreateDirectory(outside);
    Directory.CreateSymbolicLink(link, outside);
    var touch = await RunDrive(name, link, watch: [outside, link]);
    if (touch.Touched) Fail(name, "update check followed the temp symlink: " + touch.Detail);
    else if (!touch.SawRelease) Fail(name, "update check never reached the newer release (" + touch.Detail + ")");
    else Pass(name);
}

async Task UncTempIsNotOpened()
{
    const string name = "UncTempIsNotOpened";
    // TEST-NET-1 (RFC 5737): not a host this test contacts. The string is the temp path.
    string unc = @"\\192.0.2.1\updateshare";
    string sandbox = Path.Combine(Root, "unc-sandbox");
    Directory.CreateDirectory(sandbox);
    var touch = await RunDrive(name, unc, watch: [sandbox], workDir: sandbox);
    bool leftover = Directory.EnumerateFileSystemEntries(sandbox).Any();
    if (touch.Touched || leftover)
        Fail(name, "update check opened the UNC temp path: " + (touch.Detail.Length > 0 ? touch.Detail : "directory left in the working directory"));
    else if (!touch.SawRelease) Fail(name, "update check never reached the newer release (" + touch.Detail + ")");
    else Pass(name);
}

async Task StatThenUseDoesNotFollowReplacement()
{
    const string name = "StatThenUseDoesNotFollowReplacement";
    string temp = Path.Combine(Root, "swap-temp");
    string outside = Path.Combine(Root, "swap-outside");
    Directory.CreateDirectory(temp);
    Directory.CreateDirectory(outside);
    var touch = await RunDrive(name, temp, watch: [temp, outside], swapDir: temp, swapTo: outside);
    if (touch.Touched) Fail(name, "update check wrote through the temp path after it could have been replaced: " + touch.Detail);
    else if (!touch.SawRelease) Fail(name, "update check never reached the newer release (" + touch.Detail + ")");
    else Pass(name);
}

async Task<(bool Touched, bool SawRelease, string Detail)> RunDrive(
    string name, string tempEnv, IReadOnlyList<string> watch,
    string? workDir = null, string? swapDir = null, string? swapTo = null)
{
    await using var server = new ReleaseServer();
    using var eyes = new Watch(watch);
    var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
    {
        ArgumentList = { "--drive" },
        WorkingDirectory = workDir ?? Root,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    psi.Environment["TMP"] = tempEnv;
    psi.Environment["TEMP"] = tempEnv;
    psi.Environment["TMPDIR"] = tempEnv;
    psi.Environment["EXPANSE_UPDATE_SOURCE"] = server.Latest.ToString();
    psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    psi.Environment["DOTNET_EnableDiagnostics"] = "0";
    if (swapDir != null && swapTo != null)
    {
        psi.Environment["LD_PRELOAD"] = so;
        psi.Environment["EXPANSE_SWAP_DIR"] = swapDir;
        psi.Environment["EXPANSE_SWAP_TO"] = swapTo;
    }
    using var child = System.Diagnostics.Process.Start(psi)!;
    var stdout = child.StandardOutput.ReadToEndAsync();
    var stderr = child.StandardError.ReadToEndAsync();
    bool exited = child.WaitForExit(30_000);
    if (!exited) try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    string text = await stdout;
    string err = await stderr;
    var seen = eyes.Collect();
    bool saw = text.Contains("9.9.9", StringComparison.Ordinal);
    string detail = seen.Count > 0 ? string.Join(", ", seen) : (text + " " + err).Trim();
    if (!saw && name.Length > 0) detail = (text + " " + err).Trim();
    return (seen.Count > 0, saw, detail);
}

static async Task<int> Drive()
{
    string? source = Environment.GetEnvironmentVariable("EXPANSE_UPDATE_SOURCE");
    if (source == null || !Updater.IsRelease)
    {
        Console.WriteLine("drive: source missing or this assembly is not a release build");
        return 2;
    }
    var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var updater = new Updater(action => action()) { Source = new Uri(source) };
    updater.Check((outcome, text) => done.TrySetResult($"{outcome} {text}"));
    string result = await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    Console.WriteLine(result);
    return 0;
}

sealed class ReleaseServer : IAsyncDisposable
{
    readonly TcpListener listener;
    readonly CancellationTokenSource cancel = new();
    readonly Task loop;
    public Uri Latest { get; }

    public ReleaseServer()
    {
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Latest = new Uri($"http://127.0.0.1:{port}/latest");
        loop = Task.Run(Accept);
    }

    async Task Accept()
    {
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string json = $$"""
        {"tag_name":"v9.9.9","html_url":"https://example.com/expanse","assets":[
          {"name":"Expanse-9.9.9-windows-{{arch}}.zip","size":4,"browser_download_url":"http://127.0.0.1:{{port}}/update.zip"},
          {"name":"Expanse-9.9.9-windows-arm64.zip","size":4,"browser_download_url":"http://127.0.0.1:{{port}}/update.zip"},
          {"name":"Expanse-9.9.9-windows-x64.zip","size":4,"browser_download_url":"http://127.0.0.1:{{port}}/update.zip"}
        ]}
        """;
        byte[] listing = Encoding.UTF8.GetBytes(json);
        while (!cancel.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cancel.Token); }
            catch (Exception) { break; }
            using (client)
            await using (NetworkStream stream = client.GetStream())
            {
                using var acc = new MemoryStream();
                var tmp = new byte[1024];
                while (acc.Length < 8192)
                {
                    int n = await stream.ReadAsync(tmp);
                    if (n == 0) break;
                    acc.Write(tmp, 0, n);
                    if (acc.GetBuffer().AsSpan(0, (int)acc.Length).IndexOf("\r\n\r\n"u8) >= 0) break;
                }
                string request = Encoding.ASCII.GetString(acc.GetBuffer(), 0, (int)acc.Length);
                bool zip = request.Contains(" /update.zip", StringComparison.Ordinal);
                byte[] body = zip ? "xxxx"u8.ToArray() : listing;
                string type = zip ? "application/octet-stream" : "application/json";
                byte[] response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response);
                await stream.WriteAsync(body);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        cancel.Cancel();
        listener.Stop();
        return ValueTask.CompletedTask;
    }
}

sealed class Watch : IDisposable
{
    const int NonBlock = 0x800;
    const uint Create = 0x100, Delete = 0x200, Modify = 0x2, CloseWrite = 0x8, MovedFrom = 0x40, MovedTo = 0x80;
    readonly int fd;
    readonly List<int> watches = new();

    public Watch(IReadOnlyList<string> directories)
    {
        fd = inotify_init1(NonBlock);
        if (fd < 0) throw new IOException("inotify_init1 failed");
        uint mask = Create | Delete | Modify | CloseWrite | MovedFrom | MovedTo;
        foreach (var dir in directories)
        {
            int wd = inotify_add_watch(fd, dir, mask);
            if (wd >= 0) watches.Add(wd);
        }
    }

    public List<string> Collect()
    {
        var found = new List<string>();
        var buf = new byte[8192];
        while (true)
        {
            int n = read(fd, buf, buf.Length);
            if (n <= 0) break;
            int off = 0;
            while (off + 16 <= n)
            {
                uint len = BitConverter.ToUInt32(buf, off + 12);
                string name = "";
                if (len > 0 && off + 16 + len <= n)
                    name = Encoding.UTF8.GetString(buf, off + 16, (int)len).TrimEnd('\0');
                if (name.Length > 0) found.Add(name);
                off += 16 + (int)len;
            }
        }
        return found;
    }

    public void Dispose()
    {
        foreach (var wd in watches) inotify_rm_watch(fd, wd);
        close(fd);
    }

    [DllImport("libc", SetLastError = true)] static extern int inotify_init1(int flags);
    [DllImport("libc", SetLastError = true)] static extern int inotify_add_watch(int fd, string pathname, uint mask);
    [DllImport("libc", SetLastError = true)] static extern int inotify_rm_watch(int fd, int wd);
    [DllImport("libc", SetLastError = true)] static extern int read(int fd, byte[] buf, int count);
    [DllImport("libc", SetLastError = true)] static extern int close(int fd);
}
