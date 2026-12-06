#!/usr/bin/env sh
# Compile and check the B1551 folder DLL against B1551.1. B1551 is not tested.
#
# B1551 removed the string event bus, the singleton Instance properties and the public network
# variables, so one DLL cannot serve both B1235 and B1551. The B1551 DLL is a separate build of the
# same sources: PuckLibs=libs_1551_1 defines PUCK_B1551 (see the csproj), and the B1551 code paths
# are in Compatibility/GameAccess.cs, Compatibility/GameEvents.cs and Patches/B1551HarmonyPatches.cs.
# The B1551 loader reads it from the B1551/ folder of the mod (see package.sh).
#
# 1. Compile the sources against libs_1551_1, with PUCK_B1551. Nothing is deployed.
# 2. Resolve every reference of that DLL against libs_1551_1. The legacy-only types are not
#    compiled into it, so every category must be 0.
#
# Run from the repo root. Non-zero exit means do not ship.
set -e
cd "$(dirname "$0")"
. ./build-options.sh

echo "=== 1/2  compile the B1551 DLL against libs_1551_1 ==="
dotnet build -p:PuckLibs=libs_1551_1 \
             -p:BaseIntermediateOutputPath=obj_1551_1/ \
             -p:BaseOutputPath=bin_1551_1/ \
             -p:SkipDeploy=true -c "$configuration"

echo
echo "=== 2/2  resolve B1551 DLL references against libs_1551_1 ==="
pwsh -NoProfile -File ./check-references.ps1 -Libs libs_1551_1 -Dll "bin_1551_1/$configuration/net4.8/PuckReplayMod.dll"
