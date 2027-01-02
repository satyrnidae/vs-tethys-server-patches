# AGENTS.md

This file provides guidance to coding agents when working with code in this repository. See `CLAUDE.md` for Claude Code–specific notes; this file is agent-agnostic.

## Project Overview

**TethysServerPatches** is a Vintage Story mod providing compatibility patches and server-specific tweaks. It patches other mods at runtime using HarmonyLib and applies JSON asset patches for recipes and game data. Mod ID: `tethysserverpatches`. Targets Vintage Story 1.22 only (.NET 10.0). No multi-version support is intended.

When this document and the code disagree, trust the code (`CakeBuild/`, the `.csproj`, `TethysServerPatchesCore.cs`).

## Build

```bash
# Full build + package (validates JSON, compiles, zips release)
./build.sh          # Linux/macOS
.\build.ps1         # Windows

# Skip JSON validation while assets are work in progress
./build.sh --skipJsonValidation=true
```

Both scripts wrap `dotnet run --project CakeBuild/CakeBuild.csproj`. `$VINTAGE_STORY` must point at a game or server install, because the `.csproj` references its DLLs.

- **Order:** `ValidateJson` → `Build` (clean, then publish) → `Package`, defined in `CakeBuild/Program.cs`. If a step fails, rerun the whole build. There is no separate packaging command.
- **JSON validation** parses every `TethysServerPatches/assets/**/*.json`; one invalid file fails the build.
- **Output:** compiled files go to `TethysServerPatches/bin/Release/Mods/mod/publish/`. `Package` then writes the unpacked mod to `Releases/tethysserverpatches/` and the zip to `Releases/tethysserverpatches_<version>.zip`.
- **`Package` empties `Releases/` first**, so copy out any older zip you want to keep.
- `CakeBuild/Program.cs` only does packaging. Read it when adding build flags or changing output paths, not for gameplay logic.

There are no automated tests and no linter — the build only checks that the code compiles and the JSON parses. Validation is manual in a running Vintage Story instance.

## Architecture

### Layout

Source and assets live under `TethysServerPatches/`, not at the repo root. Paths in the rest of this document are relative to that folder unless they start with `CakeBuild/`, `Releases/` or `softdeps`.

- `Config/Configuration.cs` — all config classes
- `Patches/` — Harmony patch classes
- `State/`, `Utils/` — shared state and helpers used by the patches
- `Behaviors/` — block behaviors registered by this mod
- `assets/` — JSON patches, recipes, shapes, textures and translations

### Mod System Hierarchy

```
ModSystem (Vintage Story base)
  └── TethysServerPatchesCore   (TethysServerPatchesCore.cs)
        ├── TethysServerPatchesServer  (server-side: loads config, broadcasts to clients on PlayerJoin)
        └── TethysServerPatchesClient  (client-side: receives config over network channel)
```

`TethysServerPatchesCore.StartPre()` is the initialization entry point. It creates the Harmony instance, loads `Configuration`, and activates the appropriate Harmony patch categories based on which mods are detected (`api.ModLoader.IsModEnabled(modid)`). `ExecuteOrder` is 1.0 so this mod loads early.

Client-only categories (`interactionhelpfix` and `grindingwheelnullfix`) are applied in `TethysServerPatchesClient.cs` instead. The client also removes pending mipmap tasks in `Dispose()` (`Utils/MipMapRegenTeardownUtil.cs`). Do not change this to a Harmony patch: other mods can remove all patches before the tasks run.

### Configuration (`Config/Configuration.cs`)

Loaded with `api.LoadModConfig` from `tethysserverpatches.json` in the server's `ModConfig` folder at startup, and transmitted to clients via ProtoBuf over a named network channel. All config classes use `[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]`. There is one config file for the whole mod, not one per feature. Features are switched by a bool: either `Enabled` on a small class (`RpTtsPatches.Enabled`) or a named field on a shared one (`VanillaFixes.AsyncInteractionHelp`). Harmony patches for a configurable feature check it at the start of their prefix.

JSON patches cannot read `Configuration`. `TethysServerPatchesServer.LoadConfiguration()` copies the flags they need into the world config as `TethysServerPatches_<Name>`.

### Harmony Patches (`Patches/`)

Each patch file targets a specific mod. The pattern:

```csharp
[HarmonyPatch]
[HarmonyPatchCategory("modname")]
class TargetClass
{
    static IEnumerable<MethodBase> TargetMethods() { /* reflection-based resolution */ }
    static bool Prefix(...) { /* return false to skip original */ }
}
```

Patches are applied only when the target mod is enabled. Method resolution uses reflection to handle version variations.

**Resolving targets**
- Look methods up at runtime with `AccessTools.Method(...)`, including the parameter types when there are overloads. For types in third-party mods, use `AccessTools.TypeByName(...)`.
- Always handle a missing type or method: log an error naming the category, then `yield break`. Don't return `null` from `TargetMethod()`: Harmony throws, and the rest of the category isn't applied.

**Categories and gating**
- Apply a category with `TryPatchCategory("<category>")` in `StartPre()`, and add the matching `TryUnpatchCategory` call in `Dispose()`. It catches and logs failures, so one broken patch doesn't stop the others.
- Gating can depend on conflicts as well as dependencies. `rightclickpickup` is skipped if `vsrightclickpickup`, `clicktopick` or `precisepickedup` is installed; `betterhoedesirepathscompat` needs both `betterhoe` and `desirepaths`.
- Category names don't always match file names, so search for the category string to find a patch.

### Expensive work off the game thread

`Patches/InteractionHelpFix.cs` (with `State/InteractionHelpFixState.cs`) is the reference for this pattern:

- Never block the game thread on long work. Read everything the task needs into locals before calling `Task.Run()`, so the task doesn't read live game state that may have changed.
- Return a quick partial or empty result, cache the real one when the task finishes, and queue any UI update back to the game thread (`PendingCompose`).
- Cache per type in a `ConcurrentDictionary`, with one `SemaphoreSlim(1, 1)` per key. This prevents duplicate tasks while different types still resolve in parallel.
- If a prefix temporarily changes game objects, pass the originals through `__state` and restore them in a Harmony `Finalizer`, which runs even if the original method throws.
- `FrameProfilerUtil` is not thread-safe; the patch makes `Enter` do nothing off the game thread.
- .NET 10 can inline tiny wrapper methods, so a patch on one may never run. Patch the inner method instead, and confirm by profiling that the patch is hit.

### Asset Patches (`assets/tethysserverpatches/`)

- `patches/` — standard Vintage Story JSON patches (`op`, `path`, `value`) for game and mod assets. The folder is flat; name files `<modid>-<what-it-does>.json`.
- `jsonpatches/` — patches that change *other mods' patch files* before those are applied, for example to disable or redirect a broken one. They address entries by index (`/8/file`), so recheck them when the target mod updates.
- `recipes/<type>/` — new recipes (`grid`, `smithing`, `knapping`, `clayforming`).
- `lang/en.json` — translations.

Overrides for another domain's shapes, textures or config go in that domain's folder, such as `assets/game/` or `assets/toolsmith/`.

## Running a local headless test server

`softdeps/` (gitignored) holds a snapshot of third-party mod zips; `softdeps-data/` (gitignored) is a matching dedicated-server data dir (saves, mod configs, logs) for a modpack that exercises most of this mod's compat patches. Use these for headless startup validation — confirming Harmony categories patch cleanly and JSON asset patches apply without errors — after any change.

**Procedure:**

1. Run `.\\build.ps1` first. This produces the current build as an unpacked mod at `Releases/tethysserverpatches/` (and a matching `Releases/tethysserverpatches_<version>.zip` — harmless if both are picked up, they're identical). Skipping this step tests a stale build.
2. Launch the server with `Releases` added directly as a mod path — no need to copy the build output anywhere:
    ```bash
    cd "$VINTAGE_STORY" && dotnet "$VINTAGE_STORY/VintagestoryServer.dll" \
      --dataPath "D:/satyrnidae/vs-tethys-server-patches/softdeps-data" \
      --addModPath "D:/satyrnidae/vs-tethys-server-patches/softdeps" "D:/satyrnidae/vs-tethys-server-patches/Releases"
    ```
    **Gotchas:**
    - `cwd` must be `$VINTAGE_STORY` (matches `Properties/launchSettings.json`'s `workingDirectory`) — launching from elsewhere crashes immediately in `ServerProgram..ctor()` with a `NullReferenceException` before any mod code runs.
    - `--addModPath` takes multiple space-separated values under **one** flag (`CommandLineParser`'s `IEnumerable<string>` option). Repeating the flag (`--addModPath a --addModPath b`) fails argument parsing the same way (same `ServerProgram..ctor()` NRE) — pass both paths after a single `--addModPath`.
3. Watch `softdeps-data/Logs/server-main.log` for `Entering runphase GameReady` (success) vs `Unhandled exception`/`FATAL` (startup crash). Also check for `[tethysserverpatches] Patching category <name>` lines (confirms Harmony categories activated) and grep for `Error`/`Exception`/`Was not able to traverse path` to catch JSON patch failures — the JSON patch loader logs a one-line summary (`JsonPatch Loader: N patches total, successfully applied M, unmet conditions on K, no errors`) worth checking too.
4. The server process is a plain `dotnet.exe` holding the built DLL open — find it via `tasklist //FI "IMAGENAME eq dotnet.exe"` (it's the one with by far the largest memory footprint) and `taskkill //PID <pid> //F` before rebuilding, or `build.ps1`'s Package step fails with an "Access to the path ... is denied" error.

This validates startup only (no in-game interaction) — headless testing catches patch/registration errors but not gameplay-level bugs.

## Vintage Story Environment

- **Game install** (`$VINTAGE_STORY`, equiv. `~/AppData/Roaming/Vintagestory`): DLLs, EXEs, built-in mods, unpacked base assets.
- **Data dir** (`~/AppData/Roaming/Vintagestorydata`): Mods, ModsByServer, etc.
- **Built-in mod namespace**: Built-in mods use the `game:` domain. Never use `survival:` or `creative:` namespaces in patches — they are remapped to `game:`.

## Decompiling with ilspycmd

`ilspycmd` is installed as a global .NET tool (v10.0.1). Use it to inspect base game or mod DLLs when you need to understand an API, find method signatures, or verify a patch target.

**Decompile a single type to stdout:**
```bash
ilspycmd "$VINTAGE_STORY/VintagestoryAPI.dll" -t Vintagestory.API.Common.EntityAgent -r "$VINTAGE_STORY"
```

**Decompile a full assembly to a browsable project:**
```bash
ilspycmd "$VINTAGE_STORY/Vintagestory.dll" -p -o /tmp/vs-decompiled -r "$VINTAGE_STORY"
```

**Show raw IL instead of C#:**
```bash
ilspycmd "$VINTAGE_STORY/VintagestoryAPI.dll" -t Vintagestory.API.Common.EntityAgent -il -r "$VINTAGE_STORY"
```

**List all classes in an assembly:**
```bash
ilspycmd "$VINTAGE_STORY/VintagestoryAPI.dll" -l class
```

Key flags:
- `-t <FQN>` — decompile one type only (fastest for targeted lookups)
- `-r <dir>` — reference path for resolving dependencies; pass `$VINTAGE_STORY` so cross-assembly refs resolve
- `-p -o <dir>` — emit a full compilable project (needed for whole-assembly browsing)
- `-il` — emit IL bytecode instead of C#
- `--no-dead-code` / `--no-dead-stores` — cleaner output for reading

Built-in mod DLLs live in `$VINTAGE_STORY/Mods/`; third-party mods in `~/AppData/Roaming/Vintagestorydata/Mods/` or, if installed by a server, under `~/AppData/Roaming/Vintagestorydata/ModsByServer/<host>.-<port>/` (e.g. `ModsByServer/srv.satyrn.dev.-15223/`).

## Naming Conventions

- **Item/block display names**: Use sentence case — capitalize only the first word and proper nouns. If a parenthetical is present, reset capitalization inside it (e.g. `"Strong bone handle (Copper)"`, not `"Strong Bone Handle (copper)"`).

## Adding a New Feature

1. **Config flag** — add a field to `Configuration.cs` (ProtoBuf serializes it automatically).
2. **Mod detection** — use `api.ModLoader.IsModEnabled("modid")` in `StartPre()` to gate Harmony category activation, and unpatch the category in `Dispose()`.
3. **Harmony patch** — create a new file in `Patches/` following the `[HarmonyPatchCategory]` pattern; check the feature's config flag in the prefix.
4. **Asset patches** — add `patches/<modid>-<what-it-does>.json` if recipe or block data needs changing. If it is configurable, also set its world config flag in `LoadConfiguration()`.
5. **Translations** — add entries to `lang/en.json` for any new user-visible strings.

## Git

All commits and tags **must be signed** (GPG). Never use `--no-gpg-sign` or `--no-verify`.
