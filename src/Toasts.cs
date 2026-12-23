using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// One-line notices at the top centre of the screen while the panel is closed, and alerts also while it is pinned in
/// the background. No background: the text has a dark outline so it reads over bright terrain. At most three show at
/// once. Timed ones fade; sticky ones (approvals, access requests, "working") stay until removed.
/// </summary>
internal sealed class Toasts
{
    public const int MaxShown = 3;

    private sealed class Item
    {
        public string Key;
        public string Text;
        public Color Dot;
        public float Created;
        public float Expires; // <= 0: sticky
        public TextMeshProUGUI View;
    }

    private readonly RectTransform _root;
    private readonly List<Item> _items = new List<Item>();
    private System.Func<string, bool> _visible = _ => true;

    public Toasts(RectTransform canvas)
    {
        _root = Ui.Rect("SuitAI Toasts", canvas);
        _root.anchorMin = _root.anchorMax = new Vector2(0.5f, 1f);
        _root.pivot = new Vector2(0.5f, 1f);
        _root.anchoredPosition = new Vector2(0, -Margin);
        _root.sizeDelta = new Vector2(FullWidth, 200);
        var col = Ui.Column(_root, 2f);
        col.childAlignment = TextAnchor.UpperCenter;
        col.childForceExpandWidth = true;
    }

    /// <summary>Adds or replaces the notice with this key. seconds <= 0 keeps it until <see cref="Remove"/>.</summary>
    public void Show(string key, string text, Color dot, float seconds)
    {
        var it = _items.FirstOrDefault(i => i.Key == key);
        if (it == null)
        {
            it = new Item { Key = key, Created = Time.unscaledTime };
            _items.Add(it);
        }
        else if (it.Text != text) it.Created = Time.unscaledTime;
        it.Text = text;
        it.Dot = dot;
        it.Expires = seconds > 0 ? Time.unscaledTime + seconds : 0f;
    }

    public void Remove(string key)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].Key != key) continue;
            if (_items[i].View) Object.Destroy(_items[i].View.gameObject);
            _items.RemoveAt(i);
        }
    }

    public void RemoveWhere(System.Func<string, bool> match)
    {
        foreach (var k in _items.Where(i => match(i.Key)).Select(i => i.Key).ToList()) Remove(k);
    }

    public bool Has(string key) => _items.Any(i => i.Key == key);

    /// <summary>Which notices show now, by key. Hidden timed notices keep counting down.</summary>
    public void SetFilter(System.Func<string, bool> visible) => _visible = visible;

    private const float Margin = 14f, FullWidth = 1100f, SideWidth = 420f;

    /// <summary>
    /// Keeps the notices clear of the panel: at the top centre if the panel leaves that free, else at the top beside
    /// it, else right below it. With no room anywhere they go over its top edge.
    /// </summary>
    /// <param name="window">The panel (centre anchored, top left pivot) in the same canvas, or null when it is closed.</param>
    public void Place(RectTransform window)
    {
        if (!_root || !(_root.parent is RectTransform canvas)) return;
        var size = canvas.rect.size;
        float full = Mathf.Min(FullWidth, size.x - 2 * Margin), x = 0f, y = -Margin, width = full;
        bool over = false;
        if (window)
        {
            float height = MaxShown * (GameStyle.BodySize * 1.5f + 2f);
            var p = window.anchoredPosition;
            var w = window.sizeDelta * window.localScale.x;
            float left = p.x, right = p.x + w.x, bottom = p.y - w.y;
            bool blocked = p.y > size.y / 2f - Margin - height && left < full / 2f && right > -full / 2f;
            if (blocked)
            {
                float roomLeft = left + size.x / 2f - 2 * Margin, roomRight = size.x / 2f - right - 2 * Margin;
                float room = Mathf.Max(roomLeft, roomRight);
                if (room >= SideWidth)
                {
                    width = Mathf.Min(full, room);
                    x = roomRight >= roomLeft ? right + Margin + room / 2f : left - Margin - room / 2f;
                }
                else if (bottom + size.y / 2f >= height + 2 * Margin)
                {
                    float most = Mathf.Max(0f, (size.x - full) / 2f - Margin);
                    x = Mathf.Clamp((left + right) / 2f, -most, most);
                    y = bottom - Margin - size.y / 2f;
                }
                else over = true;
            }
        }
        var pos = new Vector2(x, y);
        if (_root.anchoredPosition != pos) _root.anchoredPosition = pos;
        if (_root.sizeDelta.x != width) _root.sizeDelta = new Vector2(width, _root.sizeDelta.y);
        if (over && _root.GetSiblingIndex() != canvas.childCount - 1) _root.SetAsLastSibling();
    }

    public void Update()
    {
        if (!_root) return;
        float now = Time.unscaledTime;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (it.Expires > 0 && now >= it.Expires)
            {
                if (it.View) Object.Destroy(it.View.gameObject);
                _items.RemoveAt(i);
            }
        }
        if (_items.Count == 0) return;

        // Newest last; show the newest three, oldest at the top.
        var visible = _items.Where(i => _visible(i.Key)).OrderBy(i => i.Created).ToList();
        var shown = visible.Skip(Mathf.Max(0, visible.Count - MaxShown)).ToList();
        foreach (var it in _items)
        {
            bool show = shown.Contains(it);
            if (!show) { if (it.View) it.View.gameObject.SetActive(false); continue; }
            if (!it.View) it.View = MakeLine();
            it.View.gameObject.SetActive(true);
            var text = $"<color={Theme.Hex(it.Dot)}>•</color>  <color={Theme.Hex(Theme.Accent)}>SUIT AI</color>  ·  {it.Text}";
            if (it.View.text != text) it.View.text = text;
            it.View.transform.SetSiblingIndex(shown.IndexOf(it));
            float alpha = 1f;
            if (it.Expires > 0) alpha = Mathf.Clamp01((it.Expires - now) / 0.6f);
            alpha *= Mathf.Clamp01((now - it.Created) / 0.15f);
            it.View.alpha = alpha;
        }
    }

    private TextMeshProUGUI MakeLine()
    {
        var t = Ui.Text(_root, "", GameStyle.BodySize, Theme.Text, TextAlignmentOptions.Center, false, "Toast");
        t.overflowMode = TextOverflowModes.Ellipsis;
        t.characterSpacing = 1f;
        try
        {
            t.outlineWidth = 0.22f;
            t.outlineColor = new Color32(0, 0, 0, 230);
        }
        catch { /* font material without outline support: plain text */ }
        Ui.Layout(t, minH: GameStyle.BodySize * 1.5f, prefH: GameStyle.BodySize * 1.5f);
        return t;
    }

    /// <summary>First line of a reply, as plain text, for a one-line notice.</summary>
    public static string FirstLine(string text, int max = 110)
    {
        if (string.IsNullOrWhiteSpace(text)) return "reply ready";
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = ChatMarkdown.StripColor(raw).Trim().TrimStart('#', '-', '*', '>', ' ', '|').Trim();
            if (line.Length == 0 || line.StartsWith("```")) continue;
            line = line.Replace("**", "").Replace("`", "");
            if (line.Length > max) line = line.Substring(0, max - 1).TrimEnd() + "…";
            return Ui.Escape(line);
        }
        return "reply ready";
    }
}
