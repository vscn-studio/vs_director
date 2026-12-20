using System.Globalization;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector.Data;

namespace VSDirector.Replay;

internal static class DirectorReplayVisualRuntime
{
    private static DirectorReplayVisualSettings? current;
    private static double replaySpeed = 1d;
    internal static DirectorReplayVisualSettings? Applied => Volatile.Read(ref current);

    internal static DirectorReplayVisualSettings? Current
    {
        get => VSDirector.Runtime.DirectorCreationRuntime.Current?.ActiveVisuals ?? Volatile.Read(ref current);
        set => Volatile.Write(ref current, value);
    }

    private static DirectorReplayScreenGrade? grade;
    private static DirectorReplayActiveTitle? title;

    /// <summary>Colour grade of the active ColorGrade element (null = untouched).</summary>
    internal static DirectorReplayScreenGrade? Grade
    {
        get => grade;
        set => grade = value;
    }

    /// <summary>Title card currently on screen, if any.</summary>
    internal static DirectorReplayActiveTitle? Title
    {
        get => title;
        set => title = value;
    }

    internal static double ReplaySpeed
    {
        get => Volatile.Read(ref replaySpeed);
        set => Volatile.Write(
            ref replaySpeed,
            double.IsFinite(value) ? Math.Clamp(Math.Abs(value), 0d, 64d) : 1d);
    }

    internal static Vec4f BackgroundColor
    {
        get
        {
            DirectorReplaySkyVisuals sky = Current?.Sky ?? new DirectorReplaySkyVisuals();
            string code = sky.Mode == DirectorReplaySkyMode.GreenScreen
                ? "#00FF00"
                : sky.BackgroundColor;
            Vec4f color = ParseColor(code, new Vec4f(0f, 0f, 0f, 1f));
            if (sky.Mode == DirectorReplaySkyMode.Transparent)
            {
                color.W = 0f;
            }
            return color;
        }
    }

    internal static bool ReplacesSky
        => Current?.Sky is { } sky
            && (!sky.ShowSky || sky.Mode != DirectorReplaySkyMode.Recorded);

    internal static bool SuppressesClouds
        => Current?.Sky is { } sky
            && (!sky.ShowClouds || ReplacesSky);

    internal static Vec4f ParseColor(string? code, Vec4f fallback)
    {
        string value = code?.Trim().TrimStart('#') ?? string.Empty;
        if (value.Length is not (6 or 8)
            || !uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
        {
            return fallback.Clone();
        }
        if (value.Length == 6)
        {
            return new Vec4f(
                (rgba >> 16 & 0xff) / 255f,
                (rgba >> 8 & 0xff) / 255f,
                (rgba & 0xff) / 255f,
                1f);
        }
        return new Vec4f(
            (rgba >> 24 & 0xff) / 255f,
            (rgba >> 16 & 0xff) / 255f,
            (rgba >> 8 & 0xff) / 255f,
            (rgba & 0xff) / 255f);
    }

    internal static void ApplyAmbientOverrides(AmbientManager ambient)
    {
        DirectorReplayVisualSettings? visuals = Current;
        if (visuals is null)
        {
            return;
        }

        DirectorReplayEnvironmentVisuals environment = visuals.Environment;
        if (environment.OverrideFog)
        {
            Vec4f fog = ParseColor(environment.FogColor, ambient.BlendedFogColor);
            ambient.BlendedFogColor.Set(fog.X, fog.Y, fog.Z, fog.W);
            ambient.BlendedFogDensity = environment.FogDensity;
        }
        if (environment.FullBright)
        {
            ambient.BlendedSceneBrightness = Math.Max(2f, ambient.BlendedSceneBrightness);
        }
        if (visuals.Sky.OverrideClouds)
        {
            ambient.BlendedCloudDensity = visuals.Sky.CloudDensity;
        }
    }
}

internal sealed class DirectorReplayVisualEnvironmentController
{
    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private static DirectorReplayVisualEnvironmentController? ambientController;
    private AmbientState? previousAmbient;
    private float? previousNearClip;

    internal DirectorReplayVisualEnvironmentController(ICoreClientAPI capi, ClientMain game)
    {
        this.capi = capi;
        this.game = game;
    }

    internal void Apply(DirectorReplayVisualSettings visuals)
    {
        DirectorReplayVisualSettings normalized = DirectorReplayVisualSettings.Normalize(visuals);
        DirectorReplayVisualSettings? previousVisuals = DirectorReplayVisualRuntime.Applied;
        if (previousVisuals is null
            || previousVisuals.Environment.Weather != normalized.Environment.Weather)
        {
            DirectorReplayVisualRuntime.Current = null;
            DirectorReplayWeatherVisualPatch.ClearOverrides();
        }
        RestoreAmbient();
        RestoreShader();
        DirectorReplayVisualRuntime.Current = normalized;
        bool needsAmbientOverride = normalized.Environment.OverrideFog
            || normalized.Environment.FullBright
            || normalized.Sky.OverrideClouds;
        if (needsAmbientOverride)
        {
            AmbientManager ambient = game.AmbientManager;
            previousAmbient = AmbientState.Capture(ambient, normalized);
            ambientController = this;
            DirectorReplayVisualRuntime.ApplyAmbientOverrides(ambient);
        }
        ApplyShader(normalized);
    }

    internal void Restore()
    {
        // Publish the inactive state before releasing the weather lock so an
        // async particle callback cannot register a new override during stop.
        DirectorReplayVisualRuntime.Current = null;
        DirectorReplayWeatherVisualPatch.ClearOverrides();
        RestoreAmbient();
        RestoreShader();
        DirectorReplayVisualRuntime.ReplaySpeed = 1d;
    }

    internal static void CaptureNativeAmbient(AmbientManager ambient)
    {
        if (ambientController is { previousAmbient: not null } controller
            && ReferenceEquals(controller.game.AmbientManager, ambient)
            && DirectorReplayVisualRuntime.Applied is { } visuals)
        {
            // The native ambient pass has just produced a fresh unmodified
            // blend. Keep it as the baseline for disabling/changing overrides.
            controller.previousAmbient = AmbientState.Capture(ambient, visuals);
        }
    }

    private void RestoreAmbient()
    {
        if (ReferenceEquals(ambientController, this)) ambientController = null;
        if (previousAmbient is not AmbientState state)
        {
            return;
        }
        state.Restore(game.AmbientManager);
        previousAmbient = null;
    }

    private void ApplyShader(DirectorReplayVisualSettings visuals)
    {
        DirectorReplayCameraVisuals camera = visuals.Camera;
        if (!camera.OverrideNearClip)
        {
            return;
        }

        // Restoring an entire shader snapshot here also rewound the season
        // and animation counters updated by the engine since the last frame.
        DefaultShaderUniforms uniforms = capi.Render.ShaderUniforms;
        previousNearClip = uniforms.ZNear;
        uniforms.ZNear = camera.NearClip;
    }

    private void RestoreShader()
    {
        if (previousNearClip is not float nearClip) return;
        capi.Render.ShaderUniforms.ZNear = nearClip;
        previousNearClip = null;
    }

    // Release only fields this controller changed. The engine refreshes all
    // ambient values before rendering. Restoring a complete previous snapshot
    // here rewinds current-frame sunlight, cloud brightness and weather colors.
    private readonly record struct AmbientState(
        Vec4f? FogColor,
        float FogDensity,
        float? CloudDensity,
        float? SceneBrightness)
    {
        internal static AmbientState Capture(AmbientManager manager, DirectorReplayVisualSettings visuals)
            => new(
                visuals.Environment.OverrideFog ? manager.BlendedFogColor.Clone() : null,
                manager.BlendedFogDensity,
                visuals.Sky.OverrideClouds ? manager.BlendedCloudDensity : null,
                visuals.Environment.FullBright ? manager.BlendedSceneBrightness : null);

        internal void Restore(AmbientManager manager)
        {
            if (FogColor is { } fog)
            {
                manager.BlendedFogColor.Set(fog.X, fog.Y, fog.Z, fog.W);
                manager.BlendedFogDensity = FogDensity;
            }
            if (CloudDensity is float clouds) manager.BlendedCloudDensity = clouds;
            if (SceneBrightness is float brightness) manager.BlendedSceneBrightness = brightness;
        }
    }
}

/// <summary>Additive post-process values on top of the game's own grading.</summary>
internal readonly record struct DirectorReplayScreenGrade(
    float Sepia, float Contrast, float Vignette, float Bloom, float Glitch, float Fade = 0f)
{
    internal bool IsNeutral => Sepia <= 0.0001f && Math.Abs(Contrast) <= 0.0001f && Vignette <= 0.0001f
        && Bloom <= 0.0001f && Glitch <= 0.0001f && Fade <= 0.0001f;
}

internal sealed record DirectorReplayActiveTitle(
    string Text, string SubText, VSDirector.Data.DirectorReplayTitlePosition Position, float Alpha);
