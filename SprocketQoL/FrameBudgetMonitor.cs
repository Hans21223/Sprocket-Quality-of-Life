using System.Diagnostics;

namespace SprocketQoL;

/// Lightweight rolling per-frame timing tracker for QoL's Update + OnGUI work,
/// surfaced in Mod Options > System so builders on 460+ part vehicles can verify zero-stutter overhead.
internal static class FrameBudgetMonitor
{
    const int Window = 60;
    static readonly double[] samplesMs = new double[Window];
    static int cursor, count;
    static long accumTicks;
    static int lastFrame = -1;

    internal static long Begin() => Stopwatch.GetTimestamp();

    internal static void End(long startTicks, int frame)
    {
        long dt = Math.Max(0, Stopwatch.GetTimestamp() - startTicks);
        if (frame != lastFrame)
        {
            if (lastFrame >= 0)
            {
                samplesMs[cursor] = accumTicks * 1000.0 / Stopwatch.Frequency;
                cursor = (cursor + 1) % Window;
                if (count < Window) count++;
            }
            lastFrame = frame;
            accumTicks = dt;
        }
        else
        {
            accumTicks += dt;
        }
    }

    internal static double AverageMs
    {
        get
        {
            if (count == 0) return 0;
            double sum = 0;
            for (int i = 0; i < count; i++) sum += samplesMs[i];
            return sum / count;
        }
    }

    internal static double PeakMs
    {
        get
        {
            double peak = 0;
            for (int i = 0; i < count; i++) if (samplesMs[i] > peak) peak = samplesMs[i];
            return peak;
        }
    }

    internal static string Summary => count == 0
        ? "Measuring..."
        : $"{AverageMs:0.00} ms/frame avg (peak {PeakMs:0.00} ms)";
}
