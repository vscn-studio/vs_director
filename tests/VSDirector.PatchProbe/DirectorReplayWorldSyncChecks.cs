using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using VSDirector;
using VSDirector.Data;

internal static class DirectorReplayWorldSyncChecks
{
    private const int ChunkBlockCount = 32 * 32 * 32;
    private const int ComparisonBatchSize = 128;

    private static IWorldChunk? chunk;
    private static int allowedBudgetChecks;
    private static int budgetChecks;

    private static bool GetChunk(int chunkX, int chunkY, int chunkZ, ref IWorldChunk? __result)
    {
        __result = chunk;
        return false;
    }

    private static bool OverrideBaselineBudget(ref bool __result)
    {
        budgetChecks++;
        __result = budgetChecks <= allowedBudgetChecks;
        return false;
    }

    internal static void Run()
    {
        const string harmonyId = "vsdirector.probe.replay-world-sync";
        Harmony harmony = new(harmonyId);
        Type playbackType = typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Replay.DirectorReplayWorldPlayback", true)!;
        MethodInfo getChunk = AccessTools.Method(typeof(ClientWorldMap), "GetChunk",
            [typeof(int), typeof(int), typeof(int)]);
        MethodInfo hasBaselineTime = AccessTools.Method(playbackType, "HasBaselineTime");
        harmony.Patch(getChunk,
            prefix: new HarmonyMethod(typeof(DirectorReplayWorldSyncChecks), nameof(GetChunk)));
        harmony.Patch(hasBaselineTime,
            prefix: new HarmonyMethod(typeof(DirectorReplayWorldSyncChecks), nameof(OverrideBaselineBudget)));

        try
        {
            int[] currentSolid = new int[ChunkBlockCount];
            int[] currentFluid = new int[ChunkBlockCount];
            int[] historicalSolid = new int[ChunkBlockCount];
            int[] historicalFluid = new int[ChunkBlockCount];
            int[] solidReads = new int[ChunkBlockCount];
            int[] fluidReads = new int[ChunkBlockCount];
            int[] lockCounts = new int[2];

            // Mix solid and fluid changes around both sides of comparison batch boundaries.
            int[] solidChanges = [3, 129, 4095, 32767];
            int[] fluidChanges = [0, 127, 128, 256, 8192, 32766];
            foreach (int index in solidChanges) currentSolid[index] = 5;
            foreach (int index in fluidChanges) currentFluid[index] = 7;

            IChunkBlocks blocks = ProbeDispatchProxy.Create<IChunkBlocks>((method, args) => method.Name switch
            {
                "TakeBulkReadLock" => CountReadLock(lockCounts, 0),
                "ReleaseBulkReadLock" => CountReadLock(lockCounts, 1),
                "GetBlockIdUnsafe" => Read(currentSolid, solidReads, (int)args![0]!),
                "GetFluid" => Read(currentFluid, fluidReads, (int)args![0]!),
                _ => ProbeDispatchProxy.DefaultValue(method.ReturnType)
            });
            chunk = ProbeDispatchProxy.Create<IWorldChunk>((method, _) => method.Name switch
            {
                "get_Data" => blocks,
                "Unpack_ReadOnly" => true,
                _ => ProbeDispatchProxy.DefaultValue(method.ReturnType)
            });

            var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
            var worldMap = (ClientWorldMap)RuntimeHelpers.GetUninitializedObject(typeof(ClientWorldMap));
            AccessTools.Field(typeof(ClientMain), "WorldMap").SetValue(game, worldMap);
            var document = new DirectorReplayDocument
            {
                WorldSnapshot = new DirectorReplayWorldSnapshot()
            };
            var playback = Activator.CreateInstance(playbackType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [null, game, document, (Action<bool>)(_ => { }), (Func<bool>)(() => false)],
                culture: null)!;
            MethodInfo compare = AccessTools.Method(playbackType, "AdvanceChangedBlockComparison");

            // Allow the entry check and one 128-index batch check. The next batch boundary stops work.
            allowedBudgetChecks = 2;
            budgetChecks = 0;
            var changed = new List<int>();
            int comparisonIndex = 0;
            // Reflection copies ref/out arguments back into the argument array.
            object?[] pendingArgs =
            [new DirectorReplayChunkSnapshot(), historicalSolid, historicalFluid, changed,
                comparisonIndex, int.MaxValue, Stopwatch.StartNew()];
            object pending = compare.Invoke(playback, pendingArgs)!;
            comparisonIndex = (int)pendingArgs[4]!;
            if (pending.ToString() != "Pending" || comparisonIndex != ComparisonBatchSize * 2
                || budgetChecks != 3)
            {
                throw new InvalidOperationException(
                    $"Comparison did not stop at the expected batch boundary. state={pending}, index={comparisonIndex}, checks={budgetChecks}.");
            }

            // Resume with an ample budget and verify each index is visited exactly once overall.
            allowedBudgetChecks = int.MaxValue;
            budgetChecks = 0;
            object?[] resumeArgs =
            [new DirectorReplayChunkSnapshot(), historicalSolid, historicalFluid, changed,
                comparisonIndex, int.MaxValue, Stopwatch.StartNew()];
            object complete = compare.Invoke(playback, resumeArgs)!;
            comparisonIndex = (int)resumeArgs[4]!;
            int[] expectedChanges = solidChanges.Concat(fluidChanges).Distinct().Order().ToArray();
            if (complete.ToString() != "Complete" || comparisonIndex != ChunkBlockCount
                || !changed.SequenceEqual(expectedChanges))
            {
                throw new InvalidOperationException("Resumed comparison missed, duplicated, or reordered changed block indices.");
            }

            for (int index = 0; index < ChunkBlockCount; index++)
            {
                if (solidReads[index] != 1)
                {
                    throw new InvalidOperationException($"Solid index {index} was read {solidReads[index]} times.");
                }

                int expectedFluidReads = Array.IndexOf(solidChanges, index) >= 0 ? 0 : 1;
                if (fluidReads[index] != expectedFluidReads)
                {
                    throw new InvalidOperationException($"Fluid index {index} was read {fluidReads[index]} times, expected {expectedFluidReads}.");
                }
            }

            if (lockCounts[0] != 2 || lockCounts[1] != 2)
            {
                throw new InvalidOperationException("A budget boundary failed to release the chunk read lock.");
            }

            Console.WriteLine(
                $"PASS replay world comparison checks its time budget once per {ComparisonBatchSize} indices, resumes without gaps or duplicates, and releases read locks ({ChunkBlockCount} indices)." );
        }
        finally
        {
            harmony.UnpatchAll(harmonyId);
            chunk = null;
        }
    }

    private static object? Read(int[] values, int[] reads, int index)
    {
        reads[index]++;
        return values[index];
    }

    private static object? CountReadLock(int[] counts, int index)
    {
        counts[index]++;
        return null;
    }
}
