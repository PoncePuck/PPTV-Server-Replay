#!/usr/bin/env sh
# The same two checks as build-1213-gate.sh, against Puck B1235.
#
# 1. Compile the shared and modern sources against libs_1235. Legacy-only playback sources are
#    excluded, and nothing is deployed.
# 2. Resolve every reference of the shipped root DLL (bin/Debug/net4.8, built from libs_1153)
#    against libs_1235. B1235 loads that DLL, so this check is the one that counts.
#
# Build the shipped DLL first (dotnet build -p:SkipDeploy=true, or package.sh).
# Run from the repo root. Non-zero exit means do not ship.
set -e
cd "$(dirname "$0")"

echo "=== 1/2  compile shared + modern sources against libs_1235 ==="
dotnet build -p:PuckLibs=libs_1235 \
             -p:BaseIntermediateOutputPath=obj_1235/ \
             -p:BaseOutputPath=bin_1235/ \
             -p:SkipDeploy=true "$@"

echo
echo "=== 2/2  resolve shipped DLL references against libs_1235 ==="
pwsh -NoProfile -File ./check-references.ps1 -Libs libs_1235
