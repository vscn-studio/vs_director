namespace VSDirector.Rendering;

internal static class DirectorLiveFramePacing
{
    internal static bool IsDue(long elapsedMilliseconds, int framesPerSecond, ref long lastSlot)
    {
        long elapsed = Math.Max(0, elapsedMilliseconds);
        int rate = Math.Clamp(framesPerSecond, 1, 240);
        long slot = elapsed / 1000 * rate + elapsed % 1000 * rate / 1000;
        if (slot <= lastSlot) return false;
        lastSlot = slot;
        return true;
    }
}
