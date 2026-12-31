using System;
using System.Collections.Generic;
using System.Linq;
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
// This replaces it with one listener that only touches a block when it enters or leaves range.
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
    private static FieldInfo _checkRadius;
    private static FieldInfo _checkFrequency;

    private static ICoreClientAPI _capi;
    private static long _listenerId;
    private static readonly HashSet<BlockPos> _swapped = [];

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
        _checkRadius = _config == null ? null : AccessTools.Field(_config.FieldType, "checkRadius");
        _checkFrequency = _config == null ? null : AccessTools.Field(_config.FieldType, "radiusCheckFrequency");

        if (_isSnowloggable == null || _getLayer == null || _getBlockId == null || _areSnowshoesEquipped == null
            || _placePlayerOnTop == null || _checkRadius == null || _checkFrequency == null) return null;

        return AccessTools.Method(system, "HandleSnowWalking",
            [typeof(ICoreClientAPI), typeof(IPlayer), typeof(AnimationMetaData).MakeByRefType(), typeof(EnumHandling).MakeByRefType()]);
    }

    static bool Prefix(object __instance, ICoreClientAPI api, IPlayer pl, ref AnimationMetaData meta, ref bool __result)
    {
        __result = false;
        if (!meta.Code.Contains("walk") && !meta.Code.Contains("sprint") && !meta.Code.Contains("sneak")) return false;

        // A new api means a new session; its predecessor's listener and blocks are gone.
        if (!ReferenceEquals(_capi, api))
        {
            _capi = api;
            _listenerId = 0;
            _swapped.Clear();
        }
        if (_listenerId != 0) return false;

        var config = _config.GetValue(__instance);
        var radius = (int)_checkRadius.GetValue(config);
        var frequency = (int)_checkFrequency.GetValue(config);
        var placeOnTop = _placePlayerOnTop.CreateDelegate<Action<IPlayer, Block>>(__instance);
        _listenerId = api.Event.RegisterGameTickListener(_ => OnTick(api, pl, radius, placeOnTop), frequency);
        return false;
    }

    private static void OnTick(ICoreClientAPI api, IPlayer pl, int radius, Action<IPlayer, Block> placeOnTop)
    {
        var controls = pl.Entity.Controls;
        var moving = controls.Forward || controls.Backward || controls.Left || controls.Right;
        if (!moving && _swapped.Count == 0)
        {
            api.Event.UnregisterGameTickListener(_listenerId);
            _listenerId = 0;
            return;
        }

        var accessor = api.World.BlockAccessor;
        var equipped = _areSnowshoesEquipped(pl).Item1;
        var center = pl.Entity.Pos.AsBlockPos;

        if (equipped && moving)
        {
            for (var x = -radius; x <= radius; x++)
            {
                for (var z = -radius; z <= radius; z++)
                {
                    var pos = center.AddCopy(x, 0, z);
                    var block = accessor.GetBlock(pos);
                    if (!_isSnowloggable(block)) continue;
                    var layer = _getLayer(block);
                    if (layer == -1) continue;
                    if (x == 0 && z == 0) placeOnTop(pl, block);

                    var walkableId = _getBlockId(block, layer, SnowshoesDomain);
                    if (walkableId <= 0) continue;
                    if (walkableId != block.Id) accessor.SetBlock(walkableId, pos);
                    _swapped.Add(pos);
                }
            }
        }

        // Put the real snow back once it is out of range or the snowshoes come off.
        foreach (var pos in _swapped.Where(pos => !equipped || !InRange(pos, center, radius)).ToList())
        {
            _swapped.Remove(pos);
            var block = accessor.GetBlock(pos);
            if (block.Code?.Domain != SnowshoesDomain || !_isSnowloggable(block)) continue;
            var layer = _getLayer(block);
            if (layer == -1) continue;
            var originalId = _getBlockId(block, layer, "game");
            if (originalId > 0) accessor.SetBlock(originalId, pos);
        }
    }

    private static bool InRange(BlockPos pos, BlockPos center, int radius)
        => pos.dimension == center.dimension && Math.Abs(pos.X - center.X) <= radius
            && Math.Abs(pos.Z - center.Z) <= radius && Math.Abs(pos.Y - center.Y) <= 1;
}
