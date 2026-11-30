#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using TMPro;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Player;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

// Hindi probe tooling (OQC branch probe/hindi-uitk, never merged; sx headset-device skill, "Hindi on the
// headset"). All run in batchmode from the probe worktree:
//   -executeMethod HindiProbeEditor.Create         writes the scene, the world-space PanelSettings and turns on
//                                                  UI Toolkit advanced text (committed on the branch already)
//   -executeMethod HindiProbeEditor.CompilePlayer  compiles the Android player scripts only: proves the probe
//                                                  compiles for the player and that no RealityLog assembly ships
//   -executeMethod HindiProbeEditor.Snapshot       (xvfb, no -quit) renders the panel in play mode to
//                                                  ~/p3/tmp/hindi-probe/probe-editor.png
//   -executeMethod HindiProbeEditor.Build          the probe APK, Builds/HindiProbe.apk (or $HINDI_PROBE_APK);
//                                                  HINDI_PROBE_ADVANCED=off: the size control, Builds/HindiProbe-advanced-off.apk
[InitializeOnLoad]
public static class HindiProbeEditor
{
    private const string Dir = "Assets/HindiProbe";
    private const string ScenePath = Dir + "/HindiProbe.unity";
    private const string PanelPath = Dir + "/HindiProbePanel.asset";
    private const string FloorPackage = "com.samusynth.OpenQuestCapture";
    private const int ShotW = 1600, ShotH = 1400;

    static HindiProbeEditor()
    {
        if (!SessionState.GetBool("HindiProbeSnapshot", false)) return;
        EditorApplication.delayCall += () => { if (EditorApplication.isPlaying) EditorApplication.update += Tick; };
    }

    public static void Create()
    {
        Guard(() =>
        {
            SetAdvancedText(true);
            var ps = AssetDatabase.LoadAssetAtPath<PanelSettings>(PanelPath);
            if (ps == null)
            {
                ps = ScriptableObject.CreateInstance<PanelSettings>();
                AssetDatabase.CreateAsset(ps, PanelPath);
            }
            // PanelSettings.renderMode and PanelRenderMode are internal in 6000.3.6f1 (public from 6.4 on); the
            // inspector's Render Mode = World Space is m_RenderMode.
            var rm = typeof(PanelSettings).GetProperty("renderMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new Exception("no PanelSettings.renderMode in this editor");
            rm.SetValue(ps, Enum.Parse(rm.PropertyType, "WorldSpace"));
            ps.clearColor = false;
            EditorUtility.SetDirty(ps);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var cam = new GameObject("Main Camera").AddComponent<Camera>();
            cam.tag = "MainCamera";
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.03f, 0.035f, 0.045f, 1);
            cam.nearClipPlane = 0.05f;

            // Head-locked: a child of the camera, 1.6 m ahead, about 1.5 m wide.
            var probe = new GameObject("Hindi probe");
            probe.transform.SetParent(cam.transform, false);
            probe.transform.localPosition = new Vector3(0, 0, 1.6f);

            var uitk = new GameObject("UI Toolkit (advanced)");
            uitk.transform.SetParent(probe.transform, false);
            uitk.transform.localPosition = new Vector3(0, 0.22f, 0);
            uitk.transform.localScale = Vector3.one * 0.1f;  // world-space panels draw 100 px a unit (m_PixelsPerUnit), so 1 px = 1 mm
            var doc = uitk.AddComponent<UIDocument>();
            doc.panelSettings = ps;
            doc.worldSpaceSizeMode = UIDocument.WorldSpaceSizeMode.Fixed;
            doc.worldSpaceSize = new Vector2(1500, 860);

            var canvasGo = new GameObject("TextMeshPro (contrast)", typeof(RectTransform));
            canvasGo.transform.SetParent(probe.transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = cam;
            var rect = (RectTransform)canvasGo.transform;
            rect.sizeDelta = new Vector2(1500, 400);
            rect.localPosition = new Vector3(0, -0.45f, 0);
            rect.localScale = Vector3.one * 0.001f;
            var bg = new GameObject("bg", typeof(RectTransform)).AddComponent<UnityEngine.UI.Image>();
            bg.transform.SetParent(canvasGo.transform, false);
            bg.color = new Color(0.14f, 0.11f, 0.11f, 1);
            var bgr = (RectTransform)bg.transform; bgr.anchorMin = Vector2.zero; bgr.anchorMax = Vector2.one; bgr.sizeDelta = Vector2.zero;

            var panel = probe.AddComponent<HindiProbePanel>();
            var so = new SerializedObject(panel);
            so.FindProperty("document").objectReferenceValue = doc;
            so.FindProperty("tmpRoot").objectReferenceValue = rect;
            so.ApplyModifiedPropertiesWithoutUndo();

            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
            AssetDatabase.SaveAssets();
            Debug.Log("HindiProbe: created " + ScenePath + " and " + PanelPath + " (render mode " + rm.GetValue(ps) + "); advanced text " + AdvancedText());
        });
    }

    public static void CompilePlayer()
    {
        Guard(() =>
        {
            var settings = new ScriptCompilationSettings
            {
                target = BuildTarget.Android,
                group = BuildTargetGroup.Android,
                options = ScriptCompilationOptions.None,
            };
            var result = PlayerBuildInterface.CompilePlayerScripts(settings, "Temp/HindiProbePlayerScripts");
            var names = result.assemblies.OrderBy(a => a).ToList();
            Debug.Log("HindiProbe: player assemblies (" + names.Count + "): " + string.Join(", ", names));
            if (!names.Contains("Assembly-CSharp.dll")) throw new Exception("player compile produced no Assembly-CSharp.dll");
            var floor = names.Where(a => a.StartsWith("RealityLog", StringComparison.Ordinal)).ToList();
            if (floor.Count > 0) throw new Exception("floor app assemblies would ship: " + string.Join(", ", floor));
            Debug.Log("HindiProbe: player compile OK, no RealityLog assembly");
        });
    }

    public static void Build()
    {
        Guard(() =>
        {
            var id = PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android);
            if (id == FloorPackage || !id.StartsWith(FloorPackage + ".", StringComparison.Ordinal))
                throw new Exception("refusing: applicationIdentifier is " + id + ", not the probe's own package");
            // HINDI_PROBE_ADVANCED=off builds the same probe with advanced text off: the size control only (the
            // APK size difference is what advanced text adds). Install only the default (on) build.
            var advanced = Environment.GetEnvironmentVariable("HINDI_PROBE_ADVANCED") != "off";
            var output = Environment.GetEnvironmentVariable("HINDI_PROBE_APK");
            if (string.IsNullOrWhiteSpace(output)) output = advanced ? "Builds/HindiProbe.apk" : "Builds/HindiProbe-advanced-off.apk";
            var was = AdvancedText();
            SetAdvancedText(advanced);
            try
            {
                PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { ScenePath },
                    locationPathName = output,
                    target = BuildTarget.Android,
                    options = BuildOptions.None,
                });
                if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                    throw new Exception("build " + report.summary.result);
                Debug.Log("HindiProbe: built " + output + " (" + id + ", advanced text " + AdvancedText() + ", " + new FileInfo(output).Length + " bytes)");
            }
            finally { SetAdvancedText(was); }
        });
    }

    public static void Snapshot()
    {
        EditorSceneManager.OpenScene(ScenePath);
        SessionState.SetBool("HindiProbeSnapshot", true);
        EditorApplication.EnterPlaymode();
    }

    private static int frames;

    private static void Tick()
    {
        if (++frames < 60) return;
        EditorApplication.update -= Tick;
        var code = 0;
        try
        {
            var cam = Object.FindFirstObjectByType<Camera>() ?? throw new Exception("no camera");
            var rt = new RenderTexture(ShotW, ShotH, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
            cam.targetTexture = rt;
            cam.fieldOfView = 70;
            cam.Render();
            RenderTexture.active = rt;
            var img = new Texture2D(ShotW, ShotH, TextureFormat.RGB24, false);
            img.ReadPixels(new Rect(0, 0, ShotW, ShotH), 0, 0);
            img.Apply();
            var outDir = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? ".", "p3", "tmp", "hindi-probe");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(Path.Combine(outDir, "probe-editor.png"), img.EncodeToPNG());
            Debug.Log("HindiProbe: wrote " + outDir + "/probe-editor.png; advanced text " + AdvancedText());
        }
        catch (Exception ex) { Debug.LogError("HindiProbe snapshot failed: " + ex); code = 1; }
        SessionState.SetBool("HindiProbeSnapshot", false);
        EditorApplication.Exit(code);
    }

    private static void Guard(Action act)
    {
        var code = 0;
        try { act(); } catch (Exception ex) { Debug.LogError("HindiProbe failed: " + ex); code = 1; }
        if (Application.isBatchMode) EditorApplication.Exit(code);
    }

    // UIToolkitProjectSettings is internal in 6000.3; this is ProjectSettings/UIToolkitProjectSettings.asset
    // m_EnableAdvancedText.
    private static PropertyInfo? AdvancedTextProperty()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType("UnityEditor.UIElements.UIToolkitProjectSettings", false);
            var p = t?.GetProperty("enableAdvancedText", flags);
            if (p != null) return p;
        }
        return null;
    }

    private static bool AdvancedText() => AdvancedTextProperty()?.GetValue(null) is true;

    private static void SetAdvancedText(bool on)
    {
        var p = AdvancedTextProperty() ?? throw new Exception("no UIToolkitProjectSettings.enableAdvancedText in this editor");
        p.SetValue(null, on);
    }
}
