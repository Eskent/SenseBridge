using System.Text;

namespace SenseBridge.Settings;

/// <summary>
/// Files that survive a crash or a power cut in the middle of a write, and reads that wait out a file another program
/// holds for a moment (antivirus, cloud sync, the other SenseBridge process).
/// </summary>
public static class AtomicFile
{
    /// <summary>How long a busy file is retried before giving up.</summary>
    public static readonly TimeSpan DefaultBusyWait = TimeSpan.FromSeconds(1.5);

    private const int RetryDelayMs = 50;

    /// <summary>
    /// Writes <paramref name="text"/> (UTF-8, no BOM) to a temporary file, flushes it to the disk and only then swaps it in
    /// for <paramref name="path"/> in one step. With <paramref name="backupPath"/> the old file is kept there.
    /// </summary>
    public static void WriteAllText(string path, string text, string? backupPath = null, TimeSpan? busyWait = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var temp = path + ".tmp";
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        Retry(() =>
        {
            // Written through and flushed on the stream that wrote it: FileStream.Flush(true) does nothing on a read-only one.
            using var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return 0;
        }, busyWait);
        Retry(() =>
        {
            if (!File.Exists(path)) File.Move(temp, path);
            else if (backupPath is null) File.Move(temp, path, overwrite: true);
            else File.Replace(temp, path, backupPath, ignoreMetadataErrors: true);
            return 0;
        }, busyWait);
    }

    /// <summary>Reads a whole file, retrying while another program holds it.</summary>
    public static string ReadAllText(string path, TimeSpan? busyWait = null) => Retry(() => File.ReadAllText(path), busyWait);

    /// <summary>Runs a file operation, retrying while the file is busy (sharing or lock violation, access denied by an open handle).</summary>
    public static T Retry<T>(Func<T> operation, TimeSpan? busyWait = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var deadline = Environment.TickCount64 + (long)(busyWait ?? DefaultBusyWait).TotalMilliseconds;
        while (true)
        {
            try
            {
                return operation();
            }
            catch (Exception ex) when (IsBusy(ex) && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(RetryDelayMs);
            }
        }
    }

    /// <summary>
    /// True for errors that go away when another program lets go of the file: sharing and lock violations, access denied
    /// (a replace while the target is open), and the replace errors 1175–1177.
    /// </summary>
    public static bool IsBusy(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException or PathTooLongException => false,
        UnauthorizedAccessException => true,
        IOException io => (io.HResult & 0xFFFF) is 5 or 32 or 33 or 1175 or 1176 or 1177,
        _ => false,
    };
}
