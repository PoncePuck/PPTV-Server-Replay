using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace PuckReplayMod
{
    // The game queries and commands that differ between the two Puck API generations, in one
    // place. Feature code calls these and stays free of #if.
    //
    // Up to B1235 every manager has a static Instance, the lists live on PlayerManager and
    // PuckManager, and Player/PlayerBody/Puck expose public NetworkVariables. B1360 and later
    // (this mod supports B1551) removed Instance, moved the lists to PlayerRegistry and
    // PuckRegistry, made the NetworkVariables private behind read-only properties, and replaced
    // the spawn and host methods with request events.
    internal static class GameAccess
    {
        // ---- Managers ------------------------------------------------------------------------

        public static UIManager UiManager
        {
#if PUCK_B1551
            get { return Singleton<UIManager>.Get(); }
#else
            get { return MonoBehaviourSingleton<UIManager>.Instance; }
#endif
        }

        public static ReplayManager ReplayManager
        {
#if PUCK_B1551
            get { return Singleton<ReplayManager>.Get(); }
#else
            get { return MonoBehaviourSingleton<ReplayManager>.Instance; }
#endif
        }

        public static GameManager GameManager
        {
#if PUCK_B1551
            get { return NetworkSingleton<GameManager>.Get(); }
#else
            get { return NetworkBehaviourSingleton<GameManager>.Instance; }
#endif
        }

        public static ServerManager ServerManager
        {
#if PUCK_B1551
            get { return NetworkSingleton<ServerManager>.Get(); }
#else
            get { return NetworkBehaviourSingleton<ServerManager>.Instance; }
#endif
        }

        public static ChatManager ChatManager
        {
#if PUCK_B1551
            get { return NetworkSingleton<ChatManager>.Get(); }
#else
            get { return NetworkBehaviourSingleton<ChatManager>.Instance; }
#endif
        }

        // ---- Players and pucks ---------------------------------------------------------------

        public static Player LocalPlayer
        {
            get
            {
#if PUCK_B1551
                return PlayerRegistry.LocalPlayer;
#else
                PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
                return playerManager != null ? playerManager.GetLocalPlayer() : null;
#endif
            }
        }

        // Live players, replay players excluded. Read-only; do not keep it across frames.
        public static IReadOnlyList<Player> GetPlayers()
        {
#if PUCK_B1551
            return PlayerRegistry.GetPlayers(false);
#else
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            return playerManager != null ? playerManager.GetPlayers(false) : (IReadOnlyList<Player>)EmptyPlayers;
#endif
        }

        // Live players with a spawned character, replay players excluded.
        public static IReadOnlyList<Player> GetSpawnedPlayers()
        {
#if PUCK_B1551
            List<Player> spawned = new List<Player>();
            foreach (Player player in PlayerRegistry.GetPlayers(false))
            {
                if (player != null && player.IsCharacterSpawned)
                {
                    spawned.Add(player);
                }
            }

            return spawned;
#else
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            return playerManager != null ? playerManager.GetSpawnedPlayers(false) : (IReadOnlyList<Player>)EmptyPlayers;
#endif
        }

        // A copy, so the caller can despawn while it iterates.
        public static List<Player> GetReplayPlayers()
        {
#if PUCK_B1551
            return new List<Player>(PlayerRegistry.GetReplayPlayers());
#else
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            return playerManager != null ? playerManager.GetReplayPlayers() : new List<Player>();
#endif
        }

        // The replay player spawned for the recorded client id (the game owns it as id + 1337).
        public static Player GetReplayPlayerByClientId(ulong recordedClientId)
        {
#if PUCK_B1551
            return PlayerRegistry.GetReplayPlayerByClientId(recordedClientId);
#else
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            return playerManager != null ? playerManager.GetReplayPlayerByClientId(recordedClientId) : null;
#endif
        }

        // Live pucks, replay pucks excluded. Read-only; do not keep it across frames.
        public static IReadOnlyList<Puck> GetPucks()
        {
#if PUCK_B1551
            return PuckRegistry.GetPucks(false);
#else
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            return puckManager != null ? puckManager.GetPucks(false) : (IReadOnlyList<Puck>)EmptyPucks;
#endif
        }

        // A copy, so the caller can despawn while it iterates.
        public static List<Puck> GetReplayPucks()
        {
#if PUCK_B1551
            return new List<Puck>(PuckRegistry.GetReplayPucks());
#else
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            return puckManager != null ? puckManager.GetReplayPucks() : new List<Puck>();
#endif
        }

#if !PUCK_B1551
        private static readonly List<Player> EmptyPlayers = new List<Player>();
        private static readonly List<Puck> EmptyPucks = new List<Puck>();
#endif

        // ---- Game state ----------------------------------------------------------------------

        // False when no game is loaded (no GameManager), which the callers treat as "no state".
        public static bool TryGetGameState(out GameState gameState)
        {
            GameManager gameManager = GameManager;
#if PUCK_B1551
            if (gameManager == null)
            {
                gameState = default(GameState);
                return false;
            }

            gameState = GlobalStateManager.GameState;
            return true;
#else
            if (gameManager == null || gameManager.GameState == null)
            {
                gameState = default(GameState);
                return false;
            }

            gameState = gameManager.GameState.Value;
            return true;
#endif
        }

        // The replicated server name, or null when there is none.
        public static string GetReplicatedServerName()
        {
#if PUCK_B1551
            return GlobalStateManager.Server.Name.ToString();
#else
            ServerManager serverManager = ServerManager;
            return serverManager != null && serverManager.Server != null ? serverManager.Server.Value.Name.Value.ToString() : null;
#endif
        }

#if PUCK_B1551
        private static readonly FieldInfo InitialSceneLoadedField = AccessTools.Field(typeof(GameSceneManager), "isInitialSceneLoaded");
#endif

        // True when the game finished loading its scene. B1551 keeps only a private flag for the
        // first load and has no "load in progress" flag; the caller also checks the active scene.
        public static bool IsGameSceneSettled()
        {
#if PUCK_B1551
            object loaded = InitialSceneLoadedField != null ? InitialSceneLoadedField.GetValue(null) : null;
            return !(loaded is bool) || (bool)loaded;
#else
            return !global::SceneManager.IsSceneLoadInProgress && global::SceneManager.IsInitialSceneLoaded;
#endif
        }

#if PUCK_B1551
        private static readonly FieldInfo GameStateListenersField = FindGameStateListenersField();
        private static bool gameStateListenersWarningLogged;

        internal static bool HasGameStateListenersField
        {
            get { return GameStateListenersField != null && GameStateListenersField.FieldType == typeof(Action<GameStateChanged>[]); }
        }

        private static FieldInfo FindGameStateListenersField()
        {
            Type channel = typeof(EventManager).GetNestedType("Channel`1", BindingFlags.NonPublic);
            if (channel == null)
            {
                return null;
            }

            return channel.MakeGenericType(typeof(GameStateChanged)).GetField("Listeners", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        }

        private static bool IsGameModeListener(Delegate listener)
        {
            Type type = listener != null && listener.Target != null ? listener.Target.GetType() : null;
            for (; type != null; type = type.BaseType)
            {
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(BaseGameMode<>))
                {
                    return true;
                }
            }

            return false;
        }
#endif

        // Runs the action while the game modes do not get GameStateChanged; every other listener
        // (the UI) still gets it. Up to B1235 EventManagerGameStateDuringReplayPlaybackPatch does
        // this filter inside TriggerEvent, so the action only runs here. B1551 keeps the listeners
        // of each event type in EventManager.Channel<T>.Listeners: the game-mode listeners are
        // taken out of that array for the action and put back after it.
        public static void RunWithoutGameModeStateListeners(Action action)
        {
#if PUCK_B1551
            Action<GameStateChanged>[] original = null;
            Action<GameStateChanged>[] filtered = null;
            try
            {
                original = GameStateListenersField != null ? GameStateListenersField.GetValue(null) as Action<GameStateChanged>[] : null;
                if (original != null)
                {
                    List<Action<GameStateChanged>> kept = new List<Action<GameStateChanged>>(original.Length);
                    foreach (Action<GameStateChanged> listener in original)
                    {
                        if (!IsGameModeListener(listener))
                        {
                            kept.Add(listener);
                        }
                    }

                    if (kept.Count != original.Length)
                    {
                        filtered = kept.ToArray();
                        GameStateListenersField.SetValue(null, filtered);
                    }
                }
                else if (!gameStateListenersWarningLogged)
                {
                    gameStateListenersWarningLogged = true;
                    ReplayModLog.Warning("EventManager.Channel<GameStateChanged>.Listeners is gone; the game mode also gets the replayed game state.");
                }
            }
            catch (Exception exception)
            {
                filtered = null;
                ReplayModLog.Warning("Could not hold back the game mode's game-state listener: " + exception.Message);
            }

            try
            {
                action();
            }
            finally
            {
                if (filtered != null)
                {
                    RestoreGameStateListeners(original, filtered);
                }
            }
#else
            action();
#endif
        }

#if PUCK_B1551
        private static void RestoreGameStateListeners(Action<GameStateChanged>[] original, Action<GameStateChanged>[] filtered)
        {
            Action<GameStateChanged>[] current = GameStateListenersField.GetValue(null) as Action<GameStateChanged>[];
            if (current == filtered)
            {
                GameStateListenersField.SetValue(null, original);
                return;
            }

            // A listener subscribed or unsubscribed during the action: keep that change and add
            // back only the game-mode listeners that were taken out.
            List<Action<GameStateChanged>> restored = new List<Action<GameStateChanged>>(current ?? new Action<GameStateChanged>[0]);
            foreach (Action<GameStateChanged> listener in original)
            {
                if (IsGameModeListener(listener) && !restored.Contains(listener))
                {
                    restored.Add(listener);
                }
            }

            GameStateListenersField.SetValue(null, restored.ToArray());
        }
#endif

        public static double GetTimestamp()
        {
#if PUCK_B1551
            return TimeUtils.GetTimestamp();
#else
            return Utils.GetTimestamp();
#endif
        }

        // ---- Player, body and puck values ----------------------------------------------------

        public static bool IsReplayPlayer(Player player)
        {
#if PUCK_B1551
            return player != null && player.IsReplay;
#else
            return player != null && player.IsReplay != null && player.IsReplay.Value;
#endif
        }

        public static bool IsReplayPuck(Puck puck)
        {
#if PUCK_B1551
            return puck != null && puck.IsReplay;
#else
            return puck != null && puck.IsReplay != null && puck.IsReplay.Value;
#endif
        }

#if PUCK_B1572
        // The private NetworkVariable of Player that holds the supporter level. B1572 renamed it
        // from "patreonLevel".
        public const string PlayerSupporterLevelField = "supporterLevel";
#elif PUCK_B1551
        public const string PlayerSupporterLevelField = "patreonLevel";
#endif

        // A plain copy of the per-player values the recorder writes into a snapshot.
        public struct PlayerValues
        {
            public string SteamId;
            public string Username;
            public int Number;
            public int Goals;
            public int Assists;
            // The replay file keeps the name PatreonLevel. B1572 calls the same value the
            // supporter level (Player.SupporterLevel); ReadPlayerValues and
            // WriteReplayPlayerValues map the two names.
            public int PatreonLevel;
            public int AdminLevel;
            public PlayerHandedness Handedness;
            public bool IsMuted;
            public PlayerCustomizationState CustomizationState;
        }

        public static PlayerValues ReadPlayerValues(Player player)
        {
#if PUCK_B1551
            return new PlayerValues
            {
                SteamId = player.SteamId ?? string.Empty,
                Username = player.Username ?? string.Empty,
                Number = player.Number,
                Goals = player.Goals,
                Assists = player.Assists,
#if PUCK_B1572
                PatreonLevel = player.SupporterLevel,
#else
                PatreonLevel = player.PatreonLevel,
#endif
                AdminLevel = player.AdminLevel,
                Handedness = player.Handedness,
                IsMuted = player.IsMuted,
                CustomizationState = player.CustomizationState
            };
#else
            return new PlayerValues
            {
                SteamId = player.SteamId.Value.ToString(),
                Username = player.Username.Value.ToString(),
                Number = player.Number.Value,
                Goals = player.Goals.Value,
                Assists = player.Assists.Value,
                PatreonLevel = player.PatreonLevel.Value,
                AdminLevel = player.AdminLevel.Value,
                Handedness = player.Handedness.Value,
                IsMuted = player.IsMuted.Value,
                CustomizationState = player.CustomizationState.Value
            };
#endif
        }

        public static string GetUsername(Player player)
        {
#if PUCK_B1551
            return player.Username ?? string.Empty;
#else
            return player.Username.Value.ToString();
#endif
        }

        // Server only. Writes every recorded per-player value to a replay player.
        public static void WriteReplayPlayerValues(Player player, PlayerGameState gameState, PlayerValues values, bool writeCustomization)
        {
#if PUCK_B1551
            // B1551 has public server setters for some of these values only; the rest are private
            // NetworkVariables, written by name. A name that is gone costs that one value.
            player.Server_SetGameState(gameState.Phase, gameState.Team, gameState.Role, null);
            player.Server_SetHandedness(values.Handedness);
            player.Server_SetPoints(values.Goals, values.Assists);
            player.Server_SetIsMuted(values.IsMuted);
            PrivateNetworkVariable<Player, FixedString32Bytes>.Set(player, "steamId", new FixedString32Bytes(values.SteamId ?? string.Empty));
            PrivateNetworkVariable<Player, FixedString32Bytes>.Set(player, "username", new FixedString32Bytes(values.Username ?? string.Empty));
            PrivateNetworkVariable<Player, int>.Set(player, "number", values.Number);
            PrivateNetworkVariable<Player, int>.Set(player, PlayerSupporterLevelField, values.PatreonLevel);
            PrivateNetworkVariable<Player, int>.Set(player, "adminLevel", values.AdminLevel);
            if (writeCustomization)
            {
                PrivateNetworkVariable<Player, PlayerCustomizationState>.Set(player, "customizationState", values.CustomizationState);
            }
#else
            player.GameState.Value = gameState;
            player.Handedness.Value = values.Handedness;
            player.SteamId.Value = new FixedString32Bytes(values.SteamId ?? string.Empty);
            player.Username.Value = new FixedString32Bytes(values.Username ?? string.Empty);
            player.Number.Value = values.Number;
            player.PatreonLevel.Value = values.PatreonLevel;
            player.AdminLevel.Value = values.AdminLevel;
            player.Goals.Value = values.Goals;
            player.Assists.Value = values.Assists;
            player.IsMuted.Value = values.IsMuted;
            if (writeCustomization)
            {
                player.CustomizationState.Value = values.CustomizationState;
            }
#endif
        }

        // Server only. The state the game itself stamps on a replay player before its body
        // spawns, so the body picks the right prefab and jersey.
        public static void WriteReplayBodySpawnState(Player player, PlayerGameState gameState, PlayerCustomizationState customizationState, string username, int number)
        {
#if PUCK_B1551
            player.Server_ApplyReplayBodySpawn(gameState, customizationState, username ?? string.Empty, number);
#else
            player.GameState.Value = gameState;
            player.CustomizationState.Value = customizationState;
            player.Username.Value = new FixedString32Bytes(username ?? string.Empty);
            player.Number.Value = number;
#endif
        }

        public struct BodyValues
        {
            public float Stamina;
            public float Speed;
            public bool IsSprinting;
            public bool IsSliding;
            public bool IsStopping;
            public bool IsExtendedLeft;
            public bool IsExtendedRight;
        }

        public static BodyValues ReadBodyValues(PlayerBody body)
        {
#if PUCK_B1551
            return new BodyValues
            {
                Stamina = body.Stamina,
                Speed = body.Speed,
                IsSprinting = body.IsSprinting,
                IsSliding = body.IsSliding,
                IsStopping = body.IsStopping,
                IsExtendedLeft = body.IsExtendedLeft,
                IsExtendedRight = body.IsExtendedRight
            };
#else
            return new BodyValues
            {
                Stamina = body.Stamina.Value,
                Speed = body.Speed.Value,
                IsSprinting = body.IsSprinting.Value,
                IsSliding = body.IsSliding.Value,
                IsStopping = body.IsStopping.Value,
                IsExtendedLeft = body.IsExtendedLeft.Value,
                IsExtendedRight = body.IsExtendedRight.Value
            };
#endif
        }

        // Server only. Writes the recorded movement state to a replay body.
        public static void WriteBodyValues(PlayerBody body, BodyValues values)
        {
#if PUCK_B1551
            PrivateCompressedFloat<PlayerBody>.Set(body, "stamina", values.Stamina);
            PrivateCompressedFloat<PlayerBody>.Set(body, "speed", values.Speed);
            PrivateNetworkVariable<PlayerBody, bool>.Set(body, "isSprinting", values.IsSprinting);
            PrivateNetworkVariable<PlayerBody, bool>.Set(body, "isSliding", values.IsSliding);
            PrivateNetworkVariable<PlayerBody, bool>.Set(body, "isStopping", values.IsStopping);
            PrivateNetworkVariable<PlayerBody, bool>.Set(body, "isExtendedLeft", values.IsExtendedLeft);
            PrivateNetworkVariable<PlayerBody, bool>.Set(body, "isExtendedRight", values.IsExtendedRight);
#else
            body.Stamina.Value = values.Stamina;
            body.Speed.Value = values.Speed;
            body.IsSprinting.Value = values.IsSprinting;
            body.IsSliding.Value = values.IsSliding;
            body.IsStopping.Value = values.IsStopping;
            body.IsExtendedLeft.Value = values.IsExtendedLeft;
            body.IsExtendedRight.Value = values.IsExtendedRight;
#endif
        }

        public static void SetLegPadsActive(PlayerMesh mesh, bool isActive)
        {
#if PUCK_B1551
            mesh.SetLegPadsActive(isActive);
#else
            mesh.SetLegsPadsActive(isActive);
#endif
        }

        // ---- Server commands -----------------------------------------------------------------

        // Server only. Spawns a replay player for the recorded client id and returns it.
        public static Player SpawnReplayPlayer(
            ulong recordedClientId,
            PlayerGameState gameState,
            PlayerCustomizationState customizationState,
            PlayerHandedness handedness,
            string steamId,
            string username,
            int number,
            int patreonLevel,
            int adminLevel,
            bool isMuted)
        {
#if PUCK_B1551
            Player spawned = null;
            EventManager.Trigger(new PlayerSpawnRequested(
                recordedClientId,
                gameState,
                customizationState,
                handedness,
                steamId ?? string.Empty,
                username ?? string.Empty,
                number,
                patreonLevel,
                adminLevel,
                0,
                IsMuted: isMuted,
                IsReplay: true,
                Spawned: player => spawned = player));
            return spawned != null ? spawned : PlayerRegistry.GetReplayPlayerByClientId(recordedClientId);
#else
            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager == null)
            {
                return null;
            }

            playerManager.Server_SpawnPlayer(
                recordedClientId,
                gameState,
                customizationState,
                handedness,
                steamId ?? string.Empty,
                username ?? string.Empty,
                number,
                patreonLevel,
                adminLevel,
                isMuted,
                true);
            return playerManager.GetReplayPlayerByClientId(recordedClientId);
#endif
        }

        // Server only. Returns null when no puck could be spawned.
        public static Puck SpawnReplayPuck(Vector3 position, Quaternion rotation)
        {
#if PUCK_B1551
            Puck spawned = null;
            EventManager.Trigger(new PuckSpawnRequested(position, rotation, IsReplay: true, Spawned: puck => spawned = puck));
            return spawned;
#else
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            return puckManager != null ? puckManager.Server_SpawnPuck(position, rotation, true) : null;
#endif
        }

        // Server only.
        public static void DespawnPuck(Puck puck)
        {
            if (puck == null)
            {
                return;
            }

#if PUCK_B1551
            EventManager.Trigger(new PuckDespawnRequested(puck));
#else
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puckManager != null)
            {
                puckManager.Server_DespawnPuck(puck);
            }
#endif
        }

        // Server only. Despawns the live pucks and keeps the replay pucks.
        public static void DespawnLivePucks()
        {
#if PUCK_B1551
            EventManager.Trigger(new PucksDespawnRequested());
#else
            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puckManager != null)
            {
                puckManager.Server_DespawnPucks(false);
            }
#endif
        }

        // Server only. Moves the player's spectator camera to a new pose.
        public static void RespawnSpectatorCamera(Player player, Vector3 position, Quaternion rotation)
        {
#if PUCK_B1551
            // B1551's spawn despawns the old camera first; the despawn method is private.
            player.Server_SpawnSpectatorCamera(position, rotation);
#else
            player.Server_DespawnSpectatorCamera();
            player.Server_SpawnSpectatorCamera(position, rotation);
#endif
        }

        // Server only. Stops the game's own goal replay if it runs; true when it ran. The player
        // object is called directly, not ReplayManager.Server_StopReplaying, because a patch of
        // this mod blocks the manager-level stop during playback.
        public static bool StopNativeGoalReplay()
        {
            ReplayManager replayManager = ReplayManager;
#if PUCK_B1551
            ReplayPlayback replayPlayback = replayManager != null ? replayManager.ReplayPlayback : null;
            if (replayPlayback == null || !replayPlayback.IsReplaying)
            {
                return false;
            }

            replayPlayback.Server_StopReplay();
            return true;
#else
            ReplayPlayer replayPlayer = replayManager != null ? replayManager.ReplayPlayer : null;
            if (replayPlayer == null || !replayPlayer.IsReplaying)
            {
                return false;
            }

            replayPlayer.Server_StopReplay();
            return true;
#endif
        }

#if PUCK_B1551
        private static readonly MethodInfo StartHostMethod = AccessTools.Method(
            typeof(ServerManager),
            "StartHost",
            new[] { typeof(ushort), typeof(string), typeof(int), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(string) });

        internal static bool HasPracticeHostMethod
        {
            get { return StartHostMethod != null; }
        }
#endif

        // Start the practice host on the selected port. A failure event can occur in this call.
        public static void StartPracticeHost(ServerManager serverManager, ushort port)
        {
#if PUCK_B1551
            // B1551 has a private StartHost method. Keep the selected port on every path.
            if (StartHostMethod != null)
            {
                try
                {
                    StartHostMethod.Invoke(serverManager, new object[] { port, "PRACTICE", 1, null, false, false, false, "practice" });
                }
                catch (TargetInvocationException exception)
                {
                    throw exception.InnerException ?? exception;
                }

                return;
            }

            throw new MissingMethodException("ServerManager.StartHost(ushort,string,int,string,bool,bool,bool,string) is not available.");
#else
            serverManager.StartHost(port, "PRACTICE", 1, null, isPublic: false, useVoip: false);
#endif
        }

        // ---- UI ------------------------------------------------------------------------------

        // A game view, or null. Up to B1235 UIManager holds one field per view; from B1551 the
        // views are components on the UIManager's GameObject.
        public static T GetView<T>() where T : UIView
        {
            UIManager uiManager = UiManager;
            if (uiManager == null)
            {
                return null;
            }

            return uiManager.GetComponent<T>();
        }

        public static void HideView(UIView view)
        {
#if PUCK_B1551
            // B1551 views compute their own visibility each frame from ShouldBeVisible and have no
            // Hide(). The ShouldBeVisible patches in ReplayModHarmonyPatches close the views that
            // playback must keep closed.
#else
            if (view != null && view.IsVisible)
            {
                view.Hide();
            }
#endif
        }

        // True when the local user muted this Steam id. B1572 added a local mute list and drops a
        // received chat message from a muted player before ChatManager.AddChatMessage. Replay chat
        // goes to AddChatMessage directly, so playback must do the same check. Older builds have
        // no mute list.
        public static bool IsMutedByLocalUser(string steamId)
        {
#if PUCK_B1572
            return !string.IsNullOrEmpty(steamId) && MuteListManager.IsMuted(steamId);
#else
            return false;
#endif
        }

        public static void AddChatMessageToUi(ChatMessage chatMessage)
        {
#if PUCK_B1551
            ChatRegistry.Add(chatMessage);
            EventManager.Trigger(new ChatMessageAdded(chatMessage));
#else
            EventManager.TriggerEvent("Event_OnChatMessageAdded", new Dictionary<string, object>
            {
                { "chatMessage", chatMessage }
            });
#endif
        }

        public static void ClearChatMessagesInUi()
        {
#if PUCK_B1551
            ChatRegistry.Clear();
            EventManager.Trigger<ChatMessagesCleared>();
#else
            EventManager.TriggerEvent("Event_OnChatMessagesCleared", null);
#endif
        }

#if PUCK_B1551
        // B1551 singletons keep their instance in a private static field "instance"; the public
        // Instance property is gone. A missing field falls back to a scene search.
        private static class Singleton<T> where T : MonoBehaviour
        {
            private static readonly FieldInfo InstanceField = AccessTools.Field(typeof(MonoBehaviourSingleton<T>), "instance");

            public static T Get()
            {
                return InstanceField != null ? InstanceField.GetValue(null) as T : UnityEngine.Object.FindAnyObjectByType<T>();
            }
        }

        private static class NetworkSingleton<T> where T : NetworkBehaviour
        {
            private static readonly FieldInfo InstanceField = AccessTools.Field(typeof(NetworkBehaviourSingleton<T>), "instance");

            public static T Get()
            {
                return InstanceField != null ? InstanceField.GetValue(null) as T : UnityEngine.Object.FindAnyObjectByType<T>();
            }
        }

        // Writes a private NetworkVariable<TValue> field by name. Logs once per field that is gone.
        private static class PrivateNetworkVariable<TOwner, TValue>
        {
            private static readonly Dictionary<string, FieldInfo> Fields = new Dictionary<string, FieldInfo>();

            public static void Set(TOwner owner, string fieldName, TValue value)
            {
                FieldInfo field;
                if (!Fields.TryGetValue(fieldName, out field))
                {
                    field = AccessTools.Field(typeof(TOwner), fieldName);
                    if (field == null || !typeof(NetworkVariable<TValue>).IsAssignableFrom(field.FieldType))
                    {
                        field = null;
                        ReplayModLog.Warning("Replay value " + typeof(TOwner).Name + "." + fieldName + " is not available on this Puck build; it is not replayed.");
                    }

                    Fields[fieldName] = field;
                }

                NetworkVariable<TValue> variable = field != null ? field.GetValue(owner) as NetworkVariable<TValue> : null;
                if (variable != null)
                {
                    variable.Value = value;
                }
            }
        }

        private static class PrivateCompressedFloat<TOwner>
        {
            private static readonly Dictionary<string, FieldInfo> Fields = new Dictionary<string, FieldInfo>();

            public static void Set(TOwner owner, string fieldName, float value)
            {
                FieldInfo field;
                if (!Fields.TryGetValue(fieldName, out field))
                {
                    field = AccessTools.Field(typeof(TOwner), fieldName);
                    if (field == null || !typeof(CompressedNetworkVariable<float, byte>).IsAssignableFrom(field.FieldType))
                    {
                        field = null;
                        ReplayModLog.Warning("Replay value " + typeof(TOwner).Name + "." + fieldName + " is not available on this Puck build; it is not replayed.");
                    }

                    Fields[fieldName] = field;
                }

                CompressedNetworkVariable<float, byte> variable = field != null ? field.GetValue(owner) as CompressedNetworkVariable<float, byte> : null;
                if (variable != null)
                {
                    variable.Value = value;
                }
            }
        }
#endif
    }
}
