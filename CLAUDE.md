# CLAUDE.md - ModSync for SPT 5.0

Project-level instructions for Claude Code. Loaded automatically in every session opened from this directory.

## What this is

Derived from [c-orter/ModSync](https://github.com/c-orter/ModSync), ported from SPT 3.11 to SPT 4, and now to SPT 5.0 (ushonka). Lives at [Avehulian/ModSync-for-SPT5](https://github.com/Avehulian/ModSync-for-SPT5).

**This worktree is the `main` branch** - SPT 5.0 is IL2CPP + BepInEx 6, which is a different runtime from every earlier line, so this is not a merge of the 4.1 work; it is the same mod rebuilt against a different client hosting model. The 4.1 line (0.13.2) and the 4.0 line (0.12.7) exist only in the old `Dildz/ModSync-for-SPT4` history, and the local branch `spt5-history` still holds that history here.

Upstream's last release (`v0.11.1`, Mar 2025) targets SPT 3.11. No upstream SPT 4 or 5 work exists. License is MIT (relicensed from the original WTFPL); keep Corter's attribution in the README.

## Branch strategy

- `main` - **the branch this worktree is on, and the only published one.** Versioned `0.14.x`. Its history is a single squashed commit on purpose, so the public contributor list stays clean.
- `spt5-history` - local only, never pushed. The full 5.0 port history (three commits on top of the 4.x fork) plus every inherited branch, kept as the audit trail for how the port was done.
- The old `Dildz/ModSync-for-SPT4` repo still hosts `SPT4.1.x` (0.13.2) and `SPT4.0.x` (0.12.7) for the 4.x lines.

## What SPT 5.0 changed, and why this port is shaped the way it is

| Thing | 4.1 | 5.0 |
|---|---|---|
| Game runtime | Unity 2022.3, Mono | Unity 6000.5.7, **IL2CPP** |
| BepInEx | BepInEx 5 (net472) | **BepInEx 6 be.94** (net10.0 CoreCLR, in `<game>/dotnet/`) |
| Client plugin base | `BaseUnityPlugin` (a MonoBehaviour) | `BasePlugin` (**not** a MonoBehaviour) |
| Client references | `EscapeFromTarkov_Data/Managed/*.dll` | `BepInEx/interop/*.dll`, generated on first game launch |
| SPT client modules | `BepInEx/plugins/spt/spt-*.dll` | `BepInEx/plugins/sptushonka/SPTushonka.*.dll` |
| Client JSON | Newtonsoft (`SPT.Common.Utils.Json`) | System.Text.Json |
| Server packages | `SPTarkov.*` (nuget.org) | `SPTushonka.*` (same assemblies/namespaces, still `SPTarkov.*`) |

Consequences that bite if forgotten:

- **A 4.x plugin cannot load on 5.0 at all** - different TFM, different base class, different assembly names. There is no compatibility shim.
- **BepInEx 6 plugins need a MonoBehaviour host** for Update/OnGUI/coroutines (`Plugin.Runner` in `Plugin.cs`). `BasePlugin` has no frame callbacks.
- **No transpilers.** IL2CPP methods are native; `[PatchTranspiler]`/`[PatchILManipulator]` are gone. ModSync doesn't transpile, so this cost nothing - but don't reach for one.
- **Patches go through `ModulePatch`** (`SPTushonka.Reflection.Patching`). SPT disables mods that call Harmony directly.
- **Game members are all public in the interop**, and game *fields* are properties - `AccessTools.Field` returns null for them. Direct access is the supported way.
- **Delegates**: a lambda passed to an `Il2CppSystem.Action` needs `new Action(...)` or `DelegateSupport.ConvertDelegate`.
- **`yield return new WaitUntil(() => ...)` no longer compiles** - the interop types its predicate as `Il2CppSystem.Func<bool>`. Use the `WaitFor`/`WaitUntilTrue` helpers in `Plugin.cs`.

## Project structure and targets

Everything is **net10.0** now except the Updater, which is `net10.0-windows` (WinForms).

| Project | What it is | Target |
|---|---|---|
| `ModSync/` | BepInEx 6 client plugin | `net10.0` |
| `ModSync.Server/` | SPT server mod | `net10.0`, against `SPTushonka.Server.Core` |
| `ModSync.Patcher/` | BepInEx 6 preloader patcher (`BasePatcher`), applies staged updates on headless | `net10.0` |
| `ModSync.Updater/` | Standalone WinForms exe | `net10.0-windows` |
| `ModSync.HashTester/` | Console harness for the hashers | `net10.0` |
| `ModSync.Tests/` | NUnit, client-side | `net10.0` |
| `ModSync.Server.Tests/` | NUnit, server-side | `net10.0` |
| `ModSync.Utility/` | Shared `.projitems`, compiled into both sides | follows its host project |

## Dependencies

Two feeds, both wired up in `../nuget.config` **with source mapping** - keep the mapping, it stops NuGet
resolving `BepInEx.*`/`Il2CppInterop.*` from nuget.org, which ships different builds than SPT does.

- **Server mod:** `SPTushonka.Common`, `SPTushonka.DI`, `SPTushonka.Server.Core` - from nuget.org. Version
  `5.0.0`. `ExcludeAssets="runtime"` because the server already has them.
- **Client plugin:** `BepInEx.Unity.IL2CPP` (be.94), `EscapeFromTushonka.GameLibs` (`1.3.5.1-48982.8`),
  `SPTushonka.Modules` (5.0.0) - from `https://nuget.sp-tushonka.com/v3/index.json`. All
  `IncludeAssets="compile"` + `PrivateAssets="all"`: they are compile-time only.

`References/` no longer holds any DLLs. SPT 5.0 gets the hollowed game/Unity assemblies from
`EscapeFromTushonka.GameLibs`, so there is nothing to vendor or refresh when the client updates - bump the
package version instead. **`References/README.md` explains the history**; read it before re-adding anything
to that folder.

`EscapeFromTushonka.GameLibs` is versioned `<client version>-<client build>.<package rev>`, e.g.
`1.3.5.1-48982.8` = client 1.3.5.1, build 48982. When SPT bumps the client, update that version (and the
matching `SPTushonka.Analyzers.IL2CPP`, which comes in transitively) in `ModSync.csproj`.

Path note: SPT 4.1 renamed the server folder from `SPT/` to `SPT_Runtime/`, and 5.0 kept that. Every path in
`config.jsonc` is relative to that folder. Anything that hardcodes the folder name is a bug - see
`ModSync.Server/PathExt.cs`, which derives it from the server's working directory.

## Code style preferences

- **Comments:** Teaching-oriented. User is new to C#, TypeScript and now IL2CPP. Explain concepts/patterns when first introduced (DI, async/await, properties vs fields, interop wrappers, why `IntPtr` constructors exist). Don't comment trivially obvious code.
- **Commits:** Short, concise messages. No author trailers, no Co-Authored-By, no body unless necessary.
- **Tone in chat:** Casual, direct.

## FIKA compatibility

In scope, but **Fika itself has not been ported to 5.0 yet**. The headless paths (`headlessIncludes`, the
preloader patcher, `HeadlessBundles`) are preserved rather than stripped so that the port keeps working the
day Fika lands. `Plugin.IsHeadless` now checks `IL2CPPChainloader.Instance.Plugins` for `com.fika.headless`.

## Build & test

- `dotnet build Corter-ModSync.sln -c Release` builds everything on Windows (the Updater is
  `net10.0-windows`, so a Linux host cannot build the whole solution - `NETSDK1100`).
- Tests: `dotnet test ModSync.Tests/ModSync.Tests.csproj -c Release` and
  `dotnet test ModSync.Server.Tests/ModSync.Server.Tests.csproj -c Release`. Both are green as of the 5.0
  port (70 + 109).
- **CI (`ci.yml`) runs on `windows-latest`** for pushes/PRs to `SPT4.0.x`, `SPT4.1.x` and `SPT5.0.x`.
  **CI is the authoritative correctness gate.**
- The old CLAUDE.md carried a long section about this repo being developed on a Linux container with PID
  limits. That is historical: the 5.0 line is developed on Windows against a real install.

### What the tests can and cannot tell you

The tests cover the pure logic (hashing, diffing, globs, migration, JSON round-trips). They cannot validate
anything that touches the game: patches, the IMGUI windows, IL2CPP interop. For that:

1. Build, copy the plugin to `<game>/BepInEx/plugins/Corter-ModSync/`, and launch once to let BepInEx
   generate `BepInEx/interop` (first launch only, takes minutes).
2. Start the server alone to check the server half - it writes `SPT_Runtime/user/mods/Corter-ModSync/config.jsonc`
   on first boot and logs `Corter-ModSync: server mod loaded (vX). Listening on /modsync/*`.
3. Check `BepInEx/LogOutput.log` for the plugin's load line and for any `SPT####` diagnostics from the
   IL2CPP analyzers.

## Releasing

`release.yml` is **tag-triggered** (`v*`); tagging only builds + publishes the zip, it does NOT re-run tests - so **CI must be green on the branch HEAD before you tag.** Steps:
1. Push changes to `SPT5.0.x`, wait for CI green.
2. Bump the version in **all five places** - missing one isn't fatal but shows up in logs as the wrong build (e.g. `Loaded 1 patcher method from [Corter-ModSync-Prepatch 0.14.0.0]` after a 0.14.1 deploy):
   - `ModSync.Server/ModSyncMod.cs` - `Version`
   - `ModSync/Properties/AssemblyInfo.cs` - `AssemblyVersion` + `AssemblyFileVersion`
   - `ModSync/Plugin.cs` - the `[BepInPlugin(...)]` attribute
   - `ModSync.Patcher/ModSync.Patcher.csproj` - `Version` + `AssemblyVersion` + `FileVersion`
   - `ModSync.Updater/ModSync.Updater.csproj` - `Version`

   The patcher also carries its version in `[PatcherPluginInfo]` in `ModSync.Patcher/Patcher.cs`.

   Verify with: `grep -rn "0\.14\.[0-9]" --include=*.cs --include=*.csproj . | grep -viE "/bin/|/obj/|test"`
   (the 5.0 line is versioned `0.14.x`; 4.1 is `0.13.x`, 4.0 is `0.12.x` - the major tracks the SPT line)

   Then update the `release.yml` body (see its "UPDATE BEFORE TAGGING" note).
3. `git tag vX.Y.Z && git push --tags` (use `-preN` suffix for a pre-release trial). Release workflow attaches the zip.
