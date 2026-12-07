using System;
using System.Collections.Generic;
using UnityEngine;

namespace PuckReplayMod
{
    // The data of a goal, read the same way from both event systems.
    internal struct GoalScoredInfo
    {
        public PlayerTeam ByTeam;
        public Player GoalPlayer;
        public Player AssistPlayer;
        public Player SecondAssistPlayer;
        public Puck Puck;
    }

    // One owner's subscriptions to Puck's event bus.
    //
    // Up to B1235 Puck has a string event bus (EventManager.AddEventListener("Event_...",
    // Dictionary handler)). B1360 and later (this mod supports B1551) replaced it with typed
    // events (EventManager.Subscribe<T>). The feature code asks for a game event by its meaning
    // here and gets typed arguments, so it does not know which bus the build has. Each method adds
    // one listener; Dispose removes all of them, and the object can then be used again.
    internal sealed class GameEventSubscriptions : IDisposable
    {
#if PUCK_B1551
        private readonly EventListener listener = new EventListener();
#else
        private readonly List<KeyValuePair<string, Action<Dictionary<string, object>>>> listeners =
            new List<KeyValuePair<string, Action<Dictionary<string, object>>>>();

        private void Add(string eventName, Action<Dictionary<string, object>> handler)
        {
            EventManager.AddEventListener(eventName, handler);
            this.listeners.Add(new KeyValuePair<string, Action<Dictionary<string, object>>>(eventName, handler));
        }

        private static T Get<T>(Dictionary<string, object> message, string key) where T : class
        {
            object value;
            return message != null && message.TryGetValue(key, out value) ? value as T : null;
        }
#endif

        public void Dispose()
        {
#if PUCK_B1551
            this.listener.Dispose();
#else
            foreach (KeyValuePair<string, Action<Dictionary<string, object>>> entry in this.listeners)
            {
                EventManager.RemoveEventListener(entry.Key, entry.Value);
            }

            this.listeners.Clear();
#endif
        }

        public void ClientStarted(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<ClientStarted>(message => handler());
#else
            this.Add("Event_OnClientStarted", message => handler());
#endif
        }

        public void ClientStopped(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<ClientStopped>(message => handler());
#else
            this.Add("Event_OnClientStopped", message => handler());
#endif
        }

        public void ServerStopped(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<ServerStopped>(message => handler());
#else
            this.Add("Event_Server_OnServerStopped", message => handler());
#endif
        }

        public void GameStateChanged(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<GameStateChanged>(message => handler());
#else
            this.Add("Event_Everyone_OnGameStateChanged", message => handler());
#endif
        }

        public void PlayerSpawned(Action<Player> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PlayerSpawned>(message => handler(message.Player));
#else
            this.Add("Event_Everyone_OnPlayerSpawned", message => handler(Get<Player>(message, "player")));
#endif
        }

        public void PlayerDespawned(Action<Player> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PlayerDespawned>(message => handler(message.Player));
#else
            this.Add("Event_Everyone_OnPlayerDespawned", message => handler(Get<Player>(message, "player")));
#endif
        }

        // Every per-player value that the recorder writes into a player snapshot.
        public void PlayerStateChanged(Action<Player> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PlayerGameStateChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerCustomizationStateChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerHandednessChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerUsernameChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerNumberChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerGoalsChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerAssistsChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerPositionChanged>(message => handler(message.Player));
#if PUCK_B1572
            this.listener.Subscribe<PlayerSupporterLevelChanged>(message => handler(message.Player));
#else
            this.listener.Subscribe<PlayerPatreonLevelChanged>(message => handler(message.Player));
#endif
            this.listener.Subscribe<PlayerAdminLevelChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerSteamIdChanged>(message => handler(message.Player));
            this.listener.Subscribe<PlayerIsMutedChanged>(message => handler(message.Player));
#else
            Action<Dictionary<string, object>> listener = message => handler(Get<Player>(message, "player"));
            this.Add("Event_Everyone_OnPlayerGameStateChanged", listener);
            this.Add("Event_Everyone_OnPlayerCustomizationStateChanged", listener);
            this.Add("Event_Everyone_OnPlayerHandednessChanged", listener);
            this.Add("Event_Everyone_OnPlayerUsernameChanged", listener);
            this.Add("Event_Everyone_OnPlayerNumberChanged", listener);
            this.Add("Event_Everyone_OnPlayerGoalsChanged", listener);
            this.Add("Event_Everyone_OnPlayerAssistsChanged", listener);
            this.Add("Event_Everyone_OnPlayerPositionChanged", listener);
            this.Add("Event_Everyone_OnPlayerPatreonLevelChanged", listener);
            this.Add("Event_Everyone_OnPlayerAdminLevelChanged", listener);
            this.Add("Event_Everyone_OnPlayerSteamIdChanged", listener);
            this.Add("Event_Everyone_OnPlayerIsMutedChanged", listener);
#endif
        }

        public void GoalScored(Action<GoalScoredInfo> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<GoalScored>(message => handler(new GoalScoredInfo
            {
                ByTeam = message.ByTeam,
                GoalPlayer = message.GoalPlayer,
                AssistPlayer = message.AssistPlayer,
                SecondAssistPlayer = message.SecondAssistPlayer,
                Puck = message.Puck
            }));
#else
            this.Add("Event_Everyone_OnGoalScored", message =>
            {
                object byTeam;
                handler(new GoalScoredInfo
                {
                    ByTeam = message != null && message.TryGetValue("byTeam", out byTeam) && byTeam is PlayerTeam ? (PlayerTeam)byTeam : PlayerTeam.None,
                    GoalPlayer = Get<Player>(message, "goalPlayer"),
                    AssistPlayer = Get<Player>(message, "assistPlayer"),
                    SecondAssistPlayer = Get<Player>(message, "secondAssistPlayer"),
                    Puck = Get<Puck>(message, "puck")
                });
            });
#endif
        }

        public void PlayerBodySpawned(Action<PlayerBody> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PlayerBodySpawned>(message => handler(message.PlayerBody));
#else
            this.Add("Event_Everyone_OnPlayerBodySpawned", message => handler(Get<PlayerBody>(message, "playerBody")));
#endif
        }

        public void PlayerBodyDespawned(Action<PlayerBody> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PlayerBodyDespawned>(message => handler(message.PlayerBody));
#else
            this.Add("Event_Everyone_OnPlayerBodyDespawned", message => handler(Get<PlayerBody>(message, "playerBody")));
#endif
        }

        public void StickSpawned(Action<Stick> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<StickSpawned>(message => handler(message.Stick));
#else
            this.Add("Event_Everyone_OnStickSpawned", message => handler(Get<Stick>(message, "stick")));
#endif
        }

        public void StickDespawned(Action<Stick> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<StickDespawned>(message => handler(message.Stick));
#else
            this.Add("Event_Everyone_OnStickDespawned", message => handler(Get<Stick>(message, "stick")));
#endif
        }

        public void PuckSpawned(Action<Puck> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PuckSpawned>(message => handler(message.Puck));
#else
            this.Add("Event_Everyone_OnPuckSpawned", message => handler(Get<Puck>(message, "puck")));
#endif
        }

        public void PuckDespawned(Action<Puck> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<PuckDespawned>(message => handler(message.Puck));
#else
            this.Add("Event_Everyone_OnPuckDespawned", message => handler(Get<Puck>(message, "puck")));
#endif
        }

        public void ChatMessageAdded(Action<ChatMessage> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<ChatMessageAdded>(message => handler(message.ChatMessage));
#else
            this.Add("Event_OnChatMessageAdded", message => handler(Get<ChatMessage>(message, "chatMessage")));
#endif
        }

        public void TransportFailure(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<TransportFailure>(message => handler());
#else
            this.Add("Event_OnTransportFailure", message => handler());
#endif
        }

        // The argument is the port the game failed to bind, or null when the event does not say.
        public void ServerStartFailed(Action<ushort?> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<ServerStartFailed>(message => handler(message.Port));
#else
            this.Add("Event_OnServerStartFailed", message =>
            {
                object port;
                handler(message != null && message.TryGetValue("port", out port) && port is ushort ? (ushort?)(ushort)port : null);
            });
#endif
        }

        public void ModOrPluginEnableFailed(Action<string> handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<ModEnableFailed>(message => handler("a mod failed to enable"));
            this.listener.Subscribe<PluginEnableFailed>(message => handler("a plugin failed to enable"));
#else
            this.Add("Event_OnModEnableFailed", message => handler("a mod failed to enable"));
            this.Add("Event_OnPluginEnableFailed", message => handler("a plugin failed to enable"));
#endif
        }

        public void MainMenuShown(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<MainMenuShown>(message => handler());
#else
            this.Add("Event_OnMainMenuShow", message => handler());
#endif
        }

        public void MainMenuHidden(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<MainMenuHide>(message => handler());
#else
            this.Add("Event_OnMainMenuHide", message => handler());
#endif
        }

        // The game's menu actions that open another screen or leave the server. The Replay
        // manager closes for each of them.
        public void MenuNavigatedAway(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<MainMenuClickPlay>(message => handler());
            this.listener.Subscribe<TeamSelectRequested>(message => handler());
            this.listener.Subscribe<PositionSelectRequested>(message => handler());
            this.listener.Subscribe<PauseMenuClickServerBrowser>(message => handler());
            this.listener.Subscribe<DisconnectRequested>(message => handler());
#else
            this.Add("Event_OnMainMenuClickPlay", message => handler());
            this.Add("Event_OnPauseMenuClickSelectTeam", message => handler());
            this.Add("Event_OnPauseMenuClickSelectPosition", message => handler());
            this.Add("Event_OnPauseMenuClickServerBrowser", message => handler());
            this.Add("Event_OnPauseMenuClickDisconnect", message => handler());
#endif
        }

        // B1551 only: the game attached its views to a new UI root. Older builds have no such
        // event; the controller polls for the UI each frame on every build.
        public void UiReady(Action handler)
        {
#if PUCK_B1551
            this.listener.Subscribe<UIReady>(message => handler());
#endif
        }
    }
}
