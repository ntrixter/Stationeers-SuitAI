using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Assets.Scripts.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// Look borrowed from the live Stationpedia window: its sprites, font, button colours and scrollbar.
/// Everything has a fallback so the panel still works if a game update moves things.
/// </summary>
internal static class GameStyle
{
    public static bool Resolved;
    public static Canvas RootCanvas;
    public static Vector2 DefaultSize = new Vector2(900, 720);

    public static TMP_FontAsset Font;
    public static Material FontMaterial;
    public static float TitleSize = 34f;
    public static float TitleSpacing = 6f;
    public static float BodySize = 22f;
    public static float SmallSize = 17f;
    public static Color TextColor = new Color(0.88f, 0.90f, 0.93f);
    public static Color DimColor = new Color(0.58f, 0.62f, 0.70f);

    public static Sprite PanelSprite;
    public static Image.Type PanelType = Image.Type.Sliced;
    public static float PanelPpu = 1f;
    public static Color PanelColor = new Color(0.20f, 0.22f, 0.27f, 0.97f);

    public static Sprite ButtonSprite;
    public static Image.Type ButtonType = Image.Type.Sliced;
    public static float ButtonPpu = 1f;
    public static Color ButtonColor = new Color(0.17f, 0.18f, 0.22f, 1f);
    public static ColorBlock ButtonColors = ColorBlock.defaultColorBlock;

    public static Sprite FieldSprite;
    public static Color FieldColor = new Color(0.13f, 0.14f, 0.17f, 1f);

    public static GameObject CloseTemplate;
    public static GameObject ScrollbarTemplate;
    public static TMP_InputField InputTemplate;

    public static readonly Color Accent = new Color(1f, 0.42f, 0.08f);       // Stationpedia "Guides" orange
    public static readonly Color AccentBlue = new Color(0.08f, 0.33f, 0.62f); // Stationpedia "Universe" blue
    public static readonly Color Danger = new Color(0.66f, 0.18f, 0.15f);
    public static readonly Color Good = new Color(0.40f, 0.80f, 0.45f);
    public static readonly Color CodeColor = new Color(0.62f, 0.83f, 1f);

    public static bool TryResolve()
    {
        if (Resolved && RootCanvas) return true;
        var sp = Stationpedia.Instance;
        if (!sp) return false;
        try
        {
            RootCanvas = sp.GetComponentInParent<Canvas>(true)?.rootCanvas;
            if (!RootCanvas) return false;

            var title = sp.StationpediaTitleText ? sp.StationpediaTitleText.GetComponentInChildren<TMP_Text>(true) : null;
            var anyText = title ?? sp.GetComponentsInChildren<TMP_Text>(true).FirstOrDefault();
            if (anyText)
            {
                Font = anyText.font;
                FontMaterial = anyText.fontSharedMaterial;
                TextColor = anyText.color;
            }
            if (title)
            {
                TitleSize = title.fontSize;
                TitleSpacing = title.characterSpacing;
            }

            if (sp.SearchField)
            {
                InputTemplate = sp.SearchField;
                var searchText = sp.SearchField.textComponent;
                if (searchText) BodySize = Mathf.Clamp(searchText.fontSize * 0.62f, 16f, 30f);
                if (sp.SearchField.image)
                {
                    FieldSprite = sp.SearchField.image.sprite;
                    FieldColor = sp.SearchField.image.color;
                }
            }
            SmallSize = BodySize * 0.8f;

            if (sp.Background)
            {
                PanelSprite = sp.Background.sprite;
                PanelType = sp.Background.type;
                PanelPpu = sp.Background.pixelsPerUnitMultiplier;
                PanelColor = WithAlpha(sp.Background.color, 0.97f);
                var size = sp.Background.rectTransform.rect.size;
                if (size.x > 300 && size.y > 300) DefaultSize = size;
            }

            var buttons = sp.GetComponentsInChildren<Button>(true);
            var tile = PickTileButton(sp, buttons);
            if (tile && tile.image)
            {
                ButtonSprite = tile.image.sprite;
                ButtonType = tile.image.type;
                ButtonPpu = tile.image.pixelsPerUnitMultiplier;
                ButtonColors = tile.colors;
                // What the player sees at rest: sprite tint x the button's normal colour.
                var c = tile.image.color * tile.colors.normalColor * tile.colors.colorMultiplier;
                c.a = Mathf.Clamp01(c.a);
                ButtonColor = c;
            }

            CloseTemplate = buttons.FirstOrDefault(b => b.name.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0)?.gameObject;
            ScrollbarTemplate = sp.GetComponentsInChildren<ScrollRect>(true)
                .Select(s => s.verticalScrollbar).FirstOrDefault(s => s)?.gameObject;

            Resolved = true;
            Log.Info($"Style from Stationpedia: font={Font?.name} title={TitleSize} body={BodySize} panel={PanelSprite?.name} " +
                     $"button={ButtonSprite?.name} field={FieldSprite?.name} close={CloseTemplate?.name} scrollbar={ScrollbarTemplate?.name} size={DefaultSize}");
            DumpHierarchy(sp.transform);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("Could not read Stationpedia style", e);
            return false;
        }
    }

    // The category tiles (Ores, Ingots, ...) are the most common button look in the Stationpedia.
    private static Button PickTileButton(Stationpedia sp, Button[] buttons)
    {
        var withText = buttons.Where(b => b.image && b.image.sprite && b.GetComponentInChildren<TMP_Text>(true)).ToList();
        var grouped = withText.GroupBy(b => b.image.sprite).OrderByDescending(g => g.Count()).FirstOrDefault();
        return grouped?.First() ?? (sp.HomePageButton ? sp.HomePageButton : buttons.FirstOrDefault());
    }

    private static bool _dumped;
    private static void DumpHierarchy(Transform root)
    {
        if (_dumped) return;
        _dumped = true;
        var sb = new StringBuilder("Stationpedia hierarchy (for styling):\n");
        Dump(root, 0, sb);
        Log.Info(sb.ToString());
    }

    private static void Dump(Transform t, int depth, StringBuilder sb)
    {
        if (depth > 6) return;
        sb.Append(' ', depth * 2).Append(t.name);
        var img = t.GetComponent<Image>();
        if (img) sb.Append($" [Image {img.sprite?.name} {img.type} {ColorUtility.ToHtmlStringRGBA(img.color)}]");
        var txt = t.GetComponent<TMP_Text>();
        if (txt) sb.Append($" [Text '{Trunc(txt.text)}' {txt.font?.name} {txt.fontSize} sp={txt.characterSpacing}]");
        if (t.GetComponent<Button>()) sb.Append(" [Button]");
        if (t.GetComponent<ScrollRect>()) sb.Append(" [ScrollRect]");
        var rt = t as RectTransform;
        if (rt) sb.Append($" {rt.rect.size}");
        sb.Append('\n');
        int shown = 0;
        foreach (Transform c in t)
        {
            if (++shown > 12) { sb.Append(' ', depth * 2 + 2).Append("…\n"); break; }
            Dump(c, depth + 1, sb);
        }
    }

    private static string Trunc(string s) => string.IsNullOrEmpty(s) ? "" : s.Length > 20 ? s.Substring(0, 20) : s;

    private static Color WithAlpha(Color c, float a) { c.a = a; return c; }
}
