using System.Runtime.InteropServices;

namespace Nitpick.Benchmark;

/// <summary>Listens for new clipboard images on its own thread, and keeps the user's text or image for later.</summary>
internal sealed class ClipboardWatcher : IDisposable
{
    private const uint Text = 13;
    private const uint Bitmap = 2;
    private const uint Dib = 8;
    private const uint DibV5 = 17;
    private const uint Moveable = 2;

    private readonly Lock _lock = new();
    private readonly List<ClipboardEvent> _events = [];
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly uint _png = RegisterClipboardFormat("PNG");
    private Listener? _listener;

    internal ClipboardWatcher()
    {
        _thread = new Thread(() =>
        {
            _listener = new Listener(OnChange);
            _ready.Set();
            Application.Run();
            _listener.DestroyHandle();
        })
        { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
    }

    /// <summary>The first image that arrived after <paramref name="after"/>.</summary>
    internal ClipboardEvent? FirstAfter(long after)
    {
        lock (_lock)
            return _events.Find(e => e.Time > after);
    }

    internal void Clear()
    {
        lock (_lock)
            _events.Clear();
    }

    /// <summary>The user's text and images, to be put back with <see cref="Restore"/>.</summary>
    internal List<(uint Format, byte[] Data)> Save()
    {
        var saved = new List<(uint, byte[])>();
        if (!Open(0))
            return saved;
        foreach (uint format in (uint[])[Text, Dib, _png])
        {
            if (Get(format) is { } data)
                saved.Add((format, data));
        }

        CloseClipboard();
        return saved;
    }

    /// <summary>Puts back what was saved. An empty list leaves an empty clipboard.</summary>
    internal void Restore(List<(uint Format, byte[] Data)> saved) => _listener!.Invoke(() =>
    {
        if (!Open(_listener.Handle))
            return;
        EmptyClipboard();
        foreach ((uint format, byte[] data) in saved)
        {
            nint memory = GlobalAlloc(Moveable, (nuint)data.Length);
            Marshal.Copy(data, 0, GlobalLock(memory), data.Length);
            GlobalUnlock(memory);
            SetClipboardData(format, memory);
        }

        CloseClipboard();
    });

    public void Dispose()
    {
        _listener?.Invoke(Application.ExitThread);
        _thread.Join();
        _ready.Dispose();
    }

    private void OnChange()
    {
        long time = Timing.Now;
        if (!IsClipboardFormatAvailable(_png) && !IsClipboardFormatAvailable(Dib) && !IsClipboardFormatAvailable(DibV5) && !IsClipboardFormatAvailable(Bitmap))
            return;

        byte[]? png = null;
        long? read = null;
        if (IsClipboardFormatAvailable(_png) && Open(_listener!.Handle))
        {
            png = Get(_png);
            read = png is null ? null : Timing.Now;
            CloseClipboard();
        }

        lock (_lock)
            _events.Add(new ClipboardEvent(time, read, png));
    }

    private static bool Open(nint owner)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            if (OpenClipboard(owner))
                return true;
            Thread.Sleep(1);
        }

        return false;
    }

    private static byte[]? Get(uint format)
    {
        nint memory = GetClipboardData(format);
        if (memory == 0)
            return null;
        nint pointer = GlobalLock(memory);
        if (pointer == 0)
            return null;
        var data = new byte[(int)GlobalSize(memory)];
        Marshal.Copy(pointer, data, 0, data.Length);
        GlobalUnlock(memory);
        return data;
    }

    private sealed class Listener : NativeWindow
    {
        private const int WmClipboardUpdate = 0x031D;
        private const int WmInvoke = 0x8001;

        private readonly Action _changed;
        private readonly Lock _lock = new();
        private readonly Queue<(Action Action, ManualResetEventSlim Done)> _queue = new();

        internal Listener(Action changed)
        {
            _changed = changed;
            CreateHandle(new CreateParams { Parent = -3 });
            AddClipboardFormatListener(Handle);
        }

        /// <summary>Runs on the listener's thread and waits for it.</summary>
        internal void Invoke(Action action)
        {
            using var done = new ManualResetEventSlim();
            lock (_lock)
                _queue.Enqueue((action, done));
            PostMessage(Handle, WmInvoke, 0, 0);
            done.Wait(TimeSpan.FromSeconds(10));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmClipboardUpdate)
                _changed();
            else if (m.Msg == WmInvoke)
            {
                (Action action, ManualResetEventSlim done) entry;
                lock (_lock)
                    entry = _queue.Dequeue();
                entry.action();
                entry.done.Set();
            }
            else
                base.WndProc(ref m);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(nint window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint size);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint memory);
}
