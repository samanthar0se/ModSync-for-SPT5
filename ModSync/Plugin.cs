using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Utils;
using EFT.UI;
using ModSync.UI;
using ModSync.Utility;
using SPTushonka.Common.Utils;
using SPTushonka.Reflection.Il2Cpp;
using UnityEngine;

namespace ModSync;

using SyncPathFileList = Dictionary<string, List<string>>;
using SyncPathModFiles = Dictionary<string, Dictionary<string, ModFile>>;

/// <summary>
/// BepInEx 6 loads plugins onto the .NET 10 CoreCLR, and the base class there is a plain object
/// (<see cref="BasePlugin"/>), not a Unity component. That single fact drives the shape of this
/// file: no Awake/Start/Update/OnGUI here, and no coroutines here - all of that lives on
/// <see cref="Runner"/>, which Load() adds to the chainloader's GameObject.
///
/// The dependency on `com.sptushonka.core` is what orders us after SPT's core module. That module
/// also installs the main-thread dispatcher, so an await that starts on the main thread resumes
/// there instead of on a pool thread - which matters, because most of what this mod touches
/// (UI, files under the game folder while Unity holds handles) is main-thread affine.
/// </summary>
[BepInPlugin("corter.modsync", "Corter ModSync", "0.14.0")]
[BepInDependency("com.sptushonka.core")]
public class Plugin : BasePlugin
{
    public static Plugin Instance;

    /// <summary>
    /// Component host for everything that has to run on a Unity object. BepInEx's
    /// `AddComponent&lt;T&gt;()` attaches it to the chainloader's own GameObject, which lives for
    /// the whole process, so the coroutine and the IMGUI windows survive scene loads.
    /// </summary>
    private Runner runner;

    /// <summary>
    /// This plugin's BepInPlugin attribute. BepInEx 6 dropped the `Info` property that
    /// BaseUnityPlugin exposed, so the metadata is fetched once here and read from the field.
    /// </summary>
    private BepInPlugin metadata;

    private static readonly string MODSYNC_DIR = Path.Combine(Directory.GetCurrentDirectory(), "ModSync_Data");
    private static readonly string PENDING_UPDATES_DIR = Path.Combine(MODSYNC_DIR, "PendingUpdates");
    private static readonly string PREVIOUS_SYNC_PATH = Path.Combine(MODSYNC_DIR, "PreviousSync.json");
    private static readonly string LOCAL_HASHES_PATH = Path.Combine(MODSYNC_DIR, "LocalHashes.json");
    private static readonly string REMOVED_FILES_PATH = Path.Combine(MODSYNC_DIR, "RemovedFiles.json");
    private static readonly string LOCAL_EXCLUSIONS_PATH = Path.Combine(MODSYNC_DIR, "Exclusions.jsonc");
    private static readonly string LEGACY_EXCLUSIONS_PATH = Path.Combine(MODSYNC_DIR, "Exclusions.json");
    private static readonly string UPDATER_PATH = Path.Combine(Directory.GetCurrentDirectory(), "ModSync.Updater.exe");

    /// <summary>
    /// The Updater's path in WIRE form (game-root-relative), i.e. how it appears as a key in
    /// the server's file list. Server-side it's <c>../ModSync.Updater.exe</c>; the leading
    /// <c>../</c> is stripped by PathExt.ToWirePath before it reaches us.
    /// </summary>
    private const string UPDATER_WIRE_PATH = "ModSync.Updater.exe";


    /// <summary>
    /// True when the server runs a different ModSync version than this plugin. When set, this
    /// run syncs ONLY ModSync's own components and then restarts, so the NEXT launch evaluates
    /// the server's config with matching code.
    ///
    /// Why this matters: an outdated plugin cannot be trusted to interpret a newer server's
    /// config. v0.12.6 added opt-in carve-outs and baseFiles, and a v0.12.5 client reading that
    /// config concluded a mod it should have left alone had been deleted server-side - and
    /// offered to remove it, with none of the safety checks that shipped alongside the feature.
    /// Upstream only logged a warning here and carried on; this makes the warning mean something.
    /// </summary>
    private bool selfUpdatePending;

    /// <summary>
    /// Content written to a fresh <c>ModSync_Data/Exclusions.jsonc</c> on first run.
    /// Same template for player and headless installs - no hardcoded mod names. The
    /// in-file comment header explains the semantic so admins/players can hand-edit
    /// the file without consulting docs.
    ///
    /// <c>@"..."</c> is a verbatim string literal: backslashes are taken literally,
    /// and the only escape sequence is <c>""</c> for a single double-quote.
    /// </summary>
    private const string EXCLUSIONS_SEED_TEMPLATE = @"// Personal denylist - paths or globs ModSync should NOT install or keep
// installed on this machine. Applied on top of the server's exclusions.
//
// Semantics:
//   - If ModSync previously installed a listed file, it will be REMOVED
//     on next sync.
//   - If you copied the file in by hand (ModSync never installed it),
//     ModSync leaves it alone - only files ModSync installed are touched.
//   - Listed files won't be downloaded going forward.
//
// On a Fika headless install this file is usually EMPTY - the server's
// `headlessIncludes` allowlist controls what reaches headless. Use this
// file only for per-install overrides on top of the allowlist.
//
// Edits to this file are read at game startup, not live - restart EFT
// to apply.
//
// You do NOT need to list ModSync's own components here. The headless-only
// patcher appears as its own toggle in the F12 menu (untick it to remove it),
// and a headless drops the desktop-only Updater.exe by itself.
//
// Examples (delete the empty array below and replace with your own):
//   ""BepInEx/plugins/NoInsurance.dll"",
//   ""BepInEx/plugins/HollywoodGraphics/**""
[]
";

    // Configuration
    private Dictionary<string, ConfigEntry<bool>> configSyncPathToggles;
    private ConfigEntry<bool> configDeleteRemovedFiles;

    private List<SyncPath> syncPaths = [];
    private SyncPathModFiles remoteModFiles = [];
    private SyncPathModFiles previousSync = [];
    private List<string> localExclusions = [];

    private SyncPathFileList addedFiles = [];
    private SyncPathFileList updatedFiles = [];
    private SyncPathFileList removedFiles = [];
    private SyncPathFileList createdDirectories = [];

    private List<Task> downloadTasks = [];

    private bool pluginFinished;
    private int downloadCount;
    private int totalDownloadCount;

    private Server server;
    private CancellationTokenSource cts = new();

    /// <summary>
    /// The rest of the mod logs through this static field; BepInEx 6's `Log` is an instance
    /// member, so Load() points this at it. Initialised eagerly so that code reachable without a
    /// loaded plugin (the migrator, in tests) still has somewhere to write instead of
    /// NullReferenceing.
    /// </summary>
    public static ManualLogSource Logger = BepInEx.Logging.Logger.CreateLogSource("ModSync");

    private int UpdateCount =>
        ProcessedSyncPaths
            .Select(syncPath =>
                addedFiles[syncPath.path].Count
                + updatedFiles[syncPath.path].Count
                + (configDeleteRemovedFiles.Value || syncPath.enforced ? removedFiles[syncPath.path].Count : 0)
                + createdDirectories[syncPath.path].Count
            )
            .Sum();
    /// <summary>
    /// True when this BepInEx instance is loaded inside a Fika headless client. The
    /// Server class also reads this to append `?headless=1` to relevant endpoints.
    /// `public` (was `private`) so Server.cs can read it; otherwise unchanged.
    /// </summary>
    public static bool IsHeadless => IL2CPPChainloader.Instance.Plugins.ContainsKey("com.fika.headless");

    /// <summary>
    /// This plugin's version, as announced to the server on /modsync/paths so it can decide
    /// whether we're safe to hand the full config to. `public` so Server.cs can read it.
    /// </summary>
    public static string PluginVersion => MetadataHelper.GetMetadata(typeof(Plugin)).Version.ToString();

    /// <summary>
    /// Mirrors a line into ModSync_Data/ModSync.log. Used for one-shot events a player may only
    /// question days later, by which point BepInEx has overwritten LogOutput.log several times.
    /// </summary>
    private static void AppendToModSyncLog(string message) =>
        ModSyncLog.Append(Directory.GetCurrentDirectory(), "Plugin", message);

    /// <summary>
    /// True if this syncpath's files already exist on the client. Used to seed an opt-in
    /// toggle's DEFAULT to the installed state, so a mod the player already has isn't
    /// defaulted off and immediately flagged for removal. Only affects the first bind.
    /// </summary>
    private static bool IsInstalledLocally(string relPath)
    {
        var full = Path.Combine(Directory.GetCurrentDirectory(), relPath);
        if (File.Exists(full))
            return true;
        return Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any();
    }
    /// <summary>
    /// An "optional" path is one the player genuinely chooses, and only these get a working
    /// F12 checkbox - everything else is shown for transparency but drawn as text (see
    /// <see cref="InfoOnlyDrawer"/>). Two ways to be one:
    ///   • <c>enabled:false</c> - opt-in, the toggle starts unticked
    ///   • <c>optional:true</c> - the admin marked it player-choosable; <c>enabled</c> then
    ///     only decides whether the toggle starts ticked
    /// Either way the server has the final say: <c>enforced</c> paths are never a choice.
    /// </summary>
    private static bool IsOptional(SyncPath syncPath) =>
        (syncPath.optional || !syncPath.enabled)
        && !syncPath.enforced;

    /// <summary>
    /// Which syncpaths appear in the F12 menu at all. Three kinds earn a place:
    ///   • opt-in mods - the player's actual choices, drawn as real checkboxes
    ///   • enforced paths - shown read-only so a player can SEE what the server pins
    ///   • ModSync's own components - same, so the mod isn't invisible in its own menu
    ///
    /// Everything else (the ../BepInEx/plugins|patchers|config catch-alls, and any other
    /// enabled:true path) is hidden: it's neither a choice nor a server-pinned guarantee, so
    /// listing it is noise. Those are opted out of per-machine via ModSync_Data/Exclusions.jsonc,
    /// which the F12 menu can't affect anyway.
    /// </summary>
    private static bool IsVisibleInMenu(SyncPath syncPath) =>
        IsOptional(syncPath)
        || syncPath.enforced
        || Builtins.IsBuiltinWirePath(syncPath.path);

    /// <summary>
    /// Draws a visible-but-not-selectable path as a short explainer instead of a checkbox, so
    /// the menu stays informative without offering toggles that do nothing. ConfigurationManager
    /// calls this in place of the normal control.
    ///
    /// The text deliberately omits the mod's name - ConfigurationManager already prints it in
    /// the left-hand column, so repeating it just reads as a stutter.
    /// </summary>
    private static Action<ConfigEntryBase> InfoOnlyDrawer(SyncPath syncPath)
    {
        var text = syncPath.enforced
            ? "Enforced by the server - always installed."
            : "Installed by default - opt out via ModSync_Data/Exclusions.jsonc.";

        return _ => GUILayout.Label(text, GUILayout.ExpandWidth(true));
    }

    // Players pick opt-in mods via the F12 toggles. A headless has no F12 and is driven purely
    // by the server-side recipe (headlessIncludes / headlessManagedIncludes / enforced /
    // exclusions), so it ignores the toggles entirely and syncs every configured path - the
    // server does the filtering. This keeps headlessIncludes authoritative instead of being
    // silently overridden by a toggle the headless can't reach.
    private List<SyncPath> EnabledSyncPaths =>
        // Version mismatch: restrict this run to ModSync's own components. Everything
        // downstream (local hash, remote request, diff, removals) works off this set, so
        // limiting it here is enough to make the whole run a self-update.
        selfUpdatePending
        ? syncPaths.Where(sp => Builtins.IsBuiltinWirePath(sp.path)).ToList()
        : IsHeadless
            // `headless:false` is the one thing a headless still honours - it's how an admin
            // marks a mod player-only (GPU-specific, UI-only, …). The server already omits
            // these from a headless response; filtering here too keeps the client from asking
            // for something it will never be given.
            ? syncPaths.Where(syncPath => syncPath.headless).ToList()
            : syncPaths.Where(syncPath => configSyncPathToggles[syncPath.path].Value || syncPath.enforced).ToList();

    /// <summary>
    /// Opt-in paths the player has UN-checked that ModSync previously installed (they have a
    /// PreviousSync entry). These get compared with an empty remote so their ModSync-installed
    /// files are UNINSTALLED - the toggle acts as a real install/remove switch. A path never
    /// synced by ModSync isn't here (not in PreviousSync), so hand-installed mods are left alone.
    /// Headless has no toggles, so nothing is "deselected" there.
    /// </summary>
    private List<SyncPath> DeselectedSyncPaths =>
        // Never uninstall anything during a self-update run - that decision belongs to the
        // NEW plugin, on the next launch, with the current safety checks in place.
        selfUpdatePending || IsHeadless
            ? []
            : syncPaths.Where(syncPath =>
                !syncPath.enforced
                && !configSyncPathToggles[syncPath.path].Value
                && previousSync.ContainsKey(syncPath.path)).ToList();

    /// <summary>
    /// The full set the diff/compare + apply operate on: everything to keep in sync
    /// (<see cref="EnabledSyncPaths"/>) PLUS anything just deselected that we need to uninstall
    /// (<see cref="DeselectedSyncPaths"/>). The server is only asked for the enabled set, so
    /// deselected paths get an empty remote → the removal logic uninstalls what we installed.
    /// </summary>
    private List<SyncPath> ProcessedSyncPaths => EnabledSyncPaths.Concat(DeselectedSyncPaths).ToList();

    private bool SilentMode =>
        IsHeadless
        || ProcessedSyncPaths.All(syncPath =>
            syncPath.silent
            || (
                addedFiles[syncPath.path].Count == 0
                && updatedFiles[syncPath.path].Count == 0
                && (!(configDeleteRemovedFiles.Value || syncPath.enforced) || removedFiles[syncPath.path].Count == 0)
                && createdDirectories[syncPath.path].Count == 0
            )
        );

    private bool NoRestartMode =>
        ProcessedSyncPaths.All(syncPath =>
            !syncPath.restartRequired
            || (
                addedFiles[syncPath.path].Count == 0
                && updatedFiles[syncPath.path].Count == 0
                && (!(configDeleteRemovedFiles.Value || syncPath.enforced) || removedFiles[syncPath.path].Count == 0)
                && createdDirectories[syncPath.path].Count == 0
            )
        );

    private void AnalyzeModFiles(SyncPathModFiles localModFiles)
    {
        Sync.CompareModFiles(
            Directory.GetCurrentDirectory(),
            ProcessedSyncPaths,
            localModFiles,
            remoteModFiles,
            previousSync,
            out addedFiles,
            out updatedFiles,
            out removedFiles,
            out createdDirectories
        );

        Logger.LogInfo($"Found {UpdateCount} files to download.");
        Logger.LogInfo($"- {addedFiles.SelectMany(path => path.Value).Count()} added");
        Logger.LogInfo($"- {updatedFiles.SelectMany(path => path.Value).Count()} updated");
        if (removedFiles.Count > 0)
            Logger.LogInfo($"- {removedFiles.SelectMany(path => path.Value).Count()} removed");

        if (UpdateCount > 0)
        {
            if (SilentMode)
                Task.Run(() => SyncMods(addedFiles, updatedFiles, createdDirectories));
            else
                updateWindow.Show();
        }
        else
            WriteModSyncData();
    }

    private void SkipUpdatingMods()
    {
        var enforcedAddedFiles = EnabledSyncPaths.ToDictionary(
            syncPath => syncPath.path,
            syncPath => syncPath.enforced ? addedFiles[syncPath.path] : [],
            StringComparer.OrdinalIgnoreCase
        );

        var enforcedUpdatedFiles = EnabledSyncPaths.ToDictionary(
            syncPath => syncPath.path,
            syncPath => syncPath.enforced ? updatedFiles[syncPath.path] : [],
            StringComparer.OrdinalIgnoreCase
        );

        var enforcedCreatedDirectories = EnabledSyncPaths.ToDictionary(
            syncPath => syncPath.path,
            syncPath => syncPath.enforced ? createdDirectories[syncPath.path] : [],
            StringComparer.OrdinalIgnoreCase
        );

        if (
            enforcedAddedFiles.Values.Any(files => files.Any())
            || enforcedUpdatedFiles.Values.Any(files => files.Any())
            || enforcedCreatedDirectories.Values.Any(files => files.Any())
        )
        {
            Task.Run(() => SyncMods(enforcedAddedFiles, enforcedUpdatedFiles, enforcedCreatedDirectories));
        }
        else
        {
            pluginFinished = true;
            updateWindow.Hide();
        }
    }

    private async Task SyncMods(SyncPathFileList filesToAdd, SyncPathFileList filesToUpdate, SyncPathFileList directoriesToCreate)
    {
        updateWindow.Hide();

        if (!Directory.Exists(PENDING_UPDATES_DIR))
            Directory.CreateDirectory(PENDING_UPDATES_DIR);

        foreach (var syncPath in EnabledSyncPaths)
        {
            foreach (var dir in directoriesToCreate[syncPath.path])
            {
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch (Exception e)
                {
                    Logger.LogError("Failed to create empty directories: " + e);
                }
            }
        }

        downloadCount = 0;
        totalDownloadCount = 0;

        // Conservative parallel-download cap. Upstream used 8; we dropped it because
        // slow uplinks + Mono's TLS stack proved fragile under heavy concurrency
        // (handshakes timing out, retry storms not recovering). 2 is plenty when the
        // shared HttpClient + connection pool keep TCP/TLS sessions warm.
        var limiter = new SemaphoreSlim(2);
        var filesToDownload = EnabledSyncPaths
            .Select((syncPath) => new KeyValuePair<string, List<string>>(syncPath.path, [.. filesToAdd[syncPath.path], .. filesToUpdate[syncPath.path]]))
            .ToDictionary((kvp) => kvp.Key, (kvp) => kvp.Value);

        Logger.LogInfo($"Starting download of {UpdateCount} files.");
        downloadTasks = EnabledSyncPaths
            .SelectMany(syncPath =>
                filesToDownload.TryGetValue(syncPath.path, out var pathFilesToDownload)
                    ? pathFilesToDownload.Select(file =>
                        server.DownloadFile(file, syncPath.restartRequired ? PENDING_UPDATES_DIR : Directory.GetCurrentDirectory(), limiter, cts.Token)
                    )
                    : []
            )
            .ToList();

        totalDownloadCount = downloadTasks.Count;

        if (!IsHeadless)
            progressWindow.Show();

        while (downloadTasks.Count > 0 && !cts.IsCancellationRequested)
        {
            var task = await Task.WhenAny(downloadTasks);

            try
            {
                await task;
            }
            catch (Exception e)
            {
                if (e is TaskCanceledException && cts.IsCancellationRequested)
                    continue;

                cts.Cancel();
                progressWindow.Hide();
                if (!IsHeadless)
                    downloadErrorWindow.Show();
            }

            downloadTasks.Remove(task);
            downloadCount++;
        }

        downloadTasks.Clear();
        progressWindow.Hide();

        Logger.LogInfo("Download of files finished.");

        if (!cts.IsCancellationRequested)
        {
            WriteModSyncData();

            if (NoRestartMode)
            {
                Directory.Delete(PENDING_UPDATES_DIR, true);
                pluginFinished = true;
            }
            else if (!IsHeadless)
                restartWindow.Show();
            else
                StartUpdaterProcess();
        }
    }

    private async Task CancelUpdatingMods()
    {
        progressWindow.Hide();
        cts.Cancel();

        await Task.WhenAll(downloadTasks);

        Directory.Delete(PENDING_UPDATES_DIR, true);
        pluginFinished = true;
    }

    private void WriteModSyncData()
    {
        // PreviousSync records what the server last offered, and it's the ONLY thing that
        // licenses a removal - no entry for a path means nothing under it can be removed.
        //
        // A self-update run only ever sees ModSync's own components, so writing remoteModFiles
        // wholesale would erase every other path's record and leave the next launch unable to
        // remove anything (un-ticking a mod would silently do nothing for one boot). Merge
        // instead: refresh the paths this run actually covered, keep the rest untouched.
        var syncData = selfUpdatePending ? Sync.MergePreviousSync(previousSync, remoteModFiles) : remoteModFiles;

        VFS.WriteTextFile(PREVIOUS_SYNC_PATH, Json.Serialize(syncData));
        if (ProcessedSyncPaths.Any(syncPath => (configDeleteRemovedFiles.Value || syncPath.enforced) && removedFiles[syncPath.path].Count != 0))
            VFS.WriteTextFile(REMOVED_FILES_PATH, Json.Serialize(removedFiles.SelectMany(kvp => kvp.Value).ToList()));
    }


    private void StartUpdaterProcess()
    {
        if (IsHeadless)
        {
            // Plugin DLLs are already loaded into memory by the time this runs - attempting
            // File.Copy(overwrite:true) throws IOException("File has a user-mapped section").
            // Corter-ModSync-Prepatch (BepInEx/patchers/) applies PendingUpdates at preloader
            // stage on the next boot, before any DLLs are locked, so just quit here.
            Logger.LogInfo("ModSync: headless - update staged, restarting for patcher to apply.");

            // Application.Quit is a Unity API and SPT 5.0 enforces main-thread access. This path
            // is reached from SyncMods, which runs on a Task.Run continuation - on 4.1's Mono
            // runtime that happened to work; on IL2CPP it would throw ("This operation must run
            // on the Unity main thread") and the headless would sit there instead of restarting.
            MainThread.Post(Application.Quit);
            return;
        }

        List<string> options = [];
        Logger.LogInfo($"Starting Updater with arguments {string.Join(" ", options)} {Process.GetCurrentProcess().Id}");
        var updaterStartInfo = new ProcessStartInfo
        {
            FileName = UPDATER_PATH,
            Arguments = string.Join(" ", options) + " " + Process.GetCurrentProcess().Id,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var updaterProcess = new Process { StartInfo = updaterStartInfo };
        updaterProcess.Start();
        Application.Quit();
    }

    private IEnumerator StartPlugin()
    {
        cts = new CancellationTokenSource();
        // Leftover update data at this point means the apply step couldn't finish
        // (Updater on desktop, preloader patcher on headless). Both write to the same
        // ModSync_Data/ModSync.log, so one message covers both platforms.
        if (Directory.Exists(PENDING_UPDATES_DIR) || File.Exists(REMOVED_FILES_PATH))
            Logger.LogWarning(
                "ModSync found a previous update that could not be fully applied. Check 'ModSync_Data/ModSync.log' for details. Attempting to continue."
            );

        Logger.LogDebug("Fetching server version");
        var versionTask = server.GetModSyncVersion();
        yield return WaitFor(versionTask);
        try
        {
            var version = versionTask.Result;

            Logger.LogInfo($"ModSync found server version: {version}");

            selfUpdatePending = version != metadata.Version.ToString();
            if (selfUpdatePending)
                Logger.LogWarning(
                    $"ModSync server version ({version}) does not match this plugin ({metadata.Version}). "
                    + "Updating ModSync itself first - mods will sync on the next launch.");
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error requesting server version. Please ensure the server mod is properly installed and try again."
            );
            yield break;
        }

        Logger.LogDebug("Fetching sync paths");
        var syncPathTask = server.GetModSyncPaths();
        yield return WaitFor(syncPathTask);
        try
        {
            syncPaths = syncPathTask.Result;
            Logger.LogInfo($"ModSync: fetched {syncPaths.Count} sync paths from server.");
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error requesting sync paths. Please ensure the server mod is properly installed and try again."
            );
            yield break;
        }

        Logger.LogDebug("Processing sync paths");
        foreach (var syncPath in syncPaths)
        {
            if (Path.IsPathRooted(syncPath.path))
            {
                IL2CPPChainloader.Instance.DependencyErrors.Add(
                    $"Could not load {metadata.Name} due to invalid sync path. Paths must be relative to SPT server root! Invalid path '{syncPath.path}'"
                );
                yield break;
            }

            if (!Path.GetFullPath(syncPath.path).StartsWith(Directory.GetCurrentDirectory()))
            {
                IL2CPPChainloader.Instance.DependencyErrors.Add(
                    $"Could not load {metadata.Name} due to invalid sync path. Paths must be within SPT server root! Invalid path '{syncPath.path}'"
                );
                yield break;
            }
        }

        Logger.LogDebug("Running migrator");
        new Migrator(Directory.GetCurrentDirectory(), message => Logger.LogWarning(message)).TryMigrate(pluginVersion, syncPaths);

        Logger.LogDebug("Loading syncPath configs");

        // Bring forward any choice saved under a syncpath's NAME before binding anything, so a
        // server-side rename doesn't silently reset the player's toggles. See Migrator.
        var carriedToggles = Migrator.CarryToggleValues(Config, syncPaths, message =>
        {
            Logger.LogInfo(message);
            AppendToModSyncLog(message);
        });

        try
        {
            configSyncPathToggles = syncPaths
                .Select(syncPath => new KeyValuePair<string, ConfigEntry<bool>>(
                    syncPath.path,
                    Config.Bind(
                        "Synced Paths",
                        // Keyed by PATH, which identifies what is actually synced and survives the
                        // admin relabelling an entry. The friendly name is what the player SEES,
                        // via DispName below.
                        syncPath.path.Replace("\\", "/"),
                        // Seed the toggle DEFAULT from the installed state: an opt-in mod the
                        // player already has defaults to CHECKED (kept, not flagged for removal);
                        // one they don't have defaults to unchecked. `enabled:true` paths stay on.
                        // Only the FIRST bind uses this default - the saved value wins afterwards,
                        // including one carried over from this path's old name-keyed entry.
                        carriedToggles.TryGetValue(syncPath.path, out var carried)
                            ? carried
                            : syncPath.enabled || (!IsHeadless && IsInstalledLocally(syncPath.path)),
                        new ConfigDescription(
                            $"Should the mod attempt to sync files from {syncPath.path.Replace("\\", "/")}",
                            null,
                            new ConfigurationManagerAttributes
                            {
                                // The row is keyed by path but LABELLED with the admin's name, so
                                // relabelling a mod changes what players read without touching
                                // what they chose.
                                DispName = syncPath.name,
                                // Opt-in mods, enforced paths and ModSync's own components are
                                // shown (see IsVisibleInMenu); the catch-alls are not. Of those
                                // shown, only opt-in paths are an actual choice, so they keep a
                                // real checkbox - the rest are drawn as a one-line explainer
                                // with no control, rather than a dead checkbox to click at.
                                Browsable = IsVisibleInMenu(syncPath),
                                ReadOnly = !IsOptional(syncPath),
                                HideDefaultButton = !IsOptional(syncPath),
                                CustomDrawer = IsOptional(syncPath) ? null : InfoOnlyDrawer(syncPath),
                            }
                        )
                    )
                ))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }
        catch (Exception e)
        {
            Logger.LogError($"Error binding sync path configs. This is likely a bug with ModSync. Please report it in the FIKA discord.\n{e}");
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error binding sync path configs. Please check your server configuration and try again."
            );
        }

        Logger.LogDebug("Loading previous sync data");
        try
        {
            previousSync = VFS.Exists(PREVIOUS_SYNC_PATH) ? Json.Deserialize<SyncPathModFiles>(VFS.ReadTextFile(PREVIOUS_SYNC_PATH)) : [];
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to malformed previous sync data. Please check ModSync_Data/PreviousSync.json for errors or delete it, and try again."
            );
            yield break;
        }

        // Per-install denylist - paths/globs the user (or admin, on a headless instance)
        // doesn't want ModSync to install or keep installed on this machine. Same file
        // and semantics for both player and headless. See EXCLUSIONS_SEED_TEMPLATE for
        // the in-file explanation written to the seed.
        //
        // First-run handling:
        //   1. Legacy v0.12.0 installs may have ModSync_Data/Exclusions.json (no 'c').
        //      Rename it in place so the user's existing list survives the format change.
        //   2. Otherwise, seed an empty array with the comment header.
        Logger.LogDebug("Loading local exclusions");
        if (!VFS.Exists(LOCAL_EXCLUSIONS_PATH))
        {
            if (VFS.Exists(LEGACY_EXCLUSIONS_PATH))
            {
                try
                {
                    File.Move(LEGACY_EXCLUSIONS_PATH, LOCAL_EXCLUSIONS_PATH);
                    Logger.LogInfo("ModSync: migrated legacy Exclusions.json → Exclusions.jsonc.");
                }
                catch (Exception e)
                {
                    Logger.LogWarning($"ModSync: could not migrate Exclusions.json → .jsonc, will read legacy file in place: {e.Message}");
                }
            }
            else
            {
                try
                {
                    VFS.WriteTextFile(LOCAL_EXCLUSIONS_PATH, EXCLUSIONS_SEED_TEMPLATE);
                }
                catch (Exception e)
                {
                    Logger.LogError(e);
                    IL2CPPChainloader.Instance.DependencyErrors.Add(
                        $"Could not load {metadata.Name} due to error writing local exclusions file. Please check BepInEx/LogOutput.log for more information."
                    );
                    yield break;
                }
            }
        }

        // Whichever file actually exists wins. Newtonsoft (via SPT's Json helper) skips
        // // and /* */ comments natively, so .jsonc content parses fine through the same
        // call we used for plain .json.
        var exclusionsFilePath = VFS.Exists(LOCAL_EXCLUSIONS_PATH) ? LOCAL_EXCLUSIONS_PATH : LEGACY_EXCLUSIONS_PATH;
        try
        {
            localExclusions = VFS.Exists(exclusionsFilePath) ? Json.Deserialize<List<string>>(VFS.ReadTextFile(exclusionsFilePath)) : [];
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to malformed local exclusion data. Please check ModSync_Data/Exclusions.jsonc for errors or delete it, and try again."
            );
            yield break;
        }

        // A headless never runs ModSync.Updater.exe (the patcher applies its updates), so the
        // file is pure dead weight there. Drop it unconditionally: excluding it keeps the next
        // sync from pulling it back (it's non-enforced for headless, see ResolveEnforced), and
        // the direct delete covers a FRESH install where the exe shipped in the zip and was
        // never tracked in PreviousSync - the removal path alone would never touch it. Nothing
        // loads the exe on headless, so it's never locked.
        if (IsHeadless)
        {
            localExclusions.Add(UPDATER_WIRE_PATH);
            try
            {
                if (File.Exists(UPDATER_PATH))
                {
                    File.Delete(UPDATER_PATH);
                    Logger.LogInfo("ModSync: headless - removed unused ModSync.Updater.exe.");
                }
            }
            catch (Exception e)
            {
                // Non-fatal: a leftover exe is harmless, so never block startup over it.
                Logger.LogWarning($"ModSync: could not remove unused ModSync.Updater.exe: {e.Message}");
            }
        }

        Logger.LogDebug("Fetching exclusions");

        List<string> exclusions;
        var exclusionsTask = server.GetModSyncExclusions();
        yield return WaitFor(exclusionsTask);
        try
        {
            exclusions = exclusionsTask.Result;
            Logger.LogInfo($"ModSync: fetched {exclusions.Count} exclusions from server.");
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error requesting exclusions. Please ensure the server mod is properly installed and try again."
            );
            yield break;
        }

        // Regular clients draw the sync windows (update/progress/restart) on top of
        // Tarkov's main menu, so we wait until CommonUI is up before continuing.
        // Fika.Headless skips the menu entirely (it uses PROFILE_ID to authenticate
        // and goes straight to its WebSocket loop), so CommonUI never instantiates
        // and this WaitUntil would yield forever. Skipping is safe because every
        // UI call further down is already gated on !IsHeadless (SilentMode kicks
        // in at AnalyzeModFiles, downstream windows early-exit, etc).
        if (IsHeadless)
            Logger.LogInfo("ModSync: headless detected, skipping CommonUI gate.");
        else
            yield return WaitUntilTrue(() => MonoBehaviourSingleton<CommonUI>.Instantiated);

        Logger.LogDebug("Hashing local files");
        var localModFilesTask = Sync.HashLocalFiles(
            Directory.GetCurrentDirectory(),
            syncPaths, // ALL paths, so disabled overrides claim (carve out) their own files
            exclusions.Select(Glob.Create).ToList(),
            // Must match ProcessedSyncPaths membership. Headless treats every path as active;
            // players use toggle/enforced, PLUS any deselected path they previously synced (so
            // its local files are hashed and can be uninstalled).
            isActive: syncPath => IsHeadless || configSyncPathToggles[syncPath.path].Value || syncPath.enforced || previousSync.ContainsKey(syncPath.path)
        );

        yield return WaitFor(localModFilesTask);

        // Unity coroutines swallow exceptions thrown from inside their body, including
        // the rethrow that happens when reading `task.Result` on a faulted Task.
        // We catch explicitly here so failures surface in the log instead of dying silently.
        SyncPathModFiles localModFiles;
        try
        {
            localModFiles = localModFilesTask.Result;
        }
        catch (Exception e)
        {
            Logger.LogError($"ModSync: HashLocalFiles threw - {e.GetType().Name}: {e.Message}");
            Logger.LogError(e.ToString());
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error hashing local files. Please check BepInEx/LogOutput.log."
            );
            yield break;
        }

        VFS.WriteTextFile(LOCAL_HASHES_PATH, Json.Serialize(localModFiles));

        Logger.LogDebug("Fetching remote file hashes");
        var remoteHashesTask = server.GetRemoteModFileHashes(EnabledSyncPaths);
        yield return WaitFor(remoteHashesTask);
        try
        {
            var remoteHashes = remoteHashesTask.Result;

            var localExclusionsForRemote = localExclusions.Select(Glob.CreateNoEnd).ToList();
            remoteModFiles = ProcessedSyncPaths
                .Select(
                    (syncPath) =>
                    {
                        // Deselected paths were NOT requested from the server (only EnabledSyncPaths
                        // is), so they get an empty remote - that's what makes GetRemovedFiles
                        // uninstall the files ModSync previously installed for them.
                        if (!remoteHashes.TryGetValue(syncPath.path, out var remotePathHashes))
                            return new KeyValuePair<string, Dictionary<string, ModFile>>(
                                syncPath.path, new Dictionary<string, ModFile>(StringComparer.OrdinalIgnoreCase));

                        if (!syncPath.enforced)
                            remotePathHashes = remotePathHashes
                                .Where((kvp) => !Sync.IsExcluded(localExclusionsForRemote, kvp.Key))
                                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);

                        return new KeyValuePair<string, Dictionary<string, ModFile>>(syncPath.path, remotePathHashes);
                    }
                )
                .ToDictionary((kvp) => kvp.Key, (kvp) => kvp.Value, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error requesting server mod list. Please check the server log and try again."
            );
        }

        Logger.LogDebug("Comparing file hashes");
        try
        {
            AnalyzeModFiles(localModFiles);
        }
        catch (Exception e)
        {
            Logger.LogError(e);
            IL2CPPChainloader.Instance.DependencyErrors.Add(
                $"Could not load {metadata.Name} due to error hashing local mods. Please ensure none of the files are open and try again."
            );
        }
    }

    private readonly UpdateWindow updateWindow = new("Installed mods do not match server", "Would you like to update?");
    private readonly ProgressWindow progressWindow = new("Downloading Updates...", "Your game will need to be restarted\nafter update completes.");
    private readonly AlertWindow restartWindow = new(new Vector2(480f, 200f), "Update Complete.", "Please restart your game to continue.");
    private readonly AlertWindow downloadErrorWindow = new(
        new Vector2(640f, 240f),
        "Download failed!",
        "There was an error updating mod files.\nPlease check BepInEx/LogOutput.log for more information.",
        "QUIT"
    );

    /// <summary>
    /// BepInEx 6 entry point (was Awake() on BepInEx 5's BaseUnityPlugin).
    ///
    /// Ordering here is deliberate and unchanged from 4.1: the headless bundle fetch stays
    /// synchronous and stays first, because SPT asks `/singleplayer/bundles` during startup and a
    /// coroutine would yield past it. On a headless there is no UI to freeze, which is what makes
    /// blocking acceptable; on a player install the call returns immediately (no HeadlessConfig).
    /// </summary>
    public override void Load()
    {
        Instance = this;
        Logger = Log;
        metadata = MetadataHelper.GetMetadata(this);

        // BasePlugin is not a Unity component - this is what gives the coroutine below a host.
        runner = AddComponent<Runner>();

        try
        {
            ConsoleScreen.Processor.RegisterCommand(
                "modsync",
                () =>
                {
                    ConsoleScreen.Log("Checking for updates.");
                    StartPluginCoroutine();
                }
            );
        }
        catch (Exception e)
        {
            // The command is a convenience. A changed console API must not cost the player
            // the sync that runs on its own at boot.
            Logger.LogWarning($"ModSync: could not register the 'modsync' console command ({e.Message}).");
        }

        server = new Server(pluginVersion);

        configDeleteRemovedFiles = Config.Bind("General", "Delete Removed Files", true, "Should the mod delete files that have been removed from the server?");

        // Headless only, and a no-op on a player install (gated on HeadlessConfig.json).
        //
        // SPT 4.1.3 moved bundle acquisition into the launcher, which a headless never runs, so
        // without this every server-mod bundle is reported missing and the client stalls before
        // Fika.Headless starts.
        //
        // Deliberately SYNCHRONOUS and deliberately here, after two placements that did not work:
        //   * inside StartPlugin()'s coroutine - correct capability, wrong order. A coroutine
        //     yields to the game loop, so SPT reached /singleplayer/bundles ~60 log lines before
        //     the download finished.
        //   * in ModSync.Patcher (preloader) - correct order, no capability. Mono has no TLS
        //     provider that early: "TLS Support not available" on every HTTPS attempt.
        // Awake() is both: chainloader time, so TLS works, and blocking, so the game cannot get
        // ahead of us. On a headless there is no UI to freeze, which is what makes that acceptable.
        if (IsHeadless)
            HeadlessBundles.Acquire(Directory.GetCurrentDirectory(), Logger.LogInfo, Logger.LogWarning);

        StartPluginCoroutine();
    }

    /// <summary>
    /// Unity's coroutine runner lives on <see cref="Runner"/>, not on the plugin. The extension
    /// method is BepInEx's: IL2CPP's own StartCoroutine takes an Il2Cpp enumerator, and this
    /// overload is what bridges a plain .NET IEnumerator to it.
    /// </summary>
    private void StartPluginCoroutine() => runner.StartCoroutine(StartPlugin());

    /// <summary>
    /// Version as the rest of the mod wants it.
    ///
    /// BepInEx 6 versions plugins with <c>SemanticVersioning.Version</c>, while the migrator and
    /// the `modsync-version` header predate that and use <c>System.Version</c>. Converting here
    /// keeps both call sites honest: the header carries exactly the version the server knows us
    /// by, and the migrator compares only the numeric parts (which is all it ever did).
    /// </summary>
    private Version pluginVersion => new(metadata.Version.Major, metadata.Version.Minor, metadata.Version.Patch);

    /// <summary>
    /// Wait for a task inside a coroutine.
    ///
    /// The old `yield return new WaitUntil(...)` pattern no longer compiles on SPT 5.0: Unity 6's
    /// interop types WaitUntil's predicate as `Il2CppSystem.Func&lt;bool&gt;`, which a C# lambda
    /// cannot convert to. Yielding an IEnumerator nests a coroutine, which is the supported way
    /// to do the same thing without touching IL2CPP delegate plumbing.
    /// </summary>
    private static IEnumerator WaitFor(Task task)
    {
        while (!task.IsCompleted)
            yield return null;
    }

    /// <summary>Predicate form of <see cref="WaitFor"/> - used for "is the game's UI up yet".</summary>
    private static IEnumerator WaitUntilTrue(Func<bool> predicate)
    {
        while (!predicate())
            yield return null;
    }

    // These three drive what the update window DRAWS, so they must span the same set the diff
    // ran over (ProcessedSyncPaths) - not just the enabled set. A deselected path only ever
    // contributes REMOVED lines, but if we listed it over EnabledSyncPaths its removals would
    // count towards UpdateCount (opening the window) while rendering nothing: an empty prompt.
    private List<string> _optional;
    private List<string> optional =>
        _optional ??= ProcessedSyncPaths
            .Where(syncPath => !syncPath.enforced)
            .SelectMany(syncPath =>
                addedFiles[syncPath.path]
                    .Select(file => $"ADDED {file}")
                    .Concat(updatedFiles[syncPath.path].Select(file => $"UPDATED {file}"))
                    .Concat(configDeleteRemovedFiles.Value || syncPath.enforced ? removedFiles[syncPath.path].Select(file => $"REMOVED {file}") : [])
                    .Concat(createdDirectories[syncPath.path].Select(file => $@"CREATED {file}\"))
            )
            .ToList();

    private List<string> _required;
    private List<string> required =>
        _required ??= ProcessedSyncPaths
            .Where(syncPath => syncPath.enforced)
            .SelectMany(syncPath =>
                addedFiles[syncPath.path]
                    .Select(file => $"ADDED {file}")
                    .Concat(updatedFiles[syncPath.path].Select(file => $"UPDATED {file}"))
                    .Concat(configDeleteRemovedFiles.Value ? removedFiles[syncPath.path].Select(file => $"REMOVED {file}") : [])
                    .Concat(createdDirectories[syncPath.path].Select(file => $@"CREATED {file}\"))
            )
            .ToList();

    private List<string> _noRestart;
    private List<string> noRestart =>
        _noRestart ??= ProcessedSyncPaths
            .Where(syncPath => !syncPath.restartRequired)
            .SelectMany(syncPath =>
                addedFiles[syncPath.path]
                    .Concat(updatedFiles[syncPath.path])
                    .Concat((configDeleteRemovedFiles.Value || syncPath.enforced) ? removedFiles[syncPath.path] : [])
                    .Concat(createdDirectories[syncPath.path])
            )
            .ToList();

    /// <summary>
    /// Draws the update/progress/restart windows. Called from <see cref="Runner"/>'s OnGUI -
    /// IMGUI is a main-thread Unity API and BasePlugin has no frame callback of its own.
    /// </summary>
    public void DrawWindows()
    {
        if (!MonoBehaviourSingleton<CommonUI>.Instantiated)
            return;

        if (restartWindow.Active)
            restartWindow.Draw(StartUpdaterProcess);

        if (progressWindow.Active)
            progressWindow.Draw(downloadCount, totalDownloadCount, required.Count != 0 || noRestart.Count != 0 ? null : () => Task.Run(CancelUpdatingMods));

        if (updateWindow.Active)
        {
            updateWindow.Draw(
                (optional.Count != 0 ? string.Join("\n", optional) : "")
                    + (optional.Count != 0 && required.Count != 0 ? "\n\n" : "")
                    + (required.Count != 0 ? "[Enforced]\n" + string.Join("\n", required) : ""),
                () => Task.Run(() => SyncMods(addedFiles, updatedFiles, createdDirectories)),
                required.Count != 0 && optional.Count == 0 ? null : SkipUpdatingMods
            );
        }

        if (downloadErrorWindow.Active)
            downloadErrorWindow.Draw(Application.Quit);
    }

    /// <summary>
    /// Per-frame upkeep, called from <see cref="Runner"/>'s Update. Hides the menus behind the
    /// mod's own windows while one is open, and puts them back once the run finishes.
    /// </summary>
    public void OnUpdate()
    {
        if (updateWindow.Active || progressWindow.Active || restartWindow.Active || downloadErrorWindow.Active)
        {
            if (MonoBehaviourSingleton<LoginUI>.Instantiated && MonoBehaviourSingleton<LoginUI>.Instance.gameObject.activeSelf)
                MonoBehaviourSingleton<LoginUI>.Instance.gameObject.SetActive(false);

            if (MonoBehaviourSingleton<PreloaderUI>.Instantiated && MonoBehaviourSingleton<PreloaderUI>.Instance.gameObject.activeSelf)
                MonoBehaviourSingleton<PreloaderUI>.Instance.gameObject.SetActive(false);

            if (MonoBehaviourSingleton<CommonUI>.Instantiated && MonoBehaviourSingleton<CommonUI>.Instance.gameObject.activeSelf)
                MonoBehaviourSingleton<CommonUI>.Instance.gameObject.SetActive(false);
        }
        else if (pluginFinished)
        {
            pluginFinished = false;
            if (MonoBehaviourSingleton<LoginUI>.Instantiated && !MonoBehaviourSingleton<LoginUI>.Instance.gameObject.activeSelf)
                MonoBehaviourSingleton<LoginUI>.Instance.gameObject.SetActive(true);

            if (MonoBehaviourSingleton<PreloaderUI>.Instantiated && !MonoBehaviourSingleton<PreloaderUI>.Instance.gameObject.activeSelf)
                MonoBehaviourSingleton<PreloaderUI>.Instance.gameObject.SetActive(true);

            if (MonoBehaviourSingleton<CommonUI>.Instantiated && !MonoBehaviourSingleton<CommonUI>.Instance.gameObject.activeSelf)
                MonoBehaviourSingleton<CommonUI>.Instance.gameObject.SetActive(true);
        }
    }
}

/// <summary>
/// The MonoBehaviour half of ModSync.
///
/// BepInEx 6's BasePlugin is a plain object: nothing on it runs per frame and a coroutine has no
/// host. This component supplies both - Update drives the menu hide/restore, OnGUI draws the
/// windows, and it hosts the startup coroutine (via BepInEx's IEnumerator overload, since
/// IL2CPP's own StartCoroutine wants an Il2Cpp enumerator).
///
/// The IntPtr constructor is mandatory for any class deriving from a Unity type: IL2CPP creates
/// the native object and hands the managed wrapper its pointer. Calling `new Runner()` would
/// produce a wrapper with no native object behind it.
/// </summary>
public class Runner : MonoBehaviour
{
    public Runner(IntPtr pointer)
        : base(pointer) { }

    // Static lookup rather than a field on the component: the plugin outlives any scene, and the
    // component is created by BepInEx's chainloader before Load() has finished wiring fields.
    private void Update() => Plugin.Instance?.OnUpdate();

    private void OnGUI() => Plugin.Instance?.DrawWindows();
}
