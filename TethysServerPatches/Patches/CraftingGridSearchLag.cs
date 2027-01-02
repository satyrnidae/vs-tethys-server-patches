using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;

namespace TethysServerPatches.Patches;

// Fixes lag spikes while using the crafting grid with many recipe mods installed.
//
// On every grid change, vanilla compares every filled slot with every unique ingredient of every
// recipe, even if several slots hold the same item. With ~7800 ingredients that stalls the server
// (and the client, which runs the same search) for over 100ms per click on a full grid.
//
// Which ingredients an item satisfies depends only on the item and its attributes, so this looks
// each different item up once and remembers the most recent ones. Candidates are still collected in
// the same order and checked with GridRecipe.Matches, so the recipe found is the same.
[HarmonyPatch]
[HarmonyPatchCategory("craftinggridsearchlag")]
class InventoryCraftingGrid_FindMatchingRecipe_SearchLag
{
    private const int MaxRemembered = 32;

    private sealed class Entry
    {
        public CollectibleObject Collectible;
        public ITreeAttribute Attributes;
        public List<List<IRecipeBase>> Recipes;
    }

    // Per thread because the server and client share this class in singleplayer
    [ThreadStatic] private static List<Entry> _remembered;
    [ThreadStatic] private static object _source;
    [ThreadStatic] private static int _sourceCount;

    private static readonly FieldInfo SlotsField = AccessTools.Field(typeof(InventoryCraftingGrid), "slots");
    private static readonly FieldInfo OutputField = AccessTools.Field(typeof(InventoryCraftingGrid), "outputSlot");
    private static readonly FieldInfo GridSizeField = AccessTools.Field(typeof(InventoryCraftingGrid), "GridSize");
    private static readonly MethodInfo FoundMatchMethod =
        AccessTools.Method(typeof(InventoryCraftingGrid), "FoundMatch", [typeof(GridRecipe)]);
    private static readonly Action<InventoryCraftingGrid, GridRecipe> FoundMatch = FoundMatchMethod == null
        ? null : AccessTools.MethodDelegate<Action<InventoryCraftingGrid, GridRecipe>>(FoundMatchMethod);

    static IEnumerable<MethodBase> TargetMethods()
    {
        var method = AccessTools.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe", Type.EmptyTypes);
        if (method == null || SlotsField == null || OutputField == null || GridSizeField == null || FoundMatchMethod == null)
        {
            TethysServerPatchesCore.Logger?.Error(
                "[craftinggridsearchlag] InventoryCraftingGrid has changed — crafting lag fix not applied");
            yield break;
        }
        yield return method;
    }

    static bool Prefix(InventoryCraftingGrid __instance)
    {
        var world = __instance.Api.World;
        var slots = (ItemSlot[])SlotsField.GetValue(__instance);
        var gridSize = (int)GridSizeField.GetValue(__instance);

        __instance.MatchingRecipe = null;
        ((ItemSlot)OutputField.GetValue(__instance)).Itemstack = null;

        var candidates = new List<GridRecipe>();
        var seenRecipes = new HashSet<GridRecipe>();
        var seenItems = new HashSet<Entry>();
        foreach (var slot in slots)
        {
            var stack = slot.Itemstack;
            if (stack == null || stack.StackSize == 0) continue;

            var entry = GetEntry(world, stack);
            if (!seenItems.Add(entry)) continue;

            foreach (var recipes in entry.Recipes)
            {
                foreach (var recipe in recipes)
                {
                    if (recipe is GridRecipe { Enabled: true } gridRecipe && seenRecipes.Add(gridRecipe))
                        candidates.Add(gridRecipe);
                }
            }
        }

        var player = __instance.Player;
        var match = candidates.Find(r => !r.Shapeless && r.Matches(player, world, slots, gridSize))
            ?? candidates.Find(r => r.Shapeless && r.Matches(player, world, slots, gridSize));

        if (match != null) FoundMatch(__instance, match);
        else __instance.dirtySlots.Add(gridSize * gridSize);
        return false;
    }

    private static Entry GetEntry(IWorldAccessor world, ItemStack stack)
    {
        var source = world.FastSearchRecipesByIngredient;
        if (_remembered == null || !ReferenceEquals(_source, source) || _sourceCount != source.Count)
        {
            _remembered = new List<Entry>(MaxRemembered);
            _source = source;
            _sourceCount = source.Count;
        }

        for (var i = _remembered.Count - 1; i >= 0; i--)
        {
            var known = _remembered[i];
            if (!ReferenceEquals(known.Collectible, stack.Collectible)
                || !known.Attributes.Equals(world, stack.Attributes)) continue;

            // Keep the most recently used last
            _remembered.RemoveAt(i);
            _remembered.Add(known);
            return known;
        }

        var entry = new Entry
        {
            Collectible = stack.Collectible,
            Attributes = stack.Attributes.Clone(),
            Recipes = []
        };
        foreach (var (ingredient, recipes) in source)
        {
            if (ingredient.SatisfiesAsIngredient(stack, checkStackSize: false)) entry.Recipes.Add(recipes);
        }

        if (_remembered.Count >= MaxRemembered) _remembered.RemoveAt(0);
        _remembered.Add(entry);
        return entry;
    }

    internal static void Clear()
    {
        _remembered = null;
        _source = null;
    }
}
