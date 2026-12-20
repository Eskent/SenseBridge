using System.IO;
using System.IO.Pipes;
using Serilog;

namespace SenseBridge.App.Services;

/// <summary>
/// One app per Windows user session (SPEC §6): a named mutex decides who is first; a second start sends
/// "activate" over a named pipe so the first instance brings its window forward, then exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly string Id = $"SenseBridge.{AppPaths.InstanceName}";
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    /// <summary>Returns the owner object for the first instance, or null if another instance is running.</summary>
    public static SingleInstance? TryAcquire()
    {
        var mutex = new Mutex(initiallyOwned: true, $@"Local\{Id}", out var createdNew);
        if (createdNew) return new SingleInstance(mutex);
        mutex.Dispose();
        return null;
    }

    /// <summary>Asks the running instance to show its window. Returns false if it did not answer.</summary>
    public static bool SignalFirstInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out);
            client.Connect(1500);
            using var w = new StreamWriter(client);
            w.WriteLine("activate");
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            Log.Warning(ex, "Could not reach the running instance");
            return false;
        }
    }

    /// <summary>Listens for activation requests from later starts. <paramref name="onActivate"/> runs on a pool thread.</summary>
    public void Listen(Action onActivate)
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(Id, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                    using var r = new StreamReader(server);
                    if (await r.ReadLineAsync(_cts.Token).ConfigureAwait(false) == "activate") onActivate();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException ex)
                {
                    Log.Warning(ex, "Single-instance pipe error");
                }
            }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _cts.Dispose();
    }
}
