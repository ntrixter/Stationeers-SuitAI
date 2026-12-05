using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>Small uGUI construction helpers styled with <see cref="GameStyle"/>.</summary>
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

    public static Image Panel(RectTransform rt, Sprite sprite, Color color, Image.Type type = Image.Type.Sliced, float ppu = 1f)
    {
        var img = rt.gameObject.AddComponent<Image>();
        img.sprite = sprite;
        img.type = sprite ? type : Image.Type.Simple;
        img.pixelsPerUnitMultiplier = ppu <= 0 ? 1f : ppu;
        img.color = color;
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

    public enum Tone { Normal, Accent, Blue, Danger, Selected }

    public sealed class Btn
    {
        public Button Button;
        public Image Image;
        public TextMeshProUGUI Label;
        public LayoutElement Layout;

        public void SetTone(Tone tone) => ApplyTone(Image, Button, tone);
        public void SetText(string s) => Label.text = s;
        public void SetInteractable(bool on) => Button.interactable = on;
    }

    public static Btn Button(Transform parent, string label, Action onClick, Tone tone = Tone.Normal,
        float size = -1, TextAlignmentOptions align = TextAlignmentOptions.Center, string name = "Button")
    {
        var rt = Rect(name, parent);
        var img = Panel(rt, GameStyle.ButtonSprite, GameStyle.ButtonColor, GameStyle.ButtonType, GameStyle.ButtonPpu);
        var b = rt.gameObject.AddComponent<Button>();
        b.targetGraphic = img;
        b.onClick.AddListener(() => onClick?.Invoke());
        var t = Text(rt, label, size > 0 ? size : GameStyle.BodySize, GameStyle.TextColor, align, false, "Label");
        t.characterSpacing = GameStyle.TitleSpacing * 0.5f;
        Stretch(t.rectTransform, 14, 14, 4, 4);
        var btn = new Btn { Button = b, Image = img, Label = t, Layout = Layout(b) };
        btn.SetTone(tone);
        return btn;
    }

    public static void ApplyTone(Image img, Button b, Tone tone)
    {
        Color baseColor = tone switch
        {
            Tone.Accent => GameStyle.Accent,
            Tone.Blue => GameStyle.AccentBlue,
            Tone.Danger => GameStyle.Danger,
            Tone.Selected => Color.Lerp(GameStyle.ButtonColor, Color.white, 0.18f),
            _ => GameStyle.ButtonColor,
        };
        img.color = Color.white;
        var cb = GameStyle.ButtonColors;
        cb.normalColor = baseColor;
        cb.highlightedColor = Color.Lerp(baseColor, Color.white, 0.15f);
        cb.selectedColor = baseColor;
        cb.pressedColor = Color.Lerp(baseColor, Color.black, 0.2f);
        cb.disabledColor = Color.Lerp(baseColor, Color.black, 0.45f);
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.08f;
        b.colors = cb;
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

        Scrollbar bar = null;
        if (GameStyle.ScrollbarTemplate)
        {
            var clone = UnityEngine.Object.Instantiate(GameStyle.ScrollbarTemplate, host, false);
            clone.name = "Scrollbar";
            clone.SetActive(true);
            bar = clone.GetComponent<Scrollbar>();
            bar.onValueChanged = new Scrollbar.ScrollEvent();
            var brt = (RectTransform)clone.transform;
            brt.anchorMin = new Vector2(1, 0);
            brt.anchorMax = new Vector2(1, 1);
            brt.pivot = new Vector2(1, 0.5f);
            brt.anchoredPosition = Vector2.zero;
            brt.sizeDelta = new Vector2(Mathf.Clamp(brt.sizeDelta.x, 10f, 24f), 0);
        }
        if (bar)
        {
            scroll.verticalScrollbar = bar;
            scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHideAndExpandViewport;
            scroll.verticalScrollbarSpacing = 6f;
        }
        return scroll;
    }

    public static string Escape(string s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace("<", "<noparse><</noparse>");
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
