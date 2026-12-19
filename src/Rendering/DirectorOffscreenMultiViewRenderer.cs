using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector.Replay;

namespace VSDirector.Rendering;

public sealed class DirectorOffscreenMultiViewRenderer : IDisposable
{
    public const int MaximumViews = 8;
    public const int MaximumDimension = 8192;

    private const DirectorOffscreenCapabilities ImplementedCapabilities =
        DirectorOffscreenCapabilities.IndependentColorDepthTarget
        | DirectorOffscreenCapabilities.IndependentCameraPose
        | DirectorOffscreenCapabilities.SinglePhysicalTick
        | DirectorOffscreenCapabilities.OpaqueTerrain
        | DirectorOffscreenCapabilities.OpaqueEntities
        | DirectorOffscreenCapabilities.IsolatedOpaqueParticles
        | DirectorOffscreenCapabilities.TransparentOit
        | DirectorOffscreenCapabilities.IndependentShadows
        | DirectorOffscreenCapabilities.IndependentPostProcessing;

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private readonly object sync = new();
    private readonly Dictionary<Guid, ViewTarget> targets = new();
    private readonly DirectorIndependentPlayerRenderer independentPlayerRenderer;
    private readonly DirectorOffscreenEntityAnimationScheduler entityAnimationScheduler;
    private readonly DirectorOffscreenLocalPlayerAnimationContext localPlayerAnimation;
    private List<DirectorOffscreenViewRequest> views = new();
    private List<IDirectorOffscreenFrameSink> sinks = new();
    private List<IDirectorOffscreenPassRenderer> contributors = new();
    private long physicalFrameNumber;
    private long skippedLiveFrames;
    private DirectorOpenGlFramebufferApi? framebufferApi;
    private bool enabled;
    private bool rendering;
    private bool disposed;
    private readonly Dictionary<Guid, DirectorOffscreenViewRequest> previewViews = new();

    // Workspace previews own separate slots and never replace capture requests.
    internal void SetPreviewView(Guid viewId, DirectorOffscreenViewRequest? view)
    {
        lock (sync)
        {
            ThrowIfDisposed();
            if (view is null) previewViews.Remove(viewId);
            else previewViews[viewId] = NormalizeView(view);
        }
    }

    public bool UseIndependentPlayerRenderer { get; set; }

    public bool Enabled
    {
        get
        {
            lock (sync)
            {
                return enabled;
            }
        }
        set
        {
            lock (sync)
            {
                enabled = value;
            }
        }
    }

    public DirectorOffscreenCapabilities Capabilities => ImplementedCapabilities;

    public int ActiveViewCount
    {
        get
        {
            lock (sync)
            {
                return views.Count + previewViews.Count;
            }
        }
    }

    public event Action<Exception>? RenderFailed;
    internal event Action<Guid, Exception>? PreviewRenderFailed;

    public DirectorOffscreenMultiViewRenderer(ICoreClientAPI capi)
    {
        this.capi = capi ?? throw new ArgumentNullException(nameof(capi));
        game = capi.World as ClientMain
            ?? throw new InvalidOperationException("Offscreen rendering requires the Vintage Story desktop client.");
        if (!DirectorOffscreenEngineBindings.IsValid)
        {
            throw new NotSupportedException(
                "Vintage Story offscreen render bindings are unavailable: "
                + DirectorOffscreenEngineBindings.Validate());
        }

        independentPlayerRenderer = new DirectorIndependentPlayerRenderer(capi, game);
        entityAnimationScheduler = new DirectorOffscreenEntityAnimationScheduler(capi, game);
        localPlayerAnimation = new DirectorOffscreenLocalPlayerAnimationContext(capi, game);
        DirectorOffscreenRenderRuntime.Renderer = this;
    }

    public void SetViews(IEnumerable<DirectorOffscreenViewRequest> requestedViews)
    {
        ArgumentNullException.ThrowIfNull(requestedViews);
        List<DirectorOffscreenViewRequest> normalized = requestedViews.Select(NormalizeView).ToList();
        if (normalized.Count > MaximumViews)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestedViews),
                $"At most {MaximumViews} simultaneous offscreen views are supported.");
        }
        if (normalized.Select(view => view.ViewId).Distinct().Count() != normalized.Count)
        {
            throw new ArgumentException("Every offscreen view must have a unique id.", nameof(requestedViews));
        }

        lock (sync)
        {
            ThrowIfDisposed();
            views = normalized;
        }
    }

    internal bool ShouldRenderLivePlayer(DirectorOffscreenCameraPose pose, bool previewCurrentView)
    {
        if (game.EntityPlayer is not { } player || player.Pos.Dimension != pose.Dimension) return false;
        if (previewCurrentView && game.player.CameraMode == EnumCameraMode.FirstPerson) return false;
        // Test the lens against the actor every frame: a locked camera must see
        // the player again as soon as they step out of their own shot.
        if (CameraInsideSleeper(player, pose)) return false;
        var origin = player.MountedOn?.SeatPosition ?? player.Pos;
        double dx = pose.X - origin.X, dy = pose.Y - origin.Y, dz = pose.Z - origin.Z;
        var box = player.SelectionBox;
        double radius = Math.Max(.55, Math.Max(box?.XSize ?? 0, box?.ZSize ?? 0) * .5 + .2);
        double height = Math.Max(box?.Y2 ?? 1.8, player.LocalEyePos.Y + .25);
        return dy < -.15 || dy > height + .15 || dx * dx + dz * dz > radius * radius;
    }

    internal void SetLiveView(DirectorOffscreenViewRequest request)
    {
        var view = NormalizeView(request);
        lock (sync)
        {
            ThrowIfDisposed();
            views.Clear();
            views.Add(view);
        }
    }

    public void AddSink(IDirectorOffscreenFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (sync)
        {
            ThrowIfDisposed();
            if (!sinks.Contains(sink))
            {
                sinks.Add(sink);
            }
        }
    }

    public void RemoveSink(IDirectorOffscreenFrameSink sink)
    {
        lock (sync)
        {
            sinks.Remove(sink);
        }
    }

    public void AddPassRenderer(IDirectorOffscreenPassRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        lock (sync)
        {
            ThrowIfDisposed();
            if (!contributors.Contains(renderer))
            {
                contributors.Add(renderer);
                contributors = contributors.OrderBy(item => item.RenderOrder).ToList();
            }
        }
    }

    public void RemovePassRenderer(IDirectorOffscreenPassRenderer renderer)
    {
        lock (sync)
        {
            contributors.Remove(renderer);
        }
    }

    /// <summary>
    /// Clears view definitions and releases their GPU targets on the calling
    /// render thread. Call after disabling the renderer and stopping sinks.
    /// </summary>
    public void ReleaseViews()
    {
        lock (sync)
        {
            ThrowIfDisposed();
            if (rendering)
            {
                throw new InvalidOperationException("Cannot release offscreen views during a render pass.");
            }
            views.Clear();
            if (previewViews.Count == 0)
            {
                localPlayerAnimation.Reset();
            }
        }

        foreach (ViewTarget target in targets.Values)
        {
            target.Dispose();
        }
        targets.Clear();
    }

    internal void RenderAtFrameBoundary(float deltaTime)
    {
        float frameDeltaTime = float.IsFinite(deltaTime)
            ? Math.Clamp(deltaTime, 0f, 0.1f)
            : 0f;
        List<DirectorOffscreenViewRequest> frameViews;
        List<IDirectorOffscreenFrameSink> frameSinks;
        List<IDirectorOffscreenPassRenderer> frameContributors;
        HashSet<Guid> framePreviewIds;
        long frameNumber;
        lock (sync)
        {
            physicalFrameNumber++;
            frameNumber = physicalFrameNumber;
            if (disposed || (!enabled && previewViews.Count == 0 && targets.Count == 0) || rendering)
            {
                return;
            }

            rendering = true;
            frameViews = enabled ? new List<DirectorOffscreenViewRequest>(views) : new();
            framePreviewIds = previewViews.Keys.ToHashSet();
            frameViews.AddRange(previewViews.Values);
            frameSinks = new List<IDirectorOffscreenFrameSink>(sinks);
            frameContributors = new List<IDirectorOffscreenPassRenderer>(contributors);
        }

        try
        {
            ReconcileTargets(frameViews);
            // Live capture can skip drawing a view without interrupting the player's turn.
            // Account for game time once, before filtering or visiting cameras.
            localPlayerAnimation.BeginFrame(frameViews, frameNumber, frameDeltaTime);
            DirectorLiveOffscreenSession? liveSession = DirectorLiveOffscreenRuntime.Session;
            if (liveSession is not null && frameViews.Count > 0)
            {
                frameViews.RemoveAll(view => !framePreviewIds.Contains(view.ViewId)
                    && !liveSession.ShouldRenderView(this, view));
                // Pacing gaps are not visibility gaps. Reinitializing detached animators
                // on every output frame would lose progress for off-camera entities.
                if (frameViews.Count == 0) skippedLiveFrames++;
            }
            if (frameViews.Count == 0)
            {
                return;
            }
            if (UseIndependentPlayerRenderer
                && frameViews.Any(view => view.RenderLocalPlayer))
            {
                independentPlayerRenderer.Prepare(frameNumber);
            }
            // Each view restores the same main-camera state in its finally block.
            DirectorOffscreenEngineState baseline = DirectorOffscreenEngineState.Capture(capi, game);
            float[] clearColor = ClearColor();
            foreach (DirectorOffscreenViewRequest view in frameViews)
            {
                try
                {
                    if (ReferenceEquals(view, frameViews[0])) baseline.PrepareRenderBoundary();
                    RenderView(
                        baseline,
                        ReferenceEquals(view, frameViews[0]) && liveSession?.OwnsView(this, view) == true,
                        view,
                        targets[view.ViewId],
                        frameNumber,
                        liveSession?.RenderDelta(this, view, frameDeltaTime) ?? frameDeltaTime,
                        frameSinks,
                        frameContributors,
                        clearColor);
                }
                catch (Exception exception)
                {
                    capi.Logger.Error(
                        "VS Director: offscreen view '{0}' failed: {1}",
                        view.Name,
                        exception);
                    if (framePreviewIds.Contains(view.ViewId)) PreviewRenderFailed?.Invoke(view.ViewId, exception);
                    else RenderFailed?.Invoke(exception);
                }
                finally
                {
                    baseline.Restore();
                }
            }
        }
        catch (Exception exception)
        {
            capi.Logger.Error("VS Director: offscreen multi-view frame failed: {0}", exception);
            foreach (Guid id in framePreviewIds) PreviewRenderFailed?.Invoke(id, exception);
            if (enabled) RenderFailed?.Invoke(exception);
        }
        finally
        {
            lock (sync)
            {
                rendering = false;
            }
        }
    }

    private void RenderView(
        DirectorOffscreenEngineState state,
        bool canReuseMainShadows,
        DirectorOffscreenViewRequest view,
        ViewTarget target,
        long frameNumber,
        float frameDeltaTime,
        IReadOnlyList<IDirectorOffscreenFrameSink> frameSinks,
        IReadOnlyList<IDirectorOffscreenPassRenderer> frameContributors,
        float[] clearColor)
    {
        long captureMilliseconds = view.CaptureClockMilliseconds ?? game.ElapsedMilliseconds;
        using IDisposable scope = DirectorOffscreenRenderRuntime.Enter(view, frameNumber);
        FrameBufferRef primary = game.Platform.FrameBuffers[(int)EnumFrameBuffer.Primary];
        bool shadowsEnabled = game.AmbientManager.ShadowQuality > 0
            && capi.Render.ShaderUniforms.DropShadowIntensity > .01f;
        bool drawShadows = shadowsEnabled && !(canReuseMainShadows && state.TryReuseMainShadows(view.Pose));
        state.Apply(view, primary, clearColor, clearTarget: !drawShadows);
        using IDisposable? playerRendererScope = UseIndependentPlayerRenderer && view.RenderLocalPlayer
            ? independentPlayerRenderer.Enter()
            : null;
        using IDisposable entityAnimationScope = entityAnimationScheduler.EnterView(
            view,
            frameNumber - skippedLiveFrames,
            frameDeltaTime,
            drawShadows);
        using IDisposable? localPlayerAnimationScope = localPlayerAnimation.Enter(view);

        DirectorOffscreenEngineBindings.RenderLiquidDepth(game);
        if (drawShadows)
        {
            RenderShadows();
            // Shadow passes replace the camera frustum and matrices.
            state.Apply(view, primary, clearColor);
        }
        DirectorOffscreenPointLights.Apply(capi, game, view.Pose);
        PrepareEntityVisibility(view);

        game.TriggerRenderStage(EnumRenderStage.Opaque, 0f);
        RenderContributors(
            DirectorOffscreenPass.OpaqueWorld,
            view,
            target,
            frameNumber,
            captureMilliseconds,
            frameContributors);

        if (game.doTransparentRenderPass)
        {
            game.Platform.LoadFrameBuffer(EnumFrameBuffer.Transparent);
            game.Platform.ClearFrameBuffer(EnumFrameBuffer.Transparent);
            game.TriggerRenderStage(EnumRenderStage.OIT, 0f);
            game.Platform.UnloadFrameBuffer(EnumFrameBuffer.Transparent);
            game.Platform.MergeTransparentRenderPass();
        }
        game.Platform.GlDepthMask(flag: true);
        game.Platform.GlEnableDepthTest();
        game.Platform.GlCullFaceBack();
        game.Platform.GlEnableCullFace();
        game.TriggerRenderStage(EnumRenderStage.AfterOIT, 0f);

        RenderContributors(
            DirectorOffscreenPass.OpaqueParticles,
            view,
            target,
            frameNumber,
            captureMilliseconds,
            frameContributors);

        game.Platform.RenderPostprocessingEffects(game.CurrentProjectionMatrix);
        game.RenderAfterPostProcessing(0f);
        game.Platform.RenderFinalComposition();

        EnsureFramebufferApi().BlitColor(primary, target.FrameBuffer);
        game.Platform.CurrentFrameBuffer = target.FrameBuffer;
        game.Platform.GlViewport(0, 0, target.FrameBuffer.Width, target.FrameBuffer.Height);

        DirectorOffscreenFrame frame = new(
            view.ViewId,
            view.Name,
            frameNumber,
            captureMilliseconds,
            target.FrameBuffer.Width,
            target.FrameBuffer.Height,
            target.FrameBuffer.FboId,
            target.FrameBuffer.ColorTextureIds[0],
            target.FrameBuffer.DepthTextureId,
            ImplementedCapabilities);
        foreach (IDirectorOffscreenFrameSink sink in frameSinks)
        {
            try
            {
                sink.OnFrame(in frame);
            }
            catch (Exception exception)
            {
                capi.Logger.Warning(
                    "VS Director: offscreen frame sink {0} failed: {1}",
                    sink.GetType().FullName,
                    exception.Message);
            }
        }
    }

    private void RenderShadows()
    {
        game.TriggerRenderStage(EnumRenderStage.ShadowFar, 0f);
        game.TriggerRenderStage(EnumRenderStage.ShadowFarDone, 0f);
        if (game.AmbientManager.ShadowQuality > 1)
        {
            game.TriggerRenderStage(EnumRenderStage.ShadowNear, 0f);
            game.TriggerRenderStage(EnumRenderStage.ShadowNearDone, 0f);
        }
    }

    private DirectorOpenGlFramebufferApi EnsureFramebufferApi()
    {
        if (framebufferApi is not null)
        {
            return framebufferApi;
        }
        if (!DirectorOpenGlFramebufferApi.TryCreate(out framebufferApi, out string error)
            || framebufferApi is null)
        {
            throw new NotSupportedException("OpenGL framebuffer blit is unavailable: " + error);
        }
        return framebufferApi;
    }

    private void PrepareEntityVisibility(DirectorOffscreenViewRequest view)
    {
        double maxDistanceSquared = ClientSettings.ViewDistance * ClientSettings.ViewDistance;
        double absoluteY = view.Pose.Y + view.Pose.Dimension * 32768d;
        DirectorReplayManager? replay = DirectorReplayRuntime.Manager;
        foreach (EntityRenderer renderer in DirectorOffscreenEngineBindings.GetEntityRenderers(game))
        {
            Entity entity = renderer.entity;
            double dx = entity.Pos.X - view.Pose.X;
            double dy = entity.Pos.InternalY - absoluteY;
            double dz = entity.Pos.Z - view.Pose.Z;
            bool isLocalPlayer = ReferenceEquals(entity, game.EntityPlayer);
            bool visible = view.RenderEntities
                && VSDirector.Runtime.DirectorCreationRuntime.Current?.ShouldHideEntity(entity) != true
                && entity.Pos.Dimension == view.Pose.Dimension
                && (!isLocalPlayer || (view.RenderLocalPlayer && !CameraInsideSleeper(game.EntityPlayer, view.Pose)))
                && (replay is null
                    || (!replay.IsLiveEntitySuppressed(entity)
                        && replay.ShouldRenderReplayEntity(entity.EntityId)))
                && (entity.AllowOutsideLoadedRange || dx * dx + dz * dz <= maxDistanceSquared)
                && capi.Render.DefaultFrustumCuller.SphereInFrustum(
                    entity.Pos.X,
                    entity.Pos.InternalY,
                    entity.Pos.Z,
                    Math.Max(entity.FrustumSphereRadius, Math.Abs(dy) < 1d ? 1d : entity.FrustumSphereRadius));
            entity.IsRendered = visible;
            if (visible)
            {
                replay?.PrepareReplayEntityAnimationForOffscreenRender(entity);
                renderer.BeforeRender(0f);
            }
        }
    }

    internal static bool CameraInsideSleeper(EntityPlayer player, DirectorOffscreenCameraPose pose)
    {
        if (player.MountedOn is not { SuggestedAnimation.Code: "sleep" } bed) return false;
        var seat = bed.SeatPosition;
        // The bed anchor is at the centre of the two-block sleeping surface.
        double dx = pose.X - seat.X, dz = pose.Z - seat.Z;
        return Math.Abs(pose.Y - seat.Y) < .75 && dx * dx + dz * dz < 1.1 * 1.1;
    }

    private static void RenderContributors(
        DirectorOffscreenPass pass,
        DirectorOffscreenViewRequest view,
        ViewTarget target,
        long frameNumber,
        long worldElapsedMilliseconds,
        IReadOnlyList<IDirectorOffscreenPassRenderer> contributors)
    {
        DirectorOffscreenPassContext context = new(
            view,
            frameNumber,
            worldElapsedMilliseconds,
            target.FrameBuffer.ColorTextureIds[0],
            target.FrameBuffer.DepthTextureId);
        foreach (IDirectorOffscreenPassRenderer contributor in contributors)
        {
            if (contributor.Pass == pass)
            {
                contributor.Render(in context);
            }
        }
    }

    private void ReconcileTargets(IReadOnlyList<DirectorOffscreenViewRequest> frameViews)
    {
        if (frameViews.Count == 1 && targets.Count == 1
            && targets.TryGetValue(frameViews[0].ViewId, out var current)
            && current.FrameBuffer.Width == frameViews[0].Width
            && current.FrameBuffer.Height == frameViews[0].Height)
        {
            return;
        }

        HashSet<Guid> active = frameViews.Select(view => view.ViewId).ToHashSet();
        foreach (Guid stale in targets.Keys.Where(id => !active.Contains(id)).ToArray())
        {
            targets.Remove(stale, out ViewTarget? target);
            target?.Dispose();
        }

        foreach (DirectorOffscreenViewRequest view in frameViews)
        {
            if (targets.TryGetValue(view.ViewId, out ViewTarget? existing)
                && existing.FrameBuffer.Width == view.Width
                && existing.FrameBuffer.Height == view.Height)
            {
                continue;
            }

            existing?.Dispose();
            targets[view.ViewId] = new ViewTarget(capi, game, view);
        }
    }

    private float[] ClearColor()
    {
        Vec4f fog = capi.Render.FogColor;
        return new[] { fog.R, fog.G, fog.B, 1f };
    }

    private static DirectorOffscreenViewRequest NormalizeView(DirectorOffscreenViewRequest source)
    {
        ArgumentNullException.ThrowIfNull(source);
        DirectorOffscreenCameraPose pose = source.Pose;
        if (source.ViewId == Guid.Empty)
        {
            throw new ArgumentException("An offscreen view id cannot be empty.", nameof(source));
        }
        if (source.Width < 16 || source.Width > MaximumDimension
            || source.Height < 16 || source.Height > MaximumDimension)
        {
            throw new ArgumentOutOfRangeException(
                nameof(source),
                $"Offscreen dimensions must be between 16 and {MaximumDimension} pixels.");
        }
        if (!double.IsFinite(pose.X) || !double.IsFinite(pose.Y) || !double.IsFinite(pose.Z)
            || !float.IsFinite(pose.Yaw) || !float.IsFinite(pose.Pitch)
            || !float.IsFinite(pose.Roll) || !float.IsFinite(pose.Fov))
        {
            throw new ArgumentException("The offscreen camera pose must contain finite values.", nameof(source));
        }

        return new DirectorOffscreenViewRequest
        {
            ViewId = source.ViewId,
            Name = string.IsNullOrWhiteSpace(source.Name) ? "Offscreen View" : source.Name.Trim(),
            Width = source.Width,
            Height = source.Height,
            Pose = pose with { Fov = Math.Clamp(pose.Fov, 10f, 170f) },
            CaptureClockMilliseconds = source.CaptureClockMilliseconds,
            RenderTerrain = source.RenderTerrain,
            RenderEntities = source.RenderEntities,
            RenderLocalPlayer = source.RenderLocalPlayer,
            RenderOpaqueParticles = source.RenderOpaqueParticles
        };
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            enabled = false;
            previewViews.Clear();
            views.Clear();
            sinks.Clear();
            contributors.Clear();
        }

        foreach (ViewTarget target in targets.Values)
        {
            target.Dispose();
        }
        targets.Clear();
        localPlayerAnimation.Dispose();
        entityAnimationScheduler.Dispose();
        independentPlayerRenderer.Dispose();
        if (ReferenceEquals(DirectorOffscreenRenderRuntime.Renderer, this))
        {
            DirectorOffscreenRenderRuntime.Renderer = null;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    private sealed class ViewTarget : IDisposable
    {
        private readonly ClientMain game;
        private bool disposed;

        internal FrameBufferRef FrameBuffer { get; }

        internal DirectorOffscreenParticleTarget Particles { get; }

        internal ViewTarget(
            ICoreClientAPI capi,
            ClientMain game,
            DirectorOffscreenViewRequest view)
        {
            this.game = game;
            FramebufferAttrs attrs = new(
                "VSDirector-" + view.ViewId.ToString("N"),
                view.Width,
                view.Height)
            {
                Attachments = new[]
                {
                    new FramebufferAttrsAttachment
                    {
                        AttachmentType = EnumFramebufferAttachment.ColorAttachment0,
                        Texture = new RawTexture
                        {
                            Width = view.Width,
                            Height = view.Height,
                            PixelInternalFormat = EnumTextureInternalFormat.Rgba8,
                            PixelFormat = EnumTexturePixelFormat.Rgba
                        }
                    },
                    new FramebufferAttrsAttachment
                    {
                        AttachmentType = EnumFramebufferAttachment.DepthAttachment,
                        Texture = new RawTexture
                        {
                            Width = view.Width,
                            Height = view.Height,
                            PixelInternalFormat = EnumTextureInternalFormat.DepthComponent32,
                            PixelFormat = EnumTexturePixelFormat.DepthComponent,
                            MinFilter = EnumTextureFilter.Nearest,
                            MagFilter = EnumTextureFilter.Nearest
                        }
                    }
                }
            };
            FrameBuffer = game.Platform.CreateFramebuffer(attrs);
            Particles = new DirectorOffscreenParticleTarget(capi, game);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Particles.Dispose();
            game.Platform.DisposeFrameBuffer(FrameBuffer, disposeTextures: true);
        }
    }
}

internal sealed class DirectorOffscreenLocalPlayerAnimationContext : IDisposable
{
    private static readonly Type? PlayerRendererType =
        AccessTools.TypeByName("Vintagestory.GameContent.EntityPlayerShapeRenderer");

    private static readonly MethodInfo? CalculateClientMatricesMethod =
        AccessTools.Method(
            typeof(ClientAnimator),
            "calculateMatrices",
            new[] { typeof(float) });

    private static readonly FieldInfo? BodyYawLerpedField = PlayerRendererType is null
        ? null
        : AccessTools.Field(PlayerRendererType, "bodyYawLerped");

    private static readonly FieldInfo? SmoothedBodyYawField = PlayerRendererType is null
        ? null
        : AccessTools.Field(PlayerRendererType, "smoothedBodyYaw");

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private PlayerPoseState? current;
    private bool failureLogged;
    private bool disposed;

    internal DirectorOffscreenLocalPlayerAnimationContext(
        ICoreClientAPI capi,
        ClientMain game)
    {
        this.capi = capi;
        this.game = game;
    }

    internal void Reset() => current = null;

    internal void BeginFrame(List<DirectorOffscreenViewRequest> views, long frameNumber, float deltaTime)
    {
        if (!disposed
            && game.player?.CameraMode == EnumCameraMode.FirstPerson
            && game.EntityPlayer is { } player
            && DirectorReplayRuntime.Manager?.IsLiveEntitySuppressed(player) != true)
        {
            foreach (DirectorOffscreenViewRequest view in views)
            {
                if (view.RenderEntities && view.RenderLocalPlayer && view.Pose.Dimension == player.Pos.Dimension)
                {
                    if (current is null || !ReferenceEquals(current.Player, player))
                    {
                        current = new PlayerPoseState(player);
                    }
                    current.BeginFrame(frameNumber, deltaTime);
                    return;
                }
            }
        }
        Reset();
    }

    internal IDisposable? Enter(DirectorOffscreenViewRequest view)
    {
        if (current is not { } state
            || !view.RenderEntities
            || !view.RenderLocalPlayer
            || game.player is not { } clientPlayer
            || clientPlayer.CameraMode != EnumCameraMode.FirstPerson
            || game.EntityPlayer is not { } player
            || player.Pos.Dimension != view.Pose.Dimension
            || !ReferenceEquals(state.Player, player)
            || player.TpAnimManager is not { Animator: { } animator } animationManager
            || ResolveShape(player) is not { } shape
            || !DirectorOffscreenEngineBindings.TryGetEntityRenderer(
                game,
                player.EntityId,
                out EntityRenderer? renderer)
            || renderer is null)
        {
            return null;
        }

        PlayerPoseSnapshot primaryPose = PlayerPoseSnapshot.Capture(player);
        RendererYawSnapshot rendererYaw = RendererYawSnapshot.Capture(renderer);
        EnumCameraMode? previousOverride = clientPlayer.OverrideCameraMode;
        try
        {
            clientPlayer.OverrideCameraMode = EnumCameraMode.ThirdPerson;
            state.ApplyPose(animationManager, animator, shape);
            // Select the third-person renderer mode before shadow rendering;
            // swimming, gliding, mounted transforms, and mesh selection read
            // this cached mode in addition to ClientPlayer.CameraMode.
            renderer.BeforeRender(0f);
            state.Advance();

            // Animation clips already advanced during the primary frame. Only
            // rebuild joint matrices after applying the detached third-person
            // head/body state, otherwise actions would run twice as fast.
            RebuildAnimatorMatrices(animator, animationManager.ActiveAnimationsByAnimCode);
            rendererYaw.Apply(state.Pose.BodyYaw);
            failureLogged = false;
            return new RestoreScope(
                this,
                player,
                clientPlayer,
                primaryPose,
                previousOverride,
                rendererYaw);
        }
        catch (Exception exception)
        {
            clientPlayer.OverrideCameraMode = previousOverride;
            primaryPose.Apply(player);
            rendererYaw.Restore();
            Reset();
            LogFailureOnce(exception);
            return null;
        }
    }

    private void Restore(
        EntityPlayer player,
        ClientPlayer clientPlayer,
        PlayerPoseSnapshot primaryPose,
        EnumCameraMode? previousOverride,
        RendererYawSnapshot rendererYaw)
    {
        clientPlayer.OverrideCameraMode = previousOverride;
        primaryPose.Apply(player);
        rendererYaw.Restore();
    }

    private void LogFailureOnce(Exception exception)
    {
        if (failureLogged)
        {
            return;
        }
        failureLogged = true;
        capi.Logger.Warning(
            "VS Director: detached offscreen third-person player animation failed: {0}",
            exception.GetBaseException().Message);
    }

    private static Shape? ResolveShape(EntityPlayer player)
        => player.Properties?.Client?.LoadedShapeForEntity
            ?? player.Properties?.Client?.LoadedShape;

    private static void RebuildAnimatorMatrices(
        IAnimator animator,
        IReadOnlyDictionary<string, AnimationMetaData> activeAnimations)
    {
        if (animator is ClientAnimator clientAnimator
            && CalculateClientMatricesMethod is not null)
        {
            CalculateClientMatricesMethod.Invoke(clientAnimator, new object[] { 0f });
            return;
        }

        // Compatibility fallback for custom animators. Give them a detached
        // metadata dictionary so a zero-time rebuild cannot remove or mutate
        // entries owned by the primary animation manager.
        animator.OnFrame(
            activeAnimations.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Clone(),
                StringComparer.OrdinalIgnoreCase),
            0f);
    }

    public void Dispose()
    {
        disposed = true;
        Reset();
    }

    private sealed class PlayerPoseState(EntityPlayer player)
    {
        private IAnimator? boundAnimator;
        private PlayerHeadController? controller;
        private long lastRequestedFrame = long.MinValue;
        private float pendingDelta;
        private bool advanced;

        internal EntityPlayer Player { get; } = player;
        internal PlayerPoseSnapshot Pose { get; private set; }

        internal void BeginFrame(long frameNumber, float deltaTime)
        {
            if (frameNumber != lastRequestedFrame + 1)
            {
                // A real break in capture also invalidates the native controller's
                // in-progress turn. Skipped live output frames still visit BeginFrame.
                controller = null;
                pendingDelta = 0f;
            }
            lastRequestedFrame = frameNumber;
            pendingDelta = Math.Min(0.1f, pendingDelta + deltaTime);
            advanced = false;
        }

        internal void ApplyPose(
            PlayerAnimationManager animationManager,
            IAnimator animator,
            Shape shape)
        {
            if (controller is null || !ReferenceEquals(boundAnimator, animator))
            {
                controller = new PlayerHeadController(animationManager, Player, shape);
                boundAnimator = animator;
                Pose = PlayerPoseSnapshot.Capture(Player);
            }
            Pose.Apply(Player);
        }

        internal void Advance()
        {
            if (!advanced)
            {
                controller!.OnFrame(pendingDelta);
                Pose = PlayerPoseSnapshot.Capture(Player);
                pendingDelta = 0f;
                advanced = true;
            }
        }
    }

    private readonly record struct PlayerPoseSnapshot(
        float BodyYaw,
        float HeadYaw,
        float HeadPitch)
    {
        internal static PlayerPoseSnapshot Capture(EntityPlayer player)
            => new(player.BodyYaw, player.Pos.HeadYaw, player.Pos.HeadPitch);

        internal void Apply(EntityPlayer player)
        {
            player.BodyYaw = BodyYaw;
            player.Pos.HeadYaw = HeadYaw;
            player.Pos.HeadPitch = HeadPitch;
        }
    }

    private readonly record struct RendererYawSnapshot(
        EntityRenderer Renderer,
        float? BodyYawLerped,
        float? SmoothedBodyYaw,
        bool Supported)
    {
        internal static RendererYawSnapshot Capture(EntityRenderer renderer)
        {
            bool supported = PlayerRendererType?.IsInstanceOfType(renderer) == true;
            return new RendererYawSnapshot(
                renderer,
                supported && BodyYawLerpedField?.GetValue(renderer) is float bodyYaw
                    ? bodyYaw
                    : null,
                supported && SmoothedBodyYawField?.GetValue(renderer) is float smoothedYaw
                    ? smoothedYaw
                    : null,
                supported);
        }

        internal void Apply(float bodyYaw)
        {
            if (!Supported)
            {
                return;
            }
            BodyYawLerpedField?.SetValue(Renderer, bodyYaw);
            SmoothedBodyYawField?.SetValue(Renderer, bodyYaw);
        }

        internal void Restore()
        {
            if (BodyYawLerped is float bodyYaw)
            {
                BodyYawLerpedField?.SetValue(Renderer, bodyYaw);
            }
            if (SmoothedBodyYaw is float smoothedYaw)
            {
                SmoothedBodyYawField?.SetValue(Renderer, smoothedYaw);
            }
        }
    }

    private sealed class RestoreScope : IDisposable
    {
        private DirectorOffscreenLocalPlayerAnimationContext? owner;
        private readonly EntityPlayer player;
        private readonly ClientPlayer clientPlayer;
        private readonly PlayerPoseSnapshot primaryPose;
        private readonly EnumCameraMode? previousOverride;
        private readonly RendererYawSnapshot rendererYaw;

        internal RestoreScope(
            DirectorOffscreenLocalPlayerAnimationContext owner,
            EntityPlayer player,
            ClientPlayer clientPlayer,
            PlayerPoseSnapshot primaryPose,
            EnumCameraMode? previousOverride,
            RendererYawSnapshot rendererYaw)
        {
            this.owner = owner;
            this.player = player;
            this.clientPlayer = clientPlayer;
            this.primaryPose = primaryPose;
            this.previousOverride = previousOverride;
            this.rendererYaw = rendererYaw;
        }

        public void Dispose()
        {
            DirectorOffscreenLocalPlayerAnimationContext? context =
                Interlocked.Exchange(ref owner, null);
            context?.Restore(
                player,
                clientPlayer,
                primaryPose,
                previousOverride,
                rendererYaw);
        }
    }
}
