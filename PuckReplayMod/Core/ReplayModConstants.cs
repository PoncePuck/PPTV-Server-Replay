namespace PuckReplayMod
{
    public static class ReplayModConstants
    {
        public const string ModName = "Replay Mod";
        public const string ModGuid = "puck.replaymod.client";
        public const string ModVersion = "0.1.5";
        public const string TargetGameVersion = "1153";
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
        public const string UpdateManifestUrl = "https://raw.githubusercontent.com/JohnEaganFS/Replay-Mod/main/update-manifest.json";
        public const string UpdateDownloadUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3726818657";
    }
}
