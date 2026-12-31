using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace TethysServerPatches.Patches;

// Fixes Purposeful Storage 2.3.1 failing to load when another mod ships transformations for it.
//
// The game copies <mod>/compatibility/purposefulstorage/... into the purposefulstorage domain, but
// the asset keeps its original Location. LoadTransformations looks each file up again by that
// Location, finds nothing and throws, which also skips the resource bin setup that follows it.
// Snowshoes - FORKED ships such a file. This reads the assets it already has instead.
[HarmonyPatch]
[HarmonyPatchCategory("purposefulstoragecompatfiles")]
class PSDataLoader_LoadTransformations_CompatFiles
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        var type = AccessTools.TypeByName("PurposefulStorage.PSDataLoader");
        var method = type == null ? null : AccessTools.Method(type, "LoadTransformations",
            [typeof(ICoreAPI), typeof(Dictionary<string, Dictionary<string, ModelTransform>>)]);
        if (method == null)
        {
            TethysServerPatchesCore.Logger.Error(
                "[purposefulstoragecompatfiles] Could not find PSDataLoader.LoadTransformations — compatibility file fix not applied");
            yield break;
        }
        yield return method;
    }

    static bool Prefix(ICoreAPI api, Dictionary<string, Dictionary<string, ModelTransform>> transformations)
    {
        foreach (var asset in api.Assets.GetMany("config/transformations", "purposefulstorage"))
        {
            var path = asset.Location.Path;
            if (!path.EndsWith(".json")) continue;

            var loaded = asset.ToObject<Dictionary<string, ModelTransform>>();
            if (loaded == null) continue;

            var start = path.LastIndexOf('/') + 1;
            var name = path[start..^".json".Length];
            if (!transformations.TryGetValue(name, out var existing))
            {
                transformations[name] = loaded;
                continue;
            }
            foreach (var (code, transform) in loaded) existing[code] = transform;
        }
        return false;
    }
}
