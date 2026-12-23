# References

**This folder is empty on purpose.** It used to hold the SPT/EFT/Unity/BSG DLLs the net472 client plugin
compiled against. SPT 5.0 removed that job entirely.

## Where the assemblies live now

| What | Where it comes from |
|---|---|
| Hollowed game assemblies (`Assembly-CSharp`, `Comfort`, `Il2Cppmscorlib`, …) | `EscapeFromTushonka.GameLibs` NuGet package |
| Unity engine modules | `UnityEngine.Modules.IL2CPP`, a dependency of the same package |
| SPT client modules (`SPTushonka.Common/Core/Custom/Reflection/SinglePlayer`) | `SPTushonka.Modules` NuGet package |
| BepInEx 6 + HarmonyX + Il2CppInterop | `BepInEx.Unity.IL2CPP` NuGet package |

All four come from the SP-Tushonka feed (`https://nuget.sp-tushonka.com/v3/index.json`), configured in
`../nuget.config`. `ModSync/ModSync.csproj` references them with `IncludeAssets="compile"` and
`PrivateAssets="all"`, so they are compile-time only and never reach the plugin output.

## Why this is better

- **Nothing to copy by hand.** The old workflow was "update SPT, re-copy `Managed/` and `plugins/spt/`, hope
  the ABI still matches". Now a client update is a version bump in one csproj.
- **The package is pinned to a client build.** `1.3.5.1-48982.8` means client 1.3.5.1, build 48982, package
  revision 8. The API you compile against is exactly the API the game ships.
- **No game files in git.** The hollowed assemblies are reference-only (no method bodies), published by SPT
  rather than extracted from a copyrighted install by whoever happened to build last.

## At runtime

The plugin binds to `BepInEx/interop/*.dll`, which BepInEx **generates on the first game launch** (and
regenerates after every client or BepInDXX update). That folder is per-install and never shipped.

## If you are looking for the 4.1 instructions

They are history now - check out `SPT4.1.x` and read the file there. The old `Managed/` folder does not even
exist in a 5.0 install: EFT 1.3 is IL2CPP, so the game's managed code lives in `GameAssembly.dll`, and this
repo's client no longer compiles against any file from the game directory.

## IL2CPP porting notes

`CLAUDE.md` has the summary of what changed for client mods, with links to the wiki pages it came from
(`Porting Client Mods from SPT 4.1 to 5.0`, `Working with IL2CPP`).
