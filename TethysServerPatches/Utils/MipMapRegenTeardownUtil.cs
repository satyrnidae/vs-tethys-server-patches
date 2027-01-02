using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace TethysServerPatches.Utils;

// Vanilla bug: the session can die partway through a frame's task loop. ClientMain.Dispose()
// empties AtlasTextures, then the loop keeps going, hits a queued RegenMipMaps and crashes.
//
// So we bin those tasks on the way out. Not a Harmony patch on purpose: mods dispose first, and
// any mod calling UnpatchAll() with no id wipes everyone's patches right before we'd need ours.
static class MipMapRegenTeardownUtil
{
    private const string TaskCode = "genmipmaps";

    // The batch being run this frame. Private, hence the reflection.
    private static readonly FieldInfo RunningTasks = AccessTools.Field(typeof(ClientMain), "reversedQueue");

    public static void DropPendingRegens(ClientMain game, ILogger logger)
    {
        if (game == null) return;
        if (RunningTasks == null)
            logger?.Error("ClientMain.reversedQueue not found, mipmap regen crash fix is only partly active");

        int dropped;
        lock (game.MainThreadTasksLock)
        {
            dropped = Drop(game.MainThreadTasks) + Drop(RunningTasks?.GetValue(game) as Queue<ClientTask>);
        }

        if (dropped > 0)
            logger?.Notification($"Dropped {dropped} pending mipmap regen task(s) at session teardown");
    }

    // Edits in place, the game's loop is still holding this queue.
    private static int Drop(Queue<ClientTask> queue)
    {
        if (queue == null) return 0;

        var keep = queue.Where(task => task.Code != TaskCode).ToList();
        var dropped = queue.Count - keep.Count;
        if (dropped == 0) return 0;

        queue.Clear();
        keep.ForEach(queue.Enqueue);
        return dropped;
    }
}
