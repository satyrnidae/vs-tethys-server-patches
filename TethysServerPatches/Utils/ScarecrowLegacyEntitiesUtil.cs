using HarmonyLib;
using Vintagestory.API.Common;

namespace TethysServerPatches.Utils;

// Scarecrow 1.10 merged its three entity classes into EntityScarecrow and stopped registering the
// old names. Entities are saved under their class name, so the game discards every scarecrow and
// straw dummy placed with an older version when its chunk loads. The entity codes are unchanged,
// so loading them as the new class is enough.
internal static class ScarecrowLegacyEntitiesUtil
{
    private const string CurrentName = "EntityScarecrow";

    private static readonly string[] LegacyNames =
        ["EntityLittleScareCrow", "EntityScareCrow", "EntitySC_StrawDummy"];

    internal static void Register(ICoreAPI api)
    {
        var type = AccessTools.TypeByName("Scarecrow." + CurrentName);
        if (type == null) return; // older than 1.10, which still registers the old names

        foreach (var name in LegacyNames)
        {
            // Leave the name alone if Scarecrow brings the class back
            if (AccessTools.TypeByName("Scarecrow." + name) == null) api.RegisterEntity(name, type);
        }

        // The last name registered for a type is the one it is saved and sent to clients under
        api.RegisterEntity(CurrentName, type);
        TethysServerPatchesCore.Logger.Notification("Registered the old Scarecrow entity names");
    }
}
