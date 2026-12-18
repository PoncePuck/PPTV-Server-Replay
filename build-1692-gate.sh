#!/usr/bin/env sh
# Compile and check the B1692 folder DLL against B1692.
#
# B1692 keeps the B1572 API set (the supporter level, the mute list). The B1692 client blocks a mod
# without a B1692/ folder, so the B1692 DLL is a fourth build of the same sources:
# PuckLibs=libs_1692 defines PUCK_B1551, PUCK_B1572 and PUCK_B1692 (see the csproj). The B1692
# loader reads it from the B1692/ folder of the mod (see package.sh).
#
# libs_1692 holds the B1692 Linux dedicated-server assemblies (Puck_Data/Managed). The B1692
# Windows client has the same game code.
#
# 1. Compile the sources against libs_1692, with PUCK_B1551, PUCK_B1572 and PUCK_B1692. Nothing is
#    deployed.
# 2. Resolve every reference of that DLL against libs_1692, and check the game API contracts
#    (check-references.ps1). The legacy-only types are not compiled into it, so every category
#    must be 0.
#
# Run from the repo root. Non-zero exit means do not ship.
set -e
cd "$(dirname "$0")"
. ./build-options.sh

echo "=== 1/2  compile the B1692 DLL against libs_1692 ==="
dotnet build -p:PuckLibs=libs_1692 \
             -p:BaseIntermediateOutputPath=obj_1692/ \
             -p:BaseOutputPath=bin_1692/ \
             -p:SkipDeploy=true -c "$configuration"

echo
echo "=== 2/2  resolve B1692 DLL references against libs_1692 ==="
pwsh -NoProfile -File ./check-references.ps1 -Libs libs_1692 -Dll "bin_1692/$configuration/net4.8/PuckReplayMod.dll"
