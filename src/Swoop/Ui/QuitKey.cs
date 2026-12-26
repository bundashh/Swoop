using System.Runtime.InteropServices;

namespace Swoop.Ui;

/// <summary>
/// The quit shortcut, listened for on its own thread so that it still works if the rest of Swoop is stuck.
/// </summary>
internal sealed class QuitKey : IDisposable
{
    const uint Alt = 1, Control = 2, Shift = 4, NoRepeat = 0x4000;
    const int WM_HOTKEY = 0x0312, WM_QUIT = 0x12;

    readonly Thread _thread;
    uint _id;

    /// <summary>The shortcut that was free, or null when another app has both.</summary>
    public string? Name { get; private set; }

    public QuitKey(Action pressed)
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _id = GetCurrentThreadId();
            if (RegisterHotKey(0, 1, Control | Alt | NoRepeat, (uint)Keys.X)) Name = "Ctrl+Alt+X";
            else if (RegisterHotKey(0, 1, Control | Alt | Shift | NoRepeat, (uint)Keys.X)) Name = "Ctrl+Alt+Shift+X";
            ready.Set();
            while (GetMessage(out var message, 0, 0, 0) > 0)
                if (message.Id == WM_HOTKEY) pressed();
            UnregisterHotKey(0, 1);
        }) { IsBackground = true, Name = "swoop-quit-key" };
        _thread.Start();
        ready.Wait(2000);
    }

    public void Dispose()
    {
        if (_thread.IsAlive) PostThreadMessage(_id, WM_QUIT, 0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Message { public nint Window; public int Id; public nint W, L; public uint Time; public int X, Y; }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll")] static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, int message, nint w, nint l);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
