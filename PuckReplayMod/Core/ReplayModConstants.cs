namespace PuckReplayMod
{
    public static class ReplayModConstants
    {
        public const string ModName = "Replay Mod";
        public const string ModGuid = "puck.replaymod.client";
        public const string ModVersion = "0.1.6";
        // Oldest Puck build this mod still runs on. The build actually running is detected at
        // load (GameVersionCompat) and is what gets stamped into a recording's header; this
        // constant is only the fallback for when that detection returns nothing.
        public const string MinimumSupportedGameVersion = "1153";
        public const string ReplayFileExtension = ".puckreplay";
        public const string ReplaySummaryFileSuffix = ".summary.json";
        public const string ReplayMagic = "PUCK_REPLAY_V2";
        public const string ReplayBinaryMagic = "PRB1";
        // Bumped to 5 with the CompAdjustDims event (binary kind 17). A build predating that
        // event cannot skip it (the format has no per-event length prefix), so this makes its
        // ValidateHeader reject such a replay cleanly ("newer format") instead of throwing an
        // unknown-event-kind error partway through loading the whole match.
        public const int ReplayDtoFormatVersion = 5;
        public const int ReplayBinaryFormatVersion = 5;
        public const int ReplaySummaryCacheVersion = 7;
        // This fork's own manifest and Workshop item. Both previously pointed at the upstream mod
        // (JohnEaganFS/Replay-Mod, Workshop 3726818657), which meant the in-game update check read a
        // version line nobody here controls: upstream is on 1.0.0 and a different replay format, so
        // every user of this fork was shown an update prompt that sent them to a different mod.
        public const string UpdateManifestUrl = "https://raw.githubusercontent.com/PoncePuck/PPTV-Server-Replay/main/update-manifest.json";
        public const string UpdateDownloadUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3759814919";
    }
}
