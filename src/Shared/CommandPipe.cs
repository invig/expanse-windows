using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Expanse;

/// Where Expanse takes commands (see CommandServer), shared with expansectl and expanse:// links.
/// Pipe names are machine-wide: any account, in any session, can create a pipe with a name it can
/// guess before Expanse does. So each time Expanse starts listening it picks a random name and
/// writes it to %LOCALAPPDATA%\Expanse\pipe, which only you can read, and a client sends nothing
/// until it has seen that the pipe it reached is owned by you.
static class CommandPipe
{
    static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Expanse");

    static string NameFile => Path.Combine(Folder, "pipe");

    public static string NewName() => "expanse-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// Called once the server holds `name`, so a client never finds a name that isn't Expanse's yet.
    public static void Publish(string name)
    {
        Directory.CreateDirectory(Folder);
        string temp = Path.Combine(Folder, $"pipe.{Environment.ProcessId}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(temp, options)) writer.Write(name);
        File.Move(temp, NameFile, overwrite: true);
    }

    /// The running Expanse's pipe, connected; null if Expanse isn't running.
    /// UnauthorizedAccessException if Expanse is running as administrator and this isn't, or if
    /// whatever holds the pipe isn't yours (then nothing has been sent).
    public static NamedPipeClientStream? Connect(int timeoutMilliseconds)
    {
        string name;
        try { name = File.ReadAllText(NameFile).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (!name.StartsWith("expanse-", StringComparison.Ordinal) || name.Length != 40 || !name[8..].All(char.IsAsciiHexDigitLower))
            return null;
        // Elsewhere than Windows the runtime checks the server's user itself.
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(timeoutMilliseconds);
            if (OperatingSystem.IsWindows()) CheckOwner(pipe);
            return pipe;
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            return null;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// The connected pipe's owner must be you: your account, or Administrators when you're
    /// running as administrator, which is who owns what an elevated Expanse creates. Read from
    /// the handle just connected, so it's the same pipe the command goes to.
    static void CheckOwner(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        using var me = WindowsIdentity.GetCurrent();
        if (owner is null || (owner != me.User && owner != me.Owner))
            throw new UnauthorizedAccessException($"the command pipe is owned by {owner?.Value ?? "nobody"}, not you");
    }
}
