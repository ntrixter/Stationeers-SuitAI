using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>Small uGUI construction helpers in the Suit HUD style (colours from <see cref="Theme"/>).</summary>
internal static class Ui
{
    public static RectTransform Rect(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.layer = parent ? parent.gameObject.layer : 5;
        var rt = (RectTransform)go.transform;
        rt.SetParent(parent, false);
        return rt;
    }

    public static void Stretch(RectTransform rt, float l = 0, float r = 0, float t = 0, float b = 0)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(l, b);
        rt.offsetMax = new Vector2(-r, -t);
    }

    /// <summary>A flat filled rect.</summary>
    public static Image Fill(RectTransform rt, Color color)
    {
        var img = rt.gameObject.GetComponent<Image>() ?? rt.gameObject.AddComponent<Image>();
        img.sprite = null;
        img.type = Image.Type.Simple;
        img.color = color;
        return img;
    }

    /// <summary>A 1px outline drawn over the rect, ignored by layout and raycasts.</summary>
    public static Image Outline(RectTransform rt, Color color, string name = "Outline")
    {
        var o = Rect(name, rt);
        Stretch(o);
        o.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        var img = o.gameObject.AddComponent<Image>();
        img.sprite = Sprites.Frame;
        img.type = Image.Type.Sliced;
        img.fillCenter = false;
        img.color = color;
        img.raycastTarget = false;
        return img;
    }

    /// <summary>A filled rect with a 1px outline.</summary>
    public static Image Box(RectTransform rt, Color fill, Color line)
    {
        var img = Fill(rt, fill);
        Outline(rt, line);
        return img;
    }

    /// <summary>A filled rect with a coloured bar on its left edge (player messages, notices).</summary>
    public static Image LeftBar(RectTransform rt, Color fill, Color bar, float width = 2f)
    {
        var img = Fill(rt, fill);
        var b = Rect("Bar", rt);
        b.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        b.anchorMin = new Vector2(0, 0);
        b.anchorMax = new Vector2(0, 1);
        b.pivot = new Vector2(0, 0.5f);
        b.sizeDelta = new Vector2(width, 0);
        b.anchoredPosition = Vector2.zero;
        var bi = b.gameObject.AddComponent<Image>();
        bi.color = bar;
        bi.raycastTarget = false;
        return img;
    }

    public static TextMeshProUGUI Text(Transform parent, string text, float size, Color color,
        TextAlignmentOptions align = TextAlignmentOptions.TopLeft, bool wrap = true, string name = "Text")
    {
        var rt = Rect(name, parent);
        var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
        if (GameStyle.Font) t.font = GameStyle.Font;
        if (GameStyle.FontMaterial) t.fontSharedMaterial = GameStyle.FontMaterial;
        t.fontSize = size;
        t.color = color;
        t.alignment = align;
        t.enableWordWrapping = wrap;
        t.richText = true;
        t.raycastTarget = false;
        t.text = text;
        return t;
    }

    public static LayoutElement Layout(Component c, float minW = -1, float minH = -1, float prefW = -1, float prefH = -1,
        float flexW = -1, float flexH = -1)
    {
        var le = c.GetComponent<LayoutElement>() ?? c.gameObject.AddComponent<LayoutElement>();
        le.minWidth = minW; le.minHeight = minH;
        le.preferredWidth = prefW; le.preferredHeight = prefH;
        le.flexibleWidth = flexW; le.flexibleHeight = flexH;
        return le;
    }

    public static HorizontalLayoutGroup Row(RectTransform rt, float spacing, RectOffset padding = null,
        TextAnchor align = TextAnchor.MiddleLeft, bool expandHeight = true)
    {
        var h = rt.gameObject.AddComponent<HorizontalLayoutGroup>();
        h.spacing = spacing;
        h.padding = padding ?? new RectOffset();
        h.childAlignment = align;
        h.childControlWidth = true;
        h.childControlHeight = true;
        h.childForceExpandWidth = false;
        h.childForceExpandHeight = expandHeight;
        return h;
    }

    public static VerticalLayoutGroup Column(RectTransform rt, float spacing, RectOffset padding = null)
    {
        var v = rt.gameObject.AddComponent<VerticalLayoutGroup>();
        v.spacing = spacing;
        v.padding = padding ?? new RectOffset();
        v.childAlignment = TextAnchor.UpperLeft;
        v.childControlWidth = true;
        v.childControlHeight = true;
        v.childForceExpandWidth = true;
        v.childForceExpandHeight = false;
        return v;
    }

    public enum Tone { Normal, Accent, Warn, Danger, Selected, Ghost }

    public sealed class Btn
    {
        public Button Button;
        public Image Image;
        public Image Edge;
        public TextMeshProUGUI Label;
        public LayoutElement Layout;
        public Image Icon;
        public Tone Tone;

        public void SetTone(Tone tone) { Tone = tone; ApplyTone(this, tone); }
        public void SetText(string s) { if (Label.text != s) Label.text = s; }
        public void SetInteractable(bool on)
        {
            if (Button.interactable == on) return;
            Button.interactable = on;
            ApplyTone(this, Tone);
        }
        internal float FitPad, FitMin;

        /// <summary>Width that fits the label, for chips in a row.</summary>
        public void FitWidth(float pad, float min = 0f)
        {
            FitPad = pad; FitMin = min;
            // A label built under a hidden panel has not woken up and measures 0 wide; fit it when first shown.
            if (!Label.gameObject.activeInHierarchy)
            {
                var defer = Button.GetComponent<FitWhenShown>() ?? Button.gameObject.AddComponent<FitWhenShown>();
                defer.Btn = this;
                Layout.preferredWidth = Layout.minWidth = Mathf.Max(min, pad * 2f);
                return;
            }
            Label.ForceMeshUpdate();
            Layout.preferredWidth = Mathf.Max(min, Label.preferredWidth + pad * 2f);
            Layout.minWidth = Layout.preferredWidth;
        }
    }

    internal sealed class FitWhenShown : MonoBehaviour
    {
        public Btn Btn;

        private void Start()
        {
            if (Btn != null && Btn.Label) Btn.FitWidth(Btn.FitPad, Btn.FitMin);
            Destroy(this);
        }
    }

    /// <summary>A chip button: dark fill, 1px outline, coloured by tone.</summary>
    public static Btn Button(Transform parent, string label, Action onClick, Tone tone = Tone.Normal,
        float size = -1, TextAlignmentOptions align = TextAlignmentOptions.Center, string name = "Button", bool mono = false)
    {
        var rt = Rect(name, parent);
        var img = Fill(rt, Color.white);
        var edge = Outline(rt, Theme.Line);
        var b = rt.gameObject.AddComponent<Button>();
        b.targetGraphic = img;
        b.navigation = new Navigation { mode = Navigation.Mode.None };
        b.onClick.AddListener(() => onClick?.Invoke());
        var t = Text(rt, label, size > 0 ? size : GameStyle.BodySize, Theme.Text, align, false, "Label");
        t.characterSpacing = mono ? 0f : 2f;
        Stretch(t.rectTransform, 10, 10, 2, 2);
        var btn = new Btn { Button = b, Image = img, Edge = edge, Label = t, Layout = Layout(b) };
        btn.SetTone(tone);
        return btn;
    }

    /// <summary>A square chip with an icon instead of a label.</summary>
    public static Btn IconButton(Transform parent, Sprite icon, Action onClick, float size, Tone tone = Tone.Normal, string name = "IconButton")
    {
        var btn = Button(parent, "", onClick, tone, name: name);
        var ic = Rect("Icon", btn.Button.transform);
        ic.anchorMin = ic.anchorMax = new Vector2(0.5f, 0.5f);
        ic.sizeDelta = new Vector2(size * 0.62f, size * 0.62f);
        ic.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        var img = ic.gameObject.AddComponent<Image>();
        img.sprite = icon;
        img.raycastTarget = false;
        btn.Icon = img;
        btn.Layout.minWidth = btn.Layout.preferredWidth = size;
        btn.Layout.minHeight = btn.Layout.preferredHeight = size;
        btn.SetTone(tone);
        return btn;
    }

    public static void ApplyTone(Btn btn, Tone tone)
    {
        Color fill = Theme.Current.Bg, line = Theme.Line, text = Theme.Text;
        switch (tone)
        {
            case Tone.Accent: line = Theme.Accent; text = Theme.Accent; break;
            case Tone.Warn: line = Color.Lerp(Theme.Current.Bg, Theme.Warn, 0.6f); text = Theme.Warn; break;
            case Tone.Danger: line = Color.Lerp(Theme.Current.Bg, Theme.Danger, 0.7f); text = Theme.Danger; break;
            case Tone.Selected: fill = Theme.Tint; line = Theme.Accent; text = Theme.Text; break;
            case Tone.Ghost: fill = Theme.WithAlpha(Theme.Line, 0f); line = Color.clear; text = Theme.Dim; break;
            default: text = Color.Lerp(Theme.Dim, Theme.Text, 0.45f); break;
        }
        if (!btn.Button.interactable) { text = Color.Lerp(text, Theme.Current.Bg, 0.55f); line = Color.Lerp(line, Theme.Current.Bg, 0.5f); }
        btn.Image.color = Color.white;
        var cb = ColorBlock.defaultColorBlock;
        cb.normalColor = fill;
        cb.highlightedColor = Color.Lerp(fill, Theme.Line, 0.8f);
        cb.selectedColor = fill;
        cb.pressedColor = Color.Lerp(fill, Theme.Accent, 0.25f);
        cb.disabledColor = fill;
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.06f;
        btn.Button.colors = cb;
        if (btn.Edge) btn.Edge.color = line;
        btn.Label.color = text;
        if (btn.Icon) btn.Icon.color = text;
    }

    public static ScrollRect Scroll(RectTransform host, out RectTransform content)
    {
        var scroll = host.gameObject.AddComponent<ScrollRect>();
        scroll.horizontal = false;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 40f;

        var viewport = Rect("Viewport", host);
        Stretch(viewport, 0, 0, 0, 0);
        viewport.gameObject.AddComponent<RectMask2D>();
        var vpImg = viewport.gameObject.AddComponent<Image>();
        vpImg.color = new Color(0, 0, 0, 0.001f); // raycast target so the wheel works over empty space

        content = Rect("Content", viewport);
        content.anchorMin = new Vector2(0, 1);
        content.anchorMax = new Vector2(1, 1);
        content.pivot = new Vector2(0.5f, 1);
        content.offsetMin = content.offsetMax = Vector2.zero;
        var fitter = content.gameObject.AddComponent<ContentSizeFitter>();
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        scroll.viewport = viewport;
        scroll.content = content;

        // A thin scrollbar of our own: track hidden, handle in the line colour.
        var barRt = Rect("Scrollbar", host);
        barRt.anchorMin = new Vector2(1, 0);
        barRt.anchorMax = new Vector2(1, 1);
        barRt.pivot = new Vector2(1, 0.5f);
        barRt.sizeDelta = new Vector2(6, 0);
        barRt.anchoredPosition = Vector2.zero;
        var track = barRt.gameObject.AddComponent<Image>();
        track.color = new Color(0, 0, 0, 0.001f);
        var area = Rect("Sliding Area", barRt);
        Stretch(area);
        var handle = Rect("Handle", area);
        Stretch(handle);
        var hImg = handle.gameObject.AddComponent<Image>();
        hImg.color = Theme.Line;
        var bar = barRt.gameObject.AddComponent<Scrollbar>();
        bar.handleRect = handle;
        bar.targetGraphic = hImg;
        bar.direction = Scrollbar.Direction.BottomToTop;
        var cb = ColorBlock.defaultColorBlock;
        cb.normalColor = Color.white;
        cb.highlightedColor = new Color(1.4f, 1.4f, 1.4f, 1f);
        cb.pressedColor = new Color(1.6f, 1.6f, 1.6f, 1f);
        bar.colors = cb;
        bar.navigation = new Navigation { mode = Navigation.Mode.None };

        scroll.verticalScrollbar = bar;
        scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHideAndExpandViewport;
        scroll.verticalScrollbarSpacing = 6f;
        return scroll;
    }

    /// <summary>Shown as text, not tags, with characters the game font lacks swapped for plain ones.</summary>
    public static string Escape(string s) =>
        string.IsNullOrEmpty(s) ? "" : FontSafe(s).Replace("<", "<noparse><</noparse>");

    // Typographic characters AI replies use, with ASCII stand-ins for when the game font has no glyph.
    private static readonly System.Collections.Generic.Dictionary<char, string> StandIns =
        new System.Collections.Generic.Dictionary<char, string>
        {
            { '−', "-" }, { '‐', "-" }, { '‑', "-" }, { '‒', "-" }, { '–', "-" }, { '—', "-" },
            { '‘', "'" }, { '’', "'" }, { '“', "\"" }, { '”', "\"" }, { '…', "..." },
            { ' ', " " }, { ' ', " " }, { ' ', " " }, { '≈', "~" }, { '≤', "<=" }, { '≥', ">=" },
            { '→', "->" }, { '←', "<-" },
            // Gas formulas (O₂, CO₂, N₂O) and units (m³).
            { '₀', "0" }, { '₁', "1" }, { '₂', "2" }, { '₃', "3" }, { '₄', "4" },
            { '₅', "5" }, { '₆', "6" }, { '₇', "7" }, { '₈', "8" }, { '₉', "9" },
            { '⁰', "^0" }, { '¹', "^1" }, { '²', "^2" }, { '³', "^3" }, { '⁴', "^4" },
            { '⁵', "^5" }, { '⁶', "^6" }, { '⁷', "^7" }, { '⁸', "^8" }, { '⁹', "^9" },
        };

    private static TMP_FontAsset _safeFont;
    private static readonly System.Collections.Generic.Dictionary<char, bool> Missing =
        new System.Collections.Generic.Dictionary<char, bool>();

    /// <summary>Replaces characters the game font cannot draw (they show as boxes) with ASCII stand-ins.</summary>
    public static string FontSafe(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        var font = GameStyle.Font;
        if (!font) return s;
        if (font != _safeFont) { _safeFont = font; Missing.Clear(); }
        System.Text.StringBuilder sb = null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            string sub = null;
            if (c >= ' ' && StandIns.TryGetValue(c, out var stand))
            {
                if (!Missing.TryGetValue(c, out var missing))
                {
                    try { missing = !font.HasCharacter(c, true); } catch { missing = false; }
                    Missing[c] = missing;
                }
                if (missing) sub = stand;
            }
            if (sub == null) { sb?.Append(c); continue; }
            if (sb == null) sb = new System.Text.StringBuilder(s, 0, i, s.Length + 8);
            sb.Append(sub);
        }
        return sb?.ToString() ?? s;
    }
}

/// <summary>Moves a target RectTransform while dragging this element.</summary>
internal sealed class DragMover : MonoBehaviour, IBeginDragHandler, IDragHandler
{
    public RectTransform Target;
    public Action Changed;

    public void OnBeginDrag(PointerEventData e) => Target.SetAsLastSibling();

    public void OnDrag(PointerEventData e)
    {
        var canvas = Target.GetComponentInParent<Canvas>()?.rootCanvas;
        float scale = canvas ? canvas.scaleFactor : 1f;
        Target.anchoredPosition += e.delta / scale;
        Changed?.Invoke();
    }
}

/// <summary>Resizes a top-left-pivoted RectTransform while dragging this element.</summary>
internal sealed class DragResizer : MonoBehaviour, IDragHandler
{
    public RectTransform Target;
    public Vector2 Min = new Vector2(560, 420);
    public Action Changed;

    public void OnDrag(PointerEventData e)
    {
        var canvas = Target.GetComponentInParent<Canvas>()?.rootCanvas;
        float scale = canvas ? canvas.scaleFactor : 1f;
        var d = e.delta / scale;
        var size = Target.sizeDelta + new Vector2(d.x, -d.y);
        Target.sizeDelta = Vector2.Max(size, Min);
        Changed?.Invoke();
    }
}

/// <summary>Vertical divider: dragging it left widens the pane to its right.</summary>
internal sealed class PaneSplitter : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler, IPointerEnterHandler, IPointerExitHandler
{
    public RectTransform Space;
    public Image Grip;
    public Color Normal, Hot;
    public Func<float> GetWidth;
    public Action<float> SetWidth;
    public Action Done;

    private float _startX, _startW;
    private bool _dragging, _hover;

    private bool Local(PointerEventData e, out float x)
    {
        x = 0;
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(Space, e.position, e.pressEventCamera, out var p)) return false;
        x = p.x;
        return true;
    }

    public void OnBeginDrag(PointerEventData e)
    {
        if (!Local(e, out _startX)) return;
        _startW = GetWidth();
        _dragging = true;
        Paint();
    }

    public void OnDrag(PointerEventData e)
    {
        if (!_dragging || !Local(e, out var x)) return;
        SetWidth(_startW - (x - _startX));
    }

    public void OnEndDrag(PointerEventData e)
    {
        if (!_dragging) return;
        _dragging = false;
        Paint();
        Done?.Invoke();
    }

    public void OnPointerEnter(PointerEventData e) { _hover = true; Paint(); }
    public void OnPointerExit(PointerEventData e) { _hover = false; Paint(); }

    private void Paint()
    {
        if (Grip) Grip.color = _dragging || _hover ? Hot : Normal;
    }
}
