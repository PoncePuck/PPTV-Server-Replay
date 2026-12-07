using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace PuckReplayMod
{
    // The mod reaches into a number of Puck internals by name, and a name that quietly stops
    // resolving after a game update turns into a feature that silently does nothing. This runs
    // once at enable and names anything that no longer resolves, so a Puck update shows up in the
    // log the first time the mod loads rather than the first time someone opens a replay.
    //
    // Members that only exist on one Puck build are declared with the build that has them, so the
    // report distinguishes "expected to be absent here" from "unexpectedly gone".
    internal static class ReplayCompatReport
    {
        public static void Log()
        {
            List<string> missing = new List<string>();
            List<string> expectedAbsent = new List<string>();
            int resolved = 0;

            bool legacy = GameVersionCompat.HasLegacyReplayPlayer;

            // Legacy replay engine internals: present on B1153, deliberately gone on B1213.
            Type replayPlayer = GameVersionCompat.LegacyReplayPlayerType;
            if (replayPlayer != null)
            {
                CheckField(replayPlayer, "EventMap", legacy, missing, expectedAbsent, ref resolved);
                CheckField(replayPlayer, "tickAccumulator", legacy, missing, expectedAbsent, ref resolved);
                CheckField(replayPlayer, "replayPuckNetworkObjectIdMap", legacy, missing, expectedAbsent, ref resolved);
                CheckMethod(replayPlayer, "Server_Tick", legacy, missing, expectedAbsent, ref resolved);
            }
            else
            {
                Record("ReplayPlayer (type)", false, legacy, missing, expectedAbsent, ref resolved);
            }

            // The physics handover for replay objects on newer builds. These are resolved by name
            // in ReplayKinematicCompat, and if they ever stop resolving the safety net silently
            // disappears -- replay bodies would fall under gravity with nothing in the log.
            if (!legacy)
            {
                Record("SynchronizedObject replay drive signature", ReplayKinematicCompat.IsSupported, true, missing, expectedAbsent, ref resolved);
            }

            // The spectator camera's per-frame hook was renamed from OnTick(float) to Update() in
            // B1213; exactly one of the two is expected on any given build.
            CheckMethod(typeof(SpectatorCamera), "OnTick", legacy, missing, expectedAbsent, ref resolved);
            CheckMethod(typeof(SpectatorCamera), "Update", !legacy, missing, expectedAbsent, ref resolved);

            // Everything below is expected on every build that this DLL is built for.
            CheckField(typeof(Stick), "bladeAngleStep", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(Stick), "rotationContainer", true, missing, expectedAbsent, ref resolved);
#if PUCK_B1551
            // B1551 internals that GameAccess and B1551HarmonyPatches find by name.
            CheckField(typeof(MonoBehaviourSingleton<UIManager>), "instance", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(NetworkBehaviourSingleton<GameManager>), "instance", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(GameSceneManager), "isInitialSceneLoaded", true, missing, expectedAbsent, ref resolved);
            Record("ServerManager.StartHost(ushort,string,int,string,bool,bool,bool,string)", GameAccess.HasPracticeHostMethod, true, missing, expectedAbsent, ref resolved);
            Record("EventManager.Channel<GameStateChanged>.Listeners", GameAccess.HasGameStateListenersField, true, missing, expectedAbsent, ref resolved);
            CheckMethod(typeof(ChatManager), "CloseQuickChat", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(UIScoreboard), "playerRows", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(UIScoreboard), "comparePlayers", true, missing, expectedAbsent, ref resolved);
            string[] playerFields = { "steamId", "username", "number", GameAccess.PlayerSupporterLevelField, "adminLevel", "customizationState" };
            for (int i = 0; i < playerFields.Length; i++)
            {
                CheckField(typeof(Player), playerFields[i], true, missing, expectedAbsent, ref resolved);
            }

            string[] bodyFields = { "stamina", "speed", "isSprinting", "isSliding", "isStopping", "isExtendedLeft", "isExtendedRight" };
            for (int i = 0; i < bodyFields.Length; i++)
            {
                CheckField(typeof(PlayerBody), bodyFields[i], true, missing, expectedAbsent, ref resolved);
            }
#else
            CheckField(typeof(EventManager), "events", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(UIScoreboard), "playerVisualElementMap", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(UIMinimap), "playerBodyVisualElementMap", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(UIMinimap), "puckVisualElementMap", true, missing, expectedAbsent, ref resolved);
            CheckMethod(typeof(UIMinimap), "Update", true, missing, expectedAbsent, ref resolved);
            CheckField(typeof(UIUsernames), "playerBodyVisualElementMap", true, missing, expectedAbsent, ref resolved);
#endif

            string[] spectatorCameraFields =
            {
                "movementSpeed", "positionSmoothTime", "lookSmoothing", "pitchMin", "pitchMax",
                "position", "positionVelocity", "pitch", "yaw", "targetPitch", "targetYaw"
            };
            for (int i = 0; i < spectatorCameraFields.Length; i++)
            {
                CheckField(typeof(SpectatorCamera), spectatorCameraFields[i], true, missing, expectedAbsent, ref resolved);
            }

            string summary = "Compatibility: " + resolved + " game internals resolved";
            if (expectedAbsent.Count > 0)
            {
                summary += ", " + expectedAbsent.Count + " absent as expected on this build";
            }

            if (missing.Count == 0)
            {
                ReplayModLog.Info(summary + ".");
                return;
            }

            ReplayModLog.Warning(
                summary + ", " + missing.Count + " UNEXPECTEDLY MISSING: " +
                string.Join(", ", missing.ToArray()) +
                ". Features depending on them will be inactive; this usually means Puck changed.");
        }

        private static void CheckField(Type type, string name, bool expected, List<string> missing, List<string> expectedAbsent, ref int resolved)
        {
            Record(type.Name + "." + name, AccessTools.Field(type, name) != null, expected, missing, expectedAbsent, ref resolved);
        }

        private static void CheckMethod(Type type, string name, bool expected, List<string> missing, List<string> expectedAbsent, ref int resolved)
        {
            MethodInfo method = AccessTools.Method(type, name);
            Record(type.Name + "." + name + "()", method != null, expected, missing, expectedAbsent, ref resolved);
        }

        private static void Record(string label, bool present, bool expected, List<string> missing, List<string> expectedAbsent, ref int resolved)
        {
            if (present)
            {
                resolved++;
                return;
            }

            if (expected)
            {
                missing.Add(label);
            }
            else
            {
                expectedAbsent.Add(label);
            }
        }
    }
}
