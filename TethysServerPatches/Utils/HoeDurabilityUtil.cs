using System;
using System.Collections.Generic;
using Vintagestory.API.Common;

namespace TethysServerPatches.Utils;

// Scales the durability of every hoe. Several mods add their own hoe materials, so this changes the
// loaded items instead of patching each value. Toolsmith derives the head, handle, binding and
// sharpness of a hoe from this value when it is assembled, so those scale with it.
internal static class HoeDurabilityUtil
{
    /// <returns>The number of hoes changed</returns>
    internal static int Apply(IEnumerable<Item> items, float multiplier)
    {
        if (!(multiplier > 0) || multiplier == 1) return 0;

        var changed = 0;
        foreach (var item in items)
        {
            if (item is not { Tool: EnumTool.Hoe, Durability: > 0 }) continue;

            item.Durability = Math.Max(1, (int)Math.Round(item.Durability * multiplier));
            changed++;
        }
        return changed;
    }
}
