namespace VSDirector.Data;

public readonly record struct DirectorReplayElementFreezeState(
    bool Frozen,
    bool FullyFrozen,
    double ReplayTimeSeconds)
{
    /// <summary>
    /// Clock for camera elements. Equal to the content clock unless the active
    /// time effect lets the camera keep moving (freeze with a moving camera,
    /// rewind and stutter), where it follows the logical timeline.
    /// </summary>
    public double? CameraTimeSeconds { get; init; }

    /// <summary>The active effect, when <see cref="Frozen"/>.</summary>
    public DirectorReplayTimeEffect Effect { get; init; }

    /// <summary>0-1 strength of the rewind look (for a glitch overlay).</summary>
    public double RewindAmount { get; init; }
}

public static class DirectorReplayElementTimeline
{
    private const double TimeEpsilon = 0.000001d;
    public const double TicksPerSecond = 30d;
    public const int MaxFreezeDelayTicks = 15;
    public const float MinFovDegrees = 1f;
    public const float MaxFovDegrees = 150f;

    public static bool TrySample(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes,
        DirectorReplayElementTrackType trackType,
        double timeSeconds,
        out DirectorReplayElementKeyframe sample)
        => TrySample(keyframes, trackType, Guid.Empty, timeSeconds, out sample);

    public static bool TrySample(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes,
        DirectorReplayElementTrackType trackType,
        Guid trackId,
        double timeSeconds,
        out DirectorReplayElementKeyframe sample)
    {
        if (!double.IsFinite(timeSeconds))
        {
            return TrySampleOrdered(keyframes, trackType, trackId, timeSeconds, out sample);
        }

        DirectorReplayElementKeyframe? first = null, last = null;
        DirectorReplayElementKeyframe? previous = null, left = null, right = null, next = null;
        if (keyframes is not null)
        {
            double cutoff = timeSeconds + TimeEpsilon;
            foreach (DirectorReplayElementKeyframe? keyframe in keyframes)
            {
                if (keyframe is null
                    || keyframe.TrackType != trackType
                    || trackId != Guid.Empty && keyframe.TrackId != trackId)
                    continue;

                if (first is null || CompareTimelineKeyframes(keyframe, first) < 0) first = keyframe;
                if (last is null || CompareTimelineKeyframes(keyframe, last) >= 0) last = keyframe;
                if (keyframe.TimeSeconds > cutoff)
                {
                    if (right is null || CompareTimelineKeyframes(keyframe, right) < 0)
                    {
                        next = right;
                        right = keyframe;
                    }
                    else if (next is null || CompareTimelineKeyframes(keyframe, next) < 0)
                    {
                        next = keyframe;
                    }
                }
                else if (left is null || CompareTimelineKeyframes(keyframe, left) >= 0)
                {
                    previous = left;
                    left = keyframe;
                }
                else if (previous is null || CompareTimelineKeyframes(keyframe, previous) >= 0)
                {
                    previous = keyframe;
                }
            }
        }

        if (first is null || timeSeconds + TimeEpsilon < first.TimeSeconds)
        {
            sample = EmptySample(trackType);
            return false;
        }

        if (right is null)
        {
            if (last!.EndsElement)
            {
                sample = EmptySample(trackType);
                return false;
            }
            sample = last.DeepClone();
            return true;
        }
        if (left is null || left.EndsElement)
        {
            sample = EmptySample(trackType);
            return false;
        }

        if (left.InterpolationToNext == DirectorReplayElementInterpolation.Hold
            || right.TimeSeconds <= left.TimeSeconds + TimeEpsilon)
        {
            sample = left.DeepClone();
            return true;
        }

        double amount = Math.Clamp(
            (timeSeconds - left.TimeSeconds) / (right.TimeSeconds - left.TimeSeconds),
            0d,
            1d);
        sample = SampleSegment(previous, left, right, next, amount);
        sample.TimeSeconds = timeSeconds;
        return true;
    }

    private static DirectorReplayElementKeyframe EmptySample(DirectorReplayElementTrackType trackType)
        => new() { TrackType = trackType };

    private static int CompareTimelineKeyframes(
        DirectorReplayElementKeyframe left,
        DirectorReplayElementKeyframe right)
    {
        int time = left.TimeSeconds.CompareTo(right.TimeSeconds);
        return time != 0 ? time : left.Id.CompareTo(right.Id);
    }

    internal static bool TrySampleOrdered(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes,
        DirectorReplayElementTrackType trackType,
        Guid trackId,
        double timeSeconds,
        out DirectorReplayElementKeyframe sample)
    {
        sample = EmptySample(trackType);
        if (keyframes is null) return false;
        List<DirectorReplayElementKeyframe> track = keyframes
            .Where(keyframe => keyframe is not null
                && keyframe.TrackType == trackType
                && (trackId == Guid.Empty || keyframe.TrackId == trackId))
            .OrderBy(keyframe => keyframe.TimeSeconds)
            .ThenBy(keyframe => keyframe.Id)
            .ToList();
        if (track.Count == 0 || timeSeconds + TimeEpsilon < track[0].TimeSeconds) return false;

        int upperIndex = track.FindIndex(keyframe => keyframe.TimeSeconds > timeSeconds + TimeEpsilon);
        if (upperIndex <= 0)
        {
            if (track[^1].EndsElement) return false;
            sample = track[^1].DeepClone();
            return true;
        }

        DirectorReplayElementKeyframe left = track[upperIndex - 1];
        if (left.EndsElement) return false;
        DirectorReplayElementKeyframe right = track[upperIndex];
        if (left.InterpolationToNext == DirectorReplayElementInterpolation.Hold
            || right.TimeSeconds <= left.TimeSeconds + TimeEpsilon)
        {
            sample = left.DeepClone();
            return true;
        }

        double amount = Math.Clamp(
            (timeSeconds - left.TimeSeconds) / (right.TimeSeconds - left.TimeSeconds),
            0d,
            1d);
        sample = SampleSegment(track, upperIndex - 1, amount);
        sample.TimeSeconds = timeSeconds;
        return true;
    }

    public static bool TrySample(
        DirectorReplayViewportTimeline timeline,
        DirectorReplayElementTrackType trackType,
        double timeSeconds,
        out DirectorReplayElementKeyframe sample)
    {
        sample = new DirectorReplayElementKeyframe { TrackType = trackType };
        foreach (DirectorReplayElementTrack track in timeline.EffectTracksInPriorityOrder().Where(track =>
            timeline.IsTrackEnabled(track) && track.TrackType == trackType))
        {
            if (TrySample(timeline.ElementKeyframes, trackType, track.Id, timeSeconds,
                    out DirectorReplayElementKeyframe candidate))
            {
                sample = candidate;
                return true;
            }
        }
        return false;
    }

    public static bool TrySampleFollowEntityInterval(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes,
        Guid trackId,
        double timeSeconds,
        out DirectorReplayElementKeyframe start,
        out DirectorReplayElementKeyframe end)
    {
        start = new DirectorReplayElementKeyframe
        {
            TrackType = DirectorReplayElementTrackType.FollowEntity,
            FollowEntityRole = DirectorReplayFollowEntityKeyframeRole.Start
        };
        end = new DirectorReplayElementKeyframe
        {
            TrackType = DirectorReplayElementTrackType.FollowEntity,
            FollowEntityRole = DirectorReplayFollowEntityKeyframeRole.End
        };
        if (keyframes is null || !double.IsFinite(timeSeconds))
        {
            return false;
        }

        List<DirectorReplayElementKeyframe> frames = keyframes
            .Where(keyframe => keyframe is not null
                && keyframe.TrackType == DirectorReplayElementTrackType.FollowEntity
                && (trackId == Guid.Empty || keyframe.TrackId == trackId))
            .OrderBy(keyframe => keyframe.TimeSeconds)
            .ThenBy(keyframe => keyframe.Id)
            .ToList();
        DirectorReplayElementKeyframe? selectedStart = frames
            .Where(keyframe => keyframe.FollowEntityRole == DirectorReplayFollowEntityKeyframeRole.Start
                && keyframe.TimeSeconds <= timeSeconds + TimeEpsilon)
            .LastOrDefault();
        if (selectedStart is null)
        {
            return false;
        }

        DirectorReplayElementKeyframe? selectedEnd = frames
            .Where(keyframe => keyframe.FollowEntityRole == DirectorReplayFollowEntityKeyframeRole.End
                && keyframe.TimeSeconds > selectedStart.TimeSeconds + TimeEpsilon)
            .FirstOrDefault();
        if (selectedEnd is null
            || timeSeconds + TimeEpsilon < selectedStart.TimeSeconds
            || timeSeconds + TimeEpsilon >= selectedEnd.TimeSeconds)
        {
            return false;
        }

        start = selectedStart.DeepClone();
        end = selectedEnd.DeepClone();
        // Older presets replaced the animated interval's end with the adjacent
        // hold's start. That shared pose is the end of the incoming blend.
        if (start.FollowBlend != DirectorReplayElementInterpolation.Hold)
        {
            var shared = frames.FirstOrDefault(k => k.TrackId == selectedStart.TrackId
                && k.FollowEntityRole == DirectorReplayFollowEntityKeyframeRole.Start
                && k.TimeSeconds > selectedStart.TimeSeconds + TimeEpsilon
                && k.TimeSeconds < selectedEnd.TimeSeconds - TimeEpsilon);
            if (shared is not null && shared.FollowBlend == DirectorReplayElementInterpolation.Hold
                && shared.EntityActorKey == selectedStart.EntityActorKey && shared.EntityId == selectedStart.EntityId)
            {
                end = shared.DeepClone();
                end.FollowEntityRole = DirectorReplayFollowEntityKeyframeRole.End;
            }
        }
        return true;
    }

    public static bool TrySampleFollowEntityInterval(
        DirectorReplayViewportTimeline timeline,
        Guid trackId,
        double timeSeconds,
        out DirectorReplayElementKeyframe start,
        out DirectorReplayElementKeyframe end)
        => TrySampleFollowEntityInterval(timeline.ElementKeyframes, trackId, timeSeconds, out start, out end);

    public static double SamplePlaybackRate(
        DirectorReplayViewportTimeline timeline,
        double timeSeconds)
    {
        double rate = 1d;
        foreach (DirectorReplayElementTrack elementTrack in timeline.EffectTracksInPriorityOrder().Where(track =>
            timeline.IsTrackEnabled(track) && track.TrackType == DirectorReplayElementTrackType.Timelapse))
        {
            if (TrySampleTimelapseRate(timeline, elementTrack.Id, timeSeconds, out double sampled))
            {
                return sampled;
            }
        }
        return rate;
    }

    public static double SamplePlaybackRate(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes,
        double timeSeconds)
        => SamplePlaybackRate(LegacyTimeline(keyframes), timeSeconds);

    public static double SampleSpeedMultiplier(
        DirectorReplayViewportTimeline timeline,
        double timeSeconds,
        double fallback)
    {
        double result = fallback;
        foreach (DirectorReplayElementTrack track in timeline.EffectTracksInPriorityOrder().Where(track =>
            timeline.IsTrackEnabled(track) && track.TrackType == DirectorReplayElementTrackType.Speed))
        {
            if (TrySample(timeline.ElementKeyframes, track.TrackType, track.Id, timeSeconds,
                    out DirectorReplayElementKeyframe keyframe))
            {
                return Math.Clamp(keyframe.TickRate / TicksPerSecond, 0.05d, 20d);
            }
        }
        return result;
    }

    /// <summary>
    /// Samples the first enabled timing row with a value at the requested time.
    /// </summary>
    public static double SampleTimingRate(
        DirectorReplayViewportTimeline timeline,
        double timeSeconds,
        double fallback)
    {
        foreach (DirectorReplayElementTrack track in timeline.EffectTracksInPriorityOrder())
        {
            if (!timeline.IsTrackEnabled(track))
            {
                continue;
            }

            if (track.TrackType == DirectorReplayElementTrackType.Speed
                && TrySample(timeline.ElementKeyframes, track.TrackType, track.Id, timeSeconds,
                    out DirectorReplayElementKeyframe speed))
            {
                return Math.Clamp(speed.TickRate / TicksPerSecond, 0.05d, 20d);
            }

            if (track.TrackType == DirectorReplayElementTrackType.Timelapse
                && TrySampleTimelapseRate(timeline, track.Id, timeSeconds, out double timelapse))
            {
                return timelapse;
            }
        }

        return fallback;
    }

    public static bool IsFrozen(
        DirectorReplayViewportTimeline timeline,
        double timeSeconds)
        => SampleFreeze(timeline, timeSeconds).FullyFrozen;

    public static bool IsFrozen(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes,
        double timeSeconds)
        => IsFrozen(LegacyTimeline(keyframes), timeSeconds);

    /// <summary>
    /// Samples the freeze state and maps the logical replay clock to the
    /// replay content clock. The logical clock keeps moving so a later
    /// Frozen=false keyframe remains reachable; only the content clock is
    /// slowed and held while the replay is frozen.
    /// </summary>
    public static DirectorReplayElementFreezeState SampleFreeze(
        DirectorReplayViewportTimeline timeline,
        double timeSeconds)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        double logicalTime = double.IsFinite(timeSeconds) ? timeSeconds : 0d;
        List<DirectorReplayElementKeyframe>? activeTrack = null;
        int activeIndex = -1;
        foreach (DirectorReplayElementTrack track in timeline.EffectTracksInPriorityOrder().Where(track =>
            timeline.IsTrackEnabled(track) && track.TrackType == DirectorReplayElementTrackType.Freeze))
        {
            List<DirectorReplayElementKeyframe> keyframes = timeline.ElementKeyframes
                .Where(keyframe => keyframe is not null
                    && keyframe.TrackId == track.Id
                    && keyframe.TrackType == DirectorReplayElementTrackType.Freeze)
                .OrderBy(keyframe => keyframe.TimeSeconds)
                .ThenBy(keyframe => keyframe.Id)
                .ToList();
            int candidateIndex = keyframes.FindLastIndex(keyframe =>
                keyframe.TimeSeconds <= logicalTime + TimeEpsilon);
            if (candidateIndex >= 0 && !keyframes[candidateIndex].EndsElement)
            {
                activeTrack = keyframes;
                activeIndex = candidateIndex;
                break;
            }
        }

        if (activeTrack is null || activeIndex < 0 || !activeTrack[activeIndex].Frozen)
        {
            return new DirectorReplayElementFreezeState(
                Frozen: false,
                FullyFrozen: false,
                ReplayTimeSeconds: logicalTime);
        }

        int transitionStartIndex = activeIndex;
        while (transitionStartIndex > 0
            && activeTrack[transitionStartIndex - 1].Frozen)
        {
            transitionStartIndex--;
        }

        DirectorReplayElementKeyframe transitionStart = activeTrack[transitionStartIndex];
        if (transitionStart.TimeEffect != DirectorReplayTimeEffect.Freeze)
        {
            return SampleTimeEffect(transitionStart, logicalTime);
        }
        int delayTicks = Math.Clamp(
            transitionStart.FreezeDelayTicks,
            0,
            MaxFreezeDelayTicks);
        double elapsedTicks = Math.Max(
            0d,
            (logicalTime - transitionStart.TimeSeconds) * TicksPerSecond);
        bool fullyFrozen = delayTicks <= 0
            || elapsedTicks + TimeEpsilon >= delayTicks;
        double replayTicks = FreezeReplayTicks(elapsedTicks, delayTicks);
        double replayTime = Math.Min(
            logicalTime,
            transitionStart.TimeSeconds + replayTicks / TicksPerSecond);
        return new DirectorReplayElementFreezeState(
            Frozen: true,
            FullyFrozen: fullyFrozen,
            ReplayTimeSeconds: replayTime)
        {
            CameraTimeSeconds = transitionStart.FreezeCameraContinues ? logicalTime : null,
            Effect = DirectorReplayTimeEffect.Freeze
        };
    }

    /// <summary>
    /// Rewind: over TimeEffectRate seconds the content runs back TimeEffectSeconds,
    /// then plays forward again from there. Stutter: the content advances in
    /// steps of 1/TimeEffectRate seconds. In both cases the camera elements stay
    /// on the logical clock so camera moves remain smooth.
    /// </summary>
    internal static DirectorReplayElementFreezeState SampleTimeEffect(
        DirectorReplayElementKeyframe effect,
        double logicalTime)
    {
        double start = effect.TimeSeconds;
        double elapsed = Math.Max(0d, logicalTime - start);
        double content;
        double rewindAmount = 0d;
        if (effect.TimeEffect == DirectorReplayTimeEffect.Rewind)
        {
            double distance = Math.Clamp(double.IsFinite(effect.TimeEffectSeconds) ? effect.TimeEffectSeconds : 3d, 0.1d, 60d);
            double duration = Math.Clamp(double.IsFinite(effect.TimeEffectRate) ? effect.TimeEffectRate : 1d, 0.05d, 60d);
            if (elapsed < duration)
            {
                double u = elapsed / duration;
                double eased = (1d - Math.Cos(u * Math.PI)) / 2d;
                content = start - distance * eased;
                rewindAmount = Math.Sin(u * Math.PI) * 0.5d + 0.5d;
            }
            else
            {
                content = start - distance + (elapsed - duration);
            }
        }
        else if (effect.TimeEffect == DirectorReplayTimeEffect.Slow)
        {
            double rate = Math.Clamp(double.IsFinite(effect.TimeEffectRate) ? effect.TimeEffectRate : 0.25d, 0.01d, 1d);
            content = start + elapsed * rate;
        }
        else
        {
            double fps = Math.Clamp(double.IsFinite(effect.TimeEffectRate) ? effect.TimeEffectRate : 12d, 0.5d, 60d);
            content = start + Math.Floor(elapsed * fps + TimeEpsilon) / fps;
        }
        return new DirectorReplayElementFreezeState(
            Frozen: true,
            FullyFrozen: false,
            ReplayTimeSeconds: Math.Max(0d, Math.Min(logicalTime, content)))
        {
            CameraTimeSeconds = logicalTime,
            Effect = effect.TimeEffect,
            RewindAmount = rewindAmount
        };
    }

    private static double FreezeReplayTicks(double elapsedTicks, int delayTicks)
    {
        if (delayTicks <= 0) return 0d;

        // Integrate velocity v(u) = (1-u)^2 over the requested slowdown duration.
        // This starts at normal speed, reaches zero continuously, and then holds.
        double u = Math.Clamp(elapsedTicks / delayTicks, 0d, 1d);
        return delayTicks * u * (1d - u + u * u / 3d);
    }

    private static DirectorReplayViewportTimeline LegacyTimeline(
        IReadOnlyList<DirectorReplayElementKeyframe>? keyframes)
    {
        DirectorReplayViewportTimeline timeline = new();
        foreach (IGrouping<DirectorReplayElementTrackType, DirectorReplayElementKeyframe> group in
            (keyframes ?? Array.Empty<DirectorReplayElementKeyframe>()).GroupBy(keyframe =>
                keyframe.TrackType))
        {
            DirectorReplayElementTrack track = new() { TrackType = group.Key };
            timeline.Tracks.Add(track);
            foreach (DirectorReplayElementKeyframe keyframe in group)
            {
                DirectorReplayElementKeyframe clone = keyframe.DeepClone();
                clone.TrackId = track.Id;
                timeline.ElementKeyframes.Add(clone);
            }
        }
        return timeline;
    }

    private static bool TrySampleTimelapseRate(
        DirectorReplayViewportTimeline timeline,
        Guid trackId,
        double timeSeconds,
        out double rate)
    {
        rate = 1d;
        DirectorReplayTimelapsePair? active = DirectorReplayTimelapse.FindPairs(
                timeline.ElementKeyframes,
                trackId)
            .Where(pair => pair.Start.TimeSeconds <= timeSeconds + TimeEpsilon
                && pair.End.TimeSeconds > timeSeconds + TimeEpsilon)
            .OrderByDescending(pair => pair.Start.TimeSeconds)
            .Select(pair => (DirectorReplayTimelapsePair?)pair)
            .FirstOrDefault();
        if (active is not DirectorReplayTimelapsePair pair)
        {
            return false;
        }

        DirectorReplayElementKeyframe lower = pair.Start;
        DirectorReplayElementKeyframe upper = pair.End;

        DirectorReplayElementTrack? track = timeline.Tracks.FirstOrDefault(item => item.Id == trackId);
        double durationSeconds = lower.TimelapseDurationSeconds;
        if (durationSeconds <= TimeEpsilon)
        {
            durationSeconds = upper.TimelapseDurationSeconds;
        }
        if (durationSeconds <= TimeEpsilon)
        {
            durationSeconds = track?.TimelapseDurationSeconds ?? 0d;
        }
        if (durationSeconds <= TimeEpsilon)
        {
            // Drafts from the original implementation derive the duration
            // from the two timeline keyframe positions.
            durationSeconds = upper.TimeSeconds - lower.TimeSeconds;
        }
        if (!double.IsFinite(durationSeconds) || durationSeconds <= TimeEpsilon)
        {
            return false;
        }

        double timelineTicks = (upper.TimeSeconds - lower.TimeSeconds) * TicksPerSecond;
        double playbackTicks = track?.TimelapseDurationSeconds > TimeEpsilon
            || lower.TimelapseDurationSeconds > TimeEpsilon
            ? durationSeconds * TicksPerSecond
            : upper.TimelapseTick - lower.TimelapseTick;
        if (!double.IsFinite(playbackTicks) || playbackTicks <= TimeEpsilon)
        {
            return false;
        }
        rate = Math.Clamp(timelineTicks / playbackTicks, 0.05d, 64d);
        return true;
    }

    // A keyframe owns its outgoing segment. Incoming modes do not alter it.
    internal static DirectorReplayElementKeyframe SampleSegment(
        IReadOnlyList<DirectorReplayElementKeyframe> frames, int index, double u)
        => SampleSegment(
            index > 0 ? frames[index - 1] : null,
            frames[index],
            frames[index + 1],
            index + 2 < frames.Count ? frames[index + 2] : null,
            u);

    private static DirectorReplayElementKeyframe SampleSegment(
        DirectorReplayElementKeyframe? previous,
        DirectorReplayElementKeyframe left,
        DirectorReplayElementKeyframe right,
        DirectorReplayElementKeyframe? next,
        double u)
    {
        DirectorReplayElementKeyframe result = left.DeepClone();
        if (left.TrackType == DirectorReplayElementTrackType.Weather)
        {
            // Flags and weather presets switch at the key. Disabled overrides
            // and end markers have no calendar values to interpolate towards.
            if (right.EndsElement || result.VisualSettings?.Environment is not { } environment
                || right.VisualSettings?.Environment is not { } target) return result;
            if (environment.OverrideTime && target.OverrideTime)
                environment.TimeOfDayTick = (int)Math.Round(SampleChannel(
                    previous is { EndsElement: false, VisualSettings.Environment.OverrideTime: true } ? previous : null,
                    left, right,
                    next is { EndsElement: false, VisualSettings.Environment.OverrideTime: true } ? next : null,
                    u, static frame => frame.VisualSettings!.Environment.TimeOfDayTick, 24000d));
            if (environment.OverrideSeason && target.OverrideSeason)
                environment.Season = (float)SampleChannel(
                    previous is { EndsElement: false, VisualSettings.Environment.OverrideSeason: true } ? previous : null,
                    left, right,
                    next is { EndsElement: false, VisualSettings.Environment.OverrideSeason: true } ? next : null,
                    u, static frame => frame.VisualSettings!.Environment.Season, 1d);
            return result;
        }
        result.X = SampleChannel(previous, left, right, next, u, frame => frame.X);
        result.Y = SampleChannel(previous, left, right, next, u, frame => frame.Y);
        result.Z = SampleChannel(previous, left, right, next, u, frame => frame.Z);
        result.Distance = SampleChannel(previous, left, right, next, u, frame => frame.Distance);
        result.Yaw = (float)SampleChannel(previous, left, right, next, u, frame => frame.Yaw);
        result.Pitch = (float)SampleChannel(previous, left, right, next, u, frame => frame.Pitch);
        result.Roll = (float)SampleChannel(previous, left, right, next, u, frame => frame.Roll, 360d);
        result.Fov = (float)SampleChannel(previous, left, right, next, u, frame => frame.Fov);
        result.OffsetX = SampleChannel(previous, left, right, next, u, frame => frame.OffsetX);
        result.OffsetY = SampleChannel(previous, left, right, next, u, frame => frame.OffsetY);
        result.OffsetZ = SampleChannel(previous, left, right, next, u, frame => frame.OffsetZ);
        result.ViewOffsetX = SampleChannel(previous, left, right, next, u, frame => frame.ViewOffsetX);
        result.ViewOffsetY = SampleChannel(previous, left, right, next, u, frame => frame.ViewOffsetY);
        result.ViewOffsetZ = SampleChannel(previous, left, right, next, u, frame => frame.ViewOffsetZ);
        result.FrequencyX = (float)SampleChannel(previous, left, right, next, u, frame => frame.FrequencyX);
        result.AmplitudeX = (float)SampleChannel(previous, left, right, next, u, frame => frame.AmplitudeX);
        result.FrequencyY = (float)SampleChannel(previous, left, right, next, u, frame => frame.FrequencyY);
        result.AmplitudeY = (float)SampleChannel(previous, left, right, next, u, frame => frame.AmplitudeY);
        result.TickRate = (float)SampleChannel(previous, left, right, next, u, frame => frame.TickRate);
        result.TimelapseTick = (int)Math.Round(SampleChannel(previous, left, right, next, u, frame => frame.TimelapseTick));
        result.TimeOfDayTick = (int)Math.Round(SampleChannel(previous, left, right, next, u, frame => frame.TimeOfDayTick, 24000d));
        result.Volume = (float)SampleChannel(previous, left, right, next, u, frame => frame.Volume);
        result.AudioPitch = (float)SampleChannel(previous, left, right, next, u, frame => frame.AudioPitch);
        result.TargetBlend = SampleChannel(previous, left, right, next, u, frame => frame.TargetBlend);
        result.TrackFrameSize = SampleChannel(previous, left, right, next, u, frame => frame.TrackFrameSize);
        result.GradeSepia = (float)SampleChannel(previous, left, right, next, u, frame => frame.GradeSepia);
        result.GradeContrast = (float)SampleChannel(previous, left, right, next, u, frame => frame.GradeContrast);
        result.GradeVignette = (float)SampleChannel(previous, left, right, next, u, frame => frame.GradeVignette);
        result.GradeBloom = (float)SampleChannel(previous, left, right, next, u, frame => frame.GradeBloom);
        result.GradeGlitch = (float)SampleChannel(previous, left, right, next, u, frame => frame.GradeGlitch);
        result.GradeFade = (float)SampleChannel(previous, left, right, next, u, frame => frame.GradeFade);
        return result;
    }

    private static double SampleChannel(
        DirectorReplayElementKeyframe? previous,
        DirectorReplayElementKeyframe left,
        DirectorReplayElementKeyframe right,
        DirectorReplayElementKeyframe? next,
        double u,
        Func<DirectorReplayElementKeyframe, double> read, double period = 0d)
    {
        double a = read(left);
        double b = a + ChannelDelta(read(right) - a, period);
        double duration = right.TimeSeconds - left.TimeSeconds;
        DirectorReplayElementInterpolation mode = left.InterpolationToNext;
        double value;
        if (mode is DirectorReplayElementInterpolation.Smooth or DirectorReplayElementInterpolation.Hermite)
        {
            double slope = (b - a) / duration;
            double startTangent = slope;
            double endTangent = slope;
            if (previous is not null)
            {
                double before = left.TimeSeconds - previous.TimeSeconds;
                if (before > TimeEpsilon)
                {
                    double previousSlope = ChannelDelta(a - read(previous), period) / before;
                    startTangent = SegmentTangent(previousSlope, slope, before, duration, mode);
                }
            }
            if (next is not null)
            {
                double after = next.TimeSeconds - right.TimeSeconds;
                if (after > TimeEpsilon)
                {
                    double nextSlope = ChannelDelta(read(next) - b, period) / after;
                    endTangent = SegmentTangent(slope, nextSlope, duration, after, mode);
                }
            }
            // Cubic Hermite basis with derivatives expressed per second.
            double u2 = u * u;
            double u3 = u2 * u;
            value = (2d * u3 - 3d * u2 + 1d) * a
                + (u3 - 2d * u2 + u) * duration * startTangent
                + (3d * u2 - 2d * u3) * b
                + (u3 - u2) * duration * endTangent;
        }
        else
        {
            double weight = mode switch
            {
                DirectorReplayElementInterpolation.Hold => 0d,
                DirectorReplayElementInterpolation.EaseIn => 1d - Math.Cos(u * Math.PI / 2d),
                DirectorReplayElementInterpolation.EaseOut => Math.Sin(u * Math.PI / 2d),
                DirectorReplayElementInterpolation.EaseInOut => (1d - Math.Cos(u * Math.PI)) / 2d,
                _ => u
            };
            value = a + (b - a) * weight;
        }
        if (!double.IsFinite(value)) value = double.IsFinite(a) ? a : 0d;
        if (period <= 0d) return value;
        // Keep an explicit end-of-year/day value on a flat segment.
        if (period is 1d or 24000d && value == period && a == period) return period;
        value = ((value % period) + period) % period;
        return period == 360d && value > 180d ? value - period : value;
    }

    private static double SegmentTangent(double incoming, double outgoing,
        double before, double after, DirectorReplayElementInterpolation mode)
    {
        if (mode == DirectorReplayElementInterpolation.Hermite)
            return (incoming * before + outgoing * after) / (before + after);

        // PCHIP interior derivative: flatten at extrema and preserve monotonicity.
        if (incoming == 0d || outgoing == 0d || Math.Sign(incoming) != Math.Sign(outgoing))
            return 0d;
        double firstWeight = 2d * after + before;
        double secondWeight = after + 2d * before;
        return (firstWeight + secondWeight) / (firstWeight / incoming + secondWeight / outgoing);
    }

    private static double ChannelDelta(double delta, double period)
    {
        if (period <= 0d) return delta;
        // Calendar endpoints can explicitly span a full day/year. At a
        // half-cycle keep the chosen direction (06:00 to 18:00 goes via noon).
        if (period is 1d or 24000d
            && (Math.Abs(delta) == period || Math.Abs(Math.Abs(delta) - period / 2d) <= period * 1e-7))
            return delta;
        return delta - period * Math.Floor(delta / period + 0.5d);
    }
}
