using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace TethysServerPatches.Patches;

// Improved Metallurgy 1.2.0+ has a single switch, EnableExtraMetals, for both cast iron and
// stainless steel. This keeps cast iron but turns stainless steel off again.
//
// GetDisabledMetals() is the one list the mod uses to hide items, disable smithing recipes and
// remove alloy recipes, so adding a metal here disables it exactly the way the mod itself would.
// It is read in AssetsFinalize, on the server only; clients receive the resulting items and recipes.
[HarmonyPatch]
[HarmonyPatchCategory("improvedmetallurgystainlesssteel")]
class ImprovedMetallurgyModSystem_GetDisabledMetals_StainlessSteel
{
    private const string StainlessSteel = "stainlesssteel";

    static IEnumerable<MethodBase> TargetMethods()
    {
        var type = AccessTools.TypeByName("ImprovedMetallurgy.ImprovedMetallurgyModSystem");
        var method = type == null ? null : AccessTools.Method(type, "GetDisabledMetals");
        if (method == null)
        {
            TethysServerPatchesCore.Logger.Error(
                "[improvedmetallurgystainlesssteel] Could not find ImprovedMetallurgyModSystem.GetDisabledMetals — stainless steel stays enabled");
            yield break;
        }
        yield return method;
    }

    static void Postfix(List<string> __result)
    {
        if (TethysServerPatchesCore.Configuration?.ImprovedMetallurgyPatches.DisableStainlessSteel == false) return;
        if (!__result.Contains(StainlessSteel)) __result.Add(StainlessSteel);
    }
}
