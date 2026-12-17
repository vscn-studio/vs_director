using System.Text.Json;
using VSDirector.Data;

internal static class ReplayCaptureRecoveryChecks
{
    internal static void Clock()
    {
        var clock = new DirectorReplayCaptureClock();
        clock.Reset(1000);
        Check.NearlyEqual(3.5, clock.Seconds(4500));
        clock.Pause(4500);
        Check.NearlyEqual(3.5, clock.Seconds(15000));
        clock.Resume(15000);
        Check.NearlyEqual(4, clock.Seconds(15500));
        clock.Pause(15500);
        clock.Resume(20000);
        Check.NearlyEqual(7, clock.Seconds(23000));
        clock.Reset(30000);
        Check.NearlyEqual(0, clock.Seconds(30000));
        // The engine stopwatch is stationary while the local world is paused.
        Check.NearlyEqual(0, clock.Seconds(30000));
        Check.NearlyEqual(20, clock.Seconds(50000));
    }

    private static DirectorReplayServerMotion Point(int tick, double arrival, double x, double z = 0,
        int dimension = 0, bool teleport = false)
        => new(tick, arrival, x, 20, z, dimension, tick * .01f, 0, 0, 0, 0, tick * .005f,
            .1, 0, 0, 1, teleport);

    private static DirectorReplayActorTrack Track(double start = 0)
        => new()
        {
            PlayerUid = "remote", Samples = [new()
            {
                TimeSeconds = start, Y = 20, HasPlayerState = true, HasMotion = true,
                RightHandItem = [1, 2], EquipmentItems = [[3]],
                AnimationStates = [new() { Code = "walk", Progress = .1f }]
            }]
        };

    internal static void Recovery()
    {
        var buffer = new DirectorReplayServerMotionBuffer();
        // A full burst is delivered at once after a one-second client stall.
        // Preserve the corner observed by the server, including the return leg.
        for (int i = 1; i <= 15; i++)
            buffer.Add(Point(i, 1, i <= 7 ? i : 14 - i, i <= 7 ? 0 : i - 7));
        var track = Track();
        var right = new DirectorReplayActorSample { TimeSeconds = 1, Y = 20, Z = 8, HasPlayerState = true };
        Check.Equal(14, buffer.Recover(track, right, 64));
        Check.NearlyEqual(7d / 15, track.Samples[7].TimeSeconds);
        Check.NearlyEqual(7, track.Samples[7].X);
        Check.NearlyEqual(0, track.Samples[7].Z);
        Check.True(track.Samples.Skip(1).All(s => s.HasMotion && !s.HasThirdPersonPose));
        Check.True(track.Samples.Skip(1).All(s => s.ServerControls == 1));
        Check.SequenceEqual(new byte[] { 1, 2 }, track.Samples[1].RightHandItem);
        Check.NearlyEqual(.1, track.Samples[0].AnimationStates[0].Progress);
        track.Samples.Add(right);
        for (int i = 1; i < track.Samples.Count; i++)
            Check.True(track.Samples[i].TimeSeconds > track.Samples[i - 1].TimeSeconds);
        Check.Equal(0, buffer.Recover(track, new() { TimeSeconds = 1.05 }, 64));

        // Existing documents can carry recovered points without a new schema.
        var document = new DirectorReplayDocument { DurationSeconds = 1, Actors = [track] };
        var roundTrip = JsonSerializer.Deserialize<DirectorReplayDocument>(JsonSerializer.Serialize(document))!;
        Check.Equal(track.Samples.Count, roundTrip.Actors[0].Samples.Count);
        Check.NearlyEqual(7, roundTrip.Actors[0].Samples[7].X);
        var cloned = document.DeepClone();
        cloned.Actors[0].Samples[1].RightHandItem[0] = 99;
        Check.Equal((byte)1, document.Actors[0].Samples[1].RightHandItem[0]);
    }

    internal static void LiveRecovery()
    {
        var actor = new DirectorReplayActorTrack { PlayerUid = "remote" };
        using var session = new ReplayRecordingSession(new DirectorReplayDocument { Actors = [actor] });
        session.Register(actor);
        Check.True(session.ReadBeforeGap(actor, 2, .1) is null);
        var pose = Track().Samples[0];
        for (int i = 0; i <= ReplayCapturePage.Capacity; i++)
        {
            pose.TimeSeconds = i / (double)ReplayCapturePage.Capacity;
            session.Capture(actor, pose);
        }
        pose.TimeSeconds = .51;
        session.Capture(actor, pose);
        Check.True(session.ReadBeforeGap(actor, 1.05, .1) is null);
        pose.EquipmentItems[0] = [7];
        pose.TimeSeconds = 2;
        var previous = session.ReadBeforeGap(actor, pose.TimeSeconds, .1)!;
        Check.NearlyEqual(1, previous.TimeSeconds);
        Check.Equal((byte)3, previous.EquipmentItems[0][0]);
        var buffer = new DirectorReplayServerMotionBuffer();
        for (int i = 1; i <= 15; i++) buffer.Add(Point(i, 2, i));
        Check.Equal(14, buffer.Recover(actor, pose, 64, previousSample: previous,
            captureRecovered: recovered => session.Capture(actor, recovered)));
        session.Capture(actor, pose);
        pose.EquipmentItems.Clear();
        session.Freeze();
        Check.Equal(ReplayCapturePage.Capacity + 17, actor.Samples.Count);
        Check.Equal((byte)3, actor.Samples[^15].EquipmentItems[0][0]);
        Check.Equal((byte)7, actor.Samples[^1].EquipmentItems[0][0]);
        Check.NearlyEqual(14, actor.Samples[^2].X);
        for (int i = 1; i < actor.Samples.Count; i++)
            Check.True(actor.Samples[i].TimeSeconds > actor.Samples[i - 1].TimeSeconds);
    }

    internal static void Bounds()
    {
        var buffer = new DirectorReplayServerMotionBuffer();
        for (int i = 1; i <= 500; i++) buffer.Add(Point(i, 40, i));
        Check.Equal(DirectorReplayServerMotionBuffer.Capacity, buffer.Count);
        buffer.Add(Point(500, 40, 123));
        buffer.Add(Point(501, double.NaN, 123));
        Check.Equal(DirectorReplayServerMotionBuffer.Capacity, buffer.Count);
        var track = Track(25);
        Check.Equal(4, buffer.Recover(track, new() { TimeSeconds = 40 }, 4));
        Check.NearlyEqual(373, track.Samples[1].X);
        Check.NearlyEqual(499, track.Samples[^1].X);
        Check.Equal(0, buffer.Recover(Track(), new() { TimeSeconds = 40 }, 0));
        Check.Equal(0, buffer.Recover(Track(), new() { TimeSeconds = 40 }, 64, 0));

        var rewound = new DirectorReplayServerMotionBuffer();
        rewound.Add(Point(int.MaxValue, .1, 1));
        rewound.Add(Point(int.MinValue, .2, 2));
        rewound.Add(Point(int.MinValue + 1, .3, 3));
        Check.Equal(2, rewound.Count);

        var teleport = new DirectorReplayServerMotionBuffer();
        teleport.Add(Point(1, .1, 1));
        teleport.Add(Point(2, .2, 100, teleport: true));
        teleport.Add(Point(3, .3, 101));
        Check.Equal(0, teleport.Recover(Track(), new() { TimeSeconds = .4 }, 64));
        var teleportBoundary = new DirectorReplayActorSample { TimeSeconds = .4, X = -1, Dimension = 0 };
        Check.True(teleport.TryApplyLatest(0, .4, teleportBoundary));
        Check.NearlyEqual(101, teleportBoundary.X);
        Check.True(teleport.Recover(Track(.21), new() { TimeSeconds = .4 }, 64) > 0);

        var dimensions = new DirectorReplayServerMotionBuffer();
        dimensions.Add(Point(1, .1, 1));
        dimensions.Add(Point(2, .2, 1, dimension: 1));
        Check.Equal(1, dimensions.Count);
        Check.Equal(0, dimensions.Recover(Track(), new() { TimeSeconds = .5 }, 64));
        var dimensionBoundary = new DirectorReplayActorSample { TimeSeconds = .5, Dimension = 0 };
        Check.True(dimensions.TryApplyLatest(.1, .5, dimensionBoundary));
        Check.Equal(1, dimensionBoundary.Dimension);

        // Value-only packet ingestion allocates nothing after buffer creation.
        for (int i = 501; i < 1000; i++) buffer.Add(Point(i, 80, i));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1000; i < 11000; i++) buffer.Add(Point(i, 800, i));
        Check.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
