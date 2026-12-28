namespace MidiGrabber.Core.Services;

public static class TimingConverter
{
    public const int DefaultPpq = 480;

    /// <summary>
    /// Computes the non-negative leading silence shift (in seconds) needed to align
    /// <paramref name="firstBeatOffsetSec"/> onto a bar boundary without clipping pickups.
    /// When firstBeatOffsetSec is 0, returns 0 (exact original timing).
    /// </summary>
    public static double ComputeAlignmentShiftSeconds(double bpm, double firstBeatOffsetSec)
    {
        if (firstBeatOffsetSec <= 1e-9 || bpm <= 0)
            return 0.0;

        double barSeconds = 4.0 * 60.0 / bpm;
        double rem = firstBeatOffsetSec % barSeconds;
        if (rem <= 1e-6)
            return 0.0;

        return barSeconds - rem;
    }

    public static long SecondsToTicks(double seconds, double bpm, int ppq = DefaultPpq, double firstBeatOffsetSec = 0.0)
    {
        double safeBpm = Math.Clamp(bpm, 20.0, 300.0);
        double shift = ComputeAlignmentShiftSeconds(safeBpm, firstBeatOffsetSec);
        double adjusted = Math.Max(0.0, seconds + shift);
        return Math.Max(0L, (long)Math.Round(adjusted * safeBpm * ppq / 60.0));
    }

    public static double TicksToSeconds(long ticks, double bpm, int ppq = DefaultPpq)
    {
        double safeBpm = Math.Clamp(bpm, 20.0, 300.0);
        return ticks * 60.0 / (safeBpm * ppq);
    }

    public static int BpmToMicrosecondsPerQuarter(double bpm)
    {
        double safeBpm = Math.Clamp(bpm, 20.0, 300.0);
        return Math.Max(1, (int)Math.Round(60_000_000.0 / safeBpm));
    }

    public static double MicrosecondsPerQuarterToBpm(int mpqn)
    {
        return mpqn > 0 ? 60_000_000.0 / mpqn : 120.0;
    }
}
