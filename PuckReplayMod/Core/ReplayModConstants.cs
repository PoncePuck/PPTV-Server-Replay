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
        // What this mod WRITES. Read ceilings are separate (below) so that reading a foreign format
        // never implies writing it.
        public const int ReplayDtoFormatVersion = 5;
        public const int ReplayBinaryFormatVersion = 5;

        // Version namespaces.
        //
        // Upstream (JohnEaganFS/Replay-Mod) and this fork increment the same two counters
        // independently: upstream is on container 6 / DTO 4, this fork on container 5 / DTO 5. A bare
        // number therefore does not say who minted it, and upstream reaching DTO 5 would produce a
        // file this mod would happily accept and misparse -- the format has no per-event length
        // prefixes, so that decodes into plausible garbage rather than failing cleanly.
        //
        // The rule: this fork never mints another number in the shared low range. The next time the
        // format changes here it writes ForkVersionBase, not 6. Upstream will never reach 1000, so
        // from then on a version identifies its own lineage. Until that happens we keep writing 5/5,
        // so no file this mod produces changes by a single byte.
        //
        // Files already written are unambiguous too: upstream's container is already 6 and only
        // rises, so any upstream file carrying DTO 5 necessarily carries container >= 6. The pair
        // (container 5, DTO 5) is permanently ours.
        public const int ForkVersionBase = 1000;

        // Highest shared-lineage versions this mod can read. Container 6 is upstream's chunk envelope
        // (per-chunk DEFLATE plus delta-encoded transform frames).
        public const int MaxReadableSharedContainerVersion = 6;

        // The DTO version does NOT describe the header -- that layout is fixed and never branches on
        // it. What it describes is the event-kind vocabulary, in a stream with no per-event length
        // prefixes, so accepting a DTO number minted by the other lineage means decoding an unknown
        // kind as one of ours and desynchronising the rest of the match into plausible garbage.
        //
        // Hence a per-lineage ceiling rather than one number. DTO 5 is this fork's (it added event
        // kind 17, CompAdjustDims); upstream is on 4. A container above what this fork writes can only
        // have come from upstream, so the DTO number inside it is upstream's and 4 is the most we
        // know how to read -- which is exactly the cross-check the container rule below implies.
        public const int MaxReadableSharedDtoVersion = 5;
        public const int MaxReadableUpstreamDtoVersion = 4;

        // No fork-lineage format has been minted yet, so nothing at or above ForkVersionBase is
        // readable. Raise these in the same change that first writes a fork-lineage version.
        public const int MaxReadableForkContainerVersion = ForkVersionBase - 1;
        public const int MaxReadableForkDtoVersion = ForkVersionBase - 1;

        // Local summary-cache key. It never leaves this machine, so it has no collision surface with
        // upstream's (which is on 9) and deliberately does not follow the rule above.
        public const int ReplaySummaryCacheVersion = 7;
        // This fork's own manifest and Workshop item. Both previously pointed at the upstream mod
        // (JohnEaganFS/Replay-Mod, Workshop 3726818657), which meant the in-game update check read a
        // version line nobody here controls: upstream is on 1.0.0 and a different replay format, so
        // every user of this fork was shown an update prompt that sent them to a different mod.
        public const string UpdateManifestUrl = "https://raw.githubusercontent.com/PoncePuck/PPTV-Server-Replay/main/update-manifest.json";
        public const string UpdateDownloadUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3759814919";
    }
}
