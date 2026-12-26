using System.Runtime.InteropServices;

namespace Swoop.Ui;

/// <summary>Keeps the PC and the display awake until disposed. Windows ties the request to a thread, so it gets its own.</summary>
public sealed class KeepAwake : IDisposable
{
    const uint Continuous = 0x80000000, SystemRequired = 0x1, DisplayRequired = 0x2;
    readonly ManualResetEventSlim _done = new();
    readonly Thread _thread;

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    public KeepAwake()
    {
        _thread = new Thread(() =>
        {
            SetThreadExecutionState(Continuous | SystemRequired | DisplayRequired);
            _done.Wait();
            SetThreadExecutionState(Continuous);
        }) { IsBackground = true };
        _thread.Start();
    }

    public void Dispose()
    {
        _done.Set();
        _thread.Join(1000);
    }
}
