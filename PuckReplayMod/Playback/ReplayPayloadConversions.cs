using System;
using UnityEngine;

namespace PuckReplayMod
{
    // Turning stored replay payloads back into the game's own types. Shared by both playback
    // engines, and deliberately free of anything version-specific: every type it touches is
    // identical across the Puck builds the mod supports.
    internal static class ReplayPayloadConversions
    {
        // Ordering within a single tick. Lifecycle has to settle before motion is applied, or a
        // transform frame would be addressed to an object that has not spawned yet (or has just
        // been replaced). Despawns come before spawns so a body that is replaced in the same tick
        // does not collide with its own successor.
        public static int GetEventPriority(string eventType)
        {
            switch (eventType)
            {
                case "InitialSnapshot":
                    return 0;
                case "PlayerSpawned":
                    return 1;
                case "PlayerState":
                    return 2;
                case "PlayerBodyDespawned":
                    return 3;
                case "StickDespawned":
                    return 4;
                case "PlayerBodySpawned":
                    return 5;
                case "StickSpawned":
                    return 6;
                case "PuckDespawned":
                    return 7;
                case "PuckSpawned":
                    return 8;
                case "TransformFrame":
                    return 20;
                default:
                    return 10;
            }
        }

        public static bool IsLifecycleEvent(string eventType)
        {
            return eventType == "PlayerSpawned" ||
                eventType == "PlayerDespawned" ||
                eventType == "PlayerBodySpawned" ||
                eventType == "PlayerBodyDespawned" ||
                eventType == "StickSpawned" ||
                eventType == "StickDespawned" ||
                eventType == "PuckSpawned" ||
                eventType == "PuckDespawned";
        }

        // Replay players are spawned into a phase/team/role, so a snapshot taken while the player
        // was still in a menu has to be nudged into something playable or the body never appears.
        public static PlayerGameState BuildGameState(PlayerSnapshotPayload player)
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

        public static PlayerCustomizationState BuildCustomizationState(PlayerSnapshotPayload player)
        {
            PlayerCustomizationPayload customization = player != null ? player.Customization : null;
            if (customization == null)
            {
                return default(PlayerCustomizationState);
            }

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

        public static T ParseEnum<T>(string value, T fallback) where T : struct
        {
            T parsed;
            if (!string.IsNullOrEmpty(value) && Enum.TryParse(value, true, out parsed))
            {
                return parsed;
            }

            return fallback;
        }

        public static Vector3 ToVector3(Vector3Dto dto)
        {
            return dto == null ? Vector3.zero : new Vector3(dto.X, dto.Y, dto.Z);
        }

        public static Vector2 ToVector2(Vector2Dto dto)
        {
            return dto == null ? Vector2.zero : new Vector2(dto.X, dto.Y);
        }

        public static Quaternion ToQuaternion(QuaternionDto dto)
        {
            return dto == null ? Quaternion.identity : new Quaternion(dto.X, dto.Y, dto.Z, dto.W);
        }
    }
}
