using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// One-line notices at the top centre of the screen while the panel is closed. No background: the text has a
/// dark outline so it reads over bright terrain. At most three show at once. Timed ones fade; sticky ones
/// (approvals, access requests, "working") stay until removed.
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
    private bool _hidden;

    public Toasts(RectTransform canvas)
    {
        _root = Ui.Rect("SuitAI Toasts", canvas);
        _root.anchorMin = _root.anchorMax = new Vector2(0.5f, 1f);
        _root.pivot = new Vector2(0.5f, 1f);
        _root.anchoredPosition = new Vector2(0, -14);
        _root.sizeDelta = new Vector2(1100, 200);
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

    /// <summary>Hidden while the panel is open; timed notices keep counting down.</summary>
    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (_root) _root.gameObject.SetActive(!hidden);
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
        if (_hidden) return;

        // Newest last; show the newest three, oldest at the top.
        var shown = _items.OrderBy(i => i.Created).Skip(Mathf.Max(0, _items.Count - MaxShown)).ToList();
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
