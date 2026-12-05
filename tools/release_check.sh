#!/usr/bin/env bash
# Release check (spec playable-demo 3.12 D35): starts an exported build in a window and checks it from outside
# (tools/release_check.py): title screen shot, a backtick keypress, a second shot, no script or engine errors in its log.
#   tools/release_check.sh <shots folder> [player|dev]   (default player: build/demo, the console must NOT open;
#                                                          dev: build/dev, the control, the console MUST open)
# Takes focus for a few seconds. Exit 0 ok, 1 a check failed, 2 no build or no window, 124 a stall.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
shots=${1:?usage: tools/release_check.sh <shots folder> [player|dev]}
level=${2:-player}
case $level in
	player) exe="$root/build/demo/rpgDemo.exe"; expect=no ;;
	dev) exe="$root/build/dev/rpgDemo.exe"; expect=yes ;;
	*) echo "release_check.sh: level must be player or dev" >&2; exit 2 ;;
esac
# Spec player-auth A6: the player build holds no test-account code (Rpg.Client.Testing, the rpg-dev-tools client and its secret).
if [[ $level == player ]]; then
	data=$(ls -d "$root"/build/demo/data_rpgDemo_* 2> /dev/null | head -1)
	[[ -n $data ]] || { echo "release_check.sh: no C# data folder in build/demo"; exit 2; }
	if [[ -e $(ls "$data"/Rpg.Client.Testing.dll 2> /dev/null | head -1) ]] || grep -rlaq "rpg-dev-tools" "$data"; then
		echo "FAIL player build contains test-account code (Rpg.Client.Testing or rpg-dev-tools in $data)"
		exit 1
	fi
	echo "ok player build has no test-account code"
fi
log=$(mktemp)
"$root/tools/watch.sh" --name "release-check-$level" --timeout 180 --log "$log" -- \
	python "$root/tools/release_check.py" --exe "$exe" --name "$level" --shots "$shots" --expect-console "$expect"
code=$?
cat "$log"
exit $code
