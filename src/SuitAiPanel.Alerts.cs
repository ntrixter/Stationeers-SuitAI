using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TMPro;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// The ALERTS tab, its header chip, alert toasts, sounds, voice and repeats, the ASK reference above the input,
/// and the per-player alert settings and the host's PROMPTS settings.
/// Alert text, chip names and line text come from other players: everything shown is escaped (Ui.Escape).
/// </summary>
public sealed partial class SuitAiPanel
{
    private delegate RectTransform RowFn(string label, string note);
    private delegate void ToggleFn(string label, bool on, Action<bool> set, string note = null);
    private delegate void DropFn(string label, float value, float[] steps, Func<float, string> show, Action<float> set);
    private delegate void DropButtonFn(string label, string value, float width, Action<RectTransform> fill);
    private delegate void NoteFn(string text);

    private static readonly Queue<(Alert alert, bool silent)> Delivered = new Queue<(Alert, bool)>();

    static SuitAiPanel()
    {
        AlertBus.Delivered += (a, silent) =>
        {
            if (Delivered.Count < 200) Delivered.Enqueue((a, silent));
        };
    }

    // An alert whose notice stays or whose sound repeats until it is seen, cleared, muted or resolved.
    private sealed class Repeat
    {
        public Alert Alert;
        public float Next, Every;  // Every 0 = no repeating sound
        public bool Toast;         // it has a notice that stays
        public bool Paused;        // a stopped chip that runs again; it may stop again
    }
    private readonly Dictionary<string, Repeat> _repeats = new Dictionary<string, Repeat>();

    private Alert _askAlert;
    private RectTransform _askBar;
    private TextMeshProUGUI _askLabel;
    private string _alertFilter = "uncleared";
    private int _alertListVersion = -1, _alertPrefsVersion = -1;
    private float _alertListAt;
    private string _alertShape = "";
    private readonly List<(Alert alert, TextMeshProUGUI meta)> _alertCards = new List<(Alert, TextMeshProUGUI)>();
    private bool _mayPrompts;
    private int _promptsVersion = -1;
    private float _promptsAt;

    /// <summary>The PROMPTS settings: the host's own player, or a joined player in host mode on the host's allow list.</summary>
    private bool MayPrompts => !SuitAiNet.IsClient || _remote?.MayManagePrompts == true;

    private static string TypeLabel(AlertType t)
    {
        switch (t)
        {
            case AlertType.Alarm: return "Alarm (#!A)";
            case AlertType.Info: return "Info (#!I)";
            case AlertType.Storm: return "Storm";
            case AlertType.Ai: return "AI result (#!P)";
            case AlertType.Stopped: return "Chip stopped";
        }
        return t.ToString();
    }

    // ---------- toasts, sound, voice, repeats ----------

    private void UpdateAlertToasts()
    {
        float now = Time.unscaledTime;
        int shown = 0;
        bool alarm = false, sound = false, sticky = false;
        // Seen = the panel is open and has focus. Pinned in the background counts as closed.
        bool seen = HasFocus;
        while (Delivered.Count > 0)
        {
            var (a, silent) = Delivered.Dequeue();
            if (silent || AlertBus.ClearedForMe(a) || AlertPrefs.IsMuted(a)) continue;
            var p = AlertPrefs.For(a.Type);
            // Held for a player who was away, and over by now: told once, quietly.
            bool urgent = a.IsAlarm && a.Resolved == null;
            bool stays = p.Toast && urgent, repeats = p.Sound && !AlertPrefs.Quiet && p.Repeat > 0 && a.Resolved == null;
            if (a.Type == AlertType.Stopped && a.Chip != 0) DropOlderStops(a);
            if (p.Toast)
            {
                shown++;
                sticky |= stays;
                if (!seen) ShowAlertToast(a, stays);
            }
            if (p.Sound && !AlertPrefs.Quiet)
            {
                sound = true;
                alarm |= urgent;
            }
            if (!seen && (stays || repeats))
            {
                float every = repeats ? Mathf.Max(5f, p.Repeat) : 0f;
                _repeats[a.Id] = new Repeat { Alert = a, Every = every, Next = now + every, Toast = stays };
            }
            if (p.Voice && !AlertPrefs.Quiet) SpeakAlert(Alert.OneLine(ShownText(a), 160));
        }
        // Several at once (late delivery): one summary notice instead of a stack.
        if (shown > 2 && !seen)
        {
            _toasts.RemoveWhere(k => k.StartsWith("alert:"));
            _toasts.Show("alert:many", $"{shown} alerts  ·  <color={Theme.Hex(Theme.Dim)}>open ALERTS</color>", sticky ? Theme.Danger : Theme.Warn, sticky ? 0f : SuitAiConfig.ToastSeconds.Value);
        }
        if (sound) AlertSound.Play(alarm ? AlertSound.Kind.Alarm : AlertSound.Kind.Attention);

        if (_repeats.Count == 0) return;
        List<string> done = null;
        bool ended = false;
        foreach (var r in _repeats.Values)
        {
            if (AlertBus.ClearedForMe(r.Alert) || AlertPrefs.IsMuted(r.Alert) || !AlertBus.All.Contains(r.Alert)) { (done ??= new List<string>()).Add(r.Alert.Id); continue; }
            if (r.Alert.Resolved != null)
            {
                if (r.Paused) continue;
                r.Paused = ended = true;
                _toasts.Remove("alert:" + r.Alert.Id);
                continue;
            }
            if (r.Paused) // stopped again
            {
                r.Paused = false;
                r.Next = now + r.Every;
                if (r.Toast) ShowAlertToast(r.Alert, true);
            }
            if (r.Every <= 0f || now < r.Next || AlertPrefs.Quiet) continue;
            r.Next = now + r.Every;
            AlertSound.Play(r.Alert.IsAlarm ? AlertSound.Kind.Alarm : AlertSound.Kind.Attention);
        }
        if (done != null)
            foreach (var id in done)
            {
                ended = true;
                _repeats.Remove(id);
                _toasts.Remove("alert:" + id);
            }
        if (ended && _repeats.Values.All(r => r.Paused)) _toasts.Remove("alert:many");
    }

    // The same chip stopped for another reason: the new alert takes over from the old one.
    private void DropOlderStops(Alert a)
    {
        foreach (var id in _repeats.Values.Where(r => r.Alert.Type == AlertType.Stopped && r.Alert.Chip == a.Chip && r.Alert != a).Select(r => r.Alert.Id).ToList())
        {
            _repeats.Remove(id);
            _toasts.Remove("alert:" + id);
        }
    }

    private void ShowAlertToast(Alert a, bool stays) =>
        _toasts.Show("alert:" + a.Id, ToastText(a), a.IsAlarm ? Theme.Danger : Theme.Warn, stays ? 0f : SuitAiConfig.ToastSeconds.Value);

    private string ToastText(Alert a)
    {
        var key = SuitAiConfig.Hotkey.Value.ToString();
        var count = a.Count > 1 ? $" ×{a.Count}" : "";
        var over = a.Resolved != null ? " (resolved)" : "";
        return $"{Ui.Escape(Alert.OneLine(ShownText(a), 140))}{count}{over}  ·  <color={Theme.Hex(Theme.Dim)}>{key}</color>";
    }

    /// <summary>The alert's text for this player: whoever can turn IC prompts on is told so.</summary>
    private string ShownText(Alert a)
    {
        if (a.Source != "prompt-off" || !MayPrompts) return a.Text;
        var name = string.IsNullOrEmpty(a.ChipName) ? "A chip" : a.ChipName;
        return $"{name} triggered an AI prompt, but AI prompts are turned off. You can turn them on in settings > PROMPTS.";
    }

    /// <summary>The panel opened or got focus: alerts are seen, so their notices and repeats stop.</summary>
    private void AlertsSeen()
    {
        _repeats.Clear();
        _toasts.RemoveWhere(k => k.StartsWith("alert:"));
    }

    private void RefreshAlertsChip()
    {
        if (_alertsBtn == null) return;
        int n = AlertBus.UnclearedCount(out int alarms);
        var text = n > 0 ? $"ALERTS <color={Theme.Hex(Theme.Dim)}>{n}</color>" : "ALERTS";
        if (_alertsBtn.Label.text != text) { _alertsBtn.SetText(text); _alertsBtn.FitWidth(10 * _k); }
        _alertsBtn.SetTone(_popup == Popup.Alerts ? Ui.Tone.Selected : alarms > 0 ? Ui.Tone.Danger : n > 0 ? Ui.Tone.Warn : Ui.Tone.Normal);

        bool ask = _askAlert != null && ChatShown;
        if (_askBar && _askBar.gameObject.activeSelf != ask) _askBar.gameObject.SetActive(ask);
    }

    /// <summary>
    /// Something changed: counts, times and the like are updated in place. True = the entries or their buttons differ,
    /// so the list has to be built again: at most every 2 s, never under an open menu.
    /// </summary>
    private bool AlertListStale()
    {
        float now = Time.unscaledTime, since = now - _alertListAt;
        if (now < _alertCheckAt || _menu != null) return false;
        _alertCheckAt = now + 0.5f;
        AlertPrefs.PurgeMutes();
        if (AlertBus.Version == _alertListVersion && AlertPrefs.Version == _alertPrefsVersion && MayPrompts == _alertListPrompts) return false;
        if (AlertShape(AlertItems()) != _alertShape) return since > 2f;
        _alertListVersion = AlertBus.Version;
        _alertPrefsVersion = AlertPrefs.Version;
        _alertListAt = Time.unscaledTime;
        foreach (var (a, meta) in _alertCards)
        {
            var text = MetaText(a);
            if (meta && meta.text != text) meta.text = text;
        }
        return false;
    }

    private bool _alertListPrompts;
    private float _alertCheckAt;

    private List<Alert> AlertItems() => AlertBus.Mine
        .Where(a => _alertFilter == "all" || (_alertFilter == "alarm" && a.IsAlarm) || (_alertFilter == "info" && !a.IsAlarm)
                    || (_alertFilter == "uncleared" && !AlertBus.ClearedForMe(a)))
        .OrderByDescending(a => a.Last).Take(100).ToList();

    // Everything that decides which entries and buttons there are. The order is left out: a repeat only moves an entry
    // when the list is built again for another reason.
    private string AlertShape(List<Alert> items)
    {
        var sb = new System.Text.StringBuilder(_alertFilter).Append(MayPrompts ? '+' : '-');
        foreach (var a in items.OrderBy(a => a.Id, StringComparer.Ordinal))
            sb.Append('|').Append(a.Id).Append(AlertBus.ClearedForMe(a) ? 'c' : '.').Append(a.ClearedAll ? 'a' : '.').Append(MuteLabel(a));
        return sb.ToString();
    }

    private static string ClockText(DateTime utc)
    {
        var t = utc.ToLocalTime();
        return t.ToString(t.Date == DateTime.Now.Date ? "HH:mm" : "MMM d HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>"MUTED until HH:mm", "MUTED" (until unmuted), or null.</summary>
    private static string MuteLabel(Alert a)
    {
        var mutes = AlertPrefs.MutesOf(a);
        if (mutes.Count == 0) return null;
        return mutes.Any(m => m.Until == DateTime.MinValue) ? "MUTED" : "MUTED until " + ClockText(mutes.Max(m => m.Until));
    }

    private static string MetaText(Alert a)
    {
        var last = a.Last.ToLocalTime();
        var when = last.ToString(last.Date == DateTime.Now.Date ? "HH:mm:ss" : "MMM d HH:mm", CultureInfo.InvariantCulture);
        var meta = $"{when}  ·  day {a.Day}  ·  {(a.IsAlarm ? "ALARM" : "INFO")}  ·  {Ui.Escape(SourceLabel(a))}";
        if (!string.IsNullOrEmpty(a.ChipName)) meta += $"  ·  {Ui.Escape(a.ChipName)}" + (a.Line >= 0 ? $" line {a.Line}" : "");
        if (a.Count > 1) meta += $"  ·  ×{a.Count}";
        if (a.Resolved != null) meta += $"  ·  <color={Theme.Hex(Theme.Accent)}>resolved {ClockText(a.Resolved.Value)}</color>";
        if (a.ClearedAll) meta += $"  ·  cleared by {Ui.Escape(string.IsNullOrEmpty(a.ClearedBy) ? "someone" : a.ClearedBy)}";
        else if (AlertBus.ClearedForMe(a)) meta += "  ·  cleared";
        return $"<color={Theme.Hex(Theme.Dim)}>{meta}</color>";
    }

    // ---------- ASK ----------

    private void BuildAsk(float k)
    {
        _askBar = Ui.Rect("Ask", _window);
        Ui.LeftBar(_askBar, Theme.WithAlpha(Color.Lerp(Theme.Current.Bg, Theme.Accent, 0.12f), 1f), Theme.Accent);
        Ui.Row(_askBar, 8 * k, new RectOffset((int)(14 * k), (int)(10 * k), (int)(4 * k), (int)(4 * k)), TextAnchor.MiddleLeft, false);
        Ui.Layout(_askBar, minH: ChipH + 8 * k, prefH: ChipH + 8 * k, flexH: 0);
        _askLabel = Ui.Text(_askBar, "", GameStyle.SmallSize, Theme.Text, TextAlignmentOptions.MidlineLeft, false, "AskLabel");
        _askLabel.overflowMode = TextOverflowModes.Ellipsis;
        Ui.Layout(_askLabel, flexW: 1);
        var x = Chip(_askBar, "REMOVE", () => { _askAlert = null; FocusInput(); }, Ui.Tone.Ghost, "AskRemove");
        x.FitWidth(10 * k);
        _askBar.gameObject.SetActive(false);
    }

    private void Ask(Alert a)
    {
        _askAlert = a;
        if (_askLabel) _askLabel.text = $"<color={Theme.Hex(Theme.Dim)}>ASKING ABOUT</color>  {Ui.Escape(Alert.OneLine(ShownText(a), 160))}";
        SetPopup(Popup.None);
        SetSettings(false);
        FocusInput();
    }

    /// <summary>Sends the message, with the alert ASK attached: the chat shows one line about it, the AI gets all of it.</summary>
    private void SendWithAsk(string text)
    {
        var a = _askAlert;
        if (a == null || text.TrimStart().StartsWith("/")) { _ai.Send(text); return; } // a command is not a question
        _askAlert = null;
        var shown = ShownText(a);
        _ai.Send(string.IsNullOrWhiteSpace(text) ? "What does this alert mean, and what should I do?" : text,
            AlertBus.AboutLine(a, shown), AlertBus.AskText(a, shown));
    }

    // ---------- the ALERTS list ----------

    private void BuildAlertList(float k)
    {
        _alertListVersion = AlertBus.Version;
        _alertPrefsVersion = AlertPrefs.Version;
        _alertListAt = Time.unscaledTime;
        _alertListPrompts = MayPrompts;
        _alertCards.Clear();
        string dim = Theme.Hex(Theme.Dim);

        var top = Ui.Rect("Filters", _listContent);
        Ui.Row(top, 6 * k, new RectOffset(), TextAnchor.MiddleLeft, false);
        Ui.Layout(top, minH: ChipH + 4 * k, prefH: ChipH + 4 * k);
        var title = Ui.Text(top, "ALERTS", GameStyle.SmallSize * 0.8f, Theme.Accent, TextAlignmentOptions.MidlineLeft, false, "Heading");
        title.characterSpacing = 8f;
        Ui.Layout(title, flexW: 1);
        foreach (var f in new[] { "uncleared", "all", "alarm", "info" })
        {
            var pick = f;
            var b = Chip(top, f.ToUpperInvariant(), () => { _alertFilter = pick; _listDirty = true; }, _alertFilter == f ? Ui.Tone.Selected : Ui.Tone.Ghost, "Filter");
            b.FitWidth(8 * k);
        }
        var clearAll = Chip(top, "CLEAR ALL", () =>
        {
            foreach (var a in AlertBus.Mine.Where(x => !AlertBus.ClearedForMe(x)).ToList()) AlertBus.ClearMine(a);
            _listDirty = true;
        }, Ui.Tone.Normal, "ClearAll");
        clearAll.FitWidth(8 * k);

        var items = AlertItems();
        _alertShape = AlertShape(items);

        if (items.Count == 0)
        {
            Ui.Text(_listContent, _alertFilter == "uncleared" ? "No uncleared alerts." : "No alerts yet. IC code raises them with #!I (info) and #!A (alarm) lines.",
                GameStyle.SmallSize, Theme.Dim, TextAlignmentOptions.Center);
            return;
        }

        foreach (var a in items)
        {
            var alert = a;
            bool cleared = AlertBus.ClearedForMe(a);
            var tone = a.IsAlarm ? Theme.Danger : a.Type == AlertType.Storm ? Theme.Warn : a.Type == AlertType.Ai ? Theme.Accent : Theme.Warn;
            var card = Ui.Rect("Alert", _listContent);
            Ui.LeftBar(card, Theme.WithAlpha(Color.Lerp(Theme.Current.Bg, tone, cleared ? 0.04f : 0.12f), 1f), cleared ? Theme.Faint : tone);
            Ui.Column(card, 4 * k, new RectOffset((int)(14 * k), (int)(10 * k), (int)(6 * k), (int)(6 * k)));

            _alertCards.Add((a, Ui.Text(card, MetaText(a), GameStyle.SmallSize * 0.8f, Theme.Dim, TextAlignmentOptions.TopLeft, true, "Meta")));
            Ui.Text(card, Ui.Escape(ShownText(a)), GameStyle.SmallSize, cleared ? Theme.Dim : Theme.Text, TextAlignmentOptions.TopLeft, true, "Text");
            if (!string.IsNullOrEmpty(a.LineText) && a.LineText != a.Text)
                Ui.Text(card, $"<color={dim}>{Ui.Escape(a.LineText)}</color>", GameStyle.SmallSize * 0.8f, Theme.Dim, TextAlignmentOptions.TopLeft, true, "Line");

            var row = Ui.Rect("Buttons", card);
            Ui.Row(row, 6 * k, new RectOffset(), TextAnchor.MiddleLeft, false);
            Ui.Layout(row, minH: ChipH, prefH: ChipH);
            if (!cleared) Small(row, "CLEAR", () => { AlertBus.ClearMine(alert); _listDirty = true; }, Ui.Tone.Normal);
            if (!a.ClearedAll && a.Source != "storm") Small(row, "CLEAR FOR ALL", () => { AlertBus.ClearForAll(alert); _listDirty = true; }, Ui.Tone.Normal);
            Small(row, "ASK", () => Ask(alert), Ui.Tone.Accent);
            if (a.Chip != 0) Small(row, "IC", () => { _icView.OpenRef(alert.Chip); SetPopup(Popup.None); SetIc(true); }, Ui.Tone.Normal);
            if (a.Chip != 0)
            {
                Ui.Btn mute = null;
                var muted = MuteLabel(a);
                mute = Small(row, (muted ?? "MUTE") + "  " + Down, () => OpenMenu(mute, 260 * k, menu =>
                {
                    foreach (var m in AlertPrefs.MutesOf(alert))
                    {
                        var drop = m;
                        MenuItem(menu, m.Line < 0 ? "UNMUTE this chip" : "UNMUTE this line", false, true, () => { AlertPrefs.RemoveMute(drop); _listDirty = true; });
                    }
                    if (alert.Line >= 0) MenuItem(menu, "Mute this line", false, true, () => { AlertPrefs.AddMute(alert, true, 0); _listDirty = true; });
                    MenuItem(menu, "Mute this chip", false, true, () => { AlertPrefs.AddMute(alert, false, 0); _listDirty = true; });
                    MenuItem(menu, "Mute this chip for 1 h", false, true, () => { AlertPrefs.AddMute(alert, false, 1); _listDirty = true; });
                }), muted != null ? Ui.Tone.Warn : Ui.Tone.Ghost);
            }
            if (a.Source == "prompt-off" && MayPrompts)
                Small(row, "SETTINGS", () => { _section = "PROMPTS"; SetPopup(Popup.None); SetSettings(true); }, Ui.Tone.Normal);
        }

        Ui.Btn Small(Transform parent, string label, Action click, Ui.Tone t)
        {
            var b = Chip(parent, label, click, t, "Btn");
            b.FitWidth(8 * k);
            return b;
        }
    }

    private static string SourceLabel(Alert a)
    {
        switch (a.Source)
        {
            case "ic": return "IC";
            case "prompt": return "AI PROMPT";
            case "prompt-off": return "AI PROMPT (OFF)";
            case "stopped": return "CHIP STOPPED";
            case "storm": return "STORM";
            default: return (a.Source ?? "").ToUpperInvariant();
        }
    }

    // ---------- storm notices in the history ----------

    private static void StormToHistory(StormCheck.Kind kind, string text)
    {
        string sev = kind == StormCheck.Kind.InStorm ? "alarm" : "info";
        AlertBus.RaiseLocal(sev, AlertType.Storm, "storm", text, "storm:" + kind, 600);
    }

    private static bool StormToast => AlertPrefs.For(AlertType.Storm).Toast;
    private static bool StormSound => AlertPrefs.For(AlertType.Storm).Sound && !AlertPrefs.Quiet;
    private static bool StormVoice => AlertPrefs.For(AlertType.Storm).Voice && !AlertPrefs.Quiet;

    // ---------- settings ----------

    private static readonly float[] RepeatSteps = { 0f, 10f, 30f, 60f, 300f };
    private static string RepeatText(float v) => v <= 0 ? "Once" : v < 60 ? $"Every {v:0} s" : $"Every {v / 60f:0.#} min";

    private void AlertTypeSettings(RowFn row, DropFn drop, float k)
    {
        foreach (AlertType t in Enum.GetValues(typeof(AlertType)))
        {
            var type = t;
            var p = AlertPrefs.For(type);
            var r = row(TypeLabel(type), null);
            Flag(r, "TOAST", p.Toast, v => p.Toast = v);
            Flag(r, "SOUND", p.Sound, v => p.Sound = v);
            Flag(r, "VOICE", p.Voice, v => p.Voice = v);
            Ui.Btn b = null;
            b = Chip(r, RepeatText(p.Repeat).ToUpperInvariant() + "  " + Down, () => OpenMenu(b, 180 * k, menu =>
            {
                foreach (var step in RepeatSteps)
                {
                    var pick = step;
                    MenuItem(menu, RepeatText(pick), Mathf.Abs(pick - p.Repeat) < 0.01f, true, () => { p.Repeat = pick; AlertPrefs.Changed(); _settingsDirty = true; });
                }
            }), Ui.Tone.Normal, "Repeat");
            b.FitWidth(8 * k, 90 * k);
            Chip(r, "TEST", () => TestAlert(type), Ui.Tone.Normal, "Test").FitWidth(8 * k, 52 * k);
        }

        var quiet = row("Quiet mode", AlertPrefs.Quiet
            ? "No alert sound or voice until " + AlertPrefs.QuietUntil.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) + ". Notices and the history still work."
            : "No alert sound or voice for a while. Notices and the history still work.");
        if (AlertPrefs.Quiet) Chip(quiet, "END", () => { AlertPrefs.SetQuiet(0); _settingsDirty = true; }, Ui.Tone.Warn, "Quiet").FitWidth(10 * k, 58 * k);
        else
        {
            Chip(quiet, "1 H", () => { AlertPrefs.SetQuiet(60); _settingsDirty = true; }, Ui.Tone.Normal, "Quiet").FitWidth(10 * k, 58 * k);
            Chip(quiet, "8 H", () => { AlertPrefs.SetQuiet(480); _settingsDirty = true; }, Ui.Tone.Normal, "Quiet").FitWidth(10 * k, 58 * k);
        }

        var mutes = AlertPrefs.Mutes.ToList();
        if (mutes.Count == 0) row("Muted chips and lines", "None. Mute one from its entry in ALERTS. Muting stops notices, sound and voice; the history still gets it.");
        foreach (var m in mutes)
        {
            var mute = m;
            var until = m.Until == DateTime.MinValue ? "until unmuted" : "until " + m.Until.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            var r = row("Muted: " + Ui.Escape(m.Label ?? m.Chip.ToString(CultureInfo.InvariantCulture)), until);
            Chip(r, "UNMUTE", () => { AlertPrefs.RemoveMute(mute); _settingsDirty = true; }, Ui.Tone.Normal, "Unmute").FitWidth(10 * k, 58 * k);
        }

        void Flag(RectTransform r, string label, bool on, Action<bool> set)
        {
            var b = Chip(r, label, () => { set(!on); AlertPrefs.Changed(); _settingsDirty = true; }, on ? Ui.Tone.Accent : Ui.Tone.Ghost, label);
            b.FitWidth(8 * k, 58 * k);
        }
    }

    /// <summary>TEST: the type's own sound at the volume set now, and a sample notice if the type shows one.</summary>
    private void TestAlert(AlertType type)
    {
        bool alarm = type == AlertType.Alarm || type == AlertType.Stopped;
        AlertSound.Play(alarm ? AlertSound.Kind.Alarm : AlertSound.Kind.Attention, true);
        if (AlertPrefs.For(type).Toast)
            _toasts.Show("test:" + type, "Test  ·  " + TypeLabel(type), alarm ? Theme.Danger : Theme.Warn, SuitAiConfig.ToastSeconds.Value);
    }

    /// <summary>Keeps the PROMPTS section in step with the host, and hides it when this player may not see it.</summary>
    private void UpdatePrompts()
    {
        bool may = MayPrompts, remote = SuitAiNet.IsClient;
        if (may != _mayPrompts)
        {
            _mayPrompts = may;
            if (!may && _section == "PROMPTS") _section = "PANEL";
            if (_settingsOpen) _settingsDirty = true;
        }
        bool showing = _open && _settingsOpen && _section == "PROMPTS";
        if (remote) PromptAdmin.ClientTick(showing && may);
        // Never under an open menu or a click.
        if (!showing || _promptsVersion == PromptAdmin.Version || _menu != null || MouseBusy || Time.unscaledTime - _promptsAt < 1f) return;
        _settingsDirty = true;
    }

    private void PromptSettings(RowFn row, ToggleFn toggle, DropFn drop, DropButtonFn dropButton, NoteFn note, float k)
    {
        _promptsVersion = PromptAdmin.Version;
        _promptsAt = Time.unscaledTime;
        bool remote = SuitAiNet.IsClient;
        var st = PromptAdmin.Remote;
        if (remote && st == null) { note("Asking the host for its prompt settings..."); return; }
        if (remote)
        {
            note("#!P lines in IC code ask the host's Claude a short question when a chip reaches them, and raise one alert with the answer. " +
                 "The runs use the host's Claude and limits. They can only read the game: never change it. You are in host mode, so you can change these settings on the host.");
            if (PromptAdmin.Refused != null) note($"<color={Theme.Hex(Theme.Warn)}>The host refused the change: {Ui.Escape(PromptAdmin.Refused)}</color>");
            if (!st.Enabled) note($"<color={Theme.Hex(Theme.Warn)}>Prompt runs are switched off in the host's settings (Prompts / Enabled), so nothing runs until the host turns them on.</color>");
            if (!st.ClaudeFound) note($"<color={Theme.Hex(Theme.Warn)}>Claude Code was not found on the host's PC, so a prompt run would fail.</color>");
        }
        else note("#!P lines in IC code ask your Claude a short question when a chip reaches them, and raise one alert with the answer. " +
             "Any player can write IC code, so these runs use your Claude and your limits. They can only read the game: never change it. " +
             "Players in host mode (PLAYERS) can change the first settings here too.");
        toggle("Allow IC prompts", remote ? st.Allow : SuitAiConfig.AllowIcPrompts.Value, v =>
            {
                if (remote) PromptAdmin.Ask("allow", v);
                else SuitAiConfig.AllowIcPrompts.Value = v;
            }, "Off: a reached #!P line only raises an info alert that prompts are off.");
        if (!remote)
            toggle("Prompt runs", SuitAiConfig.PromptsEnabled.Value, v => SuitAiConfig.PromptsEnabled.Value = v,
                "Master switch. Off stops all runs, even with IC prompts allowed.");
        var model = remote ? st.Model : string.IsNullOrWhiteSpace(SuitAiConfig.PromptModel.Value) ? "" : SuitAiConfig.PromptModel.Value.Trim().ToLowerInvariant();
        dropButton("Model", model == "" ? "Cheapest (haiku)" : Ui.Escape(model), 220 * k, menu =>
        {
            MenuItem(menu, "Cheapest (haiku)", model == "", true, () => SetModel(""));
            foreach (var m in IcTag.PromptModels.Where(m => m != "haiku"))
            {
                var pick = m;
                MenuItem(menu, pick, model == pick, true, () => SetModel(pick));
            }
        });
        drop("Runs per hour, most", remote ? st.MaxPerHour : SuitAiConfig.PromptMaxPerHour.Value, new[] { 5f, 10f, 20f, 40f, 100f }, v => $"{v:0}", v =>
        {
            if (remote) PromptAdmin.Ask("max", Mathf.RoundToInt(v));
            else SuitAiConfig.PromptMaxPerHour.Value = Mathf.RoundToInt(v);
        });
        drop("Shortest line cooldown", remote ? st.MinEvery : SuitAiConfig.PromptMinEvery.Value, new[] { 30f, 60f, 120f, 300f, 600f }, v => v < 120 ? $"{v:0} s" : $"{v / 60f:0.#} min", v =>
        {
            if (remote) PromptAdmin.Ask("min", Mathf.RoundToInt(v));
            else SuitAiConfig.PromptMinEvery.Value = Mathf.RoundToInt(v);
        });
        if (!remote)
        {
            drop("Time limit per run", SuitAiConfig.PromptTimeoutSeconds.Value, new[] { 60f, 120f, 180f, 300f }, v => $"{v:0} s", v => SuitAiConfig.PromptTimeoutSeconds.Value = Mathf.RoundToInt(v));
            note("Prompt rules: ic-prompt-rules.md in BepInEx\\config\\SuitAI. Every run gets it. Ask Suit AI to change it (you, or a player in host mode using HOST PC). " +
                 "Long prompts for #!P @name lines: BepInEx\\config\\SuitAI\\ic-prompts\\saved\\<save>.txt, one \"@name\" line before each prompt.");
        }

        var lines = remote ? st.Lines : PromptAdmin.HostLines.ToList();
        bool running = remote ? st.Running : IcPrompts.Running;
        int queued = remote ? st.Queued : IcPrompts.Queued;
        row("PROMPTS", lines.Count == 0 ? "No #!P line has run yet." : (running ? "A run is going now." : "Idle.") + (queued > 0 ? $" {queued} waiting." : ""));
        foreach (var s in lines)
        {
            var cost = s.Cost > 0 ? $"  ·  ${s.Cost.ToString("0.000", CultureInfo.InvariantCulture)}" : "";
            row(Ui.Escape($"{s.Chip}, line {s.Number}"),
                Ui.Escape($"{s.Runs} runs, {s.Raised} alerts, {s.Skipped} skipped  ·  {Tokens(s.Tokens)} tokens{cost}  ·  last: {s.Result}  ·  {s.Text}"));
        }

        void SetModel(string pick)
        {
            if (remote) PromptAdmin.Ask("model", pick);
            else SuitAiConfig.PromptModel.Value = pick;
            _settingsDirty = true;
        }
    }
}
