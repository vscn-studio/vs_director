using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.API.MathTools;
using VSDirector;
using VSDirector.Data;

internal static class DirectorReplayCalendarChecks
{
    internal static void Run(string? path)
    {
        var type = typeof(VSDirectorModSystem).Assembly.GetType("VSDirector.Replay.DirectorReplayManager", true)!;
        var manager = RuntimeHelpers.GetUninitializedObject(type);
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        var playerField = AccessTools.Field(typeof(ClientMain), "player");
        var player = RuntimeHelpers.GetUninitializedObject(playerField.FieldType);
        var dataField = AccessTools.Field(player.GetType(), "worlddata");
        var data = RuntimeHelpers.GetUninitializedObject(dataField.FieldType);
        AccessTools.Field(data.GetType(), "entityplayer").SetValue(data, new EntityPlayer());
        dataField.SetValue(player, data);
        playerField.SetValue(game, player);
        var uniforms = new DefaultShaderUniforms { ZNear = .15f };
        var render = ProbeDispatchProxy.Create<IRenderAPI>((m, _) =>
            m.Name == "get_ShaderUniforms" ? uniforms : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        double hours = 2400;
        float offset = .25f, speed = 1;
        float? season = .375f;
        bool south = false;
        double Days() => hours / 24 + offset;
        var calendar = ProbeDispatchProxy.Create<IClientGameCalendar>((m, args) =>
        {
            switch (m.Name)
            {
                case "get_TotalHours": return hours;
                case "get_HoursPerDay": return 24f;
                case "get_DaysPerYear": return 108;
                case "get_Timelapse": return offset;
                case "set_Timelapse": offset = (float)args![0]!; return null;
                case "get_SeasonOverride": return season;
                case "set_SeasonOverride": season = (float?)args![0]; return null;
                case "get_CalendarSpeedMul": return speed;
                case "set_CalendarSpeedMul": speed = (float)args![0]!; return null;
                case "GetHemisphere": return south ? EnumHemisphere.South : EnumHemisphere.North;
                case "GetSeasonRel": return season ?? (float)((Days() / 108 + (south ? .5 : 0)) % 1);
                default: return ProbeDispatchProxy.DefaultValue(m.ReturnType);
            }
        });
        var world = ProbeDispatchProxy.Create<IClientWorldAccessor>((m, _) =>
            m.Name == "get_Calendar" ? calendar : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var logger = ProbeDispatchProxy.Create<ILogger>((m, _) => ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) => m.Name switch
        {
            "get_World" => world, "get_Render" => render, "get_Logger" => logger,
            _ => ProbeDispatchProxy.DefaultValue(m.ReturnType)
        });
        AccessTools.Field(type, "game").SetValue(manager, game);
        AccessTools.Field(type, "capi").SetValue(manager, api);
        var playbackType = AccessTools.Inner(type, "Playback");
        object Session(DirectorReplayDocument doc)
        {
            var ctor = playbackType.GetConstructors().Single();
            return ctor.Invoke([doc, "", false, null, Activator.CreateInstance(ctor.GetParameters()[4].ParameterType),
                null, .01f, .25f, .6f, .25f, 1f, .375f]);
        }
        void Near(double actual, double expected)
        {
            if (Math.Abs(actual - expected) > .00001)
                throw new Exception($"Calendar expected {expected}, got {actual}");
        }
        var document = new DirectorReplayDocument();
        var active = Session(document);
        var environment = new DirectorReplayEnvironmentVisuals();
        void Apply(double time, bool useTrack = true)
        {
            AccessTools.Property(playbackType, "TimeSeconds").SetValue(active, time);
            AccessTools.Method(type, "ApplyClock").Invoke(manager, [active, environment, useTrack]);
            Near(game.timelapsedCurrent, offset);
        }
        void Restore() => AccessTools.Method(type, "RestoreClock").Invoke(manager, [active]);

        // Legacy recordings may be missing the clock stream entirely.
        environment.OverrideTime = environment.OverrideSeason = true;
        environment.TimeOfDayTick = 12000;
        environment.Season = .25f;
        Apply(0);
        Near(Days(), 27.5);
        Near(uniforms.SeasonRel, .25);
        south = true;
        Apply(0);
        Near(Days(), 81.5);
        south = false;
        environment.OverrideTime = environment.OverrideSeason = false;
        Apply(0);
        Near(offset, .25);
        Near(season ?? -1, .375);
        Near(game.timelapse, .01);
        Near(game.timelapseEnd, .6);

        document.ClockSamples.Add(new() { TimeSeconds = 0, TotalHours = 107 * 24 + 23, CalendarSpeedMul = .5f });
        document.ClockSamples.Add(new() { TimeSeconds = 2, TotalHours = 108 * 24 + 1, CalendarSpeedMul = .5f });
        active = Session(document);
        Apply(1);
        Near(Days(), 108);
        Near(uniforms.SeasonRel, 0);
        hours += 6;
        Apply(1);
        Near(Days(), 108);
        Apply(2);
        Near(Days(), 108 + 1d / 24);
        Apply(0);
        Near(Days(), 107 + 23d / 24);
        Near(speed, .5);
        var track = new DirectorReplayElementTrack { TrackType = DirectorReplayElementTrackType.TimeOfDay };
        document.ViewportTimeline.Tracks.Add(track);
        document.ViewportTimeline.ElementKeyframes.Add(new() { TrackType = track.TrackType, TrackId = track.Id, TimeOfDayTick = 18000 });
        environment.OverrideTime = true;
        AccessTools.Property(playbackType, "VisualClockDirty").SetValue(active, true);
        Apply(0);
        Near(Days(), 107.75);
        Apply(0, useTrack: false);
        Near(Days(), 107.5);
        Restore();
        Near(speed, 1);
        Near(uniforms.SeasonRel, .375);
        Console.WriteLine("PASS replay calendar, missing samples, both hemispheres, pause, seek, time-track priority and exit");

        var smoothingOriginMethod = AccessTools.Method(type, "ReplaySunsetSmoothingOrigin")
            ?? throw new MissingMethodException(type.FullName, "ReplaySunsetSmoothingOrigin");
        foreach (double targetDays in new[] { 0d, 81.25d, 108.999d, 109.001d, 10000d })
        {
            double transitionDaysLast = (double)smoothingOriginMethod.Invoke(null, [targetDays])!;
            double transition = targetDays + 1d / 48d;
            float amount = Math.Clamp((float)((transition - transitionDaysLast) * 6d), 1f / 24000f, 1f);
            if (amount != 1d)
                throw new Exception($"Calendar seek at day {targetDays} retained stale sunset smoothing ({amount}).");
        }
        Console.WriteLine("PASS replay calendar forward and reverse seek snaps sunset color to the target date");

        var visualType = type.Assembly.GetType("VSDirector.Replay.DirectorReplayVisualEnvironmentController", true)!;
        var controller = AccessTools.Constructor(visualType, [typeof(ICoreClientAPI), typeof(ClientMain)])
            .Invoke([api, game]);
        var visuals = new DirectorReplayVisualSettings();
        visuals.Camera.OverrideNearClip = true;
        visuals.Camera.NearClip = .05f;
        AccessTools.Method(visualType, "Apply").Invoke(controller, [visuals]);
        Near(uniforms.ZNear, .05);
        uniforms.SeasonRel = .8f;
        uniforms.SeasonTemperature = .2f;
        AccessTools.Method(visualType, "Apply").Invoke(controller, [visuals]);
        Near(uniforms.SeasonRel, .8);
        AccessTools.Method(visualType, "Restore").Invoke(controller, null);
        Near(uniforms.SeasonTemperature, .2);
        Near(uniforms.ZNear, .15);
        Console.WriteLine("PASS camera near clip does not rewind seasonal shader values");

        CheckRealCalendar();
        CheckAmbientOwnership();

        if (path is null) return;
        var replay = DirectorReplayPages.TryOpen(path) ?? throw new Exception("Expected a paged replay");
        active = Session(replay);
        environment = new();
        hours = replay.ClockSamples[0].TotalHours + 24 * 50;
        foreach (var sample in replay.ClockSamples)
        {
            Apply(sample.TimeSeconds);
            Near(Days(), sample.TotalHours / 24);
        }
        Restore();
        Console.WriteLine($"PASS {replay.ClockSamples.Count} recorded calendar samples with a 50-day live world offset");
    }
    private static void CheckRealCalendar()
    {
        var calendar = (ClientGameCalendar)RuntimeHelpers.GetUninitializedObject(typeof(ClientGameCalendar));
        calendar.HoursPerDay = 24;
        calendar.DaysPerMonth = 9;
        calendar.MoonOrbitDays = 8;
        calendar.SunPosition = new Vec3f();
        calendar.MoonPosition = new Vec3f();
        calendar.SunPositionNormalized = new Vec3f();
        calendar.OnGetLatitude = _ => .5d;
        calendar.OnGetSolarSphericalCoords = (_, _, _, day) =>
            new SolarSphericalCoords(0f, (float)(Math.PI * 2d * day));
        calendar.sunLightTextureSize = new Size2i(256, 1);
        calendar.sunLightTexture = Enumerable.Range(0, 256)
            .Select(i => unchecked((int)0xff000000) | (i << 16) | (i << 8) | i).ToArray();
        AccessTools.Field(typeof(ClientGameCalendar), "sunColor").SetValue(calendar, new Vec3f());
        AccessTools.Field(typeof(ClientGameCalendar), "reflectColor").SetValue(calendar, new Vec3f());
        AccessTools.Field(typeof(GameCalendar), "sunsetModNoise").SetValue(calendar,
            NormalizedSimplexNoise.FromDefaultOctaves(4, 1, .9, 1701));
        AccessTools.Field(typeof(GameCalendar), "superMoonNoise").SetValue(calendar,
            NormalizedSimplexNoise.FromDefaultOctaves(4, 1, .9, 13799));
        // Use the native player container. In 1.22.7 IClientPlayer inherits
        // an internal range-check signature that DispatchProxy cannot emit.
        var nativeGame = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        var playerField = AccessTools.Field(typeof(ClientMain), "player");
        var player = RuntimeHelpers.GetUninitializedObject(playerField.FieldType);
        var dataField = AccessTools.Field(player.GetType(), "worlddata");
        var data = RuntimeHelpers.GetUninitializedObject(dataField.FieldType);
        AccessTools.Field(data.GetType(), "entityplayer").SetValue(data, new EntityPlayer());
        dataField.SetValue(player, data);
        playerField.SetValue(nativeGame, player);
        var world = ProbeDispatchProxy.Create<IClientWorldAccessor>((m, _) => m.Name switch
        {
            "get_Calendar" => calendar, "get_Player" => player, "get_SeaLevel" => 110,
            _ => ProbeDispatchProxy.DefaultValue(m.ReturnType)
        });
        AccessTools.Field(typeof(ClientGameCalendar), "cworld").SetValue(calendar, world);
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) =>
            m.Name == "get_World" ? world : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var type = typeof(VSDirectorModSystem).Assembly.GetType("VSDirector.Replay.DirectorReplayManager", true)!;
        var manager = RuntimeHelpers.GetUninitializedObject(type);
        AccessTools.Field(type, "game").SetValue(manager, nativeGame);
        AccessTools.Field(type, "capi").SetValue(manager, api);
        var refresh = AccessTools.Method(type, "RefreshVisualCalendar");
        calendar.SetTotalSeconds(108L * 86400, 0);
        calendar.Update();
        float staleSunlight = calendar.SunLightStrength;
        calendar.Update();
        if (calendar.SunLightStrength - staleSunlight < .5f)
            throw new Exception("Native calendar fixture failed to expose color-before-light cache ordering.");
        foreach (double day in new[] { 108.5, 5.0, 109.75, 2.25, 10000.0, 0.0, 81.125 })
        {
            calendar.SetTotalSeconds((long)(day * 86400), 0);
            refresh.Invoke(manager, [true]);
            float daylight = calendar.DayLightStrength, sunlight = calendar.SunLightStrength;
            float sunset = calendar.SunsetMod;
            var color = calendar.SunColor.Clone();
            // A second native update must not change the date's light cache.
            // Previously a single refresh left daylight based on the old color.
            for (int i = 0; i < 100; i++)
            {
                calendar.Update();
                refresh.Invoke(manager, [false]);
                if (Math.Abs(calendar.DayLightStrength - daylight) > .00001
                    || Math.Abs(calendar.SunLightStrength - sunlight) > .00001
                    || Math.Abs(calendar.SunsetMod - sunset) > .00001
                    || calendar.SunColor.DistanceTo(color) > .00001)
                    throw new Exception($"Sky cache drift after seeking to day {day}, frame {i}.");
            }
        }
        Console.WriteLine("PASS native client calendar forward/backward seeks and 700 stable sky frames");
    }

    private static void CheckAmbientOwnership()
    {
        var ambient = (AmbientManager)RuntimeHelpers.GetUninitializedObject(typeof(AmbientManager));
        ambient.BlendedFogColor = new Vec4f(.1f, .2f, .3f, 1f);
        ambient.BlendedAmbientColor = new Vec3f(.2f, .3f, .4f);
        ambient.BlendedCloudDensity = .4f;
        ambient.BlendedSceneBrightness = .8f;
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        AccessTools.Field(typeof(ClientMain), "AmbientManager").SetValue(game, ambient);
        var uniforms = new DefaultShaderUniforms();
        var render = ProbeDispatchProxy.Create<IRenderAPI>((m, _) =>
            m.Name == "get_ShaderUniforms" ? uniforms : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) =>
            m.Name == "get_Render" ? render : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var type = typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Replay.DirectorReplayVisualEnvironmentController", true)!;
        var controller = AccessTools.Constructor(type, [typeof(ICoreClientAPI), typeof(ClientMain)])
            .Invoke([api, game]);
        var apply = AccessTools.Method(type, "Apply");
        var restore = AccessTools.Method(type, "Restore");
        var nativeUpdate = AccessTools.Method(type, "CaptureNativeAmbient");
        var runtime = type.Assembly.GetType("VSDirector.Replay.DirectorReplayVisualRuntime", true)!;
        var applyOverrides = AccessTools.Method(runtime, "ApplyAmbientOverrides");
        foreach (int mode in new[] { 0, 1, 2 })
        {
            var visuals = new DirectorReplayVisualSettings();
            visuals.Environment.OverrideFog = mode == 0;
            visuals.Environment.FullBright = mode == 1;
            visuals.Sky.OverrideClouds = mode == 2;
            apply.Invoke(controller, [visuals]);
            for (int frame = 1; frame <= 100; frame++)
            {
                float v = frame / 100f;
                // Simulate new native sky/weather data between replay frames.
                ambient.BlendedAmbientColor.Set(v, v * .5f, v * .25f);
                ambient.BlendedCloudBrightness = v;
                ambient.BlendedFogBrightness = v;
                ambient.BlendedFogMin = v;
                if (mode != 0) ambient.BlendedFogColor.Set(v, v, v, 1f);
                if (mode != 1) ambient.BlendedSceneBrightness = v;
                if (mode != 2) ambient.BlendedCloudDensity = v;
                apply.Invoke(controller, [visuals]);
                if (ambient.BlendedAmbientColor.X != v || ambient.BlendedCloudBrightness != v
                    || ambient.BlendedFogBrightness != v || ambient.BlendedFogMin != v
                    || (mode != 0 && ambient.BlendedFogColor.X != v)
                    || (mode != 1 && ambient.BlendedSceneBrightness != v)
                    || (mode != 2 && ambient.BlendedCloudDensity != v))
                    throw new Exception($"Replay rewound native sky/weather values in mode {mode}, frame {frame}.");
            }
            // A real engine pass replaces the entire blend before the postfix
            // applies replay overrides. Disabling them must release to this
            // fresh baseline, including the fields owned by the override.
            ambient.BlendedFogColor.Set(.7f, .6f, .5f, 1f);
            ambient.BlendedFogDensity = .012f;
            ambient.BlendedCloudDensity = .37f;
            ambient.BlendedSceneBrightness = .63f;
            nativeUpdate.Invoke(null, [ambient]);
            applyOverrides.Invoke(null, [ambient]);
            apply.Invoke(controller, [visuals]);
            restore.Invoke(controller, null);
            if (ambient.BlendedFogColor.X != .7f || ambient.BlendedFogDensity != .012f
                || ambient.BlendedCloudDensity != .37f || ambient.BlendedSceneBrightness != .63f)
                throw new Exception($"Replay released mode {mode} to a stale ambient baseline.");
            if (ambient.BlendedCloudBrightness != 1f || ambient.BlendedAmbientColor.X != 1f)
                throw new Exception("Stopping replay rewound native sky/weather values.");
        }
        Console.WriteLine("PASS fog, fullbright and cloud overrides preserve 300 frames of native sky/weather updates");
    }

}
