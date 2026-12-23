using System.Globalization;
using System.IO.Pipes;

namespace SenseBridge.Ipc;

/// <summary>Asks the running host to do something, for tools without a window (the CLI).</summary>
public static class HostRequests
{
    /// <summary>The answer to a request.</summary>
    public enum Outcome
    {
        Done,

        /// <summary>The window is connected: the host takes one client at a time.</summary>
        Busy,

        /// <summary>The host did not answer in time.</summary>
        NoAnswer,
    }

    /// <summary>Runs Panic restore in the running host, which undoes its own changes too. Never throws.</summary>
    public static Outcome PanicRestore(TimeSpan timeout, out int reverted, out int failed)
    {
        reverted = failed = 0;
        try
        {
            using var pipe = new NamedPipeClientStream(".", IpcProtocol.PipeName, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            try
            {
                pipe.Connect((int)timeout.TotalMilliseconds);
            }
            catch (TimeoutException)
            {
                return Outcome.Busy;
            }
            if (!ServedByHost(pipe)) return Outcome.NoAnswer;
            return AskPanicRestore(pipe, timeout * 5, out reverted, out failed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException
                                       or ObjectDisposedException)
        {
            return Outcome.NoAnswer;
        }
    }

    /// <summary>The conversation over a connected pipe; <paramref name="patience"/> is for all of it.</summary>
    internal static Outcome AskPanicRestore(PipeStream pipe, TimeSpan patience, out int reverted, out int failed)
    {
        reverted = failed = 0;
        using var connection = new IpcConnection(pipe);
        // A host that never answers must not keep the caller waiting: the pipe closes after the deadline.
        using var deadlineTimer = new Timer(_ => pipe.Dispose(), null, patience, Timeout.InfiniteTimeSpan);
        var payload = new byte[IpcProtocol.MaxFrame];
        if (!connection.Receive(payload, out var type, out _) || type != MessageType.Hello) return Outcome.NoAnswer;
        // The pipe has no buffer: the host reads nothing until somebody has read the rest of its greeting. So the request
        // goes out on a thread of its own while this one keeps reading (both sides writing would wait for ever).
        new Thread(() => connection.Send(new FrameWriter().Begin(MessageType.PanicRestore).Frame))
        { IsBackground = true, Name = "SB panic request" }.Start();

        while (connection.Receive(payload, out type, out var length))
        {
            if (type != MessageType.Notice) continue;
            var r = new FrameReader(payload.AsSpan(0, length));
            r.U8();
            if (r.Str() != "panic-restore" || r.Str() is not { } counts) continue;
            var parts = counts.Split('/');
            reverted = int.Parse(parts[0], CultureInfo.InvariantCulture);
            failed = int.Parse(parts[1], CultureInfo.InvariantCulture);
            return Outcome.Done;
        }
        return Outcome.NoAnswer;
    }

    /// <summary>The pipe is served by SenseBridge.Host that is not sandboxed (<see cref="PipePeer"/>).</summary>
    private static bool ServedByHost(NamedPipeClientStream pipe) =>
        PipePeer.IsTrusted(PipeOwner.ServerProcessId(pipe.SafePipeHandle), out _, "SenseBridge.Host");
}
