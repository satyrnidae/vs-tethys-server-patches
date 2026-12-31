using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TethysServerPatches.Patches;

// Fixes the client lag while walking through snow in snowshoes (Snowshoes - FORKED 2.3.1).
//
// The mod swaps the snow around the local player for its own walkable copy, on the client only.
// HandleSnowWalking runs on every walk, sprint or sneak animation start, and each time:
//  - it adds another tick listener, which lives until the player stops moving, so they pile up;
//  - every listener re-sets all blocks in range each tick, even ones already swapped. SetBlock
//    marks the chunk dirty even when the block doesn't change, so the chunk is redrawn constantly;
//  - every SetBlock also queues a callback that re-queues itself while the player is nearby.
//
// The copies only matter for their walk speed and collision boxes, and the game reads both from the
// block type. So instead of swapping blocks, this gives the real snow those values while the local
// player wears snowshoes. No block changes, so nothing is redrawn.
//
// Block types are shared by everything on one side, so this must only ever touch the client's.
// Each client simulates just its own player, so other players aren't affected.
[HarmonyPatch]
[HarmonyPatchCategory("snowshoeswalklag")]
class SnowshoesModSystem_HandleSnowWalking_Lag
{
    private const string SnowshoesDomain = "snowshoes";

    private static System.Func<Block, bool> _isSnowloggable;
    private static System.Func<Block, int> _getLayer;
    private static System.Func<Block, int, string, int> _getBlockId;
    private static System.Func<IPlayer, Tuple<bool, ItemStack>> _areSnowshoesEquipped;
    private static MethodInfo _placePlayerOnTop;
    private static FieldInfo _config;
    private static FieldInfo _checkFrequency;

    private static ICoreClientAPI _capi;
    private static bool _walkable;
    private static readonly List<(Block Block, float WalkSpeed, Cuboidf[] CollisionBoxes)> _originals = [];

    static IEnumerable<MethodBase> TargetMethods()
    {
        MethodBase target = null;
        try
        {
            target = Resolve();
        }
        catch (Exception e)
        {
            TethysServerPatchesCore.Logger.Error($"[snowshoeswalklag] {e.Message}");
        }
        if (target == null)
        {
            TethysServerPatchesCore.Logger.Error(
                "[snowshoeswalklag] Snowshoes has changed, so its snow walking code was left alone — lag fix not applied");
            yield break;
        }
        yield return target;
    }

    private static MethodBase Resolve()
    {
        var system = AccessTools.TypeByName("Snowshoes.SnowshoesModSystem");
        var assets = AccessTools.TypeByName("Snowshoes.src.utils.AssetUtils");
        var inventory = AccessTools.TypeByName("Snowshoes.src.utils.InventoryUtils");
        if (system == null || assets == null || inventory == null) return null;

        _isSnowloggable = AccessTools.Method(assets, "IsSnowloggable", [typeof(Block)])?.CreateDelegate<System.Func<Block, bool>>();
        _getLayer = AccessTools.Method(assets, "GetSnowloggedLayer", [typeof(Block)])?.CreateDelegate<System.Func<Block, int>>();
        _getBlockId = AccessTools.Method(assets, "GetSnowloggedBlockId", [typeof(Block), typeof(int), typeof(string)])
            ?.CreateDelegate<System.Func<Block, int, string, int>>();
        _areSnowshoesEquipped = AccessTools.Method(inventory, "AreSnowshoesEquipped", [typeof(IPlayer)])
            ?.CreateDelegate<System.Func<IPlayer, Tuple<bool, ItemStack>>>();
        _placePlayerOnTop = AccessTools.Method(system, "PlacePlayerOnTop", [typeof(IPlayer), typeof(Block)]);
        _config = AccessTools.Field(system, "config");
        _checkFrequency = _config == null ? null : AccessTools.Field(_config.FieldType, "radiusCheckFrequency");

        if (_isSnowloggable == null || _getLayer == null || _getBlockId == null || _areSnowshoesEquipped == null
            || _placePlayerOnTop == null || _checkFrequency == null) return null;

        return AccessTools.Method(system, "HandleSnowWalking",
            [typeof(ICoreClientAPI), typeof(IPlayer), typeof(AnimationMetaData).MakeByRefType(), typeof(EnumHandling).MakeByRefType()]);
    }

    static bool Prefix(object __instance, ICoreClientAPI api, IPlayer pl, ref AnimationMetaData meta, ref bool __result)
    {
        __result = false;
        if (!meta.Code.Contains("walk") && !meta.Code.Contains("sprint") && !meta.Code.Contains("sneak")) return false;

        // One listener per session. A new api means the player has joined again.
        if (ReferenceEquals(_capi, api)) return false;
        Restore();
        _capi = api;
        api.Event.LeaveWorld += () =>
        {
            Restore();
            _capi = null;
        };

        var config = _config.GetValue(__instance);
        var frequency = (int)_checkFrequency.GetValue(config);
        var placeOnTop = _placePlayerOnTop.CreateDelegate<Action<IPlayer, Block>>(__instance);
        api.Event.RegisterGameTickListener(_ => OnTick(api, pl, placeOnTop), frequency);
        return false;
    }

    private static void OnTick(ICoreClientAPI api, IPlayer pl, Action<IPlayer, Block> placeOnTop)
    {
        if (pl.Entity == null) return;
        if (!_areSnowshoesEquipped(pl).Item1)
        {
            Restore();
            return;
        }

        var justEquipped = !_walkable;
        if (justEquipped) MakeSnowWalkable(api);

        // Lift the player out of snow that is now taller than where they stand.
        var controls = pl.Entity.Controls;
        if (!justEquipped && !controls.Forward && !controls.Backward && !controls.Left && !controls.Right) return;
        var block = api.World.BlockAccessor.GetBlock(pl.Entity.Pos.AsBlockPos);
        if (_isSnowloggable(block) && _getLayer(block) != -1) placeOnTop(pl, block);
    }

    private static void MakeSnowWalkable(ICoreClientAPI api)
    {
        _walkable = true;
        foreach (var block in api.World.Blocks)
        {
            if (block?.Code?.Domain != "game" || !_isSnowloggable(block)) continue;
            var layer = _getLayer(block);
            if (layer == -1) continue;
            var walkableId = _getBlockId(block, layer, SnowshoesDomain);
            if (walkableId <= 0) continue;

            // Look the copy up through the client: the mod's own api may be the server's in singleplayer.
            var walkable = api.World.GetBlock(walkableId);
            _originals.Add((block, block.WalkSpeedMultiplier, block.CollisionBoxes));
            block.WalkSpeedMultiplier = walkable.WalkSpeedMultiplier;
            block.CollisionBoxes = walkable.CollisionBoxes;
        }
    }

    private static void Restore()
    {
        foreach (var (block, walkSpeed, collisionBoxes) in _originals)
        {
            block.WalkSpeedMultiplier = walkSpeed;
            block.CollisionBoxes = collisionBoxes;
        }
        _originals.Clear();
        _walkable = false;
    }
}
