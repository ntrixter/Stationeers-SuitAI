using System;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>Seven colours that make up a palette. Every colour the panel draws comes from the current one.</summary>
internal sealed class Palette
{
    public string Id;
    public string Name;
    public Color Bg, Line, Text, Dim, Accent, Warn, Danger;

    /// <summary>All seven, in the order CustomPalette lists them.</summary>
    public Color[] Colours => new[] { Bg, Line, Text, Dim, Accent, Warn, Danger };

    public static Palette Make(string id, string name, params string[] hex)
    {
        var c = hex.Select(Theme.Parse).ToArray();
        return new Palette { Id = id, Name = name, Bg = c[0], Line = c[1], Text = c[2], Dim = c[3], Accent = c[4], Warn = c[5], Danger = c[6] };
    }
}

/// <summary>The panel's palettes and the colours worked out from the current one. See docs/ui-facelift.md.</summary>
internal static class Theme
{
    public const string CustomId = "Custom";

    public static readonly Palette[] Builtin =
    {
        Palette.Make("P1", "Teal visor", "#0A0E11", "#1E3B3A", "#CFE7E3", "#5E8580", "#46D3C1", "#E9A93A", "#F0645A"),
        Palette.Make("P2", "Ice blue", "#080C14", "#1C2C44", "#D6E4F5", "#5D7393", "#6DB8FF", "#F2B33D", "#F0645A"),
        Palette.Make("P3", "Green phosphor", "#070D08", "#1B3522", "#CDEBD3", "#5A8063", "#5FE08A", "#E9C43A", "#F0645A"),
        Palette.Make("P4", "Amber phosphor", "#0E0B07", "#3A2C14", "#F2E2C4", "#8C7650", "#F0A830", "#FF6B4A", "#E0447A"),
        Palette.Make("P5", "Graphite + orange", "#121315", "#2C2E33", "#DEDFE2", "#7B7F87", "#FF7A1A", "#F4D03F", "#F0645A"),
        Palette.Make("P6", "Violet ops", "#0C0A12", "#2B2440", "#E2DCF2", "#7A6F96", "#A98CFF", "#F2B33D", "#F0645A"),
    };

    public const string DefaultCustom = "#0A0E11, #1E3B3A, #CFE7E3, #5E8580, #46D3C1, #E9A93A, #F0645A";

    public static Palette Current { get; private set; } = Builtin[0];
    /// <summary>Changes whenever the palette changes, so the panel knows to rebuild.</summary>
    public static int Version { get; private set; }

    private static string _loadedId, _loadedCustom;

    /// <summary>Reads the palette setting; returns true when it changed since the last call.</summary>
    public static bool Refresh()
    {
        var id = SuitAiConfig.Palette?.Value ?? "P1";
        var custom = SuitAiConfig.CustomPalette?.Value ?? DefaultCustom;
        var opacity = Mathf.Clamp(SuitAiConfig.Opacity?.Value ?? 1f, 0.25f, 1f);
        if (id == _loadedId && custom == _loadedCustom && Mathf.Approximately(opacity, Opacity)) return false;
        _loadedId = id;
        _loadedCustom = custom;
        Opacity = opacity;
        Current = Resolve(id, custom);
        Version++;
        return true;
    }

    private static Palette Resolve(string id, string custom)
    {
        if (string.Equals(id, CustomId, StringComparison.OrdinalIgnoreCase))
        {
            var parts = (custom ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 7 && parts.All(p => TryParse(p, out _)))
                return Palette.Make(CustomId, "Custom", parts);
            Log.Warn("CustomPalette needs 7 hex colours (background, line, text, dim, highlight, warning, danger); using P1.");
            return Builtin[0];
        }
        return Builtin.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Builtin[0];
    }

    /// <summary>The colours of a palette that may not be the current one, for the swatches in the settings.</summary>
    public static Palette Preview(string id) => Resolve(id, SuitAiConfig.CustomPalette?.Value ?? DefaultCustom);

    /// <summary>Colours as the text CustomPalette holds.</summary>
    public static string Join(Color[] colours) => string.Join(", ", colours.Select(Hex));

    /// <summary>Palette ids in the order the settings list shows them.</summary>
    public static string[] Ids => Builtin.Select(p => p.Id).Concat(new[] { CustomId }).ToArray();

    public static string NameOf(string id) =>
        string.Equals(id, CustomId, StringComparison.OrdinalIgnoreCase) ? "Custom" : Builtin.FirstOrDefault(p => p.Id == id)?.Name ?? id;

    // ---------- derived colours ----------

    /// <summary>The Opacity setting: how solid the window background is. Text and lines are not affected.</summary>
    public static float Opacity { get; private set; } = 1f;

    /// <summary>
    /// A pane inside the window (chat, settings, IC view, input). It sits on top of the window background, so it gets
    /// Opacity squared: solid at 1, and the two layers together stay close to the chosen opacity below that.
    /// </summary>
    public static Color Pane(Color c) => WithAlpha(c, c.a * Opacity * Opacity);

    public static Color Bg => WithAlpha(Current.Bg, 0.97f * Opacity);
    public static Color Line => Current.Line;
    public static Color Text => Current.Text;
    public static Color Dim => Current.Dim;
    public static Color Accent => Current.Accent;
    public static Color Warn => Current.Warn;
    public static Color Danger => Current.Danger;
    /// <summary>A step up from the background: popovers, code pane, input field.</summary>
    public static Color Raised => Color.Lerp(Current.Bg, Current.Line, 0.30f);
    /// <summary>Fill behind the player's own messages and selected rows.</summary>
    public static Color Tint => Color.Lerp(Current.Bg, Current.Accent, 0.10f);
    /// <summary>Text selection and changed-line highlight.</summary>
    public static Color Highlight => WithAlpha(Color.Lerp(Current.Line, Current.Accent, 0.35f), 0.85f);
    /// <summary>Faint lines: separators inside panes, line numbers.</summary>
    public static Color Faint => Color.Lerp(Current.Bg, Current.Line, 0.65f);

    public static string Hex(Color c) => "#" + ColorUtility.ToHtmlStringRGB(c);
    public static string HexA(Color c) => "#" + ColorUtility.ToHtmlStringRGBA(c);

    public static Color WithAlpha(Color c, float a) { c.a = a; return c; }

    public static Color Parse(string hex) => TryParse(hex, out var c) ? c : Color.magenta;

    public static bool TryParse(string hex, out Color c)
    {
        c = Color.magenta;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (!s.StartsWith("#")) s = "#" + s;
        if (s.Length != 7) return false;
        if (!int.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) return false;
        return ColorUtility.TryParseHtmlString(s, out c);
    }
}

/// <summary>Sprites drawn in code, white so an Image tints them. Nothing is taken from the game's UI.</summary>
internal static class Sprites
{
    private static Sprite _frame, _brackets, _dot, _cross, _sliders, _copy;

    /// <summary>Icons drawn as 2px strokes on a 24px grid: close, settings, copy.</summary>
    public static Sprite Cross => _cross ? _cross : _cross = Icon(Cross24);
    public static Sprite Sliders => _sliders ? _sliders : _sliders = Icon(Sliders24);
    public static Sprite Copy => _copy ? _copy : _copy = Icon(Copy24);

    private static void Cross24(Texture2D t)
    {
        for (int i = 5; i <= 18; i++)
        for (int w = 0; w < 2; w++)
        {
            t.SetPixel(i + w, i, Color.white);
            t.SetPixel(i + w, 23 - i, Color.white);
        }
    }

    private static void Sliders24(Texture2D t)
    {
        void Rect(int x0, int y0, int x1, int y1) { for (int x = x0; x <= x1; x++) for (int y = y0; y <= y1; y++) t.SetPixel(x, y, Color.white); }
        int[] ys = { 5, 11, 17 }, knobs = { 15, 7, 12 };
        for (int i = 0; i < 3; i++)
        {
            Rect(3, ys[i], 20, ys[i] + 1);
            Rect(knobs[i] - 2, ys[i] - 2, knobs[i] + 2, ys[i] + 3);
        }
    }

    private static void Copy24(Texture2D t)
    {
        void Box(int x0, int y0, int x1, int y1)
        {
            for (int x = x0; x <= x1; x++) for (int w = 0; w < 2; w++) { t.SetPixel(x, y0 + w, Color.white); t.SetPixel(x, y1 - w, Color.white); }
            for (int y = y0; y <= y1; y++) for (int w = 0; w < 2; w++) { t.SetPixel(x0 + w, y, Color.white); t.SetPixel(x1 - w, y, Color.white); }
        }
        Box(8, 3, 20, 15);
        Box(3, 8, 15, 20);
        for (int x = 5; x <= 13; x++) for (int y = 10; y <= 18; y++) t.SetPixel(x, y, Color.clear);
    }

    private static Sprite Icon(Action<Texture2D> draw)
    {
        var t = NewTexture(24, 24);
        t.filterMode = FilterMode.Bilinear;
        draw(t);
        t.Apply();
        var s = Sprite.Create(t, new Rect(0, 0, 24, 24), new Vector2(0.5f, 0.5f), 100f);
        s.hideFlags = HideFlags.HideAndDontSave;
        return s;
    }

    /// <summary>A 1px outline, nine-sliced: draws only the edges of whatever rect it is on.</summary>
    public static Sprite Frame => _frame ? _frame : _frame = MakeFrame();

    /// <summary>Corner brackets for the window edge, nine-sliced with the centre left empty.</summary>
    public static Sprite Brackets => _brackets ? _brackets : _brackets = MakeBrackets();

    /// <summary>A small filled circle (status lights, scrollbar ends).</summary>
    public static Sprite Dot => _dot ? _dot : _dot = MakeDot();

    private static Texture2D NewTexture(int w, int h)
    {
        var t = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.HideAndDontSave,
        };
        var clear = new Color32[w * h];
        t.SetPixels32(clear);
        return t;
    }

    private static Sprite MakeFrame()
    {
        const int n = 8;
        var t = NewTexture(n, n);
        for (int i = 0; i < n; i++)
        {
            t.SetPixel(i, 0, Color.white);
            t.SetPixel(i, n - 1, Color.white);
            t.SetPixel(0, i, Color.white);
            t.SetPixel(n - 1, i, Color.white);
        }
        t.Apply();
        var s = Sprite.Create(t, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(2, 2, 2, 2));
        s.hideFlags = HideFlags.HideAndDontSave;
        return s;
    }

    private static Sprite MakeBrackets()
    {
        const int n = 32, arm = 12, w = 2;
        var t = NewTexture(n, n);
        void Px(int x, int y) => t.SetPixel(x, y, Color.white);
        for (int i = 0; i < arm; i++)
        for (int j = 0; j < w; j++)
        {
            Px(i, j); Px(j, i);                         // bottom-left
            Px(n - 1 - i, j); Px(n - 1 - j, i);         // bottom-right
            Px(i, n - 1 - j); Px(j, n - 1 - i);         // top-left
            Px(n - 1 - i, n - 1 - j); Px(n - 1 - j, n - 1 - i); // top-right
        }
        t.Apply();
        var s = Sprite.Create(t, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(14, 14, 14, 14));
        s.hideFlags = HideFlags.HideAndDontSave;
        return s;
    }

    private static Sprite MakeDot()
    {
        const int n = 16;
        var t = NewTexture(n, n);
        t.filterMode = FilterMode.Bilinear;
        var c = (n - 1) / 2f;
        for (int x = 0; x < n; x++)
        for (int y = 0; y < n; y++)
        {
            float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c));
            float a = Mathf.Clamp01(c + 0.5f - d);
            t.SetPixel(x, y, new Color(1, 1, 1, a));
        }
        t.Apply();
        var s = Sprite.Create(t, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f);
        s.hideFlags = HideFlags.HideAndDontSave;
        return s;
    }
}
