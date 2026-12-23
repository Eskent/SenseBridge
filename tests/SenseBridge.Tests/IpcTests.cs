using System.IO.Pipes;
using SenseBridge.Ipc;
using SenseBridge.Protocol;
using SenseBridge.Triggers;

namespace SenseBridge.Tests;

public class IpcTests
{
    [Fact]
    public void FrameRoundTripsEveryFieldType()
    {
        var state = new ControllerState { LeftX = 12, R2 = 250, Buttons = Buttons.Cross | Buttons.PS, BatteryPercent = 85 };
        var output = OutputState.Default;
        TriggerEffects.Weapon(ref output.RightTrigger, 2, 6, 8);

        var w = new FrameWriter();
        var frame = w.Begin(MessageType.State).U8(7).Bool(true).I32(-5).I64(long.MaxValue).F64(1.25)
            .Bytes([1, 2, 3]).Str("привіт").Str(null).Struct(ref state).Struct(ref output).Frame.ToArray();

        Assert.Equal((byte)MessageType.State, frame[4]);
        Assert.Equal(frame.Length - 5, BitConverter.ToInt32(frame, 0));

        var r = new FrameReader(frame.AsSpan(5));
        Assert.Equal(7, r.U8());
        Assert.True(r.Bool());
        Assert.Equal(-5, r.I32());
        Assert.Equal(long.MaxValue, r.I64());
        Assert.Equal(1.25, r.F64());
        Assert.Equal(new byte[] { 1, 2, 3 }, r.Bytes().ToArray());
        Assert.Equal("привіт", r.Str());
        Assert.Null(r.Str());
        var s2 = r.Struct<ControllerState>();
        Assert.Equal(state.Buttons, s2.Buttons);
        Assert.Equal(250, s2.R2);
        var o2 = r.Struct<OutputState>();
        Assert.True(o2.RightTrigger.SequenceEquals(output.RightTrigger));
    }

    /// <summary>
    /// Regression: on a synchronous pipe handle a blocked read stalls every write, and Host and App deadlocked.
    /// With overlapped handles both sides can read and write at the same time.
    /// </summary>
    [Fact]
    public async Task BothSidesCanWriteWhileTheOtherIsReading()
    {
        var name = "sb-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await accept;

        using var hostSide = new IpcConnection(server);
        using var appSide = new IpcConnection(client);

        const int Frames = 500;
        // Both sides sit in Receive while the other side writes — exactly the shape that deadlocked.
        // Dedicated threads, like the app and the host use: blocking reads on pool threads starve a 2-core CI runner.
        static Task<int> Reader(Func<int> work) => Task.Factory.StartNew(work, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        static Task Writer(Action work) => Task.Factory.StartNew(work, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var hostGot = Reader(() => CountFrames(hostSide, Frames));
        var appGot = Reader(() => CountFrames(appSide, Frames));
        var hostWrites = Writer(() => WriteFrames(hostSide, MessageType.State, Frames));
        var appWrites = Writer(() => WriteFrames(appSide, MessageType.SetOutput, Frames));

        var all = Task.WhenAll(hostGot, appGot, hostWrites, appWrites);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(Frames, await hostGot);
        Assert.Equal(Frames, await appGot);
    }

    [Fact]
    public async Task ReceiveReportsAClosedPipe()
    {
        var name = "sb-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await accept;

        using var appSide = new IpcConnection(client);
        server.Dispose(); // host process went away
        Assert.False(appSide.Receive(new byte[IpcProtocol.MaxFrame], out _, out _));
        Assert.False(appSide.Send(new FrameWriter().Begin(MessageType.Quit).Frame));
    }

    /// <summary>The host greets with many frames and only then reads; the pipe has no buffer, so somebody must read them.</summary>
    [Fact]
    public async Task PanicRestoreIsHeardByAHostThatIsStillGreeting()
    {
        var (server, client) = await ConnectedAsync();
        var host = Task.Factory.StartNew(() =>
        {
            using var conn = new IpcConnection(server);
            var w = new FrameWriter();
            conn.Send(w.Begin(MessageType.Hello).I32(IpcProtocol.Version).Frame);
            for (var i = 0; i < 200; i++) conn.Send(w.Begin(MessageType.State).I64(i).Frame);
            if (!conn.Receive(new byte[IpcProtocol.MaxFrame], out var type, out _)) return MessageType.Quit;
            conn.Send(w.Begin(MessageType.State).I64(0).Frame);
            conn.Send(w.Begin(MessageType.Notice).U8(0).Str("panic-restore").Str("2/1").Str(null).Frame);
            return type;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var outcome = HostRequests.AskPanicRestore(client, TimeSpan.FromSeconds(5), out var reverted, out var failed);
        Assert.Equal(HostRequests.Outcome.Done, outcome);
        Assert.Equal((2, 1), (reverted, failed));
        Assert.Equal(MessageType.PanicRestore, await host);
    }

    /// <summary>A host that hangs: the caller gets "no answer" after the deadline, never an exception.</summary>
    [Fact]
    public async Task PanicRestoreGivesUpOnAHostThatNeverReads()
    {
        var (server, client) = await ConnectedAsync();
        using var conn = new IpcConnection(server);
        var hello = Task.Run(() => conn.Send(new FrameWriter().Begin(MessageType.Hello).I32(IpcProtocol.Version).Frame));
        var outcome = HostRequests.AskPanicRestore(client, TimeSpan.FromMilliseconds(400), out _, out _);
        Assert.Equal(HostRequests.Outcome.NoAnswer, outcome);
        Assert.True(await hello);
    }

    private static async Task<(NamedPipeServerStream Server, NamedPipeClientStream Client)> ConnectedAsync()
    {
        var name = "sb-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        await client.ConnectAsync(2000);
        await accept;
        return (server, client);
    }

    private static int CountFrames(IpcConnection conn, int expected)
    {
        var buffer = new byte[IpcProtocol.MaxFrame];
        var count = 0;
        while (count < expected && conn.Receive(buffer, out _, out var length))
        {
            Assert.Equal(8, length);
            count++;
        }
        return count;
    }

    private static void WriteFrames(IpcConnection conn, MessageType type, int count)
    {
        var w = new FrameWriter();
        for (var i = 0; i < count; i++) Assert.True(conn.Send(w.Begin(type).I64(i).Frame));
    }

    [Theory]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x80000000u)]
    [InlineData((uint)IpcProtocol.MaxFrame + 1)]
    public void AFrameLongerThanAllowedClosesOnlyThatConnection(uint length)
    {
        using var server = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
        using var client = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, server.ClientSafePipeHandle);
        var header = new byte[5];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        header[4] = (byte)MessageType.SetOutput;
        client.Write(header);
        client.Flush();
        using var connection = new IpcConnection(server);
        Assert.False(connection.Receive(new byte[IpcProtocol.MaxFrame], out _, out _));
    }
}

public class PipeExistsTests
{
    [Fact]
    public void APipeExistsOnlyWhileServedAndTheAnswerIsImmediate()
    {
        var name = "SenseBridge.Test." + Guid.NewGuid().ToString("N");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(PipeOwner.Exists(name));
        Assert.True(watch.ElapsedMilliseconds < 100, $"took {watch.ElapsedMilliseconds} ms");
        using (new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            Assert.True(PipeOwner.Exists(name));
        Assert.False(PipeOwner.Exists(name));
    }
}
