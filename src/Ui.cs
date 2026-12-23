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
        /// <summary>Down arrow on the right edge. Separate from the label, so a name that is cut keeps it.</summary>
        public TextMeshProUGUI Arrow;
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
        /// <summary>The width the whole label needs, kept while the chip itself may be squeezed.</summary>
        internal float FitWant;
        /// <summary>Room beside the label for something else in the chip: the arrow, or a small button.</summary>
        internal float PadLeft, PadRight;

        /// <summary>Width that fits the label, for chips in a row.</summary>
        public void FitWidth(float pad, float min = 0f)
        {
            FitPad = pad; FitMin = min;
            // The label's own margins must not be wider than the padding, or a label that cuts with an ellipsis is
            // always a few pixels short and loses its last letter.
            float side = Mathf.Min(10f, pad);
            Label.rectTransform.offsetMin = new Vector2(side + PadLeft, 2);
            Label.rectTransform.offsetMax = new Vector2(-side - PadRight, -2);
            // A label built under a hidden panel has not woken up and measures 0 wide; fit it when first shown.
            if (!Label.gameObject.activeInHierarchy)
            {
                var defer = Button.GetComponent<FitWhenShown>() ?? Button.gameObject.AddComponent<FitWhenShown>();
                defer.Btn = this;
                Layout.preferredWidth = Layout.minWidth = Mathf.Max(min, pad * 2f + PadLeft + PadRight);
                return;
            }
            Label.ForceMeshUpdate();
            Layout.preferredWidth = Mathf.Max(min, Mathf.Ceil(Label.preferredWidth) + 2f + pad * 2f + PadLeft + PadRight);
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

    /// <summary>Adds the down arrow of a button that opens a menu or list. Call FitWidth after it.</summary>
    public static void AddArrow(Btn btn, float k)
    {
        var t = Text(btn.Button.transform, "›", btn.Label.fontSize, btn.Label.color, TextAlignmentOptions.Center, false, "Arrow");
        var rt = t.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(1, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.sizeDelta = new Vector2(14 * k, 14 * k);
        rt.anchoredPosition = new Vector2(-13 * k, 0);
        rt.localRotation = Quaternion.Euler(0, 0, -90);
        btn.Arrow = t;
        btn.PadRight = 14 * k;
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
        if (btn.Arrow) btn.Arrow.color = text;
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

/// <summary>
/// A dropdown over the panel. It stays inside the window (a pinned panel gives control back to the game on a click
/// outside it), opens upward when there is more room there, and scrolls when it is longer than the room it has.
/// </summary>
internal sealed class DropMenu
{
    private readonly GameObject _root;

    public DropMenu(RectTransform window, RectTransform anchor, float width, float k, Action<RectTransform> fill, Action close)
    {
        // Covers the window, so a click anywhere else only closes the menu.
        var root = Ui.Rect("Menu", window);
        _root = root.gameObject;
        _root.AddComponent<LayoutElement>().ignoreLayout = true;
        Ui.Stretch(root);
        root.SetAsLastSibling();
        // A sibling of the box, not its parent: a click on the box itself would reach a parent's button and close the menu.
        var cover = Ui.Rect("Back", root);
        Ui.Stretch(cover);
        Ui.Fill(cover, new Color(0, 0, 0, 0.001f));
        var back = cover.gameObject.AddComponent<Button>();
        back.transition = Selectable.Transition.None;
        back.navigation = new Navigation { mode = Navigation.Mode.None };
        back.onClick.AddListener(() => close());

        float margin = 8 * k, gap = 3 * k, inset = 4 * k;
        var win = window.rect;
        width = Mathf.Min(width, win.width - 2 * margin);

        var box = Ui.Rect("Box", root);
        box.anchorMin = box.anchorMax = new Vector2(0, 1);
        box.pivot = new Vector2(0, 1);
        box.sizeDelta = new Vector2(width, win.height);
        Ui.Box(box, Theme.Raised, Theme.Accent);
        var host = Ui.Rect("Scroll", box);
        Ui.Stretch(host, inset, inset, inset, inset);
        var scroll = Ui.Scroll(host, out var content);
        Ui.Column(content, 2 * k, new RectOffset((int)(4 * k), (int)(4 * k), (int)(2 * k), (int)(4 * k)));
        fill(content);
        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(content);

        // The button's edges measured from the window's top left corner, y down.
        var corners = new Vector3[4];
        anchor.GetWorldCorners(corners); // bottom left, top left, top right, bottom right
        var topRight = window.InverseTransformPoint(corners[2]);
        var bottomRight = window.InverseTransformPoint(corners[3]);
        float right = topRight.x - win.xMin, top = win.yMax - topRight.y, bottom = win.yMax - bottomRight.y;

        float want = LayoutUtility.GetPreferredHeight(content) + 2 * inset;
        float below = win.height - bottom - gap - margin, above = top - gap - margin;
        bool down = want <= below || below >= above;
        float height = Mathf.Max(40 * k, Mathf.Min(want, down ? below : above));
        float x = Mathf.Clamp(right - width, margin, Mathf.Max(margin, win.width - margin - width));
        float y = down ? bottom + gap : top - gap - height;
        box.sizeDelta = new Vector2(width, height);
        box.anchoredPosition = new Vector2(x, -y);
        scroll.verticalNormalizedPosition = 1f;
    }

    public void Destroy()
    {
        if (!_root) return;
        _root.SetActive(false); // gone this frame; Destroy only takes effect at its end
        UnityEngine.Object.Destroy(_root);
    }
}

/// <summary>A bar painted with a range of colours; press or drag along it to pick a value from 0 to 1.</summary>
internal sealed class ColourBar : MonoBehaviour, IPointerDownHandler, IDragHandler
{
    private const int Steps = 64;
    public Action<float> Changed;
    private Texture2D _paint;
    private RectTransform _knob;

    public static ColourBar Make(Transform parent, float height)
    {
        var rt = Ui.Rect("ColourBar", parent);
        Ui.Layout(rt, flexW: 1, minH: height, prefH: height);
        var bar = rt.gameObject.AddComponent<ColourBar>();
        bar._paint = new Texture2D(Steps, 1, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
        rt.gameObject.AddComponent<RawImage>().texture = bar._paint;
        bar._knob = Ui.Rect("Knob", rt);
        bar._knob.sizeDelta = new Vector2(5, 6);
        Ui.Box(bar._knob, Color.white, Color.black).raycastTarget = false;
        return bar;
    }

    public void Show(float value, Func<float, Color> at)
    {
        for (int i = 0; i < Steps; i++) _paint.SetPixel(i, 0, at(i / (Steps - 1f)));
        _paint.Apply();
        _knob.anchorMin = new Vector2(value, 0);
        _knob.anchorMax = new Vector2(value, 1);
        _knob.anchoredPosition = Vector2.zero;
    }

    public void OnPointerDown(PointerEventData e) => Pick(e);
    public void OnDrag(PointerEventData e) => Pick(e);

    private void Pick(PointerEventData e)
    {
        var rt = (RectTransform)transform;
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, e.position, e.pressEventCamera, out var p)) return;
        Changed?.Invoke(Mathf.InverseLerp(rt.rect.xMin, rt.rect.xMax, p.x));
    }

    private void OnDestroy() => Destroy(_paint);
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

/// <summary>
/// Resizes a top-left-pivoted window from one of its corners; the opposite corner stays put. Works from where the drag
/// began, so the corner stays under the mouse at any panel size and after hitting a limit.
/// </summary>
internal sealed class DragResizer : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler
{
    public RectTransform Target;
    public bool Left, Top;
    public Vector2 Min = new Vector2(560, 420);
    public Action Started, Ended;

    private Vector2 _from, _size, _pos;
    private bool _dragging;

    private bool Point(PointerEventData e, Vector2 screen, out Vector2 p) =>
        RectTransformUtility.ScreenPointToLocalPointInRectangle((RectTransform)Target.parent, screen, e.pressEventCamera, out p);

    public void OnBeginDrag(PointerEventData e)
    {
        if (!Point(e, e.pressPosition, out _from)) return;
        _size = Target.sizeDelta;
        _pos = Target.anchoredPosition;
        _dragging = true;
        Started?.Invoke();
    }

    public void OnDrag(PointerEventData e)
    {
        if (!_dragging || !Point(e, e.position, out var p)) return;
        // The window is drawn at the Size setting, so its own units are not the mouse's.
        float s = Target.localScale.x;
        var d = (p - _from) / s;
        var half = ((RectTransform)Target.parent).rect.size / 2f;
        float right = _pos.x + _size.x * s, bottom = _pos.y - _size.y * s;
        float maxW = (Left ? right + half.x : half.x - _pos.x) / s;
        float maxH = (Top ? half.y - bottom : _pos.y + half.y) / s;
        float w = Mathf.Max(Min.x, Mathf.Min(_size.x + (Left ? -d.x : d.x), maxW));
        float h = Mathf.Max(Min.y, Mathf.Min(_size.y + (Top ? d.y : -d.y), maxH));
        Target.sizeDelta = new Vector2(w, h);
        Target.anchoredPosition = new Vector2(Left ? right - w * s : _pos.x, Top ? bottom + h * s : _pos.y);
    }

    public void OnEndDrag(PointerEventData e) => Stop();

    // Closed in the middle of a drag: no end event comes.
    private void OnDisable() => Stop();

    private void Stop()
    {
        if (!_dragging) return;
        _dragging = false;
        Ended?.Invoke();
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
