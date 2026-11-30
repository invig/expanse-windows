using System.IO.Pipes;
using System.Runtime.InteropServices;
using Expanse.Native;

namespace Expanse;

/// A command from expansectl, answered on the UI thread.
sealed class Request(string text)
{
    readonly TaskCompletionSource<string> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Text { get; } = text;
    public Task<string> Completion => done.Task;
    public void Reply(string text) => done.TrySetResult(text);
}

/// The command pipe (see CommandPipe for its name): one line in, the reply out. The pipe is
/// reachable from an SSH session as well as the desktop, which is how the Mac drives Expanse in
/// the VM.
sealed class CommandServer(nint overlay)
{
    public void Start() => new Thread(Loop) { IsBackground = true, Name = "commands" }.Start();

    /// Only you may connect, or, run as administrator, only admin processes: Expanse can then move
    /// and close admin windows, and otherwise any program could reach them through it. `first`
    /// fails if the name already exists, rather than joining someone else's pipe.
    static NamedPipeServerStream Create(string name, bool first)
    {
        var options = first ? PipeOptions.FirstPipeInstance : PipeOptions.None;
        if (!Elevation.IsElevated)
            return new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, options | PipeOptions.CurrentUserOnly);
        var security = new PipeSecurity();
        security.SetSecurityDescriptorSddlForm("D:P(A;;GA;;;SY)(A;;GA;;;BA)");
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    void Loop()
    {
        NamedPipeServerStream? listening = null;
        string name = "";
        while (true)
        {
            NamedPipeServerStream? connected = null;
            try
            {
                if (listening == null)
                {
                    name = CommandPipe.NewName();
                    listening = Create(name, first: true);
                    CommandPipe.Publish(name);
                }
                listening.WaitForConnection();
                (connected, listening) = (listening, null);
                // The next one exists before this one closes, so the name is never free to take.
                listening = Create(name, first: false);
                Answer(connected);
            }
            catch (Exception e)
            {
                Log.Info($"commands: {e.Message}");
                // Failed before a client was taken: start over under a new name.
                if (connected == null)
                {
                    listening?.Dispose();
                    listening = null;
                }
                Thread.Sleep(200);
            }
            finally
            {
                connected?.Dispose();
            }
        }
    }

    void Answer(NamedPipeServerStream pipe)
    {
        var reader = new StreamReader(pipe);
        var request = new Request(reader.ReadLine() ?? "");
        var handle = GCHandle.Alloc(request);
        if (!User32.PostMessage(overlay, Overlay.WM_COMMAND_REQUEST, GCHandle.ToIntPtr(handle), 0))
        {
            handle.Free();
            request.Reply("couldn't reach the UI thread");
        }
        string reply = request.Completion.Wait(TimeSpan.FromSeconds(60)) ? request.Completion.Result : "timed out";
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        writer.Write(reply.EndsWith('\n') ? reply : reply + "\n");
        pipe.WaitForPipeDrain();
    }
}
