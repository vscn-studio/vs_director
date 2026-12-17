namespace VSDirector.Data;

/// <summary>Read-only playback view over a replay container. The editing
/// document remains the single normalized representation of replay data.</summary>
public interface IReplaySource
{
    string Path { get; }
    int ContainerVersion { get; }
    bool IsIndexed { get; }
    bool IsLegacyContainer { get; }
    Guid ReplayId { get; }
    double DurationSeconds { get; }
    int ActorCount { get; }
    ReplayActorIdentity ReadActorIdentity(int trackId);
    int BlockEventCount { get; }
    DirectorReplayBlockEvent ReadBlockEvent(int index);
    int WeatherEventCount { get; }
    ReplayWeatherEvent ReadWeatherEvent(int index);
    bool TrySamplePosition(int trackId, double timeSeconds, out DirectorReplayActorPosition position);
    DirectorReplayActorState? FindActorState(int trackId, double timeSeconds);
}

public sealed record ReplayActorIdentity(int TrackId, string ActorKey, long EntityId, string PlayerUid,
    string EntityCode, string DisplayName, bool ForceGhost, long ReplayEntityId);

/// <summary>V1/V2 page containers are opened in place and adapted without
/// rewriting them. The returned document uses the established replay model.</summary>
public sealed class DirectorReplaySource : IReplaySource
{
    private readonly DirectorReplayDocument document;

    private DirectorReplaySource(string path, DirectorReplayDocument document)
    {
        Path = System.IO.Path.GetFullPath(path);
        this.document = document;
        ContainerVersion = document.Pages?.ContainerVersion ?? 0;
    }

    public string Path { get; }
    public int ContainerVersion { get; }
    public bool IsIndexed => ContainerVersion > 0;
    public bool IsLegacyContainer => ContainerVersion is 1 or 2;
    public Guid ReplayId => document.Id;
    public double DurationSeconds => document.DurationSeconds;
    public int ActorCount => document.Actors.Count;
    public int BlockEventCount => document.BlockEvents.Count;
    public int WeatherEventCount => document.WeatherEvents.Count;
    internal DirectorReplayDocument EditingDocument => document;

    public ReplayActorIdentity ReadActorIdentity(int trackId)
    {
        DirectorReplayActorTrack actor = document.Actors[(uint)trackId < (uint)document.Actors.Count
            ? trackId : throw new ArgumentOutOfRangeException(nameof(trackId))];
        return new(trackId, actor.ActorKey, actor.EntityId, actor.PlayerUid, actor.EntityCode,
            actor.DisplayName, actor.ForceGhost, actor.ReplayEntityId);
    }

    public DirectorReplayBlockEvent ReadBlockEvent(int index)
        => document.BlockEvents[(uint)index < (uint)document.BlockEvents.Count
            ? index : throw new ArgumentOutOfRangeException(nameof(index))].DeepClone();

    public ReplayWeatherEvent ReadWeatherEvent(int index)
        => (uint)index < (uint)document.WeatherEvents.Count
            ? document.WeatherEvents[index] with { }
            : throw new ArgumentOutOfRangeException(nameof(index));

    public bool TrySamplePosition(int trackId, double timeSeconds, out DirectorReplayActorPosition position)
    {
        if ((uint)trackId >= (uint)document.Actors.Count)
        {
            position = default;
            return false;
        }
        return DirectorReplayMath.TrySamplePosition(document.Actors[trackId], timeSeconds, out position);
    }

    public DirectorReplayActorState? FindActorState(int trackId, double timeSeconds)
        => (uint)trackId < (uint)document.Actors.Count
            ? DirectorReplayMath.FindActorState(document.Actors[trackId], timeSeconds)?.DeepClone()
            : null;

    public static async Task<DirectorReplaySource> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        string fullPath = System.IO.Path.GetFullPath(path);
        DirectorReplayDocument document = await DirectorReplayIO.LoadPagedAsync(fullPath,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(fullPath, document);
    }
}
