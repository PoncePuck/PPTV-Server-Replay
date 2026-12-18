#!/usr/bin/env sh
# Builds the four DLLs, runs every gate, and writes the mod folder to dist/Replay Mod/:
#
#   dist/Replay Mod/PuckReplayMod.dll         root DLL: Puck B1153, B1213 and B1235
#   dist/Replay Mod/B1551/PuckReplayMod.dll   Puck B1551.1 (B1551 is not tested)
#   dist/Replay Mod/B1572/PuckReplayMod.dll   Puck B1572 and B1572.4
#   dist/Replay Mod/B1692/PuckReplayMod.dll   Puck B1692
#
# Up to B1235 the game loads the first DLL in the top folder of the mod only. B1551 loads the DLL
# in the B<n> folder with the highest n that is not more than the game build, and it blocks a mod
# whose folder is not B<the game build> (BasePlugin.IsCompatible). So a later Puck build needs a new
# B<n> folder.
#
# Nothing is deployed. Copy dist/Replay Mod/ to the Workshop uploader or a Plugins folder by hand.
# Run from the repo root. Non-zero exit means a build or a gate failed; dist/ is then not written.
set -e
cd "$(dirname "$0")"
. ./build-options.sh

echo "=== check replay physics signatures ==="
for mode in Modern B1213 SignatureMismatch Legacy; do
    pwsh -NoProfile -File ./tests/test-replay-kinematic.ps1 -Mode "$mode"
done

echo "=== build the root DLL against libs_1153 ==="
dotnet build -c "$configuration" -p:PuckLibs=libs_1153 -p:SkipDeploy=true

echo
echo "=== root DLL against libs_1153 (the build it is compiled for) ==="
pwsh -NoProfile -File ./check-references.ps1 -Libs libs_1153 -Configuration "$configuration"

echo
sh ./build-1213-gate.sh -c "$configuration"
echo
sh ./build-1235-gate.sh -c "$configuration"
echo
sh ./build-1551-gate.sh -c "$configuration"
echo
sh ./build-1572-gate.sh -c "$configuration"
echo
sh ./build-1692-gate.sh -c "$configuration"

out="dist/Replay Mod"
rm -rf "$out"
mkdir -p "$out/B1551" "$out/B1572" "$out/B1692"
cp "bin/$configuration/net4.8/PuckReplayMod.dll" "$out/PuckReplayMod.dll"
cp "bin_1551_1/$configuration/net4.8/PuckReplayMod.dll" "$out/B1551/PuckReplayMod.dll"
cp "bin_1572/$configuration/net4.8/PuckReplayMod.dll" "$out/B1572/PuckReplayMod.dll"
cp "bin_1692/$configuration/net4.8/PuckReplayMod.dll" "$out/B1692/PuckReplayMod.dll"

echo
echo "=== package written to $out ==="
ls -l "$out" "$out/B1551" "$out/B1572" "$out/B1692"
