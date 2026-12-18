namespace PuckReplayMod
{
    public static class ReplayModConstants
    {
        public const string ModName = "Replay Mod";

        // Historic id, kept only so the value is not lost. Do NOT use it as the Harmony owner id:
        // upstream's Replay Mod ships the same constant, so both copies owned the same patches and
        // UnpatchSelf() from either one silently removed the other's. Nothing else ever read it --
        // settings, files and folders key off ReplayModSettings' own prefix and ReplayMagic.
        public const string ModGuid = "puck.replaymod.client";

        // Harmony owner id for THIS fork's patches, scoped to ForkId so it cannot collide with
        // another copy of the mod. See ForeignReplayModGuard.
        public const string HarmonyId = "puck.replaymod." + ForkId;
        public const string ModVersion = "0.1.10";
        // Oldest Puck build this mod still runs on. The build actually running is detected at
        // load (GameVersionCompat) and is what gets stamped into a recording's header; this
        // constant is only the fallback for when that detection returns nothing.
        public const string MinimumSupportedGameVersion = "1153";
        public const string ReplayFileExtension = ".puckreplay";
        public const string ReplaySummaryFileSuffix = ".summary.json";
        public const string ReplayMagic = "PUCK_REPLAY_V2";
        public const string ReplayBinaryMagic = "PRB1";
        // Identity of THIS fork. Every rule below that says "this fork" means the project published at
        // ForkId -- not whoever happens to be compiling the file.
        //
        // Stated as a constant rather than left implicit because these files get backported. If this
        // source is merged into JohnEaganFS/Replay-Mod, or lifted into a third fork, a rule written as
        // a bare "we" silently follows the code and starts claiming things on behalf of a project that
        // never agreed to them. Keyed to ForkId, the same rule reads as obviously not theirs the moment
        // the identity no longer matches the repository it is sitting in.
        public const string ForkId = "PoncePuck/PPTV-Server-Replay";

        // What ForkId WRITES. Read ceilings are separate (below) so that reading a foreign format
        // never implies writing it. DTO 5 came in with the CompAdjustDims event (binary kind 17): a
        // build predating that event cannot skip it, because the format has no per-event length
        // prefix, so the bump makes an older ValidateHeader reject such a replay cleanly instead of
        // failing on an unknown event kind partway through the match.
        public const int ReplayDtoFormatVersion = 5;
        public const int ReplayBinaryFormatVersion = 5;

        // Version namespaces, owned by ForkId.
        //
        // Two codebases increment these same counters independently: upstream (JohnEaganFS/Replay-Mod)
        // is on container 6 / DTO 4, ForkId on container 5 / DTO 5. A bare number therefore does not
        // say who minted it, and upstream reaching DTO 5 would produce a file this reader would accept
        // and misparse -- the format has no per-event length prefixes, so it decodes into plausible
        // garbage rather than failing cleanly.
        //
        // THE RULE, AND IT BINDS ForkId ONLY: the fork identified by ForkId never mints another number
        // in the shared low range. The next time the format changes here it writes ForkVersionBase,
        // not 6. Upstream will never reach 1000, so from then on a version identifies its own lineage.
        // Until that happens ForkId keeps writing 5/5, so no file it produces changes by a byte.
        //
        // If you are reading this in a repository that is NOT ForkId -- a backport, a re-fork, a merge
        // upstream -- this reservation is not yours and following it would recreate the collision it
        // exists to prevent. Set ForkId to your own project and pick a DIFFERENT base, or delete the
        // rule and the Fork* constants outright.
        //
        // Files already written are unambiguous: upstream's container is already 6 and only rises, so
        // any upstream file carrying DTO 5 necessarily carries container >= 6. The pair
        // (container 5, DTO 5) is permanently ForkId's.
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

        // Stamped into caches and other local side files so they can be told apart from upstream's.
        // Both mods write summaries into the same folder under the same file names and key them on a
        // CacheVersion counter they mint independently, so the producer has to be recorded rather
        // than inferred -- reading upstream's 9 as though it were on this fork's scale is exactly how
        // readable replays came to be labelled UNSUPPORTED.
        public const string SummaryCacheProducer = ForkId;

        // Local summary-cache key, meaningful only alongside SummaryCacheProducer. It never leaves
        // this machine, so it does not need the fork version namespace; a cache from any other
        // producer is discarded and rebuilt rather than compared against this number.
        public const int ReplaySummaryCacheVersion = 7;
        // This fork's own manifest and Workshop item. Both previously pointed at the upstream mod
        // (JohnEaganFS/Replay-Mod, Workshop 3726818657), which meant the in-game update check read a
        // version line nobody here controls: upstream is on 1.0.0 and a different replay format, so
        // every user of this fork was shown an update prompt that sent them to a different mod.
        public const string UpdateManifestUrl = "https://raw.githubusercontent.com/PoncePuck/PPTV-Server-Replay/main/update-manifest.json";
        public const string UpdateDownloadUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3759814919";
    }
}
