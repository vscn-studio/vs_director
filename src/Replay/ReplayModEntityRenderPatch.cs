using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace VSDirector.Replay;

internal static class ReplayModEntityRenderPatch
{
    private static readonly ConditionalWeakTable<object, Entity> BillpostOwners = new();

    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        try
        {
            if (AccessTools.TypeByName("billposting.EntityBillpost") is { } billpost)
            {
                var initialize = AccessTools.DeclaredMethod(billpost, nameof(Entity.Initialize),
                    [typeof(EntityProperties), typeof(ICoreAPI), typeof(long)]);
                var renderer = AccessTools.Field(billpost, "billpostRenderer")?.FieldType;
                var render = renderer is null ? null : AccessTools.DeclaredMethod(renderer, "OnRenderFrame",
                    [typeof(float), typeof(EnumRenderStage)]);
                if (initialize is not null && render is not null)
                {
                    harmony.Patch(initialize, postfix: new HarmonyMethod(typeof(ReplayModEntityRenderPatch), nameof(RegisterBillpost)));
                    harmony.Patch(render, prefix: new HarmonyMethod(typeof(ReplayModEntityRenderPatch), nameof(RenderBillpostText)));
                }
            }
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: Billposting replay text hook failed: {0}", exception.Message);
        }

        try
        {
            if (AccessTools.TypeByName("ChineseFarming.EntityCarrier") is { } carrier
                && AccessTools.DeclaredPropertyGetter(carrier, "DisplayPos") is { } display
                && display.ReturnType == typeof(EntityPos))
                harmony.Patch(display, prefix: new HarmonyMethod(typeof(ReplayModEntityRenderPatch), nameof(CarrierPosition)));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: Chinese Farming replay position hook failed: {0}", exception.Message);
        }
    }

    // Billposting registers the lettering separately from the paper's shape.
    // Both must observe the same live-world suppression and recorded lifetime.
    private static void RegisterBillpost(Entity __instance, object? ___billpostRenderer)
    {
        if (___billpostRenderer is not null) BillpostOwners.AddOrUpdate(___billpostRenderer, __instance);
    }

    private static bool RenderBillpostText(object __instance)
        => DirectorReplayRuntime.Manager is not { IsPlaying: true } manager
            || !BillpostOwners.TryGetValue(__instance, out var owner)
            || (!manager.IsLiveEntitySuppressed(owner) && manager.ShouldRenderReplayEntity(owner.EntityId));

    // The operator ID in the snapshot points to the live player. Resolving
    // it during playback makes the cart follow that player instead of its track.
    private static bool CarrierPosition(Entity __instance, ref EntityPos __result)
    {
        if (DirectorReplayRuntime.Manager?.IsReplayThirdPerson(__instance.EntityId) != true) return true;
        __result = __instance.Pos;
        return false;
    }
}
