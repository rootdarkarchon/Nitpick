using System.Runtime.InteropServices;

namespace Nitpick.Benchmark;

/// <summary>
/// Low-level hooks on their own thread. Once armed, input that nobody injected is the user's, and aborts the run. While
/// an app is not listening yet, the benchmark's own hotkey can be swallowed so Windows does not open its own tool.
/// </summary>
internal sealed class InputGuard : IDisposable
{
    private const int LowLevelKeyboard = 13;
    private const int LowLevelMouse = 14;
    private const uint KeyInjected = 0x10;
    private const uint MouseInjected = 0x01;
    private const uint WmQuit = 0x0012;
    private const uint WmReinstall = 0x8001;

    private readonly CancellationTokenSource _abort = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly HookProcedure _keyboard;
    private readonly HookProcedure _mouse;
    private uint _threadId;
    private nint _keyboardHook;
    private nint _mouseHook;
    private volatile Keys[] _swallow = [];
    private volatile bool _armed;
    private long _lastInput = Timing.Now;

    internal InputGuard()
    {
        _keyboard = OnKeyboard;
        _mouse = OnMouse;
        _thread = new Thread(Pump) { IsBackground = true, Priority = ThreadPriority.Highest };
        _thread.Start();
        _ready.Wait();
    }

    internal CancellationToken Abort => _abort.Token;

    /// <summary>Why the run was aborted, or null.</summary>
    internal string? Reason { get; private set; }

    /// <summary>When a key or the mouse was last used, by anyone, or else when watching started.</summary>
    internal long LastInput => Interlocked.Read(ref _lastInput);

    /// <summary>From now on, the user's input aborts.</summary>
    internal void Arm() => _armed = true;

    internal void Cancel(string reason)
    {
        if (_abort.IsCancellationRequested)
            return;
        Reason = reason;
        _abort.Cancel();
    }

    /// <summary>
    /// Swallows these keys if the benchmark injects them and no app took them before. Call before starting the app, so
    /// that the app's own hook comes first.
    /// </summary>
    internal void Swallow(Keys[] keys)
    {
        _swallow = keys;
        if (keys.Length > 0)
        {
            _ready.Reset();
            PostThreadMessage(_threadId, WmReinstall, 0, 0);
            _ready.Wait();
        }
    }

    public void Dispose()
    {
        PostThreadMessage(_threadId, WmQuit, 0, 0);
        _thread.Join();
        _abort.Dispose();
        _ready.Dispose();
    }

    private void Pump()
    {
        _threadId = GetCurrentThreadId();
        Install();
        while (GetMessage(out Msg message, 0, 0, 0) > 0)
        {
            if (message.Id == WmReinstall)
                Install();
        }

        UnhookWindowsHookEx(_keyboardHook);
        UnhookWindowsHookEx(_mouseHook);
    }

    /// <summary>Hooks installed last are called first, so installing again moves ours to the front.</summary>
    private void Install()
    {
        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            UnhookWindowsHookEx(_mouseHook);
        }

        _keyboardHook = SetWindowsHookEx(LowLevelKeyboard, _keyboard, GetModuleHandle(null), 0);
        _mouseHook = SetWindowsHookEx(LowLevelMouse, _mouse, GetModuleHandle(null), 0);
        if (_keyboardHook == 0 || _mouseHook == 0)
            Cancel("The input hooks could not be installed.");
        _ready.Set();
    }

    private nint OnKeyboard(int code, nint message, nint data)
    {
        if (code == 0)
        {
            var key = Marshal.PtrToStructure<KeyboardInfo>(data);
            Interlocked.Exchange(ref _lastInput, Timing.Now);
            if (_armed && (key.Flags & KeyInjected) == 0)
                Cancel($"Real keyboard input (key {(Keys)key.Key}).");
            else if (key.Extra == InputDriver.Signature && _swallow.AsSpan().Contains((Keys)key.Key))
                return 1;
        }

        return CallNextHookEx(0, code, message, data);
    }

    private nint OnMouse(int code, nint message, nint data)
    {
        if (code == 0)
        {
            Interlocked.Exchange(ref _lastInput, Timing.Now);
            if (_armed && (Marshal.PtrToStructure<MouseInfo>(data).Flags & MouseInjected) == 0)
                Cancel("Real mouse input.");
        }

        return CallNextHookEx(0, code, message, data);
    }

    private delegate nint HookProcedure(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInfo
    {
        public uint Key;
        public uint Scan;
        public uint Flags;
        public uint Time;
        public nint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInfo
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Window;
        public uint Id;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int hook, HookProcedure procedure, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out Msg message, nint window, uint first, uint last);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
}
