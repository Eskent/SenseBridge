using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Serilog;

namespace SenseBridge.Profiles;

/// <summary>
/// Tells which program is in front, without polling: a <c>SetWinEventHook(EVENT_SYSTEM_FOREGROUND)</c> hook on its own
/// thread with a message loop (out-of-context hooks are delivered through it). Reports the process id and the full exe
/// path; elevated processes whose path cannot be read are reported with a null path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class ForegroundWatcher : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000, WinEventSkipOwnProcess = 0x0002;
    private const uint WmQuit = 0x0012;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private WinEventProc? _callback; // kept alive while the hook exists
    private uint _threadId;
    private int _lastPid;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    public ForegroundWatcher()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "SB foreground" };
    }

    /// <summary>Raised on the watcher's thread: process id and exe path (null when Windows does not tell).</summary>
    public event Action<int, string?>? Changed;

    public void Start()
    {
        _thread.Start();
        _ready.Wait(2000);
    }

    /// <summary>The program in front right now (for the first decision at start).</summary>
    public static (int Pid, string? Path) Current()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0) return (0, null);
        GetWindowThreadProcessId(hwnd, out var pid);
        return ((int)pid, PathOf((int)pid));
    }

    /// <summary>The exe path of a process, or null (gone, or elevated beyond what a normal process may query).</summary>
    public static string? PathOf(int pid)
    {
        if (pid <= 0) return null;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == 0) return null;
        try
        {
            unsafe
            {
                const int capacity = 1024;
                var buffer = stackalloc char[capacity];
                var size = (uint)capacity;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
            }
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        _callback = OnEvent;
        var hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, Marshal.GetFunctionPointerForDelegate(_callback), 0, 0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
        _ready.Set();
        if (hook == 0)
        {
            Log.Warning("Foreground hook failed ({Error}); profiles will not switch by game", Marshal.GetLastPInvokeError());
            return;
        }
        try
        {
            while (GetMessage(out var msg, 0, 0, 0) > 0) DispatchMessage(in msg);
        }
        finally
        {
            UnhookWinEvent(hook);
        }
    }

    private void OnEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == 0) return;
        GetWindowThreadProcessId(hwnd, out var pid);
        if ((int)pid == _lastPid || pid == 0) return;
        _lastPid = (int)pid;
        try
        {
            Changed?.Invoke((int)pid, PathOf((int)pid));
        }
        catch (Exception ex)
        {
            // Never let an exception unwind into user32's callback.
            Log.Error(ex, "Foreground change handler failed");
        }
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, 0, 0);
        if (_thread.IsAlive) _thread.Join(1000);
        _ready.Dispose();
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWinEventHook(uint eventMin, uint eventMax, nint module, nint callback, uint processId, uint threadId, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(out Msg msg, nint hwnd, uint min, uint max);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(in Msg msg);

    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessage(uint thread, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* buffer, ref uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
