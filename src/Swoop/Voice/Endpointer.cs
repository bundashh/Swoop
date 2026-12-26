using System.Numerics;

namespace Swoop.Voice;

/// <summary>Decides from loudness alone when someone starts speaking and how long they have been quiet since.</summary>
public sealed class Endpointer
{
    public const int FrameMs = 20, FrameSamples = 16 * FrameMs;
    const double MinOnset = 300, MinSustain = 220;
    readonly double[] _recent = new double[3000 / FrameMs];
    int _frames, _history, _run;
    double _peak;

    public double Floor { get; private set; } = 100;
    public bool InSpeech { get; private set; }
    public int QuietMs { get; private set; }
    public int VoicedMs { get; private set; }

    public static double Rms(ReadOnlySpan<short> frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += (double)s * s;
        return frame.Length == 0 ? 0 : Math.Sqrt(sum / frame.Length);
    }

    /// <summary>Takes in one frame's loudness. True when speech starts with it.</summary>
    public bool Push(double rms)
    {
        _recent[_frames++ % _recent.Length] = rms;
        // Speech has gaps. What never once fell quiet for 3 s is noise, however loud, and must not stay "speech".
        if (_frames >= _recent.Length) Floor = Math.Max(Floor, _recent.Min());

        if (!InSpeech)
        {
            bool loud = rms > Math.Max(Floor * 3, MinOnset);
            _history = ((_history << 1) | (loud ? 1 : 0)) & 31;
            if (!loud) Floor = Math.Max(20, Floor + (rms - Floor) * (rms < Floor ? 0.1 : 0.02));
            // 4 of the last 5 frames: a key click or a knock is shorter than that.
            if (BitOperations.PopCount((uint)_history) < 4) return false;
            InSpeech = true;
            VoicedMs = 4 * FrameMs;
            QuietMs = _run = 0;
            _peak = rms;
            return true;
        }

        _peak = Math.Max(_peak, rms);
        // Also relative to how loud this utterance is, so faint background talk does not keep it open.
        if (rms > Math.Max(Math.Max(Floor * 2.2, MinSustain), Math.Min(_peak * 0.05, 800)))
        {
            VoicedMs += FrameMs;
            if (++_run >= 2) { QuietMs = 0; return false; } // a lone loud frame does not end a pause
        }
        else _run = 0;
        QuietMs += FrameMs;
        return false;
    }

    /// <summary>The utterance is over. What has been learnt about the room is kept.</summary>
    /// <param name="noisy">It was ended although sound goes on: that sound is the room, not the speaker.</param>
    public void Reset(bool noisy = false)
    {
        if (noisy)
        {
            double sum = 0;
            const int Last = 500 / FrameMs;
            for (int i = 1; i <= Last && i <= _frames; i++) sum += _recent[(_frames - i) % _recent.Length];
            Floor = Math.Max(Floor, Math.Min(400, sum / Math.Min(Last, Math.Max(1, _frames))));
        }
        InSpeech = false;
        _history = _run = QuietMs = VoicedMs = 0;
    }
}
