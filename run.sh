#!/bin/sh
# Runs every scenario, three at a time. Arguments: scenario name parts (default: all).
cd "$(dirname "$0")/tests"
dotnet build -c Release 2>&1 | grep -E " error " | sort -u | cut -c1-260 | grep . && exit 1
R="timeout 100 dotnet bin/Release/net11.0/GroupPathfinding.Tests.dll"
[ $# -eq 0 ] && set -- "wall" "midway" "narrow" "far apart" "open ground" "swimmer decides" "good swimmers" "hurt" "boxed" "first half" "long trip" "same with" "orders changed" "people" "only way" "pack animal" "snags the" "by road" "twenty times"
printf '%s\n' "$@" | xargs -P 3 -I{} sh -c "$R '{}' -v > /tmp/out.\$\$ 2>&1; cat /tmp/out.\$\$; rm /tmp/out.\$\$" | cut -c1-500
