using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace GrokBot.Desktop;

internal static partial class DesktopInput
{
    private const uint MouseInputType = 0;
    private const uint KeyboardInputType = 1;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint KeyUp = 0x0002;
    private const uint Unicode = 0x0004;
    private const ushort Shift = 0x10;
    private const ushort Control = 0x11;
    private const ushort Alt = 0x12;
    private const ushort Enter = 0x0D;

    public static void Focus(nint window, AutomationElement composer)
    {
        if (IsIconic(window))
            ShowWindow(window, 9);
        if (GetForegroundWindow() != window)
            SetForegroundWindow(window);
        RequireForeground(window);

        if (composer.Current.HasKeyboardFocus)
            return;
        if (!composer.TryGetClickablePoint(out Point point))
        {
            var bounds = composer.Current.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1)
                throw new GrokBotException("The Grok Bot composer must be visible to enter a prompt.");
            point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        }

        var hit = AutomationElement.FromPoint(point);
        while (hit is not null && !hit.Equals(composer))
            hit = TreeWalker.RawViewWalker.GetParent(hit);
        if (hit is null)
            throw new GrokBotException("The Grok Bot composer is covered by another control or window.");

        RequireForeground(window);
        GetCursorPos(out var cursor);
        if (!SetCursorPos((int)point.X, (int)point.Y))
            throw new GrokBotException("Windows could not move the pointer to the Grok Bot composer.");
        Send([Mouse(LeftDown), Mouse(LeftUp)]);
        SetCursorPos(cursor.X, cursor.Y);
    }

    public static void Type(nint window, AutomationElement composer, string prompt, Action check)
    {
        // Send short batches to recheck foreground and cancellation during long prompts.
        var batch = new List<NativeInput>(64);
        foreach (char character in prompt)
        {
            if (character == '\n')
            {
                batch.Add(Key(Shift, 0, 0));
                batch.Add(Key(Enter, 0, 0));
                batch.Add(Key(Enter, 0, KeyUp));
                batch.Add(Key(Shift, 0, KeyUp));
            }
            else
            {
                batch.Add(Key(0, character, Unicode));
                batch.Add(Key(0, character, Unicode | KeyUp));
            }

            // Keep a surrogate pair in the same batch.
            if (batch.Count >= 60 && !char.IsHighSurrogate(character))
                Flush();
        }

        if (batch.Count > 0)
            Flush();

        void Flush()
        {
            check();
            RequireForeground(window);
            if (!composer.Current.HasKeyboardFocus)
                throw new GrokBotException("The Grok Bot composer lost focus while entering the prompt.");
            if (IsDown(Shift) || IsDown(Control) || IsDown(Alt) || IsDown(0x5B) || IsDown(0x5C))
                throw new GrokBotException("Release the modifier keys before using the Grok Bot bridge.");
            Send(batch.ToArray());
            batch.Clear();
        }
    }

    private static void ReleaseKeys()
    {
        // Release Shift or Enter if a batch was only partly sent, for example during Shift+Enter.
        NativeInput[] releases = new[] { Shift, Enter }.Where(key => IsDown(key)).Select(key => Key(key, 0, KeyUp)).ToArray();
        if (releases.Length > 0)
            SendInput((uint)releases.Length, releases, Marshal.SizeOf<NativeInput>());
    }

    public static nint GetForegroundWindowHandle() => GetForegroundWindow();

    public static void RestoreForeground(nint previous, nint window)
    {
        // Only give focus back if the bridge's window still has it.
        if (previous != 0 && previous != window && GetForegroundWindow() == window)
            SetForegroundWindow(previous);
    }

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static void RequireForeground(nint window)
    {
        if (GetForegroundWindow() != window)
            throw new GrokBotException("Bring the Grok Bot window to the foreground before using the bridge.");
    }

    private static void Send(NativeInput[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (sent != inputs.Length)
        {
            int error = Marshal.GetLastWin32Error();
            ReleaseKeys();
            throw new GrokBotException("Windows could not send all input to the Grok Bot composer.",
                new Win32Exception(error));
        }
    }

    private static NativeInput Mouse(uint flags) => new()
    {
        Type = MouseInputType,
        Data = new InputData { Mouse = new MouseEvent { Flags = flags } }
    };

    private static NativeInput Key(ushort key, ushort scan, uint flags) => new()
    {
        Type = KeyboardInputType,
        Data = new InputData { Keyboard = new KeyboardEvent { Key = key, Scan = scan, Flags = flags } }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseEvent Mouse;
        [FieldOffset(0)] public KeyboardEvent Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseEvent
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardEvent
    {
        public ushort Key;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out CursorPoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
}

