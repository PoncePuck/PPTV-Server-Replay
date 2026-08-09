using System;
using System.Globalization;
using HarmonyLib;

namespace PuckReplayMod
{
    // One mod DLL has to run on more than one Puck build, so everything version-dependent is
    // decided here, once, at load.
    //
    // Behaviour is chosen by *capability*, never by build number: Puck B1213 rebuilt the native
    // replay system, and a build-number comparison would need editing again for every future
    // release that keeps the new one. The build number is only ever used for display and for the
    // replay header's informational GameVersion string.
    internal static class GameVersionCompat
    {
        // B1153 and earlier drive playback through ReplayPlayer's tick/event map. B1213 replaced
        // that with a ReplayRecording plus per-object sample tracks and deleted EventMap along
        // with the four per-tick move structs, so this field is the exact thing the legacy
        // playback engine needs in order to work at all.
        // Resolved by name rather than typeof(ReplayPlayer) so that a build which removes the
        // class outright still lands on the modern engine, instead of throwing out of this static
        // initialiser and taking the whole mod with it.
        private static readonly Type ReplayPlayerType = AccessTools.TypeByName("ReplayPlayer");

        private static readonly bool hasLegacyReplayPlayer =
            ReplayPlayerType != null && AccessTools.Field(ReplayPlayerType, "EventMap") != null;

        public static Type LegacyReplayPlayerType
        {
            get { return ReplayPlayerType; }
        }

        // Application.version is a Unity API and must not be touched from the background threads
        // that load and save replays, so it is read once on the main thread at mod enable and
        // cached. Header DTOs are constructed on those threads.
        private static string buildNumber = ReplayModConstants.MinimumSupportedGameVersion;

        public static bool HasLegacyReplayPlayer
        {
            get { return hasLegacyReplayPlayer; }
        }

        // The Puck build number as a string ("1153", "1213"), or the minimum supported version if
        // the game ever stops reporting a numeric one.
        public static string BuildNumberString
        {
            get { return buildNumber; }
        }

        public static string EngineName
        {
            get { return hasLegacyReplayPlayer ? "legacy" : "modern"; }
        }

        // Call once, on the main thread, before anything records or reads a replay.
        public static void Initialize()
        {
            try
            {
                ushort version = ApplicationManager.Version;
                if (version > 0)
                {
                    buildNumber = version.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Could not read the Puck build number: " + exception.Message);
            }
        }

        public static string Describe()
        {
            return "Puck " + BuildNumberString + " (" + EngineName + " replay engine)";
        }
    }
}
