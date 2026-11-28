#!/usr/bin/env bash
# Copies the rig's three shipped artifacts into this project, together, so they always match, and
# names the library's build beside them:
#   libsx_rig.so              -> Assets/Plugins/Android/libs/arm64-v8a/libsx_rig.so
#   sx_rig_config_keys.json   -> Assets/RealityLog/Resources/sx_rig_config_keys.json
#   sx_operator_notices.json  -> Assets/RealityLog/Resources/sx_operator_notices.json
#   sx_rig_build.json         -> Assets/RealityLog/Resources/sx_rig_build.json (written: the .so's
#                                sha256 and the sx commit its libsx_rig.so.build.json names, null
#                                without one; the app sends it as quest_app_build and the
#                                seal keeps it with every episode as /sxd/capture_app)
# The notices file is the operator's words keyed by the codes libsx_rig names (OperatorNotices.cs);
# the phone's catalogue equals it, so both screens say the same.
# The keys file is libsx_rig's own open-config key list (generated from rig.rs KNOWN); the app
# validates pod_config.json and builds the sx_rig_open config against it, and the host harness
# (tools/sx-rig-stub/test_binding.sh) fails when the app's policy names a key it does not list.
#   SX_QUEST_RIG   the sx checkout's packages/sx-rig-runtime (required)
#   RIG_SO         the built library (default ~/p3/.build/quest-rig/aarch64-linux-android/release/libsx_rig.so)
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
rig="${SX_QUEST_RIG:?set SX_QUEST_RIG to packages/sx-rig-runtime in an sx checkout}"
so="${RIG_SO:-$HOME/p3/.build/quest-rig/aarch64-linux-android/release/libsx_rig.so}"
keys="$rig/include/sx_rig_config_keys.json"
notices="$rig/include/sx_operator_notices.json"
[[ -f "$so" ]] || { echo "no library at $so" >&2; exit 1; }
[[ -f "$keys" ]] || { echo "no key list at $keys (is SX_QUEST_RIG packages/sx-rig-runtime?)" >&2; exit 1; }
[[ -f "$notices" ]] || { echo "no notice table at $notices" >&2; exit 1; }
cp "$so" "$root/Assets/Plugins/Android/libs/arm64-v8a/libsx_rig.so"
cp "$keys" "$root/Assets/RealityLog/Resources/sx_rig_config_keys.json"
cp "$notices" "$root/Assets/RealityLog/Resources/sx_operator_notices.json"
so_sha="$(sha256sum "$root/Assets/Plugins/Android/libs/arm64-v8a/libsx_rig.so" | cut -d' ' -f1)"
# The sx commit is what sx-rig-runtime's build-android.sh wrote beside the library it built
# (libsx_rig.so.build.json), and only when that file's digest is this library's: a library
# from elsewhere, or from a tree with tracked changes, names no commit, never a guessed one.
sx_commit_json=null
if [[ -f "$so.build.json" ]]; then
    built="$(python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(d.get("libsx_rig_so_sha256") or ""); print(d.get("sx_commit") or "")' "$so.build.json")"
    built_sha="${built%%$'\n'*}"
    built_commit="${built#*$'\n'}"
    if [[ "$built_sha" == "$so_sha" && "$built_commit" =~ ^[0-9a-f]{40}$ ]]; then
        sx_commit_json="\"$built_commit\""
    fi
fi
[[ "$sx_commit_json" != null ]] || echo "no build record for this library at $so.build.json: sx_rig_build.json names no sx commit" >&2
cat > "$root/Assets/RealityLog/Resources/sx_rig_build.json" <<JSON
{"schema": "oqc.sx-rig-build/v1", "libsx_rig_so_sha256": "$so_sha", "libsx_rig_sx_commit": $sx_commit_json}
JSON
sha256sum "$root/Assets/Plugins/Android/libs/arm64-v8a/libsx_rig.so" "$root/Assets/RealityLog/Resources/sx_rig_config_keys.json" \
    "$root/Assets/RealityLog/Resources/sx_operator_notices.json"
cat "$root/Assets/RealityLog/Resources/sx_rig_build.json"
