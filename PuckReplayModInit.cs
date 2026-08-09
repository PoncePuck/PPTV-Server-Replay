using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PuckReplayMod
{
    public class PuckReplayModInit : IPuckPlugin
    {
        // HarmonyId, not ModGuid: upstream's Replay Mod ships the same ModGuid, so both copies
        // owned the same patches and UnpatchSelf() from either removed the other's.
        private static readonly Harmony Harmony = new Harmony(ReplayModConstants.HarmonyId);

        public bool OnEnable()
        {
            try
            {
                ReplayModLog.Info("Enabling...");
                GameVersionCompat.Initialize();
                ReplayModLog.Info("Detected " + GameVersionCompat.Describe() + ".");
                ReplayModController.Create();
                ApplyPatches();
                // After our own patches, so a duplicate copy's orphaned patches are removed without
                // touching ours. On a client this always finds nothing yet -- Plugins/ copies enable
                // before Workshop ones -- which is why the guard also listens for enable failures.
                ForeignReplayModGuard.Initialize(Harmony);
                try
                {
                    ReplayCompatReport.Log();
                }
                catch (Exception exception)
                {
                    // Diagnostics only. Failing here after the patches are installed would report
                    // the plugin as disabled while its patches stayed applied, and Puck skips
                    // OnDisable for a plugin it believes never enabled.
                    ReplayModLog.Warning("Compatibility report failed: " + exception.Message);
                }
                ReplayModLog.Info("Enabled.");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return false;
            }
        }

        public bool OnDisable()
        {
            try
            {
                ReplayModLog.Info("Disabling...");
                ForeignReplayModGuard.Shutdown();
                Harmony.UnpatchSelf();
                ReplayModController.DestroyInstance();
                ReplayModLog.Info("Disabled.");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return false;
            }
        }

        // Harmony.PatchAll() aborts on the first patch class whose target method cannot be
        // resolved, which would take the whole mod down over one renamed method. Patching class by
        // class instead means a Puck update that moves a single hook costs that one feature and
        // nothing else -- and the counts below say immediately which one.
        private static void ApplyPatches()
        {
            List<string> failed = new List<string>();
            int applied = 0;
            int inactive = 0;

            foreach (Type type in AccessTools.GetTypesFromAssembly(Assembly.GetExecutingAssembly()))
            {
                try
                {
                    // Inside the try because reading the attribute resolves the type named in
                    // [HarmonyPatch(typeof(X), ...)]. If that type is ever gone, throwing here would
                    // abandon the loop and silently drop every patch class after it.
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0)
                    {
                        continue;
                    }

                    List<MethodInfo> patched = Harmony.CreateClassProcessor(type).Patch();
                    if (patched == null || patched.Count == 0)
                    {
                        // Prepare() opted out -- the expected outcome for the patches that only
                        // apply to one Puck build.
                        inactive++;
                    }
                    else
                    {
                        applied++;
                    }
                }
                catch (Exception exception)
                {
                    failed.Add(type.Name);
                    ReplayModLog.Warning("Harmony patch failed: " + type.Name + " - " + exception.Message);
                }
            }

            ReplayModLog.Info(
                "Harmony: " + applied + " patch classes applied, " + inactive + " inactive for this build, " +
                failed.Count + " failed" +
                (failed.Count > 0 ? " (" + string.Join(", ", failed.ToArray()) + ")" : string.Empty) + ".");
        }
    }
}
