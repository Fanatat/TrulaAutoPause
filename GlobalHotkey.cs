using System.Runtime.InteropServices;

namespace TrulaAutoPause;

internal sealed class GlobalHotkey : NativeWindow, IDisposable
{
    private const int MessageHotkey = 0x0312;
    private const int HotkeyId = 1;
    private const uint Modifiers = 0x0001 | 0x0002 | 0x4000; // Alt, Control, NoRepeat
    private readonly Action pressed;

    public GlobalHotkey(Action pressed)
    {
        this.pressed = pressed;
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
    }

    public int ActiveKey { get; private set; }

    public bool TrySet(int functionKey)
    {
        if (functionKey == ActiveKey)
            return true;

        if (ActiveKey != 0)
        {
            UnregisterHotKey(Handle, HotkeyId);
            ActiveKey = 0;
        }

        if (functionKey == 0)
            return true;
        if (!RegisterHotKey(Handle, HotkeyId, Modifiers, (uint)Keys.F1 + (uint)(functionKey - 1)))
            return false;

        ActiveKey = functionKey;
        return true;
    }

    public void Dispose()
    {
        TrySet(0);
        DestroyHandle();
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == MessageHotkey && message.WParam == HotkeyId && ActiveKey != 0)
        {
            pressed();
            return;
        }
        base.WndProc(ref message);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
