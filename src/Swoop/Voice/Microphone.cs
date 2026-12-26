// winmm waveIn capture of the Windows default microphone, 16 kHz mono 16-bit.
using System.Runtime.InteropServices;

namespace Swoop.Voice;

/// <summary>Where the listener's sound comes from.</summary>
public interface IAudioSource : IDisposable
{
    /// <summary>
    /// Starts delivering frames of <see cref="Endpointer.FrameSamples"/> samples on a background thread.
    /// Returns why it could not, or null. <paramref name="lost"/> is called if the sound stops by itself.
    /// </summary>
    string? Start(Action<short[]> frame, Action<string> lost);
}

public sealed unsafe class Microphone : IAudioSource
{
    const int Buffers = 50, Bytes = Endpointer.FrameSamples * 2; // 1 s of 20 ms buffers
    const int Mapper = -1, CallbackEvent = 0x50000, Done = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveFormat { public short tag, channels; public int rate, bytesPerSecond; public short align, bits, extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WaveHeader { public nint data; public int length, recorded; public nint user; public int flags, loops; public nint next, reserved; }

    [DllImport("winmm.dll")] static extern int waveInGetNumDevs();
    [DllImport("winmm.dll")] static extern int waveInOpen(out nint handle, int device, ref WaveFormat format, nint callback, nint instance, int flags);
    [DllImport("winmm.dll")] static extern int waveInPrepareHeader(nint handle, WaveHeader* header, int size);
    [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(nint handle, WaveHeader* header, int size);
    [DllImport("winmm.dll")] static extern int waveInAddBuffer(nint handle, WaveHeader* header, int size);
    [DllImport("winmm.dll")] static extern int waveInStart(nint handle);
    [DllImport("winmm.dll")] static extern int waveInReset(nint handle);
    [DllImport("winmm.dll")] static extern int waveInClose(nint handle);

    [DllImport("winmm.dll")] static extern int waveInMessage(nint device, int message, ref int first, ref int second);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int waveInGetDevCapsW(nint device, byte* caps, int size);

    public static int DeviceCount => waveInGetNumDevs();

    /// <summary>Which device Windows would record from now. Asks only; nothing is opened.</summary>
    public static string DefaultDevice()
    {
        int id = -1, status = 0;
        if (waveInMessage(Mapper, 0x2015 /* DRVM_MAPPER_PREFERRED_GET */, ref id, ref status) != 0 || id < 0) return $"{DeviceCount}";
        var caps = stackalloc byte[80];                // WAVEINCAPSW; the name starts at byte 8
        var name = waveInGetDevCapsW(id, caps, 80) == 0 ? new string((char*)(caps + 8), 0, 32).TrimEnd('\0') : "";
        return $"{id} {name}";
    }

    readonly AutoResetEvent _filled = new(false);
    readonly WaveHeader*[] _headers = new WaveHeader*[Buffers];
    nint _handle;
    Thread? _thread;
    volatile bool _stop;
    string _device = "";

    public string? Start(Action<short[]> frame, Action<string> lost)
    {
        if (DeviceCount == 0) return "no microphone found";
        _device = DefaultDevice();
        var format = new WaveFormat { tag = 1, channels = 1, rate = 16000, bytesPerSecond = 32000, align = 2, bits = 16 };
        int error = waveInOpen(out _handle, Mapper, ref format, _filled.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
        if (error != 0) { _handle = 0; return $"the microphone could not be opened (winmm error {error})"; }

        for (int i = 0; i < Buffers && error == 0; i++)
        {
            var header = _headers[i] = (WaveHeader*)NativeMemory.AllocZeroed((nuint)sizeof(WaveHeader));
            header->data = (nint)NativeMemory.AllocZeroed(Bytes);
            header->length = Bytes;
            error = waveInPrepareHeader(_handle, header, sizeof(WaveHeader));
            if (error == 0) error = waveInAddBuffer(_handle, header, sizeof(WaveHeader));
        }
        if (error == 0) error = waveInStart(_handle);
        if (error != 0) { Close(); return $"the microphone could not be started (winmm error {error})"; }

        _thread = new Thread(() => Read(frame, lost)) { IsBackground = true, Name = "swoop-mic", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        return null;
    }

    void Read(Action<short[]> frame, Action<string> lost)
    {
        int turn = 0;
        long looked = Environment.TickCount64;
        while (!_stop)
        {
            // An open recording stays on its device when the owner switches to another, so look now and then.
            if (Environment.TickCount64 - looked >= 2000)
            {
                looked = Environment.TickCount64;
                if (DefaultDevice() != _device) { lost("the microphone changed"); return; }
            }
            bool signalled = _filled.WaitOne(2000);
            bool any = false;
            while (!_stop && (Volatile.Read(ref _headers[turn]->flags) & Done) != 0)
            {
                var header = _headers[turn];
                if (header->recorded == Bytes)
                    frame(new ReadOnlySpan<short>((void*)header->data, Endpointer.FrameSamples).ToArray());
                if (waveInAddBuffer(_handle, header, sizeof(WaveHeader)) != 0) { lost("the microphone was disconnected"); return; }
                turn = (turn + 1) % Buffers;
                any = true;
            }
            if (!signalled && !any && !_stop) { lost("the microphone stopped delivering sound"); return; }
        }
    }

    void Close()
    {
        if (_handle == 0) return;
        waveInReset(_handle);
        for (int i = 0; i < Buffers; i++)
        {
            if (_headers[i] == null) continue;
            waveInUnprepareHeader(_handle, _headers[i], sizeof(WaveHeader));
            NativeMemory.Free((void*)_headers[i]->data);
            NativeMemory.Free(_headers[i]);
            _headers[i] = null;
        }
        waveInClose(_handle);
        _handle = 0;
    }

    public void Dispose()
    {
        _stop = true;
        if (_handle == 0) return;
        _filled.Set();
        _thread?.Join();
        Close();
        _filled.Dispose();
    }
}
