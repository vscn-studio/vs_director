using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector;
using VSDirector.Data;
using VSDirector.Networking;
using VSDirector.Rendering;

internal static class DirectorObsPreviewChecks
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void Run()
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var address = $"127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://" + address);
        listener.Start();
        var commands = new ConcurrentQueue<string>();
        var tasks = new BlockingCollection<Action>();
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        game.MainCamera = (PlayerCamera)RuntimeHelpers.GetUninitializedObject(typeof(PlayerCamera));
        game.MainCamera.CameraEyePos = new Vec3d(1, 2, 3);
        game.player = (ClientPlayer)RuntimeHelpers.GetUninitializedObject(typeof(ClientPlayer));
        var data = (ClientWorldPlayerData)RuntimeHelpers.GetUninitializedObject(typeof(ClientWorldPlayerData));
        AccessTools.Field(typeof(ClientWorldPlayerData), "entityplayer").SetValue(data, new EntityPlayer());
        AccessTools.Field(typeof(ClientPlayer), "worlddata").SetValue(game.player, data);
        AccessTools.Field(typeof(ClientPlayer), "game").SetValue(game.player, game);
        var events = ProbeDispatchProxy.Create<IClientEventAPI>((m, a) =>
        {
            if (m.Name == "EnqueueMainThreadTask") tasks.Add((Action)a![0]!);
            return ProbeDispatchProxy.DefaultValue(m.ReturnType);
        });
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) => m.Name switch
        {
            "get_World" => game, "get_Event" => events, _ => ProbeDispatchProxy.DefaultValue(m.ReturnType)
        });
        Lang.ChangeLanguage("en");
        Lang.AvailableLanguages.TryAdd("en", ProbeDispatchProxy.Create<ITranslationService>((m, a) =>
            m.Name == "Get" ? a![0] : ProbeDispatchProxy.DefaultValue(m.ReturnType)));
        var owner = new VSDirectorModSystem();
        var type = owner.GetType();
        object? Call(string method, params object?[] args) => AccessTools.Method(type, method).Invoke(owner, args);
        string Label() => (string)AccessTools.Property(type, "OffscreenActionLabel").GetValue(owner)!;
        void Set(string name, object value) => AccessTools.Field(type, name).SetValue(owner, value);
        void Pump()
        {
            if (!tasks.TryTake(out var action, 8000)) throw new TimeoutException("OBS did not respond");
            action();
        }
        var config = new DirectorConfig { ObsWebSocketUrl = "ws://" + address, OffscreenWidth = 32,
            OffscreenHeight = 32, OffscreenCaptureDirectorAudio = false, OffscreenCaptureVoiceModAudio = false };
        Set("config", config);
        Set("capi", api);
        Set("library", new CameraLibrary());
        var permissions = RuntimeHelpers.GetUninitializedObject(AccessTools.Field(type, "permissionClient").FieldType);
        AccessTools.Property(permissions.GetType(), "Permissions").SetValue(permissions, DirectorPermission.OffscreenCurrentView);
        Set("permissionClient", permissions);
        var controller = RuntimeHelpers.GetUninitializedObject(AccessTools.Field(type, "controller").FieldType);
        AccessTools.Field(controller.GetType(), "game").SetValue(controller, game);
        AccessTools.Field(controller.GetType(), "capi").SetValue(controller, api);
        Set("controller", controller);
        using var renderer = new DirectorOffscreenMultiViewRenderer(api);
        Set("offscreenRenderer", renderer);
        foreach (bool record in new[] { false, true })
        {
            var server = Serve(listener, commands);
            if (Label() != "escape-offscreen-render" || Call("TryStartEscapeMenuLiveOffscreenRecording", "", null, null) is not true)
                throw new Exception("Cannot prepare current view");
            var session = AccessTools.Field(type, "liveOffscreenSession").GetValue(owner)!;
            using var map = MemoryMappedFile.OpenExisting("Local\\VSDirector.Live");
            using var view = map.CreateViewAccessor();
            view.Write(72, Environment.TickCount64);
            var sink = (IDirectorOffscreenFrameSink)AccessTools.Field(session.GetType(), "obsSink").GetValue(session)!;
            var id = (Guid)AccessTools.Field(session.GetType(), "viewId").GetValue(session)!;
            sink.OnFrame(new(id, "preview", 1, 0, 32, 32, 0, 0, 0, 0));
            GL.Finish();
            AccessTools.Method(sink.GetType(), "PrepareLiveFrame").Invoke(sink, [false]);
            Pump();
            double Time() => (double)AccessTools.Method(session.GetType(), "SourceTime").Invoke(session, [10d])!;
            double Move(double x)
            {
                game.MainCamera.CameraEyePos.X = x;
                AccessTools.Method(session.GetType(), "BeforeOffscreenRender").Invoke(session, null);
                return ((DirectorOffscreenCameraPose)AccessTools.Property(session.GetType(), "CurrentPose").GetValue(session)!).X;
            }
            if (Label() != "escape-start-offscreen-recording" || view.ReadInt32(44) != 1 || view.ReadInt64(48) != 1
                || Time() != 0 || Move(4) != 4 || Move(7) != 7 || commands.Count != 2)
                throw new Exception("Preview must deliver video, follow the camera and wait for explicit recording");
            var views = (List<DirectorOffscreenViewRequest>)AccessTools.Field(renderer.GetType(), "views").GetValue(renderer)!;
            var due = AccessTools.Method(session.GetType(), "ShouldRenderView")
                .CreateDelegate<System.Func<DirectorOffscreenMultiViewRenderer, DirectorOffscreenViewRequest, bool>>(session);
            bool Draw(long ms) => due(renderer, new DirectorOffscreenViewRequest { ViewId = id, CaptureClockMilliseconds = ms });
            if (views.Single().RenderLocalPlayer || !Draw(0) || Draw(17) || !Draw(34))
                throw new Exception("First-person framing must hide the actor and limit preview to 30 fps.");
            if (record)
            {
                Call("StartPreparedLiveOffscreenRecording");
                Pump();
                if (Label() != "escape-stop-offscreen-recording" || view.ReadInt32(44) != 2 || Time() <= 0 || Move(9) != 7)
                    throw new Exception("OBS recording did not lock the preview angle or start the path clock");
                if (!Draw(35) || !Draw(52) || !views.Single().RenderLocalPlayer)
                    throw new Exception("Recording must resume 60 fps and include the distant actor.");
                game.EntityPlayer.Pos.SetPos(7, .4, 3);
                Move(12);
                if (views.Single().RenderLocalPlayer) throw new Exception("Locked lens clipped inside the player.");
                game.EntityPlayer.Controls.FloorSitting = true;
                game.EntityPlayer.Pos.SetPos(7, 1.2, 3);
                Move(13);
                if (views.Single().RenderLocalPlayer) throw new Exception("Seated player blocked the lens.");
                game.EntityPlayer.Controls.FloorSitting = false;
                game.EntityPlayer.Pos.SetPos(10, .4, 3);
                Move(15);
                if (!views.Single().RenderLocalPlayer) throw new Exception("Actor did not return after walking away.");
            }
            Call("TryStopLiveOffscreenRecording", new object?[] { null });
            if (record) Pump();
            server.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            var expected = record ? "GetInputKindList GetInputList GetInputList StartRecord StopRecord" : "GetInputKindList GetInputList";
            if (string.Join(" ", commands) != expected || view.ReadInt32(44) != 0)
                throw new Exception("Unexpected OBS commands: " + string.Join(" ", commands));
            commands.Clear();
        }
        config.LiveOffscreenBackend = DirectorLiveOffscreenBackend.Ffmpeg;
        if (Label() != "escape-start-offscreen-recording") throw new Exception("FFmpeg must start directly");
        Console.WriteLine("PASS OBS preview, camera lock, path clock, cancellation and explicit recording over WebSocket");
    }

    private static async Task Serve(HttpListener listener, ConcurrentQueue<string> commands)
    {
        var context = await listener.GetContextAsync();
        using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
        Task Send(object value) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value)),
            WebSocketMessageType.Text, true, CancellationToken.None);
        await Send(new { op = 0, d = new { rpcVersion = 1 } });
        var buffer = new byte[4096];
        while (true)
        {
            var response = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
            if (response.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                return;
            }
            using var json = JsonDocument.Parse(buffer.AsMemory(0, response.Count));
            if (json.RootElement.GetProperty("op").GetInt32() == 1)
            {
                await Send(new { op = 2 });
                continue;
            }
            var data = json.RootElement.GetProperty("d");
            string requestType = data.GetProperty("requestType").GetString()!;
            commands.Enqueue(requestType);
            const string kind = "vsdirector_offscreen_source";
            await Send(new { op = 7, d = new { requestId = data.GetProperty("requestId"),
                requestStatus = new { result = true }, responseData = new { inputKinds = new[] { kind },
                    inputs = new[] { new { inputKind = kind, inputName = "Director" } } } } });
        }
    }
}
