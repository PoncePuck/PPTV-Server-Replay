using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UIElements;

namespace PuckReplayMod
{
    public class ReplayGameStatePlaybackService
    {
#if !PUCK_B1551
        private static readonly FieldInfo ScoreboardPlayerMapField = typeof(UIScoreboard).GetField("playerVisualElementMap", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo MinimapPlayerBodyMapField = typeof(UIMinimap).GetField("playerBodyVisualElementMap", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo MinimapPuckMapField = typeof(UIMinimap).GetField("puckVisualElementMap", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo MinimapUpdateMethod = typeof(UIMinimap).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo UsernamesPlayerBodyMapField = typeof(UIUsernames).GetField("playerBodyVisualElementMap", BindingFlags.Instance | BindingFlags.NonPublic);
#endif
        private readonly ReplayModSettings settings;
        private readonly List<ReplayEventDto> events = new List<ReplayEventDto>();
        private readonly Dictionary<ulong, PlayerSnapshotPayload> playerStates = new Dictionary<ulong, PlayerSnapshotPayload>();
        private readonly Dictionary<ulong, Player> scoreboardPlayers = new Dictionary<ulong, Player>();
        private readonly List<ChatMessage> replayChatMessages = new List<ChatMessage>();

        private readonly CompAdjustDimsApplier dimsApplier = new CompAdjustDimsApplier();

        private int nextEventIndex;
        private int lastAppliedTick = -1;
        private GameStatePayload gameState;
        private CompAdjustDimsPayload currentDims;

        public static bool IsApplyingReplayGameState { get; private set; }

        /// <summary>
        /// The Competitive Adjustments rink/goal geometry applied so far in this playback,
        /// or null on a vanilla (unmodded) rink. Tracks forward playback; for an
        /// authoritative value at an arbitrary tick (e.g. right after a keyframe seek)
        /// resolve from the event list with <see cref="CompAdjustDimsCodec.TryGetDimsAtTick"/>.
        /// </summary>
        public CompAdjustDimsPayload CurrentCompAdjustDims
        {
            get { return this.currentDims; }
        }

        public ReplayGameStatePlaybackService(ReplayModSettings settings)
        {
            this.settings = settings;
        }

        public void Start(ReplaySessionData session)
        {
            this.Close();
            this.currentDims = null;
            this.dimsApplier.Capture();
            if (this.settings == null || this.settings.ClearChatOnPlaybackStart)
            {
                this.ClearChatMessages();
            }
            if (session == null || session.Events == null)
            {
                return;
            }

            this.events.AddRange(session.Events);
            this.events.Sort((left, right) => left.Tick.CompareTo(right.Tick));
        }

        public void AddEvents(List<ReplayEventDto> replayEvents)
        {
            if (replayEvents == null || replayEvents.Count == 0)
            {
                return;
            }

            this.events.AddRange(replayEvents);
            this.events.Sort((left, right) => left.Tick.CompareTo(right.Tick));
        }

        public void ApplyThrough(int replayTick)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
            {
                return;
            }

            RemoveLocalNonReplayPlayerFromScoreboard();

            if (replayTick < this.lastAppliedTick)
            {
                this.Rewind();
            }

            while (this.nextEventIndex < this.events.Count && this.events[this.nextEventIndex].Tick <= replayTick)
            {
                this.ApplyEvent(this.events[this.nextEventIndex]);
                this.nextEventIndex++;
            }

            this.lastAppliedTick = replayTick;
            // After the drain loop, so currentDims is whatever the recording says for this tick --
            // including after a Rewind, which re-walks from the start. Every seek path reaches
            // ApplyThrough, so they all get the rink resize for free.
            this.dimsApplier.Apply(this.currentDims);
            this.ApplyGameState();
            this.ApplyPlayerStates();
            RemoveLocalNonReplayPlayerFromScoreboard();
        }

        public void Close()
        {
            this.RemoveScoreboardPlayers();
            RemoveAllReplayPlayersFromScoreboard();
            RemoveAllReplayObjectsFromMinimap();
            RemoveAllReplayObjectsFromPlayerUsernames();
            this.ClearChatMessages();
            this.events.Clear();
            this.playerStates.Clear();
            this.scoreboardPlayers.Clear();
            this.replayChatMessages.Clear();
            this.nextEventIndex = 0;
            this.lastAppliedTick = -1;
            this.gameState = null;
            this.currentDims = null;
            this.dimsApplier.Restore();
        }

        private void Rewind()
        {
            this.RemoveScoreboardPlayers();
            RemoveAllReplayObjectsFromMinimap();
            RemoveAllReplayObjectsFromPlayerUsernames();
            this.playerStates.Clear();
            this.scoreboardPlayers.Clear();
            this.ClearChatMessages();
            this.replayChatMessages.Clear();
            this.nextEventIndex = 0;
            this.lastAppliedTick = -1;
            this.gameState = null;
            // Symmetric with gameState: the re-walk from index 0 rebuilds it, and without this a
            // seek backwards past a mid-match resize would keep the later rink.
            this.currentDims = null;
        }

        private void ApplyEvent(ReplayEventDto replayEvent)
        {
            if (replayEvent == null)
            {
                return;
            }

            switch (replayEvent.Type)
            {
                case "InitialSnapshot":
                    this.ApplyInitialSnapshot(replayEvent.Payload as InitialSnapshotPayload);
                    break;
                case "GameState":
                    this.gameState = replayEvent.Payload as GameStatePayload;
                    break;
                case "ScoreboardSnapshot":
                    this.ApplyScoreboardSnapshot(replayEvent.Payload as ScoreboardSnapshotPayload);
                    break;
                case "PlayerState":
                    this.TrackPlayer(replayEvent.Payload as PlayerSnapshotPayload);
                    break;
                case "PlayerSpawned":
                    this.TrackPlayer((replayEvent.Payload as PlayerLifecyclePayload)?.Player);
                    break;
                case "PlayerDespawned":
                    this.RemovePlayer((replayEvent.Payload as PlayerLifecyclePayload)?.Player);
                    break;
                case "ChatMessage":
                    this.ApplyChatMessage(replayEvent.Payload as ChatMessagePayload);
                    break;
                case "CompAdjustDims":
                    this.currentDims = replayEvent.Payload as CompAdjustDimsPayload ?? this.currentDims;
                    break;
            }
        }

        private void ApplyInitialSnapshot(InitialSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            if (snapshot.GameState != null)
            {
                this.gameState = snapshot.GameState;
            }

            foreach (PlayerSnapshotPayload player in snapshot.Players)
            {
                this.TrackPlayer(player);
            }
        }

        private void ApplyScoreboardSnapshot(ScoreboardSnapshotPayload snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            foreach (PlayerSnapshotPayload player in snapshot.Players)
            {
                this.TrackPlayer(player);
            }
        }

        private void TrackPlayer(PlayerSnapshotPayload player)
        {
            if (player != null)
            {
                this.playerStates[player.OwnerClientId] = player;
            }
        }

        private void RemovePlayer(PlayerSnapshotPayload player)
        {
            if (player == null)
            {
                return;
            }

            this.playerStates.Remove(player.OwnerClientId);
            this.RemoveScoreboardPlayer(player.OwnerClientId);
        }

        private void ApplyChatMessage(ChatMessagePayload payload)
        {
            if (this.settings != null && !this.settings.ShowReplayChat)
            {
                return;
            }

            if (payload == null)
            {
                return;
            }

            // Obey the local mute list, as the game does for live chat (B1572 and later).
            if (GameAccess.IsMutedByLocalUser(payload.SteamId))
            {
                return;
            }

            ChatMessage chatMessage = new ChatMessage
            {
                SteamID = string.IsNullOrEmpty(payload.SteamId) ? (FixedString32Bytes?)null : new FixedString32Bytes(payload.SteamId),
                Username = string.IsNullOrEmpty(payload.Username) ? (FixedString32Bytes?)null : new FixedString32Bytes(payload.Username),
                Team = ParseNullableEnum<PlayerTeam>(payload.Team),
                Content = new FixedString512Bytes(payload.Message ?? string.Empty),
                Timestamp = GameAccess.GetTimestamp(),
                IsQuickChat = payload.IsQuickChat,
                IsTeamChat = payload.IsTeamChat,
                IsSystem = payload.IsSystem
            };

#if PUCK_B1551
            if (!chatMessage.IsSystem)
            {
                // The file has no chat number. Use the last recorded player state.
                PlayerSnapshotPayload player = this.FindChatPlayer(payload);
                chatMessage.Number = player != null ? player.Number : 0;
                if (!chatMessage.Team.HasValue || !Enum.IsDefined(typeof(PlayerTeam), chatMessage.Team.Value))
                {
                    chatMessage.Team = ParseEnum(player != null ? player.Team : null, PlayerTeam.Spectator);
                    if (!Enum.IsDefined(typeof(PlayerTeam), chatMessage.Team.Value))
                    {
                        chatMessage.Team = PlayerTeam.Spectator;
                    }
                }
            }
#endif

            ChatManager chatManager = GameAccess.ChatManager;
            if (chatManager != null)
            {
                chatManager.AddChatMessage(chatMessage);
                this.replayChatMessages.Add(chatMessage);
                return;
            }

            GameAccess.AddChatMessageToUi(chatMessage);
            this.replayChatMessages.Add(chatMessage);
        }

#if PUCK_B1551
        private PlayerSnapshotPayload FindChatPlayer(ChatMessagePayload payload)
        {
            bool hasSteamId = !string.IsNullOrEmpty(payload.SteamId) && payload.SteamId != "0";
            foreach (PlayerSnapshotPayload player in this.playerStates.Values)
            {
                if (hasSteamId
                    ? string.Equals(player.SteamId, payload.SteamId, StringComparison.Ordinal)
                    : !string.IsNullOrEmpty(payload.Username) && string.Equals(player.Username, payload.Username, StringComparison.Ordinal))
                {
                    return player;
                }
            }

            return null;
        }
#endif

        private void ApplyGameState()
        {
            if (this.gameState == null)
            {
                return;
            }

            GameManager gameManager = GameAccess.GameManager;
            if (gameManager == null)
            {
                return;
            }

            GamePhase phase = ParseEnum(this.gameState.Phase, GamePhase.None);
            int tick = Math.Max(0, this.gameState.Tick);
            int period = Math.Max(0, this.gameState.Period);
            int blueScore = Math.Max(0, this.gameState.BlueScore);
            int redScore = Math.Max(0, this.gameState.RedScore);
            bool isOvertime = this.gameState.IsOvertime;
            try
            {
                IsApplyingReplayGameState = true;
                // The game mode must not act on the recorded state (start a phase, spawn pucks);
                // the UI must still show it.
                GameAccess.RunWithoutGameModeStateListeners(() =>
                    gameManager.Server_SetGameState(phase, tick, period, blueScore, redScore, isOvertime));
                gameManager.Server_StopTicking();
            }
            finally
            {
                IsApplyingReplayGameState = false;
            }
        }

        private void ApplyPlayerStates()
        {
            foreach (PlayerSnapshotPayload playerState in this.playerStates.Values)
            {
                Player replayPlayer = GameAccess.GetReplayPlayerByClientId(playerState.OwnerClientId);
                if (replayPlayer == null)
                {
                    continue;
                }

                this.ApplyPlayerState(replayPlayer, playerState);
                this.EnsureScoreboardPlayer(playerState.OwnerClientId, replayPlayer);
            }
        }

        private void ApplyPlayerState(Player replayPlayer, PlayerSnapshotPayload playerState)
        {
            GameAccess.WriteReplayPlayerValues(
                replayPlayer,
                BuildPlayerGameState(playerState),
                new GameAccess.PlayerValues
                {
                    Handedness = ParseEnum(playerState.Handedness, PlayerHandedness.Right),
                    SteamId = playerState.SteamId,
                    Username = playerState.Username,
                    Number = playerState.Number,
                    PatreonLevel = playerState.PatreonLevel,
                    AdminLevel = playerState.AdminLevel,
                    Goals = Math.Max(0, playerState.Goals),
                    Assists = Math.Max(0, playerState.Assists),
                    IsMuted = playerState.IsMuted,
                    CustomizationState = playerState.Customization != null ? BuildCustomizationState(playerState.Customization) : default(PlayerCustomizationState)
                },
                playerState.Customization != null);
        }

#if PUCK_B1551
        // B1551 builds the scoreboard, the minimap and the name tags again from PlayerRegistry and
        // PuckRegistry each time it renders them. The minimap and the name tags already include the
        // replay objects, and ScoreboardRenderDuringReplayPatch puts the replay players on the
        // scoreboard. So nothing is added or removed by hand here; only the mod's own map is kept.
        private void EnsureScoreboardPlayer(ulong originalOwnerClientId, Player replayPlayer)
        {
            this.scoreboardPlayers[originalOwnerClientId] = replayPlayer;
        }

        private void RemoveScoreboardPlayers()
        {
            this.scoreboardPlayers.Clear();
        }

        private void RemoveScoreboardPlayer(ulong originalOwnerClientId)
        {
            this.scoreboardPlayers.Remove(originalOwnerClientId);
        }

        public static void RemoveAllReplayPlayersFromScoreboard()
        {
        }

        public static void RemoveLocalNonReplayPlayerFromScoreboard()
        {
        }

        public static void RemoveAllReplayObjectsFromMinimap()
        {
        }

        public static void RemoveAllReplayObjectsFromPlayerUsernames()
        {
        }

        public static void EnsureReplayObjectsOnMinimap()
        {
        }
#else
        private void EnsureScoreboardPlayer(ulong originalOwnerClientId, Player replayPlayer)
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null || uiManager.Scoreboard == null || this.scoreboardPlayers.ContainsKey(originalOwnerClientId))
            {
                return;
            }

            uiManager.Scoreboard.AddPlayer(replayPlayer);
            uiManager.Scoreboard.StylePlayer(replayPlayer);
            this.scoreboardPlayers[originalOwnerClientId] = replayPlayer;
        }

        private void RemoveScoreboardPlayers()
        {
            List<ulong> ownerClientIds = new List<ulong>(this.scoreboardPlayers.Keys);
            foreach (ulong ownerClientId in ownerClientIds)
            {
                this.RemoveScoreboardPlayer(ownerClientId);
            }
        }

        private void RemoveScoreboardPlayer(ulong originalOwnerClientId)
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            Player replayPlayer;
            this.scoreboardPlayers.TryGetValue(originalOwnerClientId, out replayPlayer);
            if (replayPlayer == null)
            {
                PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
                replayPlayer = playerManager != null ? playerManager.GetReplayPlayerByClientId(originalOwnerClientId) : null;
            }

            if (uiManager != null && uiManager.Scoreboard != null && replayPlayer != null)
            {
                uiManager.Scoreboard.RemovePlayer(replayPlayer);
            }

            this.scoreboardPlayers.Remove(originalOwnerClientId);
        }

        public static void RemoveAllReplayPlayersFromScoreboard()
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null || uiManager.Scoreboard == null || ScoreboardPlayerMapField == null)
            {
                return;
            }

            Dictionary<Player, VisualElement> playerRows = ScoreboardPlayerMapField.GetValue(uiManager.Scoreboard) as Dictionary<Player, VisualElement>;
            if (playerRows == null || playerRows.Count == 0)
            {
                return;
            }

            List<Player> playersToRemove = new List<Player>();
            foreach (KeyValuePair<Player, VisualElement> entry in playerRows)
            {
                if (IsReplayOrDestroyedPlayer(entry.Key))
                {
                    playersToRemove.Add(entry.Key);
                }
            }

            foreach (Player player in playersToRemove)
            {
                VisualElement row;
                if (playerRows.TryGetValue(player, out row) && row != null && row.parent != null)
                {
                    row.parent.Remove(row);
                }

                playerRows.Remove(player);
            }
        }

        public static void RemoveLocalNonReplayPlayerFromScoreboard()
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null || uiManager.Scoreboard == null || ScoreboardPlayerMapField == null)
            {
                return;
            }

            Dictionary<Player, VisualElement> playerRows = ScoreboardPlayerMapField.GetValue(uiManager.Scoreboard) as Dictionary<Player, VisualElement>;
            if (playerRows == null || playerRows.Count == 0)
            {
                return;
            }

            List<Player> playersToRemove = new List<Player>();
            foreach (KeyValuePair<Player, VisualElement> entry in playerRows)
            {
                if (IsLocalNonReplayPlayer(entry.Key))
                {
                    playersToRemove.Add(entry.Key);
                }
            }

            foreach (Player player in playersToRemove)
            {
                VisualElement row;
                if (playerRows.TryGetValue(player, out row) && row != null && row.parent != null)
                {
                    row.parent.Remove(row);
                }

                playerRows.Remove(player);
            }
        }

        public static void RemoveAllReplayObjectsFromMinimap()
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null || uiManager.Minimap == null)
            {
                return;
            }

            RemoveReplayMinimapPlayerBodies(uiManager.Minimap);
            RemoveReplayMinimapPucks(uiManager.Minimap);
        }

        public static void RemoveAllReplayObjectsFromPlayerUsernames()
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null || uiManager.Usernames == null || UsernamesPlayerBodyMapField == null)
            {
                return;
            }

            Dictionary<PlayerBody, VisualElement> playerBodyRows = UsernamesPlayerBodyMapField.GetValue(uiManager.Usernames) as Dictionary<PlayerBody, VisualElement>;
            if (playerBodyRows == null || playerBodyRows.Count == 0)
            {
                return;
            }

            List<PlayerBody> bodiesToRemove = new List<PlayerBody>();
            foreach (KeyValuePair<PlayerBody, VisualElement> entry in playerBodyRows)
            {
                if (IsReplayOrDestroyedPlayerBody(entry.Key))
                {
                    bodiesToRemove.Add(entry.Key);
                }
            }

            foreach (PlayerBody body in bodiesToRemove)
            {
                VisualElement row;
                if (playerBodyRows.TryGetValue(body, out row) && row != null && row.parent != null)
                {
                    row.parent.Remove(row);
                }

                playerBodyRows.Remove(body);
            }
        }

        public static void EnsureReplayObjectsOnMinimap()
        {
            UIManager uiManager = MonoBehaviourSingleton<UIManager>.Instance;
            if (uiManager == null || uiManager.Minimap == null)
            {
                return;
            }

            PlayerManager playerManager = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerManager != null)
            {
                foreach (Player player in playerManager.GetReplayPlayers())
                {
                    if (player != null && player.PlayerBody != null)
                    {
                        uiManager.Minimap.AddPlayerBody(player.PlayerBody);
                        uiManager.Minimap.StylePlayer(player.PlayerBody);
                    }
                }
            }

            PuckManager puckManager = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puckManager != null)
            {
                foreach (Puck puck in puckManager.GetReplayPucks())
                {
                    if (puck != null)
                    {
                        uiManager.Minimap.AddPuck(puck);
                    }
                }
            }

            ForceMinimapUpdate(uiManager.Minimap);
        }

        private static void ForceMinimapUpdate(UIMinimap minimap)
        {
            if (minimap == null || MinimapUpdateMethod == null)
            {
                return;
            }

            try
            {
                MinimapUpdateMethod.Invoke(minimap, null);
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Failed to force replay minimap update: " + exception.Message);
            }
        }

        private static void RemoveReplayMinimapPlayerBodies(UIMinimap minimap)
        {
            if (MinimapPlayerBodyMapField == null)
            {
                return;
            }

            Dictionary<PlayerBody, VisualElement> playerBodyRows = MinimapPlayerBodyMapField.GetValue(minimap) as Dictionary<PlayerBody, VisualElement>;
            if (playerBodyRows == null || playerBodyRows.Count == 0)
            {
                return;
            }

            List<PlayerBody> bodiesToRemove = new List<PlayerBody>();
            foreach (KeyValuePair<PlayerBody, VisualElement> entry in playerBodyRows)
            {
                if (IsReplayOrDestroyedPlayerBody(entry.Key))
                {
                    bodiesToRemove.Add(entry.Key);
                }
            }

            foreach (PlayerBody body in bodiesToRemove)
            {
                VisualElement row;
                if (playerBodyRows.TryGetValue(body, out row) && row != null && row.parent != null)
                {
                    row.parent.Remove(row);
                }

                playerBodyRows.Remove(body);
            }
        }

        private static void RemoveReplayMinimapPucks(UIMinimap minimap)
        {
            if (MinimapPuckMapField == null)
            {
                return;
            }

            Dictionary<Puck, VisualElement> puckRows = MinimapPuckMapField.GetValue(minimap) as Dictionary<Puck, VisualElement>;
            if (puckRows == null || puckRows.Count == 0)
            {
                return;
            }

            List<Puck> pucksToRemove = new List<Puck>();
            foreach (KeyValuePair<Puck, VisualElement> entry in puckRows)
            {
                if (IsReplayOrDestroyedPuck(entry.Key))
                {
                    pucksToRemove.Add(entry.Key);
                }
            }

            foreach (Puck puck in pucksToRemove)
            {
                VisualElement row;
                if (puckRows.TryGetValue(puck, out row) && row != null && row.parent != null)
                {
                    row.parent.Remove(row);
                }

                puckRows.Remove(puck);
            }
        }
#endif

        private static bool IsReplayOrDestroyedPlayer(Player player)
        {
            if (player == null)
            {
                return true;
            }

            try
            {
                return GameAccess.IsReplayPlayer(player);
            }
            catch
            {
                return true;
            }
        }

        private static bool IsLocalNonReplayPlayer(Player player)
        {
            if (player == null)
            {
                return false;
            }

            try
            {
                return player.IsLocalPlayer && !GameAccess.IsReplayPlayer(player);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsReplayOrDestroyedPlayerBody(PlayerBody body)
        {
            if (body == null || body.Player == null)
            {
                return true;
            }

            try
            {
                return GameAccess.IsReplayPlayer(body.Player);
            }
            catch
            {
                return true;
            }
        }

        private static bool IsReplayOrDestroyedPuck(Puck puck)
        {
            if (puck == null)
            {
                return true;
            }

            try
            {
                return GameAccess.IsReplayPuck(puck);
            }
            catch
            {
                return true;
            }
        }

        private void ClearChatMessages()
        {
            ChatManager chatManager = GameAccess.ChatManager;
            if (chatManager != null)
            {
                chatManager.ClearChatMessages();
                return;
            }

            if (this.replayChatMessages.Count > 0)
            {
                GameAccess.ClearChatMessagesInUi();
            }
        }

        private static PlayerGameState BuildPlayerGameState(PlayerSnapshotPayload player)
        {
            PlayerPhase phase = ParseEnum(player != null ? player.Phase : null, PlayerPhase.Play);
            PlayerTeam team = ParseEnum(player != null ? player.Team : null, PlayerTeam.Spectator);
            PlayerRole role = ParseEnum(player != null ? player.Role : null, PlayerRole.Attacker);
            if (phase == PlayerPhase.None || phase == PlayerPhase.TeamSelect || phase == PlayerPhase.PositionSelect)
            {
                phase = PlayerPhase.Play;
            }

            if (role == PlayerRole.None)
            {
                role = PlayerRole.Attacker;
            }

            return new PlayerGameState
            {
                Phase = phase,
                Team = team,
                Role = role
            };
        }

        private static PlayerCustomizationState BuildCustomizationState(PlayerCustomizationPayload customization)
        {
            return new PlayerCustomizationState
            {
                FlagID = customization.FlagID,
                HeadgearIDBlueAttacker = customization.HeadgearIDBlueAttacker,
                HeadgearIDRedAttacker = customization.HeadgearIDRedAttacker,
                HeadgearIDBlueGoalie = customization.HeadgearIDBlueGoalie,
                HeadgearIDRedGoalie = customization.HeadgearIDRedGoalie,
                MustacheID = customization.MustacheID,
                BeardID = customization.BeardID,
                JerseyIDBlueAttacker = customization.JerseyIDBlueAttacker,
                JerseyIDRedAttacker = customization.JerseyIDRedAttacker,
                JerseyIDBlueGoalie = customization.JerseyIDBlueGoalie,
                JerseyIDRedGoalie = customization.JerseyIDRedGoalie,
                StickSkinIDBlueAttacker = customization.StickSkinIDBlueAttacker,
                StickSkinIDRedAttacker = customization.StickSkinIDRedAttacker,
                StickSkinIDBlueGoalie = customization.StickSkinIDBlueGoalie,
                StickSkinIDRedGoalie = customization.StickSkinIDRedGoalie,
                StickShaftTapeIDBlueAttacker = customization.StickShaftTapeIDBlueAttacker,
                StickShaftTapeIDRedAttacker = customization.StickShaftTapeIDRedAttacker,
                StickShaftTapeIDBlueGoalie = customization.StickShaftTapeIDBlueGoalie,
                StickShaftTapeIDRedGoalie = customization.StickShaftTapeIDRedGoalie,
                StickBladeTapeIDBlueAttacker = customization.StickBladeTapeIDBlueAttacker,
                StickBladeTapeIDRedAttacker = customization.StickBladeTapeIDRedAttacker,
                StickBladeTapeIDBlueGoalie = customization.StickBladeTapeIDBlueGoalie,
                StickBladeTapeIDRedGoalie = customization.StickBladeTapeIDRedGoalie
            };
        }

        private static T ParseEnum<T>(string value, T fallback) where T : struct
        {
            T parsed;
            if (!string.IsNullOrEmpty(value) && Enum.TryParse(value, true, out parsed))
            {
                return parsed;
            }

            return fallback;
        }

        private static T? ParseNullableEnum<T>(string value) where T : struct
        {
            T parsed;
            if (!string.IsNullOrEmpty(value) && Enum.TryParse(value, true, out parsed))
            {
                return parsed;
            }

            return null;
        }

        private static FixedString32Bytes ToFixedString(string value)
        {
            return new FixedString32Bytes(value ?? string.Empty);
        }
    }
}
