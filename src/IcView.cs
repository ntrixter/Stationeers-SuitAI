using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Motherboards;
using Assets.Scripts.Objects.Pipes;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// The IC view: a read-only, live view of the chips this session's AI read, changed or was asked to show.
/// Reads each chip from this PC's own copy of the game. The source and errors reach every player's game; the
/// running line only exists on the host, so a joining player gets it from the host through <see cref="IcWatch"/>.
/// </summary>
internal sealed class IcView
{
    private sealed class Tab
    {
        public string Key;
        public long Ref;
        public string Player;
        public long HolderRef;
        public string Name = "IC";
        public string Source;
        public bool Seen;
        public float EditedAt = -1f;
        public char[] Marks;                   // per source line: ' ', '+', '~'
        public List<(int at, string text)> Removed = new List<(int, string)>();
        public float NextPoll;
        public Ui.Btn Chip, Close;
    }

    private readonly RectTransform _root;
    private readonly RectTransform _tabsRow;
    private readonly TextMeshProUGUI _info, _gutter, _code, _footer, _empty;
    private readonly RectTransform _codeHost;
    private readonly ScrollRect _scroll;
    private readonly Ui.Btn _diffBtn, _copyBtn;
    private readonly RectTransform _quadLayer;
    private readonly List<Image> _quads = new List<Image>();
    private readonly List<Tab> _tabs = new List<Tab>();
    private Tab _current;
    private SessionInfo _session;
    private int _seenEntries;
    private bool _showRemoved;
    private string _renderKey, _infoText;
    private float _copiedUntil;
    private readonly float _size;

    private readonly LayoutElement _layout;

    public RectTransform Root => _root;
    /// <summary>Preferred width in the panel's body row; the chat takes the rest.</summary>
    public float Width
    {
        get => _layout.preferredWidth;
        set => _layout.preferredWidth = value;
    }
    public float MinWidth => _layout.minWidth;
    public bool Visible => _root && _root.gameObject.activeSelf;
    public int TabCount => _tabs.Count;
    /// <summary>Set when a new IC appears in the session, so the header chip can light up.</summary>
    public bool Fresh { get; set; }

    public IcView(RectTransform parent, float k)
    {
        _size = GameStyle.SmallSize;
        _root = Ui.Rect("IcView", parent);
        Ui.Box(_root, Theme.Pane(Theme.Raised), Theme.Line);
        Ui.Column(_root, 6 * k, new RectOffset((int)(10 * k), (int)(10 * k), (int)(8 * k), (int)(8 * k)));
        _layout = Ui.Layout(_root, minW: 280 * k, prefW: 420 * k, flexW: 0, flexH: 1);

        float h = _size * 1.9f;
        _tabsRow = Ui.Rect("Tabs", _root);
        Ui.Row(_tabsRow, 4 * k, expandHeight: false);
        Ui.Layout(_tabsRow, minH: h, prefH: h, flexH: 0);
        var tabsEnd = Ui.Rect("TabsEnd", _tabsRow);
        Ui.Layout(tabsEnd, flexW: 1);
        _copyBtn = Ui.IconButton(_tabsRow, Sprites.Copy, CopyAll, h, Ui.Tone.Ghost, "Copy");

        _info = Ui.Text(_root, "", _size * 0.9f, Theme.Dim, TextAlignmentOptions.TopLeft, true, "Info");
        _info.lineSpacing = 8f;

        var line = Ui.Rect("Sep", _root);
        Ui.Fill(line, Theme.Line);
        Ui.Layout(line, minH: 1, prefH: 1, flexH: 0);

        _codeHost = Ui.Rect("Code", _root);
        Ui.Layout(_codeHost, flexH: 1, minH: 80);
        _scroll = _codeHost.gameObject.AddComponent<ScrollRect>();
        _scroll.horizontal = true;
        _scroll.vertical = true;
        _scroll.movementType = ScrollRect.MovementType.Clamped;
        _scroll.scrollSensitivity = 40f;
        var viewport = Ui.Rect("Viewport", _codeHost);
        Ui.Stretch(viewport);
        viewport.gameObject.AddComponent<RectMask2D>();
        viewport.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0.001f);
        var content = Ui.Rect("Content", viewport);
        content.anchorMin = content.anchorMax = new Vector2(0, 1);
        content.pivot = new Vector2(0, 1);
        var row = Ui.Row(content, 10 * k, new RectOffset(0, (int)(12 * k), 2, 6), TextAnchor.UpperLeft, false);
        row.childForceExpandHeight = false;
        var fit = content.gameObject.AddComponent<ContentSizeFitter>();
        fit.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
        fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        _scroll.viewport = viewport;
        _scroll.content = content;

        _gutter = Ui.Text(content, "", _size, Theme.Faint, TextAlignmentOptions.TopRight, false, "Gutter");
        _code = Ui.Text(content, "", _size, Theme.Text, TextAlignmentOptions.TopLeft, false, "Source");
        _code.gameObject.AddComponent<SelectableText>();
        _quadLayer = Ui.Rect("Marks", _code.transform);
        Ui.Stretch(_quadLayer);
        _quadLayer.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        _quadLayer.SetAsFirstSibling();

        _empty = Ui.Text(_root, "No ICs in this session yet.\nAsk about an IC, or one the AI reads or changes shows up here.",
            _size * 0.95f, Theme.Dim, TextAlignmentOptions.Center, true, "Empty");
        Ui.Layout(_empty, flexH: 1);

        var foot = Ui.Rect("Footer", _root);
        Ui.Row(foot, 6 * k, expandHeight: false);
        Ui.Layout(foot, minH: h, prefH: h, flexH: 0);
        _footer = Ui.Text(foot, "", _size * 0.9f, Theme.Dim, TextAlignmentOptions.MidlineLeft, false, "Summary");
        Ui.Layout(_footer, flexW: 1);
        _diffBtn = Ui.Button(foot, "DIFF", () => { _showRemoved = !_showRemoved; _renderKey = null; }, Ui.Tone.Normal, _size * 0.85f, name: "Diff");
        _diffBtn.FitWidth(10 * k, 60 * k);
        _diffBtn.Layout.preferredHeight = h;
        RefreshChrome();
    }

    public void SetVisible(bool on)
    {
        if (_root.gameObject.activeSelf != on) _root.gameObject.SetActive(on);
        if (on) { Fresh = false; _renderKey = null; }
    }

    // ---------- tabs from the session log ----------

    /// <summary>Opens a chip holder's tab (ALERTS "IC" button), as a tool step touching it would.</summary>
    public void OpenRef(long id)
    {
        if (id == 0) return;
        var key = "r" + id;
        var tab = _tabs.FirstOrDefault(t => t.Key == key);
        if (tab == null)
        {
            _session?.ClosedIcs?.Remove(id);
            tab = new Tab { Key = key, Ref = id };
            _tabs.Add(tab);
        }
        _current = tab;
        Fresh = true;
        _renderKey = null;
        RefreshChrome();
    }

    /// <summary>Called on every chat sync. Adds a tab for each IC a tool step touched, newest in front.</summary>
    public void Sync(SessionInfo session)
    {
        if (session != _session)
        {
            foreach (var t in _tabs) DestroyTabButtons(t);
            _tabs.Clear();
            _current = null;
            _session = session;
            _seenEntries = 0;
            _renderKey = null;
        }
        var log = session?.Log;
        if (log == null) { RefreshChrome(); return; }
        if (_seenEntries > log.Count) _seenEntries = 0;
        bool changed = false;
        bool initial = _seenEntries == 0;
        for (int i = 0; i < log.Count; i++)
        {
            var e = log[i];
            if (e.Kind != EntryKind.Tool || (e.IcRef == 0 && string.IsNullOrEmpty(e.IcPlayer))) continue;
            var key = e.IcRef != 0 ? "r" + e.IcRef : "p" + e.IcPlayer.ToLowerInvariant();
            var tab = _tabs.FirstOrDefault(t => t.Key == key);
            bool isNew = !initial && i >= _seenEntries;
            if (tab == null)
            {
                if (session.ClosedIcs != null && e.IcRef != 0 && session.ClosedIcs.Contains(e.IcRef))
                {
                    if (!isNew) continue;
                    session.ClosedIcs.Remove(e.IcRef); // touched again: reopen
                }
                tab = new Tab { Key = key, Ref = e.IcRef, Player = e.IcPlayer };
                _tabs.Add(tab);
                changed = true;
            }
            if (isNew) { _current = tab; changed = true; Fresh = true; }
        }
        _seenEntries = log.Count;
        if (_current == null || !_tabs.Contains(_current)) _current = _tabs.LastOrDefault();
        if (changed) { _renderKey = null; RefreshChrome(); }
    }

    private void Close(Tab t)
    {
        if (t.Ref != 0 && _session != null)
        {
            _session.ClosedIcs ??= new List<long>();
            if (!_session.ClosedIcs.Contains(t.Ref)) _session.ClosedIcs.Add(t.Ref);
        }
        DestroyTabButtons(t);
        _tabs.Remove(t);
        if (_current == t) _current = _tabs.LastOrDefault();
        _renderKey = null;
        RefreshChrome();
    }

    private static void DestroyTabButtons(Tab t)
    {
        if (t.Chip != null && t.Chip.Button) UnityEngine.Object.Destroy(t.Chip.Button.gameObject);
        if (t.Close != null && t.Close.Button) UnityEngine.Object.Destroy(t.Close.Button.gameObject);
        t.Chip = t.Close = null;
    }

    private void RefreshChrome()
    {
        float h = _size * 1.9f;
        int idx = 0;
        foreach (var t in _tabs)
        {
            var tab = t;
            if (t.Chip == null)
            {
                t.Chip = Ui.Button(_tabsRow, "", () => { _current = tab; _renderKey = null; RefreshChrome(); }, Ui.Tone.Normal, _size * 0.85f, name: "Tab");
                t.Chip.Layout.preferredHeight = h;
                t.Close = Ui.IconButton(_tabsRow, Sprites.Cross, () => Close(tab), h * 0.8f, Ui.Tone.Ghost, "CloseTab");
            }
            var label = Ui.Escape(Short(t.Name, 18));
            t.Chip.SetText(label);
            t.Chip.FitWidth(8, 40);
            t.Chip.SetTone(t == _current ? Ui.Tone.Selected : Ui.Tone.Normal);
            t.Chip.Button.transform.SetSiblingIndex(idx++);
            t.Close.Button.transform.SetSiblingIndex(idx++);
        }
        bool any = _current != null;
        _codeHost.gameObject.SetActive(any);
        _info.gameObject.SetActive(any);
        _empty.gameObject.SetActive(!any);
        _copyBtn.Button.gameObject.SetActive(any);
        _diffBtn.Button.transform.parent.gameObject.SetActive(any);
    }

    private static string Short(string s, int max) => string.IsNullOrEmpty(s) ? "IC" : s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    // ---------- live reading ----------

    public void Update()
    {
        float now = Time.unscaledTime;
        foreach (var t in _tabs)
        {
            bool visible = Visible && t == _current;
            if (now < t.NextPoll) continue;
            t.NextPoll = now + (visible ? 0.25f : 1f);
            Poll(t);
        }
        if (Visible) Render();
        if (_copiedUntil > 0 && now > _copiedUntil) { _copiedUntil = 0; }
    }

    /// <summary>Reference IDs of the chip holders the player is looking at, for the host's line updates.</summary>
    public IEnumerable<long> Watched()
    {
        if (Visible && _current != null && _current.HolderRef != 0) yield return _current.HolderRef;
    }

    private Thing Holder(Tab t)
    {
        try
        {
            if (t.Ref != 0) return Referencable.Find<Thing>(t.Ref);
            var who = (t.Player ?? "").Trim();
            Human h = null;
            if (who.Length == 0 || who.Equals("me", StringComparison.OrdinalIgnoreCase)) h = Human.LocalHuman;
            else if (long.TryParse(who, out var id))
            {
                var th = Referencable.Find<Thing>(id);
                if (th is Human hh) h = hh; else return th;
            }
            else h = Human.AllHumans.FirstOrDefault(x => string.Equals(x.DisplayName, who, StringComparison.OrdinalIgnoreCase));
            return h?.SuitSlot?.Get();
        }
        catch { return null; }
    }

    private void Poll(Tab t)
    {
        var holder = Holder(t);
        if (holder == null) { t.HolderRef = 0; return; }
        t.HolderRef = holder.ReferenceId;
        t.Name = holder.DisplayName;
        var chip = DeviceIcApi.ChipOf(holder);
        string src = null;
        try { src = chip != null ? chip.GetSourceCode().ToString() : null; } catch { }
        src = (src ?? "").Replace("\r", "");
        if (!t.Seen) { t.Seen = true; t.Source = src; return; }
        if (src == t.Source) return;
        Diff(t.Source, src, t);
        t.Source = src;
        t.EditedAt = Time.unscaledTime;
        if (t == _current) _renderKey = null;
    }

    // Line diff (LCS). A removed line followed by an added one at the same place counts as changed.
    private static void Diff(string oldText, string newText, Tab t)
    {
        var a = (oldText ?? "").Split('\n');
        var b = (newText ?? "").Split('\n');
        int n = a.Length, m = b.Length;
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        for (int j = m - 1; j >= 0; j--)
            lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var marks = new char[m];
        for (int j = 0; j < m; j++) marks[j] = ' ';
        var removed = new List<(int, string)>();
        int x = 0, y = 0, pendingRemoved = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[x] == b[y]) { x++; y++; pendingRemoved = 0; }
            else if (y < m && (x >= n || lcs[x, y + 1] >= lcs[x + 1, y]))
            {
                if (pendingRemoved > 0) { marks[y] = '~'; removed.RemoveAt(removed.Count - pendingRemoved); pendingRemoved--; }
                else marks[y] = '+';
                y++;
            }
            else { removed.Add((y, a[x])); pendingRemoved++; x++; }
        }
        t.Marks = marks;
        t.Removed = removed;
    }

    // ---------- drawing ----------

    private struct State
    {
        public string Status;
        public Color StatusColor;
        public int Line;      // running line, -1 unknown
        public int ErrorLine; // -1 none
        public string Error;
    }

    private State ReadState(Tab t)
    {
        var s = new State { Line = -1, ErrorLine = -1, Status = "NOT FOUND", StatusColor = Theme.Danger };
        var holder = t.HolderRef != 0 ? Referencable.Find<Thing>(t.HolderRef) : null;
        if (holder == null) return s;
        var chip = DeviceIcApi.ChipOf(holder);
        if (chip == null) { s.Status = "NO CHIP"; s.StatusColor = Theme.Warn; return s; }

        bool paused = SuitApi.PausedChips.Contains(holder.ReferenceId);
        if (SuitAiNet.IsClient)
        {
            var r = IcWatch.Remote(holder.ReferenceId);
            if (r != null) { s.Line = r.Value.line; paused = r.Value.paused; }
        }
        else s.Line = (int)chip.LineNumber;

        try
        {
            if (chip.CompilationError)
            {
                s.Error = "compile error";
                s.ErrorLine = Traverse.Create(chip).Property("CompileErrorLineNumber").GetValue<ushort>();
            }
            else
            {
                var type = chip.ErrorTypeString;
                if (!string.IsNullOrEmpty(type) && type != "None")
                {
                    s.Error = type;
                    s.ErrorLine = int.TryParse(chip.ErrorLineNumberString, out var el) ? el : -1;
                }
            }
        }
        catch { }

        var device = holder as Device;
        if (s.Error != null) { s.Status = "ERROR"; s.StatusColor = Theme.Danger; }
        else if (device != null && !device.OnOff) { s.Status = "OFF"; s.StatusColor = Theme.Dim; }
        else if (device != null && !device.Powered) { s.Status = "NO POWER"; s.StatusColor = Theme.Warn; }
        else if (paused) { s.Status = "PAUSED"; s.StatusColor = Theme.Warn; }
        else { s.Status = "RUNNING"; s.StatusColor = Theme.Accent; }
        return s;
    }

    private void Render()
    {
        var t = _current;
        if (t == null) return;
        var st = ReadState(t);

        // Info: name, reference, status, line, last edit, then lines and size against the chip's limits.
        var (lines, bytes) = Measure(t.Source);
        string ago = t.EditedAt < 0 ? "" : $"  ·  edited {Ago(Time.unscaledTime - t.EditedAt)} ago";
        string lineText = st.Line >= 0 && st.Status != "OFF" ? $"  ·  line {st.Line}" : "";
        string err = st.Error != null ? $"  ·  <color={Theme.Hex(Theme.Danger)}>{Ui.Escape(st.Error)}{(st.ErrorLine >= 0 ? " at line " + st.ErrorLine : "")}</color>" : "";
        string copied = _copiedUntil > 0 ? $"  ·  <color={Theme.Hex(Theme.Accent)}>copied</color>" : "";
        var info = $"<color={Theme.Hex(Theme.Text)}>{Ui.Escape(t.Name)}</color>  ·  {t.HolderRef}\n" +
                   $"<color={Theme.Hex(st.StatusColor)}>• {st.Status}</color>{lineText}{ago}{err}{copied}\n" +
                   $"{Limit(lines, Assets.Scripts.UI.InputSourceCode.MAX_LINES)} lines  ·  {Limit(bytes, Assets.Scripts.UI.InputSourceCode.MAX_FILE_SIZE)} bytes";
        if (info != _infoText) { _infoText = info; _info.text = info; }

        int added = t.Marks?.Count(c => c == '+') ?? 0, changed = t.Marks?.Count(c => c == '~') ?? 0, removed = t.Removed?.Count ?? 0;
        _footer.text = t.Marks == null ? "no edits seen yet" : $"+{added} added  ·  ~{changed} changed  ·  -{removed} removed";
        _diffBtn.SetTone(_showRemoved ? Ui.Tone.Selected : Ui.Tone.Normal);

        var key = $"{t.Key}|{t.Source?.GetHashCode()}|{t.Marks?.Length}|{_showRemoved}|{st.Line}|{st.ErrorLine}|{Theme.Version}";
        if (key == _renderKey) return;
        _renderKey = key;
        Draw(t, st);
    }

    /// <summary>Lines and size as the game's IC editor counts them: up to the last non-empty line, each line
    /// trimmed at the end, 2 bytes per line break.</summary>
    private static (int lines, int bytes) Measure(string source)
    {
        if (string.IsNullOrEmpty(source)) return (0, 0);
        var src = source.Replace("\r", "").Split('\n');
        int last = -1;
        for (int i = src.Length - 1; i >= 0; i--)
            if (src[i].TrimEnd().Length > 0) { last = i; break; }
        if (last < 0) return (0, 0);
        int bytes = 0;
        for (int i = 0; i <= last; i++) bytes += src[i].TrimEnd().Length;
        return (last + 1, bytes + 2 * last);
    }

    /// <summary>"used / max", amber from 90 % of the limit, red over it.</summary>
    private static string Limit(int used, int max)
    {
        var text = $"{used.ToString(CultureInfo.InvariantCulture)} / {max.ToString(CultureInfo.InvariantCulture)}";
        if (used > max) return $"<color={Theme.Hex(Theme.Danger)}>{text}</color>";
        if (used >= max * 0.9f) return $"<color={Theme.Hex(Theme.Warn)}>{text}</color>";
        return text;
    }

    private static string Ago(float s) =>
        s < 60 ? $"{(int)s} s" : s < 3600 ? $"{(int)(s / 60)} min" : $"{(int)(s / 3600)} h";

    private enum Kind { Normal, Added, Changed, Removed }

    private void Draw(Tab t, State st)
    {
        var src = (t.Source ?? "").Split('\n');
        var rows = new List<(int num, string text, Kind kind)>();
        for (int i = 0; i < src.Length; i++)
        {
            if (_showRemoved && t.Removed != null)
                foreach (var r in t.Removed.Where(r => r.at == i)) rows.Add((-1, r.text, Kind.Removed));
            var mark = t.Marks != null && i < t.Marks.Length ? t.Marks[i] : ' ';
            rows.Add((i, src[i], mark == '+' ? Kind.Added : mark == '~' ? Kind.Changed : Kind.Normal));
        }
        if (_showRemoved && t.Removed != null)
            foreach (var r in t.Removed.Where(r => r.at >= src.Length)) rows.Add((-1, r.text, Kind.Removed));

        const string mono = "<mspace=0.6em>";
        var g = new StringBuilder(mono);
        var c = new StringBuilder(mono);
        string faint = Theme.Hex(Theme.Faint), acc = Theme.Hex(Theme.Accent), warn = Theme.Hex(Theme.Warn), dang = Theme.Hex(Theme.Danger);
        // Removed lines: light text with a red tint, no strikethrough, so they stay readable on the red row fill.
        string gone = Theme.Hex(Color.Lerp(Theme.Text, Theme.Danger, 0.3f));
        foreach (var r in rows)
        {
            string mark = r.kind == Kind.Added ? $"<color={acc}>+</color>" : r.kind == Kind.Changed ? $"<color={warn}>~</color>"
                : r.kind == Kind.Removed ? $"<color={dang}>-</color>" : "<color=#00000000>+</color>"; // a space would be dropped by the right alignment
            string num = r.num >= 0 ? r.num.ToString(CultureInfo.InvariantCulture) : "";
            bool running = r.num >= 0 && r.num == st.Line && st.Status == "RUNNING";
            g.Append(running ? $"<color={acc}>>{num.PadLeft(3)}</color>" : $"<color={faint}>{num.PadLeft(4)}</color>").Append(mark).Append('\n');
            c.Append(r.kind == Kind.Removed ? $"<color={gone}>{Ui.Escape(r.text)}</color>" : Syntax(r.text)).Append('\n');
        }
        _gutter.text = g.ToString();
        _code.text = c.ToString();
        _code.ForceMeshUpdate();
        _gutter.ForceMeshUpdate();

        // Row marks on the code text: changed lines, the running line, the error line.
        foreach (var q in _quads) q.gameObject.SetActive(false);
        int used = 0;
        var info = _code.textInfo;
        float width = Mathf.Max(_code.preferredWidth, ((RectTransform)_scroll.viewport).rect.width);
        for (int i = 0; i < rows.Count && i < info.lineCount; i++)
        {
            var r = rows[i];
            Color? fill = null;
            bool outline = false;
            if (r.num >= 0 && r.num == st.ErrorLine && st.Error != null) fill = Theme.WithAlpha(Theme.Danger, 0.22f);
            else if (r.kind == Kind.Removed) fill = Theme.WithAlpha(Theme.Danger, 0.10f);
            else if (r.kind == Kind.Added || r.kind == Kind.Changed) fill = Theme.WithAlpha(Theme.Accent, 0.13f);
            if (r.num >= 0 && r.num == st.Line && st.Status == "RUNNING") outline = true;
            if (fill == null && !outline) continue;
            var li = info.lineInfo[i];
            var q = Quad(ref used);
            q.sprite = outline ? Sprites.Frame : null;
            q.type = outline ? Image.Type.Sliced : Image.Type.Simple;
            q.fillCenter = !outline;
            q.color = outline ? Theme.Accent : fill.Value;
            // Anchored to the top-left corner: the code is top-aligned, so a row's offset from the top stays put
            // when the layout later changes the text's height (DIFF on or off, lines added).
            var rt = q.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0, 1);
            rt.pivot = Vector2.zero;
            rt.anchoredPosition = new Vector2(-4, li.descender - _code.rectTransform.rect.yMax);
            rt.sizeDelta = new Vector2(width + 8, li.ascender - li.descender);
            if (outline && fill != null)
            {
                var f = Quad(ref used);
                f.sprite = null; f.type = Image.Type.Simple; f.color = fill.Value;
                f.rectTransform.anchorMin = f.rectTransform.anchorMax = rt.anchorMin;
                f.rectTransform.pivot = Vector2.zero;
                f.rectTransform.anchoredPosition = rt.anchoredPosition;
                f.rectTransform.sizeDelta = rt.sizeDelta;
            }
        }
    }

    private Image Quad(ref int used)
    {
        Image q;
        if (used < _quads.Count) q = _quads[used];
        else
        {
            var rt = Ui.Rect("Mark", _quadLayer);
            q = rt.gameObject.AddComponent<Image>();
            q.raycastTarget = false;
            _quads.Add(q);
        }
        used++;
        q.gameObject.SetActive(true);
        return q;
    }

    // ---------- IC10 colours ----------

    private static readonly Regex Token = new Regex(@"(""[^""]*""|\S+|\s+)");
    private static readonly Regex Register = new Regex(@"^(r\d{1,2}|sp|ra|rr+\d+)$", RegexOptions.IgnoreCase);
    private static readonly Regex DeviceRef = new Regex(@"^(d[0-5]|db|dr+\d+)(:\d+)?$", RegexOptions.IgnoreCase);
    private static readonly Regex Number = new Regex(@"^-?(\d+(\.\d+)?([eE][-+]?\d+)?|\$[0-9A-Fa-f_]+|%[01_]+)$");

    private static string Syntax(string line)
    {
        if (string.IsNullOrEmpty(line)) return "";
        string comment = null;
        int hash = IndexOfComment(line);
        if (hash >= 0) { comment = line.Substring(hash); line = line.Substring(0, hash); }

        string kw = Theme.Hex(Theme.Accent);
        string reg = Theme.Hex(Color.Lerp(Theme.Text, Theme.Accent, 0.45f));
        string num = Theme.Hex(Color.Lerp(Theme.Text, Theme.Warn, 0.55f));
        string lbl = Theme.Hex(Theme.Warn);
        string dim = Theme.Hex(Theme.Dim);

        var sb = new StringBuilder();
        bool first = true;
        foreach (Match m in Token.Matches(line))
        {
            var tok = m.Value;
            var esc = Ui.Escape(tok);
            if (char.IsWhiteSpace(tok[0])) { sb.Append(tok); continue; }
            if (first)
            {
                first = false;
                sb.Append(tok.EndsWith(":") ? $"<color={lbl}>{esc}</color>" : $"<color={kw}>{esc}</color>");
                continue;
            }
            if (Register.IsMatch(tok) || DeviceRef.IsMatch(tok)) sb.Append($"<color={reg}>{esc}</color>");
            else if (Number.IsMatch(tok) || tok.StartsWith("HASH(") || tok.StartsWith("STR(")) sb.Append($"<color={num}>{esc}</color>");
            else sb.Append(esc);
        }
        if (comment != null)
        {
            if (line.Trim().Length > 0 && comment.StartsWith("#!"))
                // An alert tag after an instruction is never reached as its own line: the chip runs the instruction.
                sb.Append($"<color={Theme.Hex(Theme.Danger)}>{Ui.Escape(comment)}  ← own line needed</color>");
            else if (line.Trim().Length == 0 && IcTag.Parse(comment, 0) != null)
                sb.Append($"<color={Theme.Hex(Theme.Warn)}>{Ui.Escape(comment)}</color>");
            else sb.Append($"<color={dim}>{Ui.Escape(comment)}</color>");
        }
        return sb.ToString();
    }

    private static int IndexOfComment(string line)
    {
        bool quote = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quote = !quote;
            else if (line[i] == '#' && !quote) return i;
        }
        return -1;
    }

    private void CopyAll()
    {
        if (_current?.Source == null) return;
        try { GUIUtility.systemCopyBuffer = _current.Source; _copiedUntil = Time.unscaledTime + 1.5f; }
        catch (Exception e) { Log.Warn("Copy failed: " + e.Message); }
    }
}

/// <summary>
/// The running line of a chip only exists on the host (chips run there). A joining player's panel names the
/// chips it shows; the host sends their line and pause state a few times a second.
/// </summary>
internal static class IcWatch
{
    private sealed class Watcher { public HashSet<long> Ids = new HashSet<long>(); public float LastAsked; }

    private static readonly Dictionary<long, Watcher> Watchers = new Dictionary<long, Watcher>();
    private static readonly Dictionary<long, (int line, bool paused, float at)> Lines = new Dictionary<long, (int, bool, float)>();
    private static string _sentKey;
    private static float _nextAsk, _nextPush;

    // ---------- joining player ----------

    public static void ClientTick(IEnumerable<long> ids)
    {
        if (!SuitAiNet.IsClient || !SuitAiNet.ClientEncrypted) return;
        var list = ids.Distinct().OrderBy(x => x).ToList();
        var key = string.Join(",", list);
        float now = Time.unscaledTime;
        if (key == _sentKey && now < _nextAsk) return;
        _sentKey = key;
        _nextAsk = now + 4f; // re-sent while watching, so the host can forget players who stopped
        SuitAiNet.SendToHost(new JObject { ["op"] = "ic-watch", ["ids"] = new JArray(list.Select(x => x.ToString())) });
    }

    public static void ApplyFromHost(JObject o)
    {
        float now = Time.unscaledTime;
        foreach (var t in o["l"] as JArray ?? new JArray())
        {
            if (!(t is JArray a) || a.Count < 3) continue;
            if (!long.TryParse((string)a[0], out var id)) continue;
            Lines[id] = ((int)a[1], (bool)a[2], now);
        }
    }

    public static (int line, bool paused)? Remote(long id) =>
        Lines.TryGetValue(id, out var v) && Time.unscaledTime - v.at < 3f ? (v.line, v.paused) : ((int, bool)?)null;

    // ---------- host ----------

    public static void HostAsk(long connection, JObject o)
    {
        if (!Watchers.TryGetValue(connection, out var w)) Watchers[connection] = w = new Watcher();
        w.Ids.Clear();
        foreach (var t in o["ids"] as JArray ?? new JArray())
            if (long.TryParse((string)t, out var id) && w.Ids.Count < 8) w.Ids.Add(id);
        w.LastAsked = Time.unscaledTime;
    }

    public static void HostTick(Func<long, bool> connected)
    {
        float now = Time.unscaledTime;
        if (now < _nextPush) return;
        _nextPush = now + 0.25f;
        foreach (var kv in Watchers.ToList())
        {
            if (!connected(kv.Key) || now - kv.Value.LastAsked > 10f) { Watchers.Remove(kv.Key); continue; }
            if (kv.Value.Ids.Count == 0) continue;
            var l = new JArray();
            foreach (var id in kv.Value.Ids)
            {
                var holder = Referencable.Find<Thing>(id);
                var chip = holder != null ? DeviceIcApi.ChipOf(holder) : null;
                if (chip == null) continue;
                l.Add(new JArray(id.ToString(), (int)chip.LineNumber, SuitApi.PausedChips.Contains(id)));
            }
            if (l.Count > 0) SuitAiNet.SendToClient(kv.Key, new JObject { ["op"] = "ic-lines", ["l"] = l });
        }
    }
}
