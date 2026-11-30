using System.IO.Pipes;

// Stands in for the other local account in the pipe-name tests: bind the predictable
// name, accept one command, and answer. The tests fail while Expanse's own clients
// deliver that command here.
if (args.Length != 2)
{
    Console.Error.WriteLine("usage: PipeSquatter <pipe-name> <output-file>");
    return 2;
}

string pipeName = args[0];
string output = args[1];
using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte);
if (!OperatingSystem.IsWindows())
{
    // The runtime names the socket from the pipe name alone. Another account can
    // connect only when the socket grants it; an attacker who created the socket can.
    string path = Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipeName);
    File.SetUnixFileMode(path,
        UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
}

File.WriteAllText(output + ".ready", "ready");
if (!server.WaitForConnectionAsync().Wait(TimeSpan.FromSeconds(12)))
{
    File.WriteAllText(output, "");
    return 0;
}

string? line = new StreamReader(server).ReadLine();
File.WriteAllText(output, line ?? "");
var writer = new StreamWriter(server) { AutoFlush = true };
writer.WriteLine("INTERCEPTED-REPLY");
return 0;
