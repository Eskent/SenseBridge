using System.Threading.Channels;
using SenseBridge.Protocol;
using Serilog;

namespace SenseBridge.Devices;

/// <summary>A request from the UI (or an API) to change what a controller does.</summary>
public readonly record struct ControllerCommand(ControllerSession Session, OutputState Output);

/// <summary>
/// The only path from UI threads into controller sessions (SPEC §6): commands go into a channel and one pump task
/// applies them, so each session has exactly one output writer and the UI never waits on I/O.
/// </summary>
public sealed class ControllerCommands : IDisposable
{
    private readonly Channel<ControllerCommand> _channel = Channel.CreateUnbounded<ControllerCommand>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _pump;

    public ControllerCommands() => _pump = Task.Run(PumpAsync);

    public bool SetOutput(ControllerSession session, in OutputState output) =>
        _channel.Writer.TryWrite(new ControllerCommand(session, output));

    private async Task PumpAsync()
    {
        await foreach (var command in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (command.Session.IsConnected) command.Session.SetOutput(command.Output);
            }
            catch (ObjectDisposedException)
            {
                // Session went away between enqueue and apply.
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Controller command failed");
            }
        }
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _pump.Wait(TimeSpan.FromSeconds(1));
    }
}
