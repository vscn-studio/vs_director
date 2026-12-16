using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using ImGuiNET;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using VSDirector;
using VSDirector.Data;

internal static partial class DirectorImGuiProbe
{
    private static Vector2 voiceSelectMin, voiceSelectMax, voiceWindowMin, voiceWindowMax;
    private static float voiceScroll;

    private static bool OpenVoiceProbeDialog(object __instance, ref bool __result)
    {
        if (__instance.GetType().Name != "DirectorWorkspaceHud") return true;
        __result = true;
        return false;
    }

    private static void CaptureVoiceSelect(ReadOnlySpan<char> __0)
    {
        if (!__0.SequenceEqual(Lang.Get("vsdirector:voice-open-file-dialog"))) return;
        voiceSelectMin = ImGui.GetItemRectMin();
        voiceSelectMax = ImGui.GetItemRectMax();
        voiceWindowMin = ImGui.GetWindowPos();
        voiceWindowMax = voiceWindowMin + ImGui.GetWindowSize();
        voiceScroll = ImGui.GetScrollMaxY();
    }

    private static void CheckVoiceRecorderWindow(Assembly assembly, ICoreClientAPI api, Harmony harmony)
    {
        Type hudType = assembly.GetType("VSDirector.Gui.DirectorWorkspaceHud", true)!;
        Type recorderType = assembly.GetType("VSDirector.Voice.DirectorMicrophoneRecorder", true)!;
        object hud = RuntimeHelpers.GetUninitializedObject(hudType);
        void Set(string field, object value) => AccessTools.Field(hudType, field).SetValue(hud, value);
        void Call(string method) => AccessTools.Method(hudType, method).Invoke(hud, null);
        var owner = new VSDirectorModSystem();
        using var recorder = (IDisposable)Activator.CreateInstance(recorderType,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [api], null)!;
        AccessTools.Field(typeof(VSDirectorModSystem), "microphoneRecorder").SetValue(owner, recorder);
        Set("owner", owner);
        Set("capi", api);
        Set("voiceAudioDirectory", Path.GetTempPath());
        foreach (string field in new[] { "voiceAudioPath", "voiceFileImportError", "voiceFileBrowserPath", "voiceFileCandidatePath" }) Set(field, "");
        harmony.Patch(AccessTools.Method(typeof(GuiDialog), "IsOpened"), prefix: new HarmonyMethod(typeof(DirectorImGuiProbe), nameof(OpenVoiceProbeDialog)));
        harmony.Patch(AccessTools.Method(typeof(ImGui), "Button", [typeof(ReadOnlySpan<char>), typeof(Vector2)]),
            postfix: new HarmonyMethod(typeof(DirectorImGuiProbe), nameof(CaptureVoiceSelect)));
        var io = ImGui.GetIO();
        void Frame()
        {
            ImGui.NewFrame();
            using ((IDisposable)AccessTools.Method(assembly.GetType("VSDirector.Gui.DirectorImGuiRuntime", true)!, "UseFont").Invoke(null, [false])!)
            {
                ImGui.Begin("voice-probe-host");
                Call("DrawVoiceRecorderWindow");
                ImGui.End();
            }
            ImGui.Render();
        }
        foreach (string language in new[] { "zh-cn", "en" })
        foreach (float scale in new[] { 1f, 1.5f, 2f })
        {
            LoadCreationProbeLanguage(language);
            RuntimeEnv.GUIScale = scale;
            io.DisplaySize = new Vector2(1920, 1080);
            Call("OpenVoiceRecorder");
            for (int frame = 0; frame < 5; frame++) Frame();
            if (voiceSelectMin.X < voiceWindowMin.X || voiceSelectMax.X > voiceWindowMax.X - 1
                || voiceSelectMax.Y > voiceWindowMax.Y || voiceScroll > 1)
                throw new Exception($"Voice selector clipped or window scrolls at {language}/{scale}: {voiceSelectMin}/{voiceSelectMax}, window {voiceWindowMin}/{voiceWindowMax}, scroll {voiceScroll}.");
            var data = ImGui.GetDrawData();
            for (int list = 0; list < data.CmdListsCount; list++)
            for (int index = 0; index < data.CmdLists[list].VtxBuffer.Size; index++)
                if (data.CmdLists[list].VtxBuffer[index].col == 0xD9FFFFFF)
                    throw new Exception("Voice recorder still draws a white veil.");
            io.MousePos = (voiceSelectMin + voiceSelectMax) * .5f;
            Frame(); io.MouseDown[0] = true; Frame(); io.MouseDown[0] = false; Frame();
            if (!(bool)AccessTools.Field(hudType, "voiceFileBrowserOpen").GetValue(hud)!)
                throw new Exception("Voice file selector did not open on click.");
            Set("voiceFileBrowserOpen", false);
            Set("voiceFileBrowserPopupRequested", false);
            ImGui.NewFrame(); ImGui.Begin("voice-probe-host");
            if (ImGui.BeginPopupModal(Lang.Get("vsdirector:voice-file-browser") + "###voice-file-browser"))
            {
                ImGui.CloseCurrentPopup(); ImGui.EndPopup();
            }
            ImGui.End(); ImGui.Render();
            Set("voiceRecorderWindowOpen", false);
            ImGui.NewFrame(); ImGui.Begin("voice-probe-host");
            if (ImGui.BeginPopupModal(Lang.Get("vsdirector:voice-recorder") + "###vsdirector-voice-recorder"))
            {
                ImGui.CloseCurrentPopup(); ImGui.EndPopup();
            }
            ImGui.End(); ImGui.Render();
            Set("voiceFileBrowserOpen", false);
            Console.WriteLine($"PASS voice recorder, unclipped selector, no veil and no scroll at {language}/{scale}.");
        }
        CheckClipGainGesture(assembly, api);
        CheckIdleWaveform(assembly, api, hud);
    }

    private static void CheckIdleWaveform(Assembly assembly, ICoreClientAPI api, object hud)
    {
        Type T(string name) => assembly.GetType("VSDirector.Gui." + name, true)!;
        var track = new DirectorReplayElementTrack { TrackType = DirectorReplayElementTrackType.VoiceAudio, SpeakerId = "mic" };
        var timeline = new DirectorReplayViewportTimeline { Tracks = [track] };
        AccessTools.Field(hud.GetType(), "waveformFrames").SetValue(hud,
            new DirectorReplayVoiceFrame[] { new() { SpeakerId = "mic", Volume = 1, Pcm16 = [0, 64, 0, 64] } });
        using var workspace = (IDisposable)Activator.CreateInstance(T("DirectorImGuiWorkspace"), api)!;
        Action<MouseEvent> mouse = _ => { };
        Action noop = () => { };
        using var view = (IDisposable)Activator.CreateInstance(T("DirectorTimelineWindow"), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [api, mouse, mouse, mouse, (Action<int, int, float, bool>)((_, _, _, _) => { }),
                (Action<KeyEvent>)(_ => { }), noop, noop, workspace], null)!;
        var poll = AccessTools.Method(hud.GetType(), "PollWaveforms");
        AccessTools.Property(view.GetType(), "BeforeDraw").SetValue(view, (Action)(() => poll.Invoke(hud, null)));
        AccessTools.Method(view.GetType(), "OpenTimeline").Invoke(view, null);
        AccessTools.Method(hud.GetType(), "RequestWaveforms").Invoke(hud, [timeline, timeline.Tracks, 0d, 1d, 200d]);
        ((Task)AccessTools.Field(hud.GetType(), "waveformJob").GetValue(hud)!).GetAwaiter().GetResult();
        ImGui.NewFrame();
        AccessTools.Method(view.GetType(), "DrawDocked").Invoke(view, null);
        ImGui.Render();
        var result = (Dictionary<string, float[]>?)AccessTools.Field(hud.GetType(), "waveforms").GetValue(hud);
        if (result == null || result["mic"].Max() <= 0 || !(bool)AccessTools.Field(hud.GetType(), "imGuiTimelineDirty").GetValue(hud)!)
            throw new Exception("Idle timeline failed to publish the finished waveform.");
        Console.WriteLine("PASS idle timeline publishes waveform and requests redraw without pointer input.");
    }

    private static void CheckClipGainGesture(Assembly assembly, ICoreClientAPI api)
    {
        Type T(string name) => assembly.GetType("VSDirector.Gui." + name, true)!;
        using var workspace = (IDisposable)Activator.CreateInstance(T("DirectorImGuiWorkspace"), api)!;
        Action<MouseEvent> mouse = _ => { };
        Action noop = () => { };
        using var view = (IDisposable)Activator.CreateInstance(T("DirectorTimelineWindow"), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [api, mouse, mouse, mouse, (Action<int, int, float, bool>)((_, _, _, _) => { }),
                (Action<KeyEvent>)(_ => { }), noop, noop, workspace], null)!;
        void Call(string name, params object[] args) => AccessTools.Method(view.GetType(), name).Invoke(view, args);
        RuntimeEnv.GUIScale = 1;
        var io = ImGui.GetIO();
        var gains = new List<double>();
        var moves = new List<double>();
        Guid source = Guid.NewGuid(), target = Guid.NewGuid(), clip = Guid.NewGuid();
        Guid lastTrack = Guid.Empty;
        var interval = assembly.GetType("VSDirector.Data.DirectorAudioClipPlacement+Interval", true)!;
        var occupied = Array.CreateInstance(interval, 1);
        occupied.SetValue(Activator.CreateInstance(interval, Guid.NewGuid(), 1d, 3d), 0);
        Call("Begin", 0d, 0d, 480d, 160d);
        Call("AudioLaneBounds", source, 20d, 20d, 400d, 60d, Array.CreateInstance(interval, 0), 10d);
        Call("AudioLaneBounds", target, 20d, 80d, 400d, 60d, occupied, 10d);
        Call("AudioGainLine", "gain", 0d, (Action<double>)gains.Add, 20d, 20d, 200d, 60d);
        Call("AudioTrimClip", clip, source, 0d, 2d, 0d, 0d, 100d, 20d, 20d, 200d, 60d,
            (Action<Guid,double,double,double>)((track, start, _, _) => { lastTrack = track; moves.Add(start); }), noop, false);
        Vector2 origin = default;
        void Frame(int x, int y, bool held)
        {
            io.MousePos = origin + new Vector2(x, y);
            io.MouseDown[0] = held;
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(new(10, 10)); ImGui.SetNextWindowSize(new(520, 200));
            ImGui.Begin("gain-gesture-probe", ImGuiWindowFlags.NoDecoration);
            origin = ImGui.GetCursorScreenPos();
            Call("DrawSurface");
            ImGui.End(); ImGui.Render();
        }
        Frame(80, 65, false); Frame(80, 65, false); Frame(80, 65, true);
        Frame(100, 50, true); Frame(120, 40, true); Frame(120, 40, false);
        if (gains.Count != 0 || moves.Count != 1 || moves[0] <= 0)
            throw new Exception("Dragging a clip across its gain line changed the wrong control.");
        Frame(80, 50, false); Frame(80, 50, true); Frame(92, 50, true); Frame(92, 50, false);
        if (gains.Count != 0) throw new Exception("Horizontal movement on the gain line committed an edit.");
        Frame(80, 50, false); Frame(80, 50, true); Frame(80, 35, true); Frame(80, 35, false);
        if (gains.Count != 1 || Math.Abs(gains[0] - 3.01) > .02 || moves.Count != 1)
            throw new Exception("Vertical drag on an armed gain line must commit one clip gain.");
        Frame(80, 65, false); Frame(80, 65, true); Frame(160, 110, true); Frame(160, 110, false);
        if (moves.Count != 2 || lastTrack != target || moves[1] != 3 || gains.Count != 1)
            throw new Exception("Cross-track drop failed to snap past the occupied interval.");
        Frame(80, 65, false); Frame(80, 65, true); Frame(160, 150, true); Frame(160, 150, false);
        if (moves.Count != 2) throw new Exception("Dropping outside audio tracks committed a move.");
        Console.WriteLine("PASS clip move, cross-track snapping, canceled drop and independent gain adjustment.");
    }
}
