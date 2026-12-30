using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TethysServerPatches.Utils;
using Vintagestory.API.Common;

namespace TethysServerPatches.Patches;

// Stored items (player inventories, chests, dropped items) all resolve their block through this
// method when they are loaded, so this is where leftover ChandelierCraft 2.x items are converted.
// Placed blocks are handled by ChandelierCraftMigrationUtil.ConvertColumn.
[HarmonyPatch]
[HarmonyPatchCategory("chandeliercraftmigration")]
class ItemStack_ResolveBlockOrItem_ChandelierCraftMigration
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        var method = AccessTools.Method(typeof(ItemStack), nameof(ItemStack.ResolveBlockOrItem), [typeof(IWorldAccessor)]);
        if (method == null)
        {
            TethysServerPatchesCore.Logger.Error(
                "[chandeliercraftmigration] Could not find ItemStack.ResolveBlockOrItem — stored items will not be converted");
            yield break;
        }
        yield return method;
    }

    static void Postfix(ItemStack __instance, IWorldAccessor resolver, bool __result)
    {
        if (!__result || __instance.Class != EnumItemClass.Block || __instance.Block?.IsMissing != true) return;
        if (resolver.Side != EnumAppSide.Server) return;
        ChandelierCraftMigrationUtil.ConvertStack(__instance);
    }
}
