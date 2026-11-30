using System.IO.Pipes;
using Expanse;

// expansectl: sends one command to the running Expanse and prints the reply.
//   expansectl state | log [N] | toggle | zoomout | back | pick <title> | view X Y SCALE | bench [S] | quit
if (args.Length == 0)
{
    Console.Error.WriteLine("usage: expansectl <command> [args]   (try: expansectl help)");
    return 2;
}
NamedPipeClientStream? connected;
try
{
    connected = CommandPipe.Connect(3000);
}
catch (UnauthorizedAccessException e)
{
    // Run as administrator, Expanse only takes commands from admin processes.
    Console.Error.WriteLine($"Expanse's command pipe refused this ({e.Message}). If Expanse is running as administrator, run expansectl as administrator too");
    return 1;
}
if (connected is not { } pipe)
{
    Console.Error.WriteLine("Expanse isn't running");
    return 1;
}
using (pipe)
{
    var writer = new StreamWriter(pipe) { AutoFlush = true };
    writer.WriteLine(string.Join(' ', args));
    Console.Write(new StreamReader(pipe).ReadToEnd());
}
return 0;
