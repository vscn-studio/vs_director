namespace VSDirector.Data;

public readonly record struct DirectorReplayAnchorPose(
    double X,
    double Y,
    double Z,
    int Dimension);

public static class DirectorReplayAnchorSelector
{
    private const int ChunkSize = 32;

    public static bool TrySelect(
        DirectorReplayDocument? document,
        double timeSeconds,
        string? preferredPlayerUid,
        out DirectorReplayAnchorPose pose)
    {
        pose = default;
        if (document is null)
        {
            return false;
        }

        var actors = document.Actors;
        string preferredUid = preferredPlayerUid?.Trim() ?? string.Empty;

        if (actors is { Count: > 0 }
            && (TrySelectActor(actors, timeSeconds, preferredUid, requireVisible: true, out pose)
                || TrySelectActor(actors, timeSeconds, preferredUid, requireVisible: false, out pose)))
        {
            return true;
        }

        DirectorReplayWorldSnapshot? snapshot = document.WorldSnapshot;
        if (snapshot?.Chunks is not { Count: > 0 })
        {
            return false;
        }

        pose = new DirectorReplayAnchorPose(
            snapshot.CenterChunkX * ChunkSize + ChunkSize / 2d,
            0d,
            snapshot.CenterChunkZ * ChunkSize + ChunkSize / 2d,
            snapshot.Dimension);
        return true;
    }

    private static bool TrySelectActor(
        IReadOnlyList<DirectorReplayActorTrack> actors,
        double timeSeconds,
        string preferredPlayerUid,
        bool requireVisible,
        out DirectorReplayAnchorPose pose)
    {
        pose = default;
        // Preserve stable priority without sorting the whole cast on every camera query.
        for (int priority = preferredPlayerUid.Length > 0 ? 2 : 1; priority >= 0; priority--)
        {
            for (int i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor?.Samples is not { Count: > 0 }) continue;
                int rank = preferredPlayerUid.Length > 0 && actor.PlayerUid == preferredPlayerUid ? 2
                    : !string.IsNullOrWhiteSpace(actor.PlayerUid) ? 1 : 0;
                if (rank != priority || requireVisible && !DirectorReplayMath.IsActorVisible(actor, timeSeconds))
                    continue;

                if (!DirectorReplayMath.TrySamplePosition(actor, timeSeconds, out var sample)
                    || !double.IsFinite(sample.X) || !double.IsFinite(sample.Y) || !double.IsFinite(sample.Z))
                    continue;

                pose = new DirectorReplayAnchorPose(sample.X, sample.Y, sample.Z, sample.Dimension);
                return true;
            }
        }

        return false;
    }
}
