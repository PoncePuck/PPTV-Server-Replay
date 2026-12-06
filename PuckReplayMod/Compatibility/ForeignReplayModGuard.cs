using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckReplayMod
{
    // Survives a second copy of the Replay Mod being installed.
    //
    // Upstream's Replay Mod (Steam Workshop 3726818657) is the same assembly name as this fork and,
    // until now, the same Harmony owner id. A user with upstream installed -- which is exactly the
    // user who has upstream-recorded replays worth reading -- runs two copies in one process.
    //
    // The damaging case is upstream FAILING to enable, not succeeding. Puck's BasePlugin.Enable loads
    // the assembly, invokes OnEnable, and only then marks the mod enabled; upstream's OnEnable calls
    // Harmony.PatchAll(), which installs patch classes one at a time and throws partway on a target a
    // newer Puck deleted. The mod is reported as failed and IsEnabled stays false -- but every patch
    // installed before the throw is still live, and Puck cannot unwind them because Disable() returns
    // early on !IsEnabled. One of those orphans sits on Player.Server_SpawnSpectatorCamera and throws
    // TypeLoadException every time the game spawns a spectator camera, so no spectator camera is ever
    // created and the player is stuck on the cinematic camera. That is not upstream's mod misbehaving
    // visibly; it looks exactly like this mod being broken.
    //
    // So: find patches owned by another copy of this mod, and if that copy is not actually enabled,
    // remove them. Nothing here touches any other mod.
    internal static class ForeignReplayModGuard
    {
        private const string ConstantsTypeName = "PuckReplayMod.ReplayModConstants";
        private const float SweepIntervalSeconds = 10f;

        private static Harmony harmony;
        private static readonly GameEventSubscriptions enableFailedEvents = new GameEventSubscriptions();
        private static readonly HashSet<string> reported = new HashSet<string>();
        private static float nextSweepRealtime;
        private static bool listenersRegistered;
        private static bool sweepErrorLogged;

        internal static void Initialize(Harmony instance)
        {
            harmony = instance;
            RegisterListeners();
            Sweep("startup");
        }

        internal static void Shutdown()
        {
            UnregisterListeners();
            harmony = null;
            reported.Clear();
            nextSweepRealtime = 0f;
            sweepErrorLogged = false;
        }

        // A failed enable fires ONLY Event_OnMod/PluginEnableFailed -- never a state-changed event,
        // because BasePlugin.SetState is never reached. These are the single reliable signal that a
        // copy has just half-patched the game, and they fire again on every retry: ApplyModStatus()
        // runs on each transition to Disconnected, so the broken copy re-installs its patches every
        // time the player leaves a server.
        private static void RegisterListeners()
        {
            if (listenersRegistered)
            {
                return;
            }

            try
            {
                enableFailedEvents.ModOrPluginEnableFailed(Sweep);
                listenersRegistered = true;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not listen for mod enable failures: " + exception.Message);
            }
        }

        private static void UnregisterListeners()
        {
            if (!listenersRegistered)
            {
                return;
            }

            try
            {
                enableFailedEvents.Dispose();
                listenersRegistered = false;
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not detach mod-failure listeners: " + exception.Message);
            }
        }

        // Backstop for the paths no event covers -- notably a dedicated server, where plugin and
        // workshop load order is not guaranteed. Deliberately not per frame.
        internal static void TickThrottled()
        {
            if (harmony == null)
            {
                return;
            }

            float realtime = Time.realtimeSinceStartup;
            if (realtime < nextSweepRealtime)
            {
                return;
            }

            nextSweepRealtime = realtime + SweepIntervalSeconds;
            Sweep("periodic check");
        }

        internal static void Sweep(string reason)
        {
            if (harmony == null)
            {
                return;
            }

            try
            {
                Assembly self = Assembly.GetExecutingAssembly();
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly == self)
                    {
                        continue;
                    }

                    Type constants = SafeGetType(assembly);
                    if (constants == null)
                    {
                        continue;
                    }

                    HandleForeignCopy(assembly, constants, reason);
                }
            }
            catch (Exception exception)
            {
                if (!sweepErrorLogged)
                {
                    sweepErrorLogged = true;
                    ReplayModLog.Warning("Duplicate Replay Mod check failed: " + exception.Message);
                }
            }
        }

        private static Type SafeGetType(Assembly assembly)
        {
            try
            {
                return assembly.GetType(ConstantsTypeName, false);
            }
            catch (Exception)
            {
                // A dynamic or partially loaded assembly is not a second copy of this mod.
                return null;
            }
        }

        private static void HandleForeignCopy(Assembly assembly, Type constants, string reason)
        {
            string location = SafeLocation(assembly);
            string describe = Describe(assembly, constants, location);

            if (IsForeignCopyEnabled(location))
            {
                // Both copies are live. That is a conflict for the user to resolve -- silently
                // stripping a mod they deliberately enabled would be worse than saying so.
                if (reported.Add("enabled:" + describe))
                {
                    ReplayModLog.Warning(
                        "Another copy of the Replay Mod is installed AND enabled: " + describe +
                        ". Both copies patch the same game methods; disable one of them. " +
                        "This copy: " + SafeLocation(Assembly.GetExecutingAssembly()) + ".");
                }

                return;
            }

            int removed = RemovePatchesFrom(assembly);
            if (removed <= 0)
            {
                return;
            }

            ReplayModLog.Warning(
                "Removed " + removed + " Harmony patch(es) left behind by another copy of the Replay Mod that is " +
                "installed but not enabled (" + describe + "), found during " + reason + ". " +
                "A mod whose OnEnable throws part-way keeps the patches it already installed, and Puck " +
                "cannot unwind them; left in place they break this game session.");
        }

        private static int RemovePatchesFrom(Assembly foreign)
        {
            int removed = 0;

            // Snapshot first: unpatching mutates Harmony's registry while we walk it.
            List<MethodBase> patchedMethods = new List<MethodBase>(Harmony.GetAllPatchedMethods());
            for (int i = 0; i < patchedMethods.Count; i++)
            {
                MethodBase original = patchedMethods[i];
                if (original == null)
                {
                    continue;
                }

                Patches info;
                try
                {
                    info = Harmony.GetPatchInfo(original);
                }
                catch (Exception)
                {
                    continue;
                }

                if (info == null)
                {
                    continue;
                }

                // All five categories, not just prefixes -- a stray transpiler or finalizer is just
                // as capable of throwing out of a game method.
                removed += Unpatch(original, info.Prefixes, foreign);
                removed += Unpatch(original, info.Postfixes, foreign);
                removed += Unpatch(original, info.Transpilers, foreign);
                removed += Unpatch(original, info.Finalizers, foreign);
                removed += Unpatch(original, info.ILManipulators, foreign);
            }

            return removed;
        }

        private static int Unpatch(MethodBase original, ReadOnlyCollection<Patch> patches, Assembly foreign)
        {
            if (patches == null)
            {
                return 0;
            }

            int removed = 0;
            for (int i = 0; i < patches.Count; i++)
            {
                Patch patch = patches[i];
                MethodInfo patchMethod = patch != null ? patch.PatchMethod : null;
                if (patchMethod == null || patchMethod.DeclaringType == null || patchMethod.DeclaringType.Assembly != foreign)
                {
                    continue;
                }

                try
                {
                    // Owner-agnostic: PatchProcessor.Unpatch takes the patch method and no owner id,
                    // which is the only reason this is possible at all -- both copies of the mod
                    // historically used the same Harmony owner id.
                    harmony.Unpatch(original, patchMethod);
                    removed++;
                }
                catch (Exception exception)
                {
                    ReplayModLog.Warning(
                        "Could not remove a duplicate Replay Mod patch on " +
                        (original.DeclaringType != null ? original.DeclaringType.Name + "." : string.Empty) +
                        original.Name + ": " + exception.Message);
                }
            }

            return removed;
        }

        // Puck keys a mod by its containing folder name: the Workshop item id for a subscribed mod,
        // the folder name for a Plugins/ build. The assembly was loaded with Assembly.LoadFile from
        // inside that folder, so its location maps straight back to the id.
        private static bool IsForeignCopyEnabled(string location)
        {
            if (string.IsNullOrEmpty(location))
            {
                return false;
            }

            try
            {
                string directory = Path.GetDirectoryName(location);
                if (string.IsNullOrEmpty(directory))
                {
                    return false;
                }

#if PUCK_B1551
                // B1551 loads the DLL from a B<build> folder inside the mod folder, so the folder
                // name is not the id, and GetPluginById is private. Match the folder against the
                // content folder of each enabled mod and plugin instead.
                return IsEnabledContentDirectory(directory);
#else
                string id = Path.GetFileName(directory);
                if (string.IsNullOrEmpty(id))
                {
                    return false;
                }

                Mod mod = ModManager.GetModById(id);
                if (mod != null)
                {
                    return mod.IsEnabled;
                }

                Plugin plugin = ModManager.GetPluginById(id);
                if (plugin != null)
                {
                    return plugin.IsEnabled;
                }
#endif
            }
            catch (Exception)
            {
            }

            // Loaded but not attributable to any registered mod: that is the failed-enable shape, so
            // treat its patches as orphaned rather than leaving them to break the session.
            return false;
        }

#if PUCK_B1551
        private static bool IsEnabledContentDirectory(string directory)
        {
            string target = NormalizeDirectory(directory);
            foreach (Mod mod in ModManager.GetEnabledMods())
            {
                if (mod != null && NormalizeDirectory(mod.ContentPath) == target)
                {
                    return true;
                }
            }

            foreach (Plugin plugin in ModManager.GetEnabledPlugins())
            {
                if (plugin != null && NormalizeDirectory(plugin.ContentPath) == target)
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizeDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return string.Empty;
            }

            return Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        }
#endif

        private static string Describe(Assembly assembly, Type constants, string location)
        {
            string version = ReadStringConstant(constants, "ModVersion");
            string download = ReadStringConstant(constants, "UpdateDownloadUrl");
            string description = "version " + (string.IsNullOrEmpty(version) ? "unknown" : version);
            if (!string.IsNullOrEmpty(download))
            {
                description += ", " + download;
            }

            if (!string.IsNullOrEmpty(location))
            {
                description += ", at " + location;
            }

            return description;
        }

        private static string ReadStringConstant(Type constants, string name)
        {
            try
            {
                FieldInfo field = constants.GetField(name, BindingFlags.Public | BindingFlags.Static);
                return field != null ? field.GetRawConstantValue() as string : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string SafeLocation(Assembly assembly)
        {
            try
            {
                return assembly.Location;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
