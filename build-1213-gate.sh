#!/usr/bin/env sh
# Two checks that together say "the shipped DLL is safe on the newer Puck build".
#
# 1. Compile the shared and modern sources against libs_1213. Catches anything *deleted* that the
#    non-legacy code still names. Legacy-only playback sources are excluded (they are written
#    against pre-B1213 replay types on purpose) and nothing is deployed -- this is not a build you
#    ship, it is a check.
#
# 2. Resolve every reference the *shipped* DLL actually carries against libs_1213. Strictly
#    stronger than the compile: it also catches a changed signature, which recompiles green while
#    the shipped bytes still point at the old one, and it distinguishes references that break a
#    class at load from ones that only break a method when it is called.
#
# Run from the repo root. Non-zero exit means do not ship.
set -e
cd "$(dirname "$0")"
. ./build-options.sh

echo "=== 1/2  compile shared + modern sources against libs_1213 ==="
dotnet build -p:PuckLibs=libs_1213 \
             -p:BaseIntermediateOutputPath=obj_1213/ \
             -p:BaseOutputPath=bin_1213/ \
             -p:SkipDeploy=true -c "$configuration"

echo
echo "=== 2/2  resolve shipped DLL references against libs_1213 ==="
pwsh -NoProfile -File ./check-references.ps1 -Libs libs_1213 -Configuration "$configuration"
