using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.Client.NoObf;
using VSDirector;
using VSDirector.Rendering;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

internal static class DirectorOffscreenPoseChecks
{
    private sealed class Player : EntityPlayer
    {
        internal Player() => Properties = new EntityProperties();
    }

    internal static void Run()
    {
        var entity = new Player();
        var client = (ClientPlayer)RuntimeHelpers.GetUninitializedObject(typeof(ClientPlayer));
        var data = (ClientWorldPlayerData)RuntimeHelpers.GetUninitializedObject(typeof(ClientWorldPlayerData));
        data.PlayerUID = "local";
        AccessTools.Field(typeof(ClientWorldPlayerData), "entityplayer").SetValue(data, entity);
        AccessTools.Field(typeof(ClientPlayer), "worlddata").SetValue(client, data);
        client.OverrideCameraMode = EnumCameraMode.ThirdPerson;
        var world = ProbeDispatchProxy.Create<IClientWorldAccessor>((method, _) =>
            method.Name is "get_Player" or "PlayerByUid" ? client : ProbeDispatchProxy.DefaultValue(method.ReturnType));
        var input = ProbeDispatchProxy.Create<IInputAPI>((method, _) =>
            method.Name == "get_MouseGrabbed" ? true : ProbeDispatchProxy.DefaultValue(method.ReturnType));
        var flags = ProbeDispatchProxy.Create<ISettingsClass<bool>>((method, _) => ProbeDispatchProxy.DefaultValue(method.ReturnType));
        var settings = ProbeDispatchProxy.Create<ISettings>((method, _) =>
            method.Name == "get_Bool" ? flags : ProbeDispatchProxy.DefaultValue(method.ReturnType));
        entity.World = world;
        entity.Api = ProbeDispatchProxy.Create<ICoreClientAPI>((method, _) => method.Name switch
        {
            "get_World" => world,
            "get_Input" => input,
            "get_Settings" => settings,
            _ => ProbeDispatchProxy.DefaultValue(method.ReturnType)
        });
        var animator = ProbeDispatchProxy.Create<IAnimator>((method, _) =>
            method.Name == "GetPosebyName" ? new ElementPose() : ProbeDispatchProxy.DefaultValue(method.ReturnType));
        entity.TpAnimManager.Animator = animator;
        var shape = new Shape();
        Type type = typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Rendering.DirectorOffscreenLocalPlayerAnimationContext+PlayerPoseState", true)!;
        object state = Activator.CreateInstance(type, entity)!;
        void Begin(long frame) => AccessTools.Method(type, "BeginFrame").Invoke(state, [frame, 1f / 120f]);
        (float Body, float Head) Render(float yaw)
        {
            // The main first-person frame always finishes with the body facing the camera.
            entity.BodyYaw = entity.Pos.Yaw = yaw;
            entity.Pos.HeadYaw = 0f;
            AccessTools.Method(type, "ApplyPose").Invoke(state, [entity.TpAnimManager, animator, shape]);
            AccessTools.Method(type, "Advance").Invoke(state, null);
            return (entity.BodyYaw, entity.Pos.HeadYaw);
        }

        Begin(1);
        var initial = Render(0.2f);
        if (initial.Body != 0.2f) throw new Exception("Initial offscreen orientation lost.");
        // 120 Hz game, 30 Hz OBS. Only one in four frames actually draws the player.
        for (int i = 2; i <= 5; i++) Begin(i);
        var look = Render(0.8f);
        if (look.Body != initial.Body || Math.Abs(look.Head - 0.12f) > 0.0001f)
            throw new Exception($"OBS skipped frames lost third-person head motion: {look}");
        if (Render(0.8f) != look) throw new Exception("A second view advanced the same turn twice.");
        Begin(6);
        var turn = Render(1.6f);
        if (turn.Body <= look.Body || turn.Body >= 1.6f)
            throw new Exception("The body did not gradually follow a large turn.");
        Begin(7);
        if (Render(0.8f).Body <= turn.Body) throw new Exception("The in-progress native turn was abandoned.");
        Begin(1);
        if (Render(1f).Body != 1f) throw new Exception("Frame rewind retained stale player pose.");
        Begin(2);
        if (Render(1.2f).Body != 1f) throw new Exception("Frame rewind retained native turn state.");
        Begin(20);
        if (Render(2f).Body != 2f) throw new Exception("A new capture reused the preceding take's body yaw.");
        Console.WriteLine("PASS native third-person body follow across OBS gaps and multiple views");
        CheckBed(entity, client);
        CheckOffscreenCarryAnimator(entity);
        CheckOffscreenMountedEntityMatrix();
        var translation = typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Rendering.DirectorOffscreenEngineState+ShadowTranslation", true)!;
        float[] matrix = [0, 2, 0, 0, -1, 0, 0, 0, 0, 0, .5f, 0, .5f, .5f, .5f, 1];
        var original = (float[])matrix.Clone();
        var shift = Activator.CreateInstance(translation, System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic, null, [matrix, 1d, 2d, 3d], null)!;
        if (matrix[12] != -1.5f || matrix[13] != 2.5f || matrix[14] != 2f)
            throw new Exception("Offscreen shadows shifted relative to terrain.");
        AccessTools.Method(translation, "Restore").Invoke(shift, null);
        if (!matrix.SequenceEqual(original)) throw new Exception("Main view shadow matrix changed.");
        Console.WriteLine("PASS camera-relative shadow map translation and exact restoration");
    }

    private static void CheckOffscreenCarryAnimator(Player entity)
    {
        Type assemblyType = typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Rendering.DirectorOffscreenPlayerAnimationManagerPatch", true)!;
        var postfix = AccessTools.Method(assemblyType, "Postfix")!;
        var enter = AccessTools.Method(typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Rendering.DirectorOffscreenRenderRuntime", true)!, "Enter")!;
        var view = new DirectorOffscreenViewRequest
        {
            RenderEntities = true,
            RenderLocalPlayer = false,
            Pose = new(0, 0, 0, 0, 0, 0, 0, 70)
        };
        object?[] arguments = [entity, ProbeDispatchProxy.Create<IAnimationManager>((method, _) =>
            ProbeDispatchProxy.DefaultValue(method.ReturnType))];
        using ((IDisposable)enter.Invoke(null, [view, 1L])!)
        {
            postfix.Invoke(null, arguments);
            if (!ReferenceEquals(arguments[1], entity.TpAnimManager))
                throw new Exception("Hidden local player did not expose its third-person attachment animator to Carry On.");
        }
        Console.WriteLine("PASS hidden local body retains third-person Carry On attachment poses in offscreen views");
    }

    private static void CheckOffscreenMountedEntityMatrix()
    {
        var assembly = typeof(VSDirectorModSystem).Assembly;
        var rendererType = typeof(EntityShapeRenderer);
        var renderer = (EntityShapeRenderer)RuntimeHelpers.GetUninitializedObject(rendererType);
        var mountable = ProbeDispatchProxy.Create<IMountable>((method, _) =>
            ProbeDispatchProxy.DefaultValue(method.ReturnType));
        var mountableField = AccessTools.Field(rendererType, "ims")
            ?? throw new Exception("EntityShapeRenderer mountable field was not found.");
        mountableField.SetValue(renderer, mountable);
        var patch = assembly.GetType("VSDirector.Rendering.DirectorOffscreenMountModelMatrixPatch", true)!;
        var prefix = AccessTools.Method(patch, "Prefix")!;
        var finalizer = AccessTools.Method(patch, "Finalizer")!;
        object?[] state = [renderer, null];
        prefix.Invoke(null, state);
        if (state[1] is not null || !ReferenceEquals(mountableField.GetValue(renderer), mountable))
            throw new Exception("Main camera rendering must leave native mount state alone.");
        var enter = AccessTools.Method(assembly.GetType("VSDirector.Rendering.DirectorOffscreenRenderRuntime", true)!, "Enter")!;
        using ((IDisposable)enter.Invoke(null, [new DirectorOffscreenViewRequest
        {
            RenderEntities = true,
            Pose = new(3, 4, 5, 0, 0, 0, 0, 70)
        }, 2L])!)
        {
            prefix.Invoke(null, state);
            if (mountableField.GetValue(renderer) is not null || !ReferenceEquals(state[1], mountable))
                throw new Exception("Offscreen mount renderer retained main-camera-relative placement.");
            finalizer.Invoke(null, [renderer, state[1], null]);
        }
        if (!ReferenceEquals(mountableField.GetValue(renderer), mountable))
            throw new Exception("Offscreen mount renderer did not restore its mountable interface.");
        Console.WriteLine("PASS offscreen mounted vehicle uses camera-relative world position and restores native mount state");
    }

    private static void CheckBed(Player entity, ClientPlayer client)
    {
        var assembly = typeof(VSDirectorModSystem).Assembly;
        var seat = new EntityPos(11, 12, 13);
        var animation = new AnimationMetaData { Code = "sleep" };
        var controls = new EntityControls();
        var bed = ProbeDispatchProxy.Create<IMountableSeat>((method, _) => method.Name switch
        {
            "get_SuggestedAnimation" => animation, "get_SeatPosition" => seat, "get_Controls" => controls,
            _ => ProbeDispatchProxy.DefaultValue(method.ReturnType)
        });
        AccessTools.PropertySetter(typeof(EntityAgent), "MountedOn").Invoke(entity, [bed]);
        var renderer = (EntityPlayerShapeRenderer)RuntimeHelpers.GetUninitializedObject(typeof(EntityPlayerShapeRenderer));
        AccessTools.Field(typeof(EntityRenderer), "entity").SetValue(renderer, entity);
        var enter = AccessTools.Method(assembly.GetType("VSDirector.Rendering.DirectorOffscreenRenderRuntime"), "Enter");
        var correct = AccessTools.Method(assembly.GetType("VSDirector.Rendering.DirectorOffscreenSeatOffsetPatch"), "Postfix");
        var offset = new Vec3f();
        var view = new DirectorOffscreenViewRequest { RenderLocalPlayer = true, Pose = new(1, 2, 3, 0, 0, 0, 0, 70) };
        correct.Invoke(null, [renderer, offset]);
        if (offset.Length() != 0) throw new Exception("Bed offset leaked into main camera.");
        using ((IDisposable)enter.Invoke(null, [view, 1L])!) correct.Invoke(null, [renderer, offset]);
        if (offset.X != 10 || offset.Y != 10 || offset.Z != 10 || entity.MountedOn != bed)
            throw new Exception("Offscreen sleeper must stay on the bed, away from the lens.");
        var inside = AccessTools.Method(typeof(DirectorOffscreenMultiViewRenderer), "CameraInsideSleeper");
        var close = view.Pose with { X = 11, Y = 12.3, Z = 13 };
        if (inside.Invoke(null, [entity, view.Pose]) is not false || inside.Invoke(null, [entity, close]) is not true)
            throw new Exception("Incorrect near-camera sleeper visibility.");

        var controllerType = assembly.GetType("VSDirector.Runtime.DirectorCameraController", true)!;
        var controller = RuntimeHelpers.GetUninitializedObject(controllerType);
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        game.player = client;
        AccessTools.Field(controllerType, "game").SetValue(controller, game);
        var stand = AccessTools.Method(controllerType, "PrepareStandingPose");
        var wake = AccessTools.Method(controllerType, "TakeBedControlsForWakeUp");
        entity.Controls.FloorSitting = true;
        stand.Invoke(controller, null);
        if (entity.Controls.FloorSitting || wake.Invoke(controller, null) != controls || wake.Invoke(controller, null) != null)
            throw new Exception("Free camera did not clear sitting and request a single wake-up.");
        animation.Code = "ride";
        offset.Set(0, 0, 0);
        using ((IDisposable)enter.Invoke(null, [view, 2L])!) correct.Invoke(null, [renderer, offset]);
        if (offset.X != 10 || offset.Y != 10 || offset.Z != 10)
            throw new Exception("Mounted actor appeared at the lens instead of the seat.");
        stand.Invoke(controller, null);
        if (wake.Invoke(controller, null) != null || inside.Invoke(null, [entity, close]) is not false)
            throw new Exception("A non-bed mount was treated as a sleeper.");
        RuntimeHelpers.RunClassConstructor(assembly.GetType("VSDirector.Runtime.PlayerControlTickPatch", true)!.TypeHandle);
        Console.WriteLine("PASS bed offset, near clipping, free-camera standing and non-bed mounts");
    }
}
