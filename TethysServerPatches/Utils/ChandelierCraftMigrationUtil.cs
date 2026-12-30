using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace TethysServerPatches.Utils;

// ChandelierCraft 2.x registered one block per metal/candle count/orientation in the "game" domain.
// 3.x replaced them with four blocks in its own domain that keep those details in a "types"
// attribute tree. The game's own remapper (config/remaps.json) can't do this conversion: it only
// renames block ids, can't write attributes, and breaks when several old blocks share one new block.
//
// Blocks whose mod is gone stay registered as placeholders (IsMissing) under their old code, so the
// old details are read from that code. Nothing happens while 2.x is installed, because its blocks
// are not missing then.
static class ChandelierCraftMigrationUtil
{
    public sealed class Conversion
    {
        public Block Target;
        public Dictionary<string, string> Types;

        public ItemStack CreateStack(int quantity)
        {
            var stack = new ItemStack(Target, quantity);
            if (Types.Count > 0)
            {
                var types = stack.Attributes.GetOrAddTreeAttribute("types");
                foreach (var (key, value) in Types) types.SetString(key, value);
            }
            return stack;
        }
    }

    // Candle part of the "dyedcandle" blocks, e.g. candle-mint, dyedcandle-blue or waxcandle-plain.
    private const string DyedCandle = @"(?:dyedcandle-[a-z]+|waxcandle-[a-z]+|candle(?:-[a-z]+)?)";
    // Colour and flame parts of the "flamedcandle" blocks, e.g. blue-copper.
    private const string FlamedCandle = "[a-z]+-[a-z]+";

    private static readonly Regex CandleHolder = new(
        "^(?<family>craftablechandelier|candlecupsconce|candlecup)" +
        $"(?:-(?<metal>.+)|dyedcandle-(?<metal>.+?)-{DyedCandle}|flamedcandle-(?<metal>.+)-{FlamedCandle})" +
        "-candle(?<candles>[0-8])(?:-(?<orientation>north|east|south|west))?$",
        RegexOptions.CultureInvariant);

    private static readonly Regex RustyChandelier = new(
        $"^craftablerustychandelier(?:|dyedcandle-{DyedCandle}|flamedcandle-{FlamedCandle})-candle(?<candles>[0-8])$",
        RegexOptions.CultureInvariant);

    private static readonly Regex TorchBracket = new(
        "^craftabletorchbracket-(?<metal>.+)-(?<state>empty|filled)-(?<orientation>north|east|south|west)$",
        RegexOptions.CultureInvariant);

    private static Dictionary<int, Conversion> _conversions;

    /// <summary>
    /// Works out what an old block code becomes. Dyed, scented, wax and coloured-flame candles have
    /// no 3.x equivalent and become plain candles.
    /// </summary>
    public static bool TryParse(AssetLocation oldCode, out AssetLocation newCode, out Dictionary<string, string> types)
    {
        newCode = null;
        types = [];
        if (oldCode?.Domain != "game") return false;

        var match = CandleHolder.Match(oldCode.Path);
        if (match.Success)
        {
            var family = match.Groups["family"].Value;
            var isSconce = family == "candlecupsconce";
            if (isSconce != match.Groups["orientation"].Success) return false;

            newCode = new AssetLocation("chandeliercraft", family);
            types["metal"] = match.Groups["metal"].Value;
            types["candles"] = match.Groups["candles"].Value;
            if (family == "craftablechandelier") types["style"] = "classic";
            if (isSconce) types["orientation"] = match.Groups["orientation"].Value;
            return true;
        }

        // 3.x dropped the rusty chandelier; it looked the same as the vanilla one, and 3.x's own
        // limewater recipe now produces the vanilla one as well.
        match = RustyChandelier.Match(oldCode.Path);
        if (match.Success)
        {
            newCode = new AssetLocation("game", "chandelier-candle" + match.Groups["candles"].Value);
            return true;
        }

        match = TorchBracket.Match(oldCode.Path);
        if (match.Success)
        {
            newCode = new AssetLocation("chandeliercraft", "craftabletorchbracket");
            types["metal"] = match.Groups["metal"].Value;
            types["torch"] = match.Groups["state"].Value == "filled" ? "1" : "0";
            types["orientation"] = match.Groups["orientation"].Value;
            return true;
        }

        return false;
    }

    /// <summary>Finds leftover 2.x blocks. Call after block ids are final and before chunks load.</summary>
    public static int Initialize(ICoreServerAPI api, ILogger logger)
    {
        _conversions = null;
        var conversions = new Dictionary<int, Conversion>();
        foreach (var block in api.World.Blocks)
        {
            if (block is not { IsMissing: true } || !TryParse(block.Code, out var newCode, out var types)) continue;

            var target = api.World.GetBlock(newCode);
            if (target == null || target.Id == 0 || target.IsMissing)
            {
                logger.Warning($"[chandeliercraftmigration] {block.Code} not converted: {newCode} does not exist");
                continue;
            }
            // Without a block entity there is nowhere to keep the metal and candle count.
            if (types.Count > 0 && target.EntityClass == null)
            {
                logger.Warning($"[chandeliercraftmigration] {block.Code} not converted: {newCode} has no block entity");
                continue;
            }
            conversions[block.Id] = new Conversion { Target = target, Types = types };
        }

        if (conversions.Count > 0) _conversions = conversions;
        return conversions.Count;
    }

    public static void Clear() => _conversions = null;

    public static bool TryGetConversion(int blockId, out Conversion conversion)
    {
        conversion = null;
        return _conversions?.TryGetValue(blockId, out conversion) == true;
    }

    /// <summary>
    /// Converts placed blocks. ChunkColumnLoaded fires before the chunks are registered with the
    /// world, so block accessor calls would do nothing here; the chunk is edited directly instead.
    /// The game initializes the new block entities right after this event. No neighbour updates are
    /// triggered, so wall-mounted blocks can't fall off because the next chunk isn't loaded yet.
    /// </summary>
    public static int ConvertColumn(ICoreServerAPI api, Vec2i chunkCoord, IWorldChunk[] chunks, ILogger logger)
    {
        if (_conversions == null) return 0;

        const int size = ChunkSize;
        var converted = 0;
        var palette = new List<int>();
        for (var chunkY = 0; chunkY < chunks.Length; chunkY++)
        {
            var chunk = chunks[chunkY];
            if (chunk == null || !ContainsOldBlock(chunk, palette)) continue;

            chunk.Unpack();
            var convertedInChunk = 0;
            for (var index = 0; index < size * size * size; index++)
            {
                if (!TryGetConversion(chunk.Data.GetBlockId(index, BlockLayersAccess.Solid), out var conversion)) continue;

                var pos = new BlockPos(
                    chunkCoord.X * size + index % size,
                    chunkY * size + index / (size * size),
                    chunkCoord.Y * size + index / size % size,
                    0);
                try
                {
                    // Create the block entity first, so a failure leaves the old block untouched.
                    BlockEntity blockEntity = null;
                    if (conversion.Target.EntityClass != null)
                    {
                        blockEntity = api.ClassRegistry.CreateBlockEntity(conversion.Target.EntityClass);
                        blockEntity.Pos = pos;
                        blockEntity.CreateBehaviors(conversion.Target, api.World);
                        blockEntity.stackForWorldgen = conversion.CreateStack(1);
                    }

                    chunk.Data[index] = conversion.Target.Id;
                    chunk.BlockEntities.Remove(pos);
                    if (blockEntity != null) chunk.BlockEntities[pos] = blockEntity;
                    convertedInChunk++;
                }
                catch (Exception e)
                {
                    logger.Error($"[chandeliercraftmigration] Could not convert the block at {pos}: {e}");
                }
            }

            if (convertedInChunk > 0) chunk.MarkModified();
            converted += convertedInChunk;
        }
        return converted;
    }

    /// <summary>Converts a stored item in place, keeping its stack size and any other attributes.</summary>
    public static void ConvertStack(ItemStack stack)
    {
        if (!TryGetConversion(stack.Id, out var conversion)) return;

        var converted = conversion.CreateStack(stack.StackSize);
        foreach (var (key, value) in stack.Attributes)
        {
            if (!converted.Attributes.HasAttribute(key)) converted.Attributes[key] = value.Clone();
        }
        stack.SetFrom(converted);
    }

    private const int ChunkSize = 32;

    private static bool ContainsOldBlock(IWorldChunk chunk, List<int> palette)
    {
        chunk.Unpack_ReadOnly();
        palette.Clear();
        chunk.Data.FuzzyListBlockIds(palette);
        foreach (var id in palette)
        {
            if (_conversions.ContainsKey(id)) return true;
        }
        return false;
    }
}
