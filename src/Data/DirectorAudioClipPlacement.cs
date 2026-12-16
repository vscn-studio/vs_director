namespace VSDirector.Data;

internal static class DirectorAudioClipPlacement
{
    internal readonly record struct Interval(Guid Id, double Start, double End);

    // Occupied intervals are sorted by start. Each free gap defines a range of valid start times.
    internal static double? Find(IReadOnlyList<Interval> occupied, Guid moving, double desired,
        double length, double lastStart, double snap)
    {
        double? best = null;
        double distance = double.PositiveInfinity;
        double left = 0;
        void Consider(double right)
        {
            double limit = Math.Min(lastStart, right - length);
            if (limit < left) return;
            double start = Math.Clamp(desired, left, limit);
            if (start - left <= snap && start - left <= limit - start) start = left;
            else if (right - length - start <= snap) start = limit;
            double delta = Math.Abs(desired - start);
            if (delta < distance) { distance = delta; best = start; }
        }
        foreach (var clip in occupied)
        {
            if (clip.Id == moving) continue;
            Consider(clip.Start);
            left = Math.Max(left, clip.End);
        }
        Consider(double.PositiveInfinity);
        return best;
    }
}
