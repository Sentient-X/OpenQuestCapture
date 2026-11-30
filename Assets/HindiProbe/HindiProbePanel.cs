#nullable enable
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.Text;
using UnityEngine.UI;
using UnityEngine.UIElements;

// Hindi probe (OQC branch probe/hindi-uitk; never merged, never a floor build; sx headset-device skill,
// "Hindi on the headset"). Does UI Toolkit's advanced text generator (ICU + HarfBuzz) shape Devanagari in an
// Android player on a Quest, where TextMeshPro does not? The top panel is a world-space UI Toolkit document
// drawing the notice table's Hindi with TextGeneratorType.Advanced; the bottom is the same words through TMP
// (LiberationSans SDF + a Noto Sans Devanagari fallback, exactly as the Pod card would). Both are children of
// the camera, so they stay in front of the eyes. Nothing here records, uploads, checks in or talks to anyone.
public sealed class HindiProbePanel : MonoBehaviour
{
    [SerializeField] private UIDocument? document;
    [SerializeField] private RectTransform? tmpRoot;

    // The notice table's hi section (sx packages/sx-rig-runtime/include/sx_operator_notices.json).
    internal static readonly string[] Steps =
    {
        "1  sx खोलें · चेक इन करें",
        "2  अपनी टेबल स्कैन करें",
        "3  शुरू दबाएँ",
    };

    internal static readonly string[] OutsideShift =
    {
        "आपकी शिफ़्ट 19:00 बजे ख़त्म हो गई",
        "अभी आपकी कोई शिफ़्ट नहीं है",
        "आपकी रिकॉर्डिंग सुरक्षित हैं।",
        "sx ऐप में एक्स्ट्रा शिफ़्ट माँगें। फ़्लोर पर जगह होने पर शिफ़्ट टेक्नीशियन इसे मंज़ूर करता है।",
    };

    internal const string TestWords = "स्कैन  क्षमा  शिफ़्ट  कृपया  दबाएँ  टेबल स्कैन करें  चेक इन करें";

    private static readonly Color Ink = new(0.96f, 0.97f, 0.99f, 1);
    private static readonly Color Quiet = new(0.62f, 0.68f, 0.76f, 1);
    private static readonly Color Accent = new(0.45f, 0.85f, 0.6f, 1);
    private static readonly Color Warn = new(1f, 0.62f, 0.4f, 1);

    private void Start()
    {
        var noto = Resources.Load<Font>("NotoSansDevanagari");
        var inter = Resources.Load<Font>("CaptureInter");
        if (document != null) BuildUitk(document.rootVisualElement, noto, inter);
        if (tmpRoot != null) BuildTmp(tmpRoot, noto);
    }

    private static void BuildUitk(VisualElement root, Font noto, Font inter)
    {
        var deva = FontAsset.CreateFontAsset(noto);
        var latin = FontAsset.CreateFontAsset(inter);
        // "sx", "·" and Latin are not in Noto Sans Devanagari; Inter (already in the app) supplies them.
        deva.fallbackFontAssetTable = new List<FontAsset> { latin };
        root.style.backgroundColor = new Color(0.10f, 0.12f, 0.15f, 1);
        root.style.paddingLeft = 40; root.style.paddingRight = 40; root.style.paddingTop = 28;
        Label(root, latin, "UI Toolkit · advanced text (ICU + HarfBuzz) · Noto Sans Devanagari", 30, Accent);
        foreach (var step in Steps) Label(root, deva, step, 58, Ink);
        foreach (var line in OutsideShift) Label(root, deva, line, 40, Ink);
        Label(root, deva, TestWords, 60, Warn);
        Label(root, latin, "Hindi probe · " + Application.identifier + " · Unity " + Application.unityVersion, 22, Quiet);
    }

    private static void Label(VisualElement root, FontAsset font, string text, int size, Color color)
    {
        var l = new Label(text);
        l.style.unityFontDefinition = FontDefinition.FromSDFFont(font);
        l.style.unityTextGenerator = TextGeneratorType.Advanced;
        l.style.fontSize = size;
        l.style.color = color;
        l.style.whiteSpace = WhiteSpace.Normal;
        l.style.marginBottom = size / 4;
        root.Add(l);
    }

    private static void BuildTmp(RectTransform root, Font noto)
    {
        // The Pod card's TMP font with a Noto fallback, added to a copy so no project asset changes.
        var card = Instantiate(Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF"));
        var deva = TMP_FontAsset.CreateFontAsset(noto);
        deva.material.shader = card.material.shader;
        card.fallbackFontAssetTable = new List<TMP_FontAsset> { deva };
        var y = -24f;
        y = Row(root, card, "TextMeshPro · LiberationSans SDF + Noto fallback (today's Pod card text): expect broken", 30, Quiet, y);
        y = Row(root, card, Steps[1], 58, Ink, y);
        y = Row(root, card, Steps[2], 58, Ink, y);
        Row(root, card, TestWords, 60, Warn, y);
    }

    private static float Row(RectTransform root, TMP_FontAsset font, string text, float size, Color color, float y)
    {
        var go = new GameObject("tmp", typeof(RectTransform));
        go.transform.SetParent(root, false);
        var t = go.AddComponent<TextMeshProUGUI>();
        t.font = font; t.fontSize = size; t.color = color; t.text = text;
        t.textWrappingMode = TextWrappingModes.NoWrap;
        t.alignment = TextAlignmentOptions.TopLeft;
        var r = (RectTransform)go.transform;
        r.anchorMin = r.anchorMax = r.pivot = new Vector2(0, 1);
        r.sizeDelta = new Vector2(root.rect.width - 80, size * 1.6f);
        r.anchoredPosition = new Vector2(40, y);
        return y - size * 1.6f;
    }
}
