#!/usr/bin/env sh
# Compile and check the B1572 folder DLL against B1572.
#
# B1572 keeps the B1551 API generation, but renames the Patreon level to the supporter level
# (Player.SupporterLevel, the private network variable "supporterLevel" and the event
# PlayerSupporterLevelChanged). A DLL built for B1551.1 does not load these members on B1572, and the
# B1572 client blocks a mod without a B1572/ folder. So the B1572 DLL is a third build of the same
# sources: PuckLibs=libs_1572 defines PUCK_B1551 and PUCK_B1572 (see the csproj). The B1572 loader
# reads it from the B1572/ folder of the mod (see package.sh).
#
# 1. Compile the sources against libs_1572, with PUCK_B1551 and PUCK_B1572. Nothing is deployed.
# 2. Resolve every reference of that DLL against libs_1572, and check the game API contracts
#    (check-references.ps1). The legacy-only types are not compiled into it, so every category
#    must be 0.
#
# Run from the repo root. Non-zero exit means do not ship.
set -e
cd "$(dirname "$0")"
. ./build-options.sh

echo "=== 1/2  compile the B1572 DLL against libs_1572 ==="
dotnet build -p:PuckLibs=libs_1572 \
             -p:BaseIntermediateOutputPath=obj_1572/ \
             -p:BaseOutputPath=bin_1572/ \
             -p:SkipDeploy=true -c "$configuration"

echo
echo "=== 2/2  resolve B1572 DLL references against libs_1572 ==="
pwsh -NoProfile -File ./check-references.ps1 -Libs libs_1572 -Dll "bin_1572/$configuration/net4.8/PuckReplayMod.dll"
