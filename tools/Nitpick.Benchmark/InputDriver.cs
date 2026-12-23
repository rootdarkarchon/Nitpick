using System.Runtime.InteropServices;

namespace Nitpick.Benchmark;

/// <summary>Types and moves the mouse like a person, with SendInput. Remembers what is down, to release it on abort.</summary>
internal sealed class InputDriver
{
    /// <summary>Marks the benchmark's own input for <see cref="InputGuard"/>.</summary>
    internal const nint Signature = 0x4E504245;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint KeyUp = 0x0002;
    private const uint ExtendedKey = 0x0001;
    private const uint Move = 0x0001;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint Absolute = 0x8000;
    private const uint VirtualDesktop = 0x4000;

    /// <summary>An unassigned key. Pressed with modifiers held, it keeps the Start menu closed.</summary>
    private const Keys Unassigned = (Keys)0xFF;

    private readonly List<Keys> _down = [];
    private bool _buttonDown;

    /// <returns>The time just before the key that triggers the hotkey went down.</returns>
    internal long Press(Chord chord)
    {
        foreach (Keys modifier in chord.Modifiers)
            Key(modifier, down: true);
        if (chord.Modifiers.Length > 0)
            Thread.Sleep(30);

        long pressed = Timing.Now;
        Key(chord.Key, down: true);
        Thread.Sleep(5);
        Key(chord.Key, down: false);
        if (chord.Modifiers.Length > 0)
        {
            Key(Unassigned, down: true);
            Key(Unassigned, down: false);
        }

        foreach (Keys modifier in chord.Modifiers.Reverse())
            Key(modifier, down: false);
        return pressed;
    }

    internal void MoveTo(Point point)
    {
        Rectangle desktop = SystemInformation.VirtualScreen;

        // Rounded up, so that Windows' rounding down arrives at exactly this pixel.
        int x = (int)((((long)point.X - desktop.X) * 65536 + desktop.Width - 1) / desktop.Width);
        int y = (int)((((long)point.Y - desktop.Y) * 65536 + desktop.Height - 1) / desktop.Height);
        Mouse(x, y, Move | Absolute | VirtualDesktop);
    }

    /// <summary>Drags with the left button, always the same way for every app.</summary>
    /// <returns>The times of pressing and releasing the button.</returns>
    internal (long Down, long Up) Drag(Point from, Point to)
    {
        MoveTo(from);
        Thread.Sleep(30);
        long down = Timing.Now;
        Mouse(0, 0, LeftDown);
        _buttonDown = true;
        const int steps = 20;
        for (int i = 1; i <= steps; i++)
        {
            Thread.Sleep(10);
            MoveTo(new Point(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps));
        }

        Thread.Sleep(30);
        long up = Timing.Now;
        Mouse(0, 0, LeftUp);
        _buttonDown = false;
        return (down, up);
    }

    internal long Click(Point point)
    {
        MoveTo(point);
        Thread.Sleep(100);
        long at = Timing.Now;
        Mouse(0, 0, LeftDown);
        _buttonDown = true;
        Thread.Sleep(30);
        Mouse(0, 0, LeftUp);
        _buttonDown = false;
        return at;
    }

    internal void ReleaseAll()
    {
        foreach (Keys key in _down.ToArray())
            Key(key, down: false);
        if (_buttonDown)
        {
            Mouse(0, 0, LeftUp);
            _buttonDown = false;
        }
    }

    private void Key(Keys key, bool down)
    {
        uint flags = (down ? 0 : KeyUp) | (key is Keys.PrintScreen or Keys.LWin ? ExtendedKey : 0);
        var input = new Input
        {
            Type = InputKeyboard,
            Keyboard = new KeyboardData { Key = (ushort)key, Scan = (ushort)MapVirtualKey((uint)key, 0), Flags = flags, Extra = Signature },
        };
        Send(input);
        if (down)
            _down.Add(key);
        else
            _down.Remove(key);
    }

    private static void Mouse(int x, int y, uint flags) =>
        Send(new Input { Type = InputMouse, Mouse = new MouseData { X = x, Y = y, Flags = flags, Extra = Signature } });

    private static void Send(Input input)
    {
        if (SendInput(1, in input, Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException("Windows refused the input. Is the screen locked or a window of an administrator in front?");
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)]
        internal uint Type;

        [FieldOffset(8)]
        internal KeyboardData Keyboard;

        [FieldOffset(8)]
        internal MouseData Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        internal ushort Key;
        internal ushort Scan;
        internal uint Flags;
        internal uint Time;
        internal nint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        internal int X;
        internal int Y;
        internal uint Data;
        internal uint Flags;
        internal uint Time;
        internal nint Extra;
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, in Input input, int size);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint type);
}
