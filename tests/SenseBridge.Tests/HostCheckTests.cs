using System.Buffers.Binary;
using SenseBridge.Ipc;

namespace SenseBridge.Tests;

/// <summary>
/// A window meets hosts of other versions and other folders (an update over a running copy, two unpacked zips). It must
/// always be able to read the greeting's version and ask such a host to quit: those parts never change.
/// </summary>
public sealed class HostCheckTests
{
    private const string Dir = @"C:\Apps\SenseBridge";

    [Fact]
    public void IntegrityLevelsAreRead()
    {
        // This test runs as an ordinary or an administrator program: Medium or High.
        Assert.InRange(Elevation.IntegrityOf(Environment.ProcessId) ?? 0, Elevation.MediumIntegrity, 0x3000);
        Assert.Null(Elevation.IntegrityOf(0));
        Assert.Null(Elevation.IntegrityOf(int.MaxValue));
    }

    [Fact]
    public void APipePeerIsTrustedOnlyByItsImageAndIntegrity()
    {
        var self = Path.GetFileNameWithoutExtension(Environment.ProcessPath!);
        Assert.True(PipePeer.IsTrusted(Environment.ProcessId, out var path, "Other", self));
        Assert.Equal(Environment.ProcessPath, path, ignoreCase: true);
        Assert.False(PipePeer.IsTrusted(Environment.ProcessId, out _, "SenseBridge.Host"));
        // Nothing to read means no: a process gone, or one that made itself unreadable.
        Assert.False(PipePeer.IsTrusted(0, out _, self));
        Assert.False(PipePeer.IsTrusted(int.MaxValue, out _, self));
    }

    [Fact]
    public void TheWayToMeetAnyOtherVersionNeverChanges()
    {
        Assert.Equal(1, (int)MessageType.Hello);
        Assert.Equal(72, (int)MessageType.Quit);
        Assert.StartsWith("SenseBridge.Host.", IpcProtocol.PipeName, StringComparison.Ordinal);

        // Frame: payload length (UInt32, little-endian), type, payload. Hello's payload starts with the protocol version.
        var hello = new FrameWriter().Begin(MessageType.Hello).I32(IpcProtocol.Version).Frame.ToArray();
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(hello));
        Assert.Equal(1, hello[4]);
        Assert.Equal(IpcProtocol.Version, BinaryPrimitives.ReadInt32LittleEndian(hello.AsSpan(5)));
        Assert.Equal([0, 0, 0, 0, 72], new FrameWriter().Begin(MessageType.Quit).Frame.ToArray());
    }

    [Fact]
    public void TheSameBuildFromTheSameFolderIsUsed() =>
        Assert.Equal(HostCheck.Verdict.Use, HostCheck.Decide(IpcProtocol.Version, true, "0.1.0", Dir + @"\", "0.1.0", Dir));

    [Theory]
    [InlineData(4, true, null, Dir)] // an older protocol
    [InlineData(-1, true, "0.1.0", Dir)]
    [InlineData(0, false, "0.1.0", Dir)] // other sizes
    [InlineData(0, true, "0.1.0-preview.3", Dir)] // same protocol, other release
    [InlineData(0, true, "0.1.0", @"C:\Users\me\Downloads\SenseBridge")] // the same release unpacked elsewhere
    public void AnythingElseIsAskedToQuit(int protocol, bool sizes, string? version, string directory) =>
        Assert.Equal(HostCheck.Verdict.Replace,
            HostCheck.Decide(protocol == 0 ? IpcProtocol.Version : protocol, sizes, version, directory, "0.1.0", Dir));

    [Fact]
    public void AnUnknownHostFolderDoesNotCount() =>
        Assert.Equal(HostCheck.Verdict.Use, HostCheck.Decide(IpcProtocol.Version, true, "0.1.0", null, "0.1.0", Dir));

    [Fact]
    public void TheProcessAtTheOtherEndOfALocalConnectionIsFound()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            client.Connect((System.Net.IPEndPoint)listener.LocalEndpoint);
            using var accepted = listener.AcceptTcpClient();
            var owner = SenseBridge.Virtual.UsbIp.TcpOwner.ProcessOf((System.Net.IPEndPoint)accepted.Client.LocalEndPoint!,
                (System.Net.IPEndPoint)accepted.Client.RemoteEndPoint!);
            Assert.Equal(Environment.ProcessId, owner);
        }
        finally
        {
            listener.Stop();
        }
    }
}
