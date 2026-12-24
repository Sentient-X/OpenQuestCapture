# nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RealityLog.Rig
{
    /// <summary>
    /// The sx_rig_open config and the validation of pod_config.json. The keys sx_rig_open
    /// accepts are not listed here: they are libsx_rig's own (rig.rs KNOWN), shipped beside the
    /// .so as <c>sx_rig_config_keys.json</c> (Assets/RealityLog/Resources, copied by
    /// scripts/copy_rig_artifacts.sh) and passed in as <c>rigKeys</c>. What this file owns is
    /// app policy: which of those keys pod_config.json may set, and the app's own keys. No
    /// UnityEngine dependency, so it is tested on the host (tools/sx-rig-stub/test_binding.sh).
    /// </summary>
    public static class RigOpenConfig
    {
        /// <summary>The key list's schema, as quest-rig publishes it.</summary>
        public const string KeysSchema = "sx.rig_config_keys/v1";

        /// <summary>
        /// <c>"dev_offline": true</c>, written over adb by an engineer on a development headset
        /// only: libsx_rig opens with it (no Factory site, uplink, custody or hand-off; a start
        /// needs no task, table or check-in), the app starts no phone link, pod setup or break
        /// alarm and serves its API on loopback only. Takes record and seal exactly as on the
        /// floor, wrist cameras and encoders included, and stay on the headset (pull and delete
        /// them over adb). Absent or false, nothing changes and nothing is sent.
        /// </summary>
        public const string DevOfflineKey = "dev_offline";

        /// <summary>pod_config.json keys the app itself reads; never sent to the rig.</summary>
        public static readonly string[] AppKeys = { DevOfflineKey };

        /// <summary>Whether pod_config.json turns on <see cref="DevOfflineKey"/>; only a JSON true does.</summary>
        public static bool DevOffline(JObject podConfig) =>
            podConfig[DevOfflineKey] is JValue { Type: JTokenType.Boolean } flag && (bool)flag;

        /// <summary>
        /// pod_config.json keys the app no longer reads, tolerated so a headset provisioned
        /// before still opens, never sent: <c>operator_id</c> (the rig seals the Factory shift's
        /// collector now), <c>local_only</c> (the Local only mode, removed 2026-11-22: an enrolled
        /// headset always declares, and one not set up records nothing), and the locked wrist
        /// colour (<c>gripper_colour_preset_left</c>, <c>gripper_colour_preset_right</c>,
        /// <c>umi_wrist_colour_001</c>; removed 2026-11-27 after build 115 stopped sending it:
        /// one room's exposure and white balance turned the wrists blue and dark under any other
        /// light, so the cameras run auto white balance and the rig's exposure controller).
        /// </summary>
        public static readonly string[] RetiredKeys =
            { "operator_id", "local_only", "gripper_colour_preset_left", "gripper_colour_preset_right", "umi_wrist_colour_001" };

        /// <summary>The retired keys a pod_config.json still carries, for the one log line that names them.</summary>
        public static string[] RetiredPodConfigKeys(JObject podConfig) =>
            podConfig.Properties().Select(p => p.Name).Where(RetiredKeys.Contains).ToArray();

        /// <summary>Rig settings pod_config.json may give, sent when present.</summary>
        public static readonly string[] Settings =
            { "min_free_bytes", "max_episode_seconds", "seal", "headset_serial", "pod_name", "tailscale_ip" };

        /// <summary>The site pod_config.json may give, sent when present.</summary>
        public static readonly string[] Site = { "factory_url", "auth_url", "rig_type_id", "upload_limit_mib_s", "lan_limit_mib_s", "lan_recording_limit_mib_s" };

        /// <summary>Rig keys the app sets itself (pod_config.json may not).</summary>
        public static readonly string[] AppSet =
            { "staging_dir", "credentials_dir", "rig_config_path", "embodiment_assets_dir", "rig" };

        /// <summary>
        /// Rig keys the app sets when the shipped rig list has them (a newer rig): the installed
        /// APK's content identity, which the rig reports as its recorder build, and the app's
        /// version, which the rig's activity names as its Quest app, and the build's sources
        /// (<c>quest_app_build</c>), which the seal keeps with every episode as its capture app.
        /// </summary>
        public static readonly string[] OptionalAppSet = { "quest_apk_build_id", "quest_app_version", "quest_app_build" };

        /// <summary>The <c>quest_app_version</c> value: the app's versionName and versionCode.</summary>
        public static JObject QuestAppVersion(string versionName, long versionCode) => new()
        {
            ["version_name"] = versionName,
            ["version_code"] = versionCode,
        };

        /// <summary>
        /// The <c>quest_app_build</c> value: the Android package, and the sources this APK was
        /// built from as the build wrote them into Resources: <c>oqc_build.json</c> (the
        /// OpenQuestCapture and QuestCameraLib commits; scripts/archive_release.sh --build writes
        /// it, so a development build has none) and <c>sx_rig_build.json</c> (the libsx_rig.so
        /// digest and its sx commit; scripts/copy_rig_artifacts.sh writes it beside the .so).
        /// Only a well-formed fact is named: a commit is 40 lowercase hex digits, a digest 64, and
        /// anything else (a missing or unreadable file, a malformed value) is left out, so the
        /// rig seals it as unknown and never refuses the open over it.
        /// </summary>
        public static JObject QuestAppBuild(string? packageName, string? oqcBuildJson, string? sxRigBuildJson)
        {
            var build = new JObject();
            if (!string.IsNullOrWhiteSpace(packageName) && packageName!.Length <= 255) build["package_name"] = packageName;
            foreach (var (json, keys) in new[]
            {
                (oqcBuildJson, new[] { ("oqc_commit", 40), ("questcameralib_commit", 40) }),
                (sxRigBuildJson, new[] { ("libsx_rig_so_sha256", 64), ("libsx_rig_sx_commit", 40) }),
            })
            {
                JObject? facts = null;
                try { facts = string.IsNullOrEmpty(json) ? null : JObject.Parse(json!); }
                catch (JsonException) { }
                if (facts == null) continue;
                foreach (var (key, length) in keys)
                {
                    if (facts[key] is JValue { Type: JTokenType.String } value && IsHex((string)value!, length)) build[key] = (string)value!;
                }
            }
            return build;
        }

        private static bool IsHex(string value, int length) =>
            value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        /// <summary>
        /// The rig's key set from <c>sx_rig_config_keys.json</c>: a JSON array of strings, or an
        /// object whose <c>keys</c> is one. Throws <see cref="InvalidOperationException"/> on any
        /// other shape, so a build never runs without the rig's own list.
        /// </summary>
        public static HashSet<string> ParseRigKeys(string json)
        {
            JToken token;
            try
            {
                token = JToken.Parse(json);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("sx_rig_config_keys.json is not JSON: " + ex.Message);
            }
            // quest-rig publishes {"schema": "sx.rig_config_keys/v1", "keys": [...]}; any other
            // schema is a list this build does not understand.
            if (token is JObject { } published && published["schema"] is JToken schema
                && (schema.Type != JTokenType.String || (string?)schema != KeysSchema))
            {
                throw new InvalidOperationException($"sx_rig_config_keys.json schema is {schema}, this build reads {KeysSchema}");
            }
            var list = token as JArray ?? (token as JObject)?["keys"] as JArray
                ?? throw new InvalidOperationException("sx_rig_config_keys.json is neither an array nor {\"keys\": [...]}");
            var keys = new HashSet<string>();
            foreach (var item in list)
            {
                if (item.Type != JTokenType.String || string.IsNullOrEmpty((string?)item))
                {
                    throw new InvalidOperationException("sx_rig_config_keys.json lists a non-string key");
                }
                keys.Add((string)item!);
            }
            if (keys.Count == 0) throw new InvalidOperationException("sx_rig_config_keys.json lists no keys");
            return keys;
        }

        /// <summary>
        /// The app-policy keys the rig does not know (they would be refused at open): empty when
        /// this build's policy agrees with the shipped rig key set.
        /// </summary>
        public static string[] PolicyKeysUnknownToRig(ISet<string> rigKeys) =>
            Settings.Concat(Site).Concat(AppSet).Where(k => !rigKeys.Contains(k)).ToArray();

        /// <summary>
        /// pod_config.json keys that are neither the app's nor rig keys it may set: a misspelled
        /// <c>max_episode_secs</c>, a key only the app sets (<c>staging_dir</c>), a key the rig
        /// does not know. Never silently ignored: the coordinator refuses to open on them.
        /// </summary>
        public static string[] UnknownPodConfigKeys(JObject podConfig, ISet<string> rigKeys) =>
            podConfig.Properties().Select(p => p.Name)
                .Where(k => !AppKeys.Contains(k) && !RetiredKeys.Contains(k)
                    && !((Settings.Contains(k) || Site.Contains(k)) && rigKeys.Contains(k)))
                .ToArray();

        /// <summary>
        /// The config: the app's own paths (staging, credentials, pod_config.json for the
        /// serial, the installed meshes), rig_config.json as <c>rig</c> when present, the rig
        /// settings and site pod_config.json names, and the tailnet address when pod_config.json
        /// names none. Throws
        /// <see cref="InvalidOperationException"/> on any key not in <paramref name="rigKeys"/>,
        /// rather than send it.
        /// </summary>
        public static JObject Build(JObject podConfig, ISet<string> rigKeys, string stagingDir, string credentialsDir,
            string podConfigPath, string? embodimentAssetsDir, string? tailscaleIp, JToken? rig,
            string? questApkBuildId = null, JObject? questAppVersion = null, JObject? questAppBuild = null)
        {
            var config = new JObject
            {
                ["staging_dir"] = stagingDir,
                ["credentials_dir"] = credentialsDir,
                ["rig_config_path"] = podConfigPath,
            };
            foreach (var key in Settings.Concat(Site))
            {
                if (podConfig[key] is JToken value && value.Type != JTokenType.Null) config[key] = value.DeepClone();
            }
            if (config["tailscale_ip"] == null && !string.IsNullOrEmpty(tailscaleIp))
            {
                config["tailscale_ip"] = tailscaleIp;
            }
            if (!string.IsNullOrEmpty(embodimentAssetsDir))
            {
                config["embodiment_assets_dir"] = embodimentAssetsDir;
            }
            if (rig != null)
            {
                config["rig"] = rig.DeepClone();
            }
            if (!string.IsNullOrEmpty(questApkBuildId) && rigKeys.Contains("quest_apk_build_id"))
            {
                config["quest_apk_build_id"] = questApkBuildId;
            }
            if (questAppVersion != null && rigKeys.Contains("quest_app_version"))
            {
                config["quest_app_version"] = questAppVersion.DeepClone();
            }
            if (questAppBuild != null && rigKeys.Contains("quest_app_build"))
            {
                config["quest_app_build"] = questAppBuild.DeepClone();
            }
            // Only when on: a libsx_rig too old to know it refuses below, on a development
            // headset alone, rather than record where the engineer thinks nothing leaves.
            if (DevOffline(podConfig))
            {
                config[DevOfflineKey] = true;
            }
            var unknown = config.Properties().Select(p => p.Name).Where(k => !rigKeys.Contains(k)).ToArray();
            if (unknown.Length > 0)
            {
                throw new InvalidOperationException("the open config would carry keys libsx_rig does not know: " + string.Join(", ", unknown));
            }
            return config;
        }
    }
}
