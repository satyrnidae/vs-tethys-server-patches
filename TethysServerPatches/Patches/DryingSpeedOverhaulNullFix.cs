using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace TethysServerPatches.Patches;

// Fixes Drying Speed Overhaul 1.1.4 throwing when a block entity is removed before it has loaded.
//
// Its BlockEntity.OnBlockRemoved prefix reads __instance.Api.World, but Api is null until the block
// entity is initialized. A falling block that loads with its chunk removes the block in its place
// before that, so the game discarded the falling block. Seen with Leaf Litter's fruit litter.
// Heat sources are only cached once initialized, so there is nothing to evict in that case.
[HarmonyPatch]
[HarmonyPatchCategory("dryingspeedoverhaulnullfix")]
class HeatSourceCacheEvictPatch_Prefix_NullFix
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        var type = AccessTools.TypeByName("DryingSpeedOverhaul.HeatSourceCacheEvictPatch");
        var method = type == null ? null : AccessTools.Method(type, "Prefix", [typeof(BlockEntity)]);
        if (method == null)
        {
            TethysServerPatchesCore.Logger.Error(
                "[dryingspeedoverhaulnullfix] Could not find HeatSourceCacheEvictPatch.Prefix — null fix not applied");
            yield break;
        }
        yield return method;
    }

    // The target is static and names its own parameter __instance, which Harmony reserves, so take
    // the block entity by position.
    static bool Prefix(BlockEntity __0) => __0.Api != null && __0.Pos != null;
}
