using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using VSDirector;
using VSDirector.Data;

internal static class DirectorReplayFidelityChecks
{
    private static Type Replay(string name) =>
        typeof(VSDirectorModSystem).Assembly.GetType("VSDirector.Replay." + name, true)!;

    private static readonly List<string> Calls = [];
    private static bool KnownBlock(ref bool __result) { __result = true; return false; }
    private static bool Promote() { Calls.Add("priority"); return false; }
    private static bool Ordered(bool advanceRevision)
    {
        Calls.Add(advanceRevision ? "revision" : "refresh");
        return false;
    }

    private static void UnsupportedOverride() { }
    private static void MissingArgument(int incompatibleParameter) { }
    private static void SupportedOverride() { }
    private static void ValidPrefix() { }

    private static void CheckHookFailure(Harmony harmony, ILogger logger)
    {
        var targets = new HashSet<MethodBase>();
        var install = AccessTools.Method(Replay("ReplayBlockEntityStateCapturePatch"), "TryInstall");
        MethodInfo Method(string name) => AccessTools.Method(typeof(DirectorReplayFidelityChecks), name);
        void Hook(string target, string prefix) => install.Invoke(null,
            [harmony, Method(target), targets, logger, new HarmonyMethod(Method(prefix)), null, null]);
        Hook(nameof(UnsupportedOverride), nameof(MissingArgument));
        Hook(nameof(SupportedOverride), nameof(ValidPrefix));
        if (!targets.SetEquals([Method(nameof(SupportedOverride))]))
            throw new Exception("A failed state hook prevented the next hook from installing");
        Console.WriteLine("PASS isolated Harmony failure and subsequent state hook installation");
    }

    internal static void Run(string? path)
    {
        var source = path is null ? null : DirectorReplayPages.TryOpen(path)
            ?? throw new Exception("Expected a paged replay");
        var harvests = new List<DirectorReplayBlockEvent>();
        if (source is null)
        {
            for (int i = 1; i <= 5; i++)
                harvests.Add(new() { X = 45, Y = i, Z = 55, SolidBlockId = 123, TimeSeconds = i * 1.7 });
        }
        else
        {
            int doors = 0;
            foreach (var e in source.BlockEvents)
            {
                if (e.BlockEntityClass is not ("Transient" or "Generic") || e.BlockEntityData.Length == 0) continue;
                var tree = DirectorGameCompatibilityChecks.ReadTree(e.BlockEntityData);
                string code = tree.GetString("blockCode", "") ?? "";
                if (code.Contains("resinharvested")) harvests.Add(e);
                if (!code.Contains("trapdoor-")) continue;
                CheckDoor(e, tree.GetBool("opened"));
                doors++;
            }
            if (doors == 0) throw new Exception("Fixture has no trapdoor transitions");
            Console.WriteLine($"PASS {doors} recorded trapdoor states and animated renderer handoffs");
        }

        var events = harvests.DistinctBy(e => (e.X, e.Y, e.Z, e.Dimension)).ToArray();
        if (events.Length < 2) throw new Exception("Expected consecutive harvests");
        var harmony = new Harmony("vsdirector.probe.fidelity");
        var logger = ProbeDispatchProxy.Create<ILogger>((m, _) => ProbeDispatchProxy.DefaultValue(m.ReturnType));
        try
        {
            CheckHookFailure(harmony, logger);
            var revision = Replay("ReplayChunkTessellationRevisionPatch");
            if (AccessTools.Method(revision, "TryPatch").Invoke(null, [harmony, logger]) is not true)
                throw new Exception("Mesh revision protection unavailable");
            var chunks = Replay("ReplayRemoteChunkPriorityPatch");
            var playback = Replay("DirectorReplayWorldPlayback");
            void Patch(Type type, string method, string prefix) => harmony.Patch(AccessTools.Method(type, method),
                prefix: new HarmonyMethod(typeof(DirectorReplayFidelityChecks), prefix));
            Patch(playback, "ValidBlockId", nameof(KnownBlock));
            Patch(chunks, "PrioritizeExistingChunk", nameof(Promote));
            Patch(chunks, "RetessellateExistingChunkInOrder", nameof(Ordered));
            CheckHarvests(playback, events);
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    private static void CheckDoor(DirectorReplayBlockEvent e, bool opened)
    {
        var serialization = Replay("DirectorReplaySerialization");
        var door = new BlockEntityGeneric { Pos = new BlockPos(e.X, e.Y, e.Z, e.Dimension) };
        var animation = (BlockEntityAnimationUtil)RuntimeHelpers.GetUninitializedObject(typeof(BlockEntityAnimationUtil));
        animation.activeAnimationsByAnimCode = new();
        if (!opened) animation.activeAnimationsByAnimCode["opened"] = new() { Code = "opened", Animation = "opened" };
        door.Behaviors = [new BEBehaviorAnimatable(door) { animUtil = animation }];
        AccessTools.Method(serialization, "ApplyAnimations").Invoke(null,
            [door, DirectorGameCompatibilityChecks.ReadTree(e.BlockEntityData)]);
        animation.renderer = (AnimatableRenderer)RuntimeHelpers.GetUninitializedObject(typeof(AnimatableRenderer));
        var handoff = AccessTools.Method(serialization, "CreateActiveAnimationRetessellationCallback")
            .Invoke(null, [door]) as Action;
        handoff?.Invoke();
        if (opened != animation.activeAnimationsByAnimCode.ContainsKey("opened")
            || opened != animation.renderer.ShouldRender)
            throw new Exception($"Trapdoor lost its renderer at {e.TimeSeconds}");
    }

    private static void CheckHarvests(Type type, DirectorReplayBlockEvent[] events)
    {
        // Retain original positions, block IDs and times. Stub game storage and
        // inspect the exact order of commits and mesh submissions without a GPU.
        var document = new DirectorReplayDocument { DurationSeconds = events.Last().TimeSeconds + 1 };
        foreach (var e in events)
        {
            var change = e.DeepClone();
            change.BlockEntityCaptured = false;
            document.BlockEvents.Add(change);
        }
        var bulk = ProbeDispatchProxy.Create<IBulkBlockAccessor>((m, args) =>
        {
            if (m.Name == "GetBlock") return new Block { BlockId = 0 };
            if (m.Name == "SetBlock") Calls.Add($"set {args![0]}");
            if (m.Name == "Commit") Calls.Add("commit");
            return ProbeDispatchProxy.DefaultValue(m.ReturnType);
        });
        var world = ProbeDispatchProxy.Create<IClientWorldAccessor>((m, _) =>
            m.Name is "get_BlockAccessor" or "GetBlockAccessorBulkUpdate" ? bulk : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) =>
            m.Name == "get_World" ? world : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        var player = Activator.CreateInstance(type, api, game, document, (Action<bool>)(_ => {}), (Func<bool>)(() => false))!;
        AccessTools.Field(type, "started").SetValue(player, true);
        void Call(string name, params object[] args) => AccessTools.Method(type, name).Invoke(player, args);
        void Step(double t)
        {
            Call("ApplyAt", t, false);
            for (int i = 0; i < 10 && (bool)AccessTools.Property(type, "IsBusy").GetValue(player)!; i++)
                Call("Advance", 32768);
        }
        foreach (var e in events)
        {
            Calls.Clear();
            Step(e.TimeSeconds - .001);
            if (Calls.Count != 0) throw new Exception("Early harvest");
            Step(e.TimeSeconds);
            var pos = new BlockPos(e.X, e.Y, e.Z, e.Dimension);
            Call("QueueChunkRedraw", pos, false, false);
            Step(e.TimeSeconds);
            if (!Calls.SequenceEqual([$"set {e.SolidBlockId}", "commit", "priority", "refresh"]))
                throw new Exception($"Unexpected redraw at {e.TimeSeconds}: {string.Join(", ", Calls)}");
        }
        Console.WriteLine("PASS independent harvest commits and timer refreshes at " +
            string.Join(", ", events.Select(e => e.TimeSeconds.ToString("F3"))));
    }
}
