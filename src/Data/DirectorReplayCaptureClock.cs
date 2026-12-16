namespace VSDirector.Data;

// Uses the engine's in-world stopwatch, which stops during a local world pause.
// A slow client frame must retain its full duration instead of compressing time.
internal sealed class DirectorReplayCaptureClock
{
    private long origin;
    private double elapsed;
    private bool paused;

    internal void Reset(long milliseconds)
    {
        origin = milliseconds;
        elapsed = 0d;
        paused = false;
    }

    internal double Seconds(long milliseconds)
        => elapsed + (paused ? 0d : Math.Max(0L, milliseconds - origin) / 1000d);

    internal void Pause(long milliseconds)
    {
        elapsed = Seconds(milliseconds);
        origin = milliseconds;
        paused = true;
    }

    internal void Resume(long milliseconds)
    {
        origin = milliseconds;
        paused = false;
    }
}
