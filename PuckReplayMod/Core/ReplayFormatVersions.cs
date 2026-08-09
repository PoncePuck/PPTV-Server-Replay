namespace PuckReplayMod
{
    // How a replay's version numbers should be read. See the version-namespace comment in
    // ReplayModConstants: two codebases increment the same counters, so a version is only meaningful
    // alongside the lineage that minted it.
    public enum ReplayFormatSupport
    {
        // Written by this fork (or by the shared history both forks descend from).
        Current,

        // A foreign format from the shared lineage that this mod can still read -- today that means
        // upstream's container 6.
        Upstream,

        // Above its own lineage's read ceiling.
        Unsupported
    }

    public static class ReplayFormatVersions
    {
        public static bool IsForkLineage(int version)
        {
            return version >= ReplayModConstants.ForkVersionBase;
        }

        public static bool IsReadableContainerVersion(int containerVersion)
        {
            if (containerVersion < 1)
            {
                return false;
            }

            return IsForkLineage(containerVersion)
                ? containerVersion <= ReplayModConstants.MaxReadableForkContainerVersion
                : containerVersion <= ReplayModConstants.MaxReadableSharedContainerVersion;
        }

        // The DTO ceiling depends on which lineage minted the file, and the container version is what
        // says so: upstream's container is already 6 and only rises, so a container above what this
        // fork writes is upstream's, and the DTO number in it means what upstream means by it.
        // Without this cross-check an upstream DTO 5 -- a number they are free to mint at any time --
        // would be accepted as if it were ours and decoded with our event-kind vocabulary.
        public static int MaxReadableDtoVersionFor(int containerVersion)
        {
            if (IsForkLineage(containerVersion))
            {
                return ReplayModConstants.MaxReadableForkDtoVersion;
            }

            return containerVersion > ReplayModConstants.ReplayBinaryFormatVersion
                ? ReplayModConstants.MaxReadableUpstreamDtoVersion
                : ReplayModConstants.MaxReadableSharedDtoVersion;
        }

        // Deliberately has no lower bound: every DTO version below the ceiling was readable before
        // this split existed, and narrowing that would reject files that load today.
        public static bool IsReadableDtoVersion(int containerVersion, int dtoVersion)
        {
            return IsForkLineage(dtoVersion)
                ? dtoVersion <= ReplayModConstants.MaxReadableForkDtoVersion
                : dtoVersion <= MaxReadableDtoVersionFor(containerVersion);
        }

        // For the legacy JSON replay format, which has no container version of its own. Those files
        // are always this lineage's.
        public static bool IsReadableJsonDtoVersion(int dtoVersion)
        {
            return IsReadableDtoVersion(ReplayModConstants.ReplayBinaryFormatVersion, dtoVersion);
        }

        // Whether a container uses upstream's compressed/delta chunk envelope. Deliberately NOT a bare
        // `>= 6`: a future fork-lineage container (1000+) is numerically above 6 but is this fork's
        // own format, and would otherwise be parsed with upstream's 36-byte chunk header and 44-byte
        // index entries the moment the fork version is minted.
        public static bool UsesChunkEnvelope(int containerVersion)
        {
            return !IsForkLineage(containerVersion) &&
                containerVersion >= ReplayModConstants.MaxReadableSharedContainerVersion;
        }

        // Drives the library badge, so it reports a resolved fact rather than inferring from a bare
        // integer. A container above what this mod writes but still readable is a foreign format and
        // is labelled as such -- calling it "current" would be wrong.
        public static ReplayFormatSupport GetSupport(int containerVersion, int dtoVersion)
        {
            if (!IsReadableContainerVersion(containerVersion) || !IsReadableDtoVersion(containerVersion, dtoVersion))
            {
                return ReplayFormatSupport.Unsupported;
            }

            return !IsForkLineage(containerVersion) && containerVersion > ReplayModConstants.ReplayBinaryFormatVersion
                ? ReplayFormatSupport.Upstream
                : ReplayFormatSupport.Current;
        }

        public static string DescribeLineage(int version)
        {
            return IsForkLineage(version) ? "fork format" : "shared/upstream format";
        }
    }
}
