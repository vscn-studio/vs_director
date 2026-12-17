using Vintagestory.API.Config;
using Vintagestory.GameContent;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed partial class DirectorReplayManager
{
    private Guid? weatherRecordingId;
    private WeatherSystemClient? recordingWeather;

    private void CaptureWeather(DirectorReplayDocument active, double timeSeconds)
    {
        if (!active.UseV3Pages || !double.IsFinite(timeSeconds) || timeSeconds < 0d) return;
        var events = active.WeatherEvents;
        var previous = events.Count == 0 ? null : events[^1];
        bool replace = previous is not null && Math.Abs(timeSeconds - previous.TimeSeconds) <= TimeEpsilon;
        // The native client updates the local climate every quarter second.
        // Pausing and resuming can observe a new value at the same replay time.
        if (previous is not null && !replace && timeSeconds - previous.TimeSeconds < .25d - TimeEpsilon)
            return;

        if (weatherRecordingId != active.Id)
        {
            weatherRecordingId = active.Id;
            recordingWeather = capi.ModLoader?.GetModSystem<WeatherSystemClient>();
        }

        // These are the client's existing player-local readings. Do not fetch
        // climate or wind from unloaded camera chunks or run weather simulation.
        if (recordingWeather?.clientClimateCond is not { } climate
            || capi.World.Player?.Entity?.Pos is not { } position
            || !double.IsFinite(position.X) || !double.IsFinite(position.Z)) return;
        float rain = climate.Rainfall;
        float wind = GlobalConstants.CurrentWindSpeedClient.Length();
        if (!float.IsFinite(rain) || !float.IsFinite(wind)) return;
        int x = (int)Math.Floor(position.X / GlobalConstants.ChunkSize);
        int z = (int)Math.Floor(position.Z / GlobalConstants.ChunkSize);
        if (previous is not null && previous.Dimension == position.Dimension
            && previous.ChunkX == x && previous.ChunkZ == z
            && previous.Rainfall == rain && previous.WindSpeed == wind) return;

        var sample = new ReplayWeatherEvent
        {
            TimeSeconds = replace ? previous!.TimeSeconds : timeSeconds,
            Dimension = position.Dimension,
            ChunkX = x,
            ChunkZ = z,
            Rainfall = rain,
            WindSpeed = wind
        };
        if (replace) events[^1] = sample;
        else events.Add(sample);
    }
}
