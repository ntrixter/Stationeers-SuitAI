using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Assets.Scripts;
using Assets.Scripts.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// The Suit AI window. Built with the game's own UI system and Stationpedia styling.
/// Registers as an IModal while open so the game keeps the cursor free, like the Stationpedia.
/// </summary>
public sealed class SuitAiPanel : MonoBehaviour, IModal
{
    private const string InputStateKey = "SuitAI";

    public static SuitAiPanel Instance { get; private set; }
    public bool UnlockCursor => _open;

    private ISuitAi _ai;
    private SuitAiController _local;
    private RemoteSuitAi _remote;
    private bool _open, _built, _unseenReply, _wasBusy, _sendRequested, _forceScroll, _dirty, _listDirty;
    private float _anim;

    private enum Popup { None, Sessions, Models, Effort, Players }
    private Popup _popup;
    private SessionInfo _renaming, _confirmDelete;
    private ulong _confirmForget;

    // UI
    private GameObject _canvasGo;
    private RectTransform _window;
    private CanvasGroup _group;
    private TextMeshProUGUI _status;
    private sealed class Meter
    {
        public RectTransform Bar;
        public Image Fill;
        public TextMeshProUGUI Percent; // inside the bar
        public TextMeshProUGUI Detail;  // beside it: reset time or token count
    }
    private Meter _five, _seven, _context;
    private Ui.Btn _sessionBtn, _newBtn, _modelBtn, _effortBtn, _askBtn, _autoBtn, _sendBtn, _stepsBtn, _modeBtn, _playersBtn, _suitEditBtn, _suitShareBtn;
    private int _playersVersion = -1;
    private ScrollRect _chatScroll, _listScroll;
    private RectTransform _chatContent, _listContent;
    private TextMeshProUGUI _emptyHint;
    private TMP_InputField _input;
    private RectTransform _hud;
    private TextMeshProUGUI _hudText;
    private RectTransform _accessBar;
    private int _accessVersion = -1;
    private Vector2? _savedPos, _savedSize;
    private float _k = 1f; // spacing scale relative to the game font size

    private sealed class EntryView
    {
        public GameObject Root;
        public TextMeshProUGUI Text;
        public GameObject Buttons;
        public int Version = -1;
    }
    private readonly Dictionary<ChatEntry, EntryView> _views = new Dictionary<ChatEntry, EntryView>();
    private SessionInfo _viewSession;

    // ---------- lifecycle ----------

    private void Awake()
    {
        Instance = this;
        _local = new SuitAiController();
        _local.ContentChanged += MarkDirty;
        _ai = _local;
    }

    private void MarkDirty() => _dirty = true;

    private void OnDestroy()
    {
        DisposeAll();
        if (Instance == this) Instance = null;
    }

    private void OnApplicationQuit() => DisposeAll();

    private void DisposeAll()
    {
        _local?.Dispose();
        _remote?.Dispose();
        SuitAiHost.Shutdown();
    }

    /// <summary>As a client of someone else's game, the panel talks to the host's Suit AI; otherwise to the local one.</summary>
    private void PickBackend()
    {
        bool client = false;
        // Wait until this player's character exists, so nothing is sent while joining.
        try { client = SuitAiNet.IsClient && InGame() && Assets.Scripts.Objects.Entities.Human.LocalHuman != null; }
        catch { }

        if (client && _remote == null)
        {
            _remote = new RemoteSuitAi();
            _remote.ContentChanged += MarkDirty;
        }
        else if (!client && _remote != null && !SuitAiNet.IsClient)
        {
            _remote.ContentChanged -= MarkDirty;
            _remote.Dispose();
            _remote = null;
        }

        // As a joining player: HOST PC shows the host's Claude; MY PC shows this PC's own Claude, whose game
        // tools reach the host's game through the relay that _remote keeps running either way.
        ISuitAi want = client && _remote != null && SuitAiConfig.UseHostClaude ? _remote : _local;
        if (want == _ai) return;
        _ai = want;
        _renaming = _confirmDelete = null;
        _dirty = _listDirty = _forceScroll = true;
    }

    private void Update()
    {
        // Each step is isolated so one failure (logged once) cannot stop the hotkey or the panel.
        Guard("backend", PickBackend);
        Guard("host relay", SuitAiHost.Update);
        Guard("remote", () => _remote?.Update());
        Guard("update", () => _local.Update());
        Guard("suit tools", SuitMcp.Pump);

        if (_wasBusy && !_ai.Busy && !_open) _unseenReply = true;
        _wasBusy = _ai.Busy;

        if (_built && !_canvasGo) { _built = false; _open = false; _views.Clear(); _viewSession = null; _accessVersion = -1; }
        if (!_built && InGame()) TryBuild();

        bool pressed;
        try { pressed = SuitAiConfig.Hotkey.Value.IsDown(); }
        catch { pressed = false; }
        if (pressed)
        {
            if (_open) Close();
            else if (CanOpen()) Open();
            else Log.Info($"Hotkey ignored: inGame={InGame()} built={_built} inputState={SafeInputState()}");
        }

        if (_sendRequested)
        {
            _sendRequested = false;
            SendInput();
        }

        if (!_built) return;
        if (_accessVersion != SuitAiAccess.Version) RebuildAccess();
        if (_popup == Popup.Players && _playersVersion != SuitAiAccess.Version) _listDirty = true;
        UpdateHud();
        if (!_open) return;

        if (_anim < 1f)
        {
            _anim = Mathf.Min(1f, _anim + Time.unscaledDeltaTime / 0.14f);
            float e = 1f - (1f - _anim) * (1f - _anim);
            _group.alpha = e;
            _window.localScale = Vector3.one * Mathf.Lerp(0.965f, 1f, e);
        }
        RefreshChrome();
    }

    private void LateUpdate()
    {
        if (!_open || !_built) return;
        if (_dirty)
        {
            bool stick = _forceScroll || _chatScroll.verticalNormalizedPosition <= 0.02f;
            _dirty = false;
            SyncChat();
            if (stick) ScrollToBottom();
        }
        if (_listDirty) { _listDirty = false; RebuildList(); }
    }

    private static bool InGame()
    {
        try { return GameManager.GameState == Assets.Scripts.GridSystem.GameState.Running; }
        catch { return false; }
    }

    // The game font lacks ● ▼ ■, so use the bullet it has and a rotated chevron.
    private const string Dot = "<size=140%>•</size>";
    private const string Down = "<rotate=-90>›</rotate>";

    private readonly HashSet<string> _reported = new HashSet<string>();

    private void Guard(string step, Action action)
    {
        try { action(); }
        catch (Exception e)
        {
            if (_reported.Add(step + e.GetType().Name)) Log.Error($"Step '{step}' failed (further repeats not logged)", e);
        }
    }

    private static string SafeInputState()
    {
        try { return KeyManager.InputState.ToString(); }
        catch (Exception e) { return "error: " + e.Message; }
    }

    private bool CanOpen()
    {
        if (!InGame()) return false;
        try
        {
            var state = KeyManager.InputState;
            return state != KeyInputState.Typing && state != KeyInputState.Paused;
        }
        catch { return true; }
    }

    public static bool IsOpen => Instance != null && Instance._open;

    public static bool ConsumeEscape()
    {
        var p = Instance;
        if (p == null || !p._open) return false;
        if (p._popup != Popup.None) { p.SetPopup(Popup.None); return true; }
        p.Close();
        return true;
    }

    private void Open()
    {
        if (!_built && !TryBuild()) { Log.Warn("Panel could not be built yet."); return; }
        _open = true;
        _unseenReply = false;
        _anim = 0f;
        _group.alpha = 0f;
        _window.gameObject.SetActive(true);
        _window.SetAsLastSibling();
        ClampWindow();
        try { MouseModeController.AddModal(this); }
        catch (Exception e) { Log.Warn("AddModal failed: " + e.Message); }
        _dirty = true;
        _forceScroll = true;
        SetPopup(Popup.None);
        FocusInput();
    }

    private void Close()
    {
        _open = false;
        SetPopup(Popup.None);
        if (_window) _window.gameObject.SetActive(false);
        try
        {
            MouseModeController.RemoveModal(this);
            KeyManager.RemoveInputState(InputStateKey);
            var es = EventSystem.current;
            if (es && _input && es.currentSelectedGameObject == _input.gameObject) es.SetSelectedGameObject(null);
        }
        catch (Exception e) { Log.Warn("Close cleanup failed: " + e.Message); }
    }

    // ---------- build ----------

    private bool TryBuild()
    {
        try
        {
            GameStyle.TryResolve();
            Build();
            _built = true;
            return true;
        }
        catch (Exception e)
        {
            Log.Error("Building the panel failed", e);
            if (_canvasGo) Destroy(_canvasGo);
            _canvasGo = null;
            return false;
        }
    }

    private void Build()
    {
        _k = Mathf.Max(0.6f, GameStyle.BodySize / 22f);
        float k = _k;

        // Canvas: inside the game's UI canvas when available, so scaling matches the Stationpedia.
        RectTransform canvasRt;
        if (GameStyle.RootCanvas)
        {
            canvasRt = Ui.Rect("SuitAI Canvas", GameStyle.RootCanvas.transform);
            Ui.Stretch(canvasRt);
            _canvasGo = canvasRt.gameObject;
            var c = _canvasGo.AddComponent<Canvas>();
            c.overrideSorting = true;
            int spOrder = 0;
            try { spOrder = Stationpedia.Instance ? Stationpedia.Instance.ZLayer : 0; } catch { }
            c.sortingOrder = Math.Max(spOrder + 5, 120);
        }
        else
        {
            _canvasGo = new GameObject("SuitAI Canvas", typeof(RectTransform));
            DontDestroyOnLoad(_canvasGo);
            var c = _canvasGo.AddComponent<Canvas>();
            c.renderMode = RenderMode.ScreenSpaceOverlay;
            c.sortingOrder = 500;
            var scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 0.5f;
            canvasRt = (RectTransform)_canvasGo.transform;
        }
        _canvasGo.AddComponent<GraphicRaycaster>();

        BuildHud(canvasRt);

        // Window
        _window = Ui.Rect("SuitAI Window", canvasRt);
        _window.anchorMin = _window.anchorMax = new Vector2(0.5f, 0.5f);
        _window.pivot = new Vector2(0f, 1f);
        var size = _savedSize ?? new Vector2(Mathf.Clamp(GameStyle.DefaultSize.x * 0.9f, 640f, 1500f), Mathf.Clamp(GameStyle.DefaultSize.y * 0.9f, 480f, 1300f));
        _window.sizeDelta = size;
        _window.anchoredPosition = _savedPos ?? new Vector2(-size.x / 2f, size.y / 2f);
        Ui.Panel(_window, GameStyle.PanelSprite, GameStyle.PanelColor, GameStyle.PanelType, GameStyle.PanelPpu);
        _group = _window.gameObject.AddComponent<CanvasGroup>();
        Ui.Column(_window, 12 * k, new RectOffset((int)(22 * k), (int)(22 * k), (int)(16 * k), (int)(22 * k)));

        BuildTitleBar(k);
        BuildToolbar(k);
        BuildUsage(k);
        BuildAccess(k);
        BuildBody(k);
        BuildInput(k);
        BuildResizeHandle(k);

        _window.gameObject.SetActive(false);
        Log.Info("Panel built.");
    }

    private void BuildTitleBar(float k)
    {
        var bar = Ui.Rect("TitleBar", _window);
        Ui.Row(bar, 12 * k, expandHeight: false);
        Ui.Layout(bar, minH: GameStyle.TitleSize * 1.5f, prefH: GameStyle.TitleSize * 1.5f, flexH: 0);
        var hit = bar.gameObject.AddComponent<Image>();
        hit.color = new Color(0, 0, 0, 0.001f);
        var mover = bar.gameObject.AddComponent<DragMover>();
        mover.Target = _window;
        mover.Changed = () => { ClampWindow(); _savedPos = _window.anchoredPosition; };

        var icon = Ui.Rect("Icon", bar);
        var iconImg = icon.gameObject.AddComponent<Image>();
        iconImg.color = GameStyle.Accent;
        iconImg.raycastTarget = false;
        icon.localRotation = Quaternion.Euler(0, 0, 45);
        Ui.Layout(iconImg, prefW: 16 * k, prefH: 16 * k, minW: 16 * k, minH: 16 * k);

        var title = Ui.Text(bar, "Suit AI", GameStyle.TitleSize * 0.85f, GameStyle.TextColor, TextAlignmentOptions.MidlineLeft, false, "Title");
        title.characterSpacing = GameStyle.TitleSpacing;
        Ui.Layout(title, minW: title.preferredWidth + 4);

        _status = Ui.Text(bar, "", GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.MidlineLeft, false, "Status");
        Ui.Layout(_status, flexW: 1);

        _modeBtn = Ui.Button(bar, "MY PC", () =>
        {
            _remote?.SetUseHost(!SuitAiConfig.UseHostClaude);
            _dirty = true;
            _forceScroll = true;
        }, size: GameStyle.SmallSize);
        _modeBtn.Layout.preferredWidth = 150 * k;
        _modeBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;
        _modeBtn.Button.gameObject.SetActive(false);

        _playersBtn = Ui.Button(bar, "PLAYERS", () => SetPopup(_popup == Popup.Players ? Popup.None : Popup.Players), size: GameStyle.SmallSize);
        _playersBtn.Layout.preferredWidth = 150 * k;
        _playersBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;
        _playersBtn.Button.gameObject.SetActive(false);

        _stepsBtn = Ui.Button(bar, "STEPS", () =>
        {
            SuitAiConfig.ShowSteps.Value = !SuitAiConfig.ShowSteps.Value;
            _dirty = true;
            _forceScroll = true;
        }, size: GameStyle.SmallSize);
        _stepsBtn.Layout.preferredWidth = 110 * k;
        _stepsBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;

        // SUIT EDIT: this player's Suit AI may change programmable suits. SUIT SHARE: others may change this player's suit.
        _suitEditBtn = Ui.Button(bar, "SUIT EDIT", () => SuitAiConfig.SuitEdit.Value = !SuitAiConfig.SuitEdit.Value, size: GameStyle.SmallSize);
        _suitEditBtn.Layout.preferredWidth = 140 * k;
        _suitEditBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;
        _suitShareBtn = Ui.Button(bar, "SUIT SHARE", () => SuitAiConfig.SuitShare.Value = !SuitAiConfig.SuitShare.Value, size: GameStyle.SmallSize);
        _suitShareBtn.Layout.preferredWidth = 150 * k;
        _suitShareBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;
        var gap = Ui.Rect("Gap", bar);
        Ui.Layout(gap, minW: 12 * k, prefW: 12 * k);

        var writes = Ui.Text(bar, "WRITES", GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.MidlineRight, false, "WritesLabel");
        Ui.Layout(writes, minW: writes.preferredWidth + 2);
        _askBtn = Ui.Button(bar, "ASK", () => _ai.AutoApprove = false, size: GameStyle.SmallSize);
        _askBtn.Layout.preferredWidth = 90 * k;
        _askBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;
        _autoBtn = Ui.Button(bar, "AUTO", () => _ai.AutoApprove = true, size: GameStyle.SmallSize);
        _autoBtn.Layout.preferredWidth = 90 * k;
        _autoBtn.Layout.preferredHeight = GameStyle.TitleSize * 1.15f;

        float closeSize = GameStyle.TitleSize * 1.25f;
        Button close = null;
        if (GameStyle.CloseTemplate)
        {
            try
            {
                var go = Instantiate(GameStyle.CloseTemplate, bar, false);
                go.name = "Close";
                go.SetActive(true);
                StripGameScripts(go);
                close = go.GetComponent<Button>();
                close.onClick = new Button.ButtonClickedEvent();
                close.interactable = true;
            }
            catch (Exception e) { Log.Warn("Close button clone failed: " + e.Message); close = null; }
        }
        if (!close) close = Ui.Button(bar, "X", null).Button;
        close.onClick.AddListener(Close);
        Ui.Layout(close, minW: closeSize, minH: closeSize, prefW: closeSize, prefH: closeSize);
    }

    private void BuildToolbar(float k)
    {
        var bar = Ui.Rect("Toolbar", _window);
        Ui.Row(bar, 10 * k);
        float h = GameStyle.BodySize * 2.3f;
        Ui.Layout(bar, minH: h, prefH: h, flexH: 0);

        _sessionBtn = Ui.Button(bar, "", () => SetPopup(_popup == Popup.Sessions ? Popup.None : Popup.Sessions),
            align: TextAlignmentOptions.MidlineLeft);
        _sessionBtn.Layout.flexibleWidth = 1;
        _sessionBtn.Layout.preferredHeight = h;

        _newBtn = Ui.Button(bar, "+  New", () => { _ai.NewSession(); SetPopup(Popup.None); FocusInput(); }, Ui.Tone.Accent);
        _newBtn.Layout.preferredWidth = 130 * k;
        _newBtn.Layout.preferredHeight = h;

        _modelBtn = Ui.Button(bar, "", () => SetPopup(_popup == Popup.Models ? Popup.None : Popup.Models), Ui.Tone.Blue);
        _modelBtn.Layout.preferredWidth = 200 * k;
        _modelBtn.Layout.preferredHeight = h;
        // Long names (Gemini 4 Hydrogen, Claude Sonnet 5.5) wrap to two lines and shrink to fit.
        var modelLabel = _modelBtn.Label;
        modelLabel.enableWordWrapping = true;
        modelLabel.enableAutoSizing = true;
        modelLabel.fontSizeMax = GameStyle.BodySize;
        modelLabel.fontSizeMin = GameStyle.SmallSize * 0.85f;
        modelLabel.lineSpacing = -20f;
        modelLabel.overflowMode = TextOverflowModes.Ellipsis;

        _effortBtn = Ui.Button(bar, "", () => SetPopup(_popup == Popup.Effort ? Popup.None : Popup.Effort), Ui.Tone.Blue);
        _effortBtn.Layout.preferredWidth = 200 * k;
        _effortBtn.Layout.preferredHeight = h;
    }

    private void BuildUsage(float k)
    {
        var row = Ui.Rect("Usage", _window);
        Ui.Row(row, 24 * k, expandHeight: false);
        Ui.Layout(row, minH: GameStyle.SmallSize * 2f, prefH: GameStyle.SmallSize * 2f, flexH: 0);
        _five = UsageMeter(row, "5-HOUR", k);
        _seven = UsageMeter(row, "7-DAY", k);
        _context = UsageMeter(row, "CONTEXT", k);
    }

    // Label, a bar about as tall as the text with the percentage inside, and a detail line beside it.
    // The three meters share the row's width.
    private Meter UsageMeter(RectTransform row, string label, float k)
    {
        var group = Ui.Rect(label + "Meter", row);
        Ui.Row(group, 8 * k, expandHeight: false);
        Ui.Layout(group, flexW: 1, minH: GameStyle.SmallSize * 2f, prefH: GameStyle.SmallSize * 2f);

        var l = Ui.Text(group, label, GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.MidlineLeft, false, "Label");
        Ui.Layout(l, minW: l.preferredWidth + 2, prefW: l.preferredWidth + 2);

        var holder = Ui.Rect("BarHolder", group);
        Ui.Layout(holder, minW: 80 * k, prefW: 160 * k, flexW: 1, prefH: GameStyle.SmallSize * 2f);
        var bar = Ui.Rect("Bar", holder);
        bar.anchorMin = new Vector2(0, 0.5f);
        bar.anchorMax = new Vector2(1, 0.5f);
        bar.sizeDelta = new Vector2(0, GameStyle.SmallSize * 1.35f);
        Ui.Panel(bar, null, Color.Lerp(GameStyle.FieldColor, Color.black, 0.35f)); // solid: the game's sliced sprites collapse at this size
        var edge = bar.gameObject.AddComponent<Outline>();
        edge.effectColor = new Color(1f, 1f, 1f, 0.12f);
        edge.effectDistance = new Vector2(1, -1);

        var f = Ui.Rect("Fill", bar);
        f.anchorMin = Vector2.zero;
        f.anchorMax = new Vector2(0, 1);
        f.offsetMin = new Vector2(1, 1);
        f.offsetMax = new Vector2(-1, -1);
        var fill = Ui.Panel(f, null, GameStyle.Good);

        var pct = Ui.Text(bar, "", GameStyle.SmallSize * 0.95f, Color.white, TextAlignmentOptions.Center, false, "Percent");
        pct.fontStyle = FontStyles.Bold;
        Ui.Stretch(pct.rectTransform, 4, 4, 0, 0);

        var detail = Ui.Text(group, "no data yet", GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.MidlineLeft, false, "Detail");
        Ui.Layout(detail, minW: 60 * k, prefW: 150 * k);
        detail.overflowMode = TextOverflowModes.Ellipsis;

        return new Meter { Bar = bar, Fill = fill, Percent = pct, Detail = detail };
    }

    /// <summary>u = fraction used (0..1), or null for no data.</summary>
    private static void SetMeter(Meter m, float? u, string detail)
    {
        if (u == null)
        {
            m.Fill.rectTransform.anchorMax = new Vector2(0, 1);
            m.Fill.enabled = false;
            m.Percent.text = "";
            m.Detail.text = detail ?? "no data yet";
            return;
        }
        float v = Mathf.Clamp01(u.Value);
        m.Fill.enabled = v > 0f;
        // A sliver stays visible for small values.
        float barW = m.Bar.rect.width;
        float shown = barW > 0 ? Mathf.Max(v, v > 0f ? 4f / barW : 0f) : v;
        m.Fill.rectTransform.anchorMax = new Vector2(Mathf.Clamp01(shown), 1);
        // Darker than the usual accents so the white percentage stays readable on top.
        var c = v < 0.6f ? GameStyle.Good : v < 0.85f ? GameStyle.Accent : GameStyle.Danger;
        m.Fill.color = Color.Lerp(c, Color.black, 0.3f);
        m.Percent.text = Mathf.RoundToInt(v * 100f) + "%";
        m.Detail.text = detail ?? "";
    }

    // Host only: one row per joining player waiting for Suit AI access.
    private void BuildAccess(float k)
    {
        _accessBar = Ui.Rect("Access", _window);
        Ui.Column(_accessBar, 8 * k);
        Ui.Layout(_accessBar, flexH: 0);
        _accessBar.gameObject.SetActive(false);
    }

    private void RebuildAccess()
    {
        _accessVersion = SuitAiAccess.Version;
        if (!_accessBar) return;
        foreach (Transform child in _accessBar) Destroy(child.gameObject);
        var waiting = SuitAiNet.IsHost ? SuitAiAccess.Waiting.ToList() : new List<SuitAiAccess.Conn>();
        _accessBar.gameObject.SetActive(waiting.Count > 0);
        float k = _k;
        float h = GameStyle.BodySize * 2f;
        foreach (var c in waiting)
        {
            var conn = c;
            var card = Ui.Rect("Request", _accessBar);
            Ui.Panel(card, GameStyle.FieldSprite, Color.Lerp(GameStyle.Accent, Color.black, 0.72f));
            Ui.Row(card, 10 * k, new RectOffset((int)(16 * k), (int)(16 * k), (int)(8 * k), (int)(8 * k)), TextAnchor.MiddleLeft, false);
            Ui.Layout(card, minH: h + 16 * k, prefH: h + 16 * k);
            var steamName = string.IsNullOrEmpty(c.SteamName) ? "" : Ui.Escape(c.SteamName);
            var gameName = Ui.Escape(c.GameName ?? "");
            var who = steamName.Length > 0 && steamName != gameName ? $"{steamName} <color=#9AA3B2>(in game: {gameName})</color>" : (steamName.Length > 0 ? steamName : gameName);
            var label = Ui.Text(card, $"{who}  <color=#9AA3B2>Steam {c.SteamId}</color>\nwants to use your Suit AI", GameStyle.SmallSize, new Color(1f, 0.87f, 0.7f));
            Ui.Layout(label, flexW: 1);
            var accept = Ui.Button(card, "Accept", () => SuitAiAccess.Accept(conn, false), Ui.Tone.Accent);
            accept.Layout.preferredWidth = 140 * k; accept.Layout.preferredHeight = h;
            var always = Ui.Button(card, "Always", () => SuitAiAccess.Accept(conn, true), Ui.Tone.Blue);
            always.Layout.preferredWidth = 130 * k; always.Layout.preferredHeight = h;
            var deny = Ui.Button(card, "Deny", () => SuitAiAccess.Deny(conn), Ui.Tone.Danger);
            deny.Layout.preferredWidth = 120 * k; deny.Layout.preferredHeight = h;
        }
    }

    private void BuildBody(float k)
    {
        var body = Ui.Rect("Body", _window);
        Ui.Layout(body, flexH: 1, minH: 120);
        Ui.Panel(body, GameStyle.FieldSprite, Color.Lerp(GameStyle.FieldColor, Color.black, 0.25f));

        var chatHost = Ui.Rect("Chat", body);
        Ui.Stretch(chatHost, 8 * k, 8 * k, 8 * k, 8 * k);
        _chatScroll = Ui.Scroll(chatHost, out _chatContent);
        Ui.Column(_chatContent, 10 * k, new RectOffset((int)(10 * k), (int)(14 * k), (int)(8 * k), (int)(8 * k)));

        _emptyHint = Ui.Text(_chatContent, "Suit AI online. Ask about your base, devices or IC code.\nEnter sends · Shift+Enter new line · Esc closes",
            GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.Center, true, "Hint");

        var listHost = Ui.Rect("List", body);
        Ui.Stretch(listHost, 8 * k, 8 * k, 8 * k, 8 * k);
        _listScroll = Ui.Scroll(listHost, out _listContent);
        Ui.Column(_listContent, 8 * k, new RectOffset((int)(6 * k), (int)(14 * k), (int)(6 * k), (int)(6 * k)));
        listHost.gameObject.SetActive(false);
    }

    private void BuildInput(float k)
    {
        var row = Ui.Rect("InputRow", _window);
        Ui.Row(row, 12 * k);
        float h = GameStyle.BodySize * 3.6f;
        Ui.Layout(row, minH: h, prefH: h, flexH: 0);

        _input = MakeInputField(row, true, "Ask the suit AI…");
        Ui.Layout(_input, flexW: 1, minH: h, prefH: h);
        _input.onValidateInput = (text, index, ch) =>
        {
            if ((ch == '\n' || ch == '\r') && !(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
            {
                _sendRequested = true;
                return '\0';
            }
            return ch;
        };

        _sendBtn = Ui.Button(row, "Send", () =>
        {
            if (_ai.Busy) _ai.Interrupt();
            else SendInput();
        }, Ui.Tone.Accent);
        _sendBtn.Layout.preferredWidth = 150 * k;
        _sendBtn.Layout.preferredHeight = h;
    }

    private TMP_InputField MakeInputField(Transform parent, bool multiLine, string placeholder)
    {
        TMP_InputField field = null;
        if (GameStyle.InputTemplate)
        {
            try
            {
                var go = Instantiate(GameStyle.InputTemplate.gameObject, parent, false);
                go.name = "Input";
                go.SetActive(true);
                StripGameScripts(go);
                field = go.GetComponent<TMP_InputField>();
                // Hide decoration such as the search icon; keep the field background and its text area.
                foreach (var img in go.GetComponentsInChildren<Image>(true))
                {
                    if (img.gameObject == go) continue;
                    if (field.textViewport && img.transform.IsChildOf(field.textViewport)) continue;
                    img.enabled = false;
                }
                if (field.textViewport) Ui.Stretch(field.textViewport, 14 * _k, 14 * _k, 10 * _k, 10 * _k);
            }
            catch (Exception e)
            {
                Log.Warn("Input clone failed: " + e.Message);
                field = null;
            }
        }
        if (!field)
        {
            var go = TMP_DefaultControls.CreateInputField(new TMP_DefaultControls.Resources());
            go.transform.SetParent(parent, false);
            field = go.GetComponent<TMP_InputField>();
            if (field.image)
            {
                field.image.sprite = GameStyle.FieldSprite;
                field.image.type = Image.Type.Sliced;
                field.image.color = GameStyle.FieldColor;
            }
        }

        field.onSubmit = new TMP_InputField.SubmitEvent();
        field.onEndEdit = new TMP_InputField.SubmitEvent();
        field.onValueChanged = new TMP_InputField.OnChangeEvent();
        field.onSelect = new TMP_InputField.SelectionEvent();
        field.onDeselect = new TMP_InputField.SelectionEvent();
        field.onSelect.AddListener(_ => KeyManager.SetInputState(InputStateKey, KeyInputState.Typing));
        field.onDeselect.AddListener(_ => KeyManager.RemoveInputState(InputStateKey));
        field.characterLimit = 0;
        field.restoreOriginalTextOnEscape = false;
        field.lineType = multiLine ? TMP_InputField.LineType.MultiLineNewline : TMP_InputField.LineType.SingleLine;
        field.text = "";

        if (field.textComponent)
        {
            if (GameStyle.Font) field.textComponent.font = GameStyle.Font;
            field.textComponent.fontSize = GameStyle.BodySize;
            field.textComponent.enableWordWrapping = multiLine;
            field.textComponent.alignment = multiLine ? TextAlignmentOptions.TopLeft : TextAlignmentOptions.MidlineLeft;
            field.textComponent.color = Color.white;
            if (multiLine)
            {
                // Lines past the box must still be laid out (not truncated) so the field can scroll to the caret;
                // the viewport mask hides them.
                Log.Info($"Input text overflow was {field.textComponent.overflowMode}, viewport mask {(field.textViewport && field.textViewport.GetComponent<RectMask2D>() ? "yes" : "no")}.");
                field.textComponent.overflowMode = TextOverflowModes.Overflow;
                if (field.textViewport && !field.textViewport.GetComponent<RectMask2D>())
                    field.textViewport.gameObject.AddComponent<RectMask2D>();
                field.scrollSensitivity = 10f;
            }
        }
        if (field.placeholder is TMP_Text ph)
        {
            ph.text = placeholder;
            ph.fontSize = GameStyle.BodySize;
            ph.alignment = multiLine ? TextAlignmentOptions.TopLeft : TextAlignmentOptions.MidlineLeft;
            ph.enableWordWrapping = multiLine;
        }
        field.pointSize = GameStyle.BodySize;
        return field;
    }

    private void BuildResizeHandle(float k)
    {
        var handle = Ui.Rect("Resize", _window);
        var le = handle.gameObject.AddComponent<LayoutElement>();
        le.ignoreLayout = true;
        handle.anchorMin = handle.anchorMax = new Vector2(1, 0);
        handle.pivot = new Vector2(1, 0);
        handle.sizeDelta = new Vector2(22 * k, 22 * k);
        handle.anchoredPosition = new Vector2(-4, 4);
        var img = handle.gameObject.AddComponent<Image>();
        img.color = new Color(1, 1, 1, 0.12f);
        var r = handle.gameObject.AddComponent<DragResizer>();
        r.Target = _window;
        r.Changed = () => { ClampWindow(); _savedSize = _window.sizeDelta; };
    }

    private void BuildHud(RectTransform canvasRt)
    {
        _hud = Ui.Rect("SuitAI Hud", canvasRt);
        _hud.anchorMin = _hud.anchorMax = new Vector2(0.5f, 1f);
        _hud.pivot = new Vector2(0.5f, 1f);
        _hud.anchoredPosition = new Vector2(0, -16);
        Ui.Panel(_hud, GameStyle.PanelSprite, GameStyle.PanelColor, GameStyle.PanelType, GameStyle.PanelPpu).raycastTarget = false;
        Ui.Row(_hud, 0, new RectOffset(18, 18, 8, 8), TextAnchor.MiddleCenter, false);
        var fit = _hud.gameObject.AddComponent<ContentSizeFitter>();
        fit.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
        fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        _hudText = Ui.Text(_hud, "", GameStyle.SmallSize, GameStyle.TextColor, TextAlignmentOptions.Center, false, "HudText");
        _hud.gameObject.SetActive(false);
    }

    private static void StripGameScripts(GameObject go)
    {
        foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (mb && mb.GetType().Assembly.GetName().Name == "Assembly-CSharp")
                DestroyImmediate(mb);
        }
    }

    // ---------- refresh ----------

    private void RefreshChrome()
    {
        string color = _ai.PendingApprovals > 0 ? "#FFA040" : _ai.Busy ? "#6FC3FF" : "#7DDC7D";
        var model = string.IsNullOrEmpty(_ai.LastModelName) ? "" : $"    <color=#7A8290>{_ai.LastModelName}</color>";
        var banner = _ai == _local && _remote != null ? _remote.RelayBanner : _ai.Banner;
        _status.text = $"<color={color}>{Dot}</color>  {_ai.Status.ToUpperInvariant()}{model}" + (banner == null ? "" : $"    <color=#FFA040>{banner}</color>");

        bool joined = _remote != null;
        if (_modeBtn.Button.gameObject.activeSelf != joined) _modeBtn.Button.gameObject.SetActive(joined);
        if (joined)
        {
            bool host = SuitAiConfig.UseHostClaude;
            _modeBtn.SetText(host ? "HOST PC" : "MY PC");
            _modeBtn.SetTone(host ? Ui.Tone.Blue : Ui.Tone.Accent);
        }
        bool hosting = SuitAiNet.IsHost && !joined;
        if (_playersBtn.Button.gameObject.activeSelf != hosting) _playersBtn.Button.gameObject.SetActive(hosting);
        if (hosting)
        {
            int asking = SuitAiAccess.Waiting.Count();
            _playersBtn.SetText(asking > 0 ? $"PLAYERS <color=#FFA040>({asking})</color>" : "PLAYERS");
            _playersBtn.SetTone(_popup == Popup.Players ? Ui.Tone.Selected : Ui.Tone.Normal);
        }

        var name = _ai.Active?.Name ?? "No session";
        if (name.Length > 48) name = name.Substring(0, 47) + "…";
        _sessionBtn.SetText($"{Ui.Escape(name)}  <color=#9AA3B2>{Down}</color>");
        _sessionBtn.SetTone(_popup == Popup.Sessions ? Ui.Tone.Selected : Ui.Tone.Normal);

        var alias = _ai.Active?.Model ?? SuitAiConfig.DefaultModel.Value;
        _modelBtn.SetText($"{SuitAiController.LabelFor(alias)}  {Down}");
        _modelBtn.SetInteractable(!_ai.Busy);
        var effort = _ai.Active != null ? _ai.Active.Effort : SuitAiConfig.DefaultEffort.Value;
        _effortBtn.SetText($"{SuitAiController.EffortLabel(effort)}  {Down}");
        _effortBtn.SetInteractable(!_ai.Busy);
        _newBtn.SetInteractable(!_ai.Busy);

        bool auto = _ai.AutoApprove;
        _askBtn.SetTone(auto ? Ui.Tone.Normal : Ui.Tone.Blue);
        _autoBtn.SetTone(auto ? Ui.Tone.Accent : Ui.Tone.Normal);
        _stepsBtn.SetTone(SuitAiConfig.ShowSteps.Value ? Ui.Tone.Blue : Ui.Tone.Normal);
        _suitEditBtn.SetTone(SuitAiConfig.SuitEdit.Value ? Ui.Tone.Blue : Ui.Tone.Normal);
        _suitShareBtn.SetTone(SuitAiConfig.SuitShare.Value ? Ui.Tone.Blue : Ui.Tone.Normal);

        _sendBtn.SetText(_ai.Busy ? "Stop" : "Send");
        _sendBtn.SetTone(_ai.Busy ? Ui.Tone.Danger : Ui.Tone.Accent);

        SetUsage(_five, _ai.FiveHour, false);
        SetUsage(_seven, _ai.SevenDay, true);
        SetContext(_ai.Active);
    }

    private static void SetUsage(Meter m, UsageWindow w, bool weekly)
    {
        if (w == null) { SetMeter(m, null, null); return; }
        var reset = DateTimeOffset.FromUnixTimeSeconds(w.ResetsAt).ToLocalTime();
        bool expired = w.ResetsAt > 0 && reset < DateTimeOffset.Now;
        string when = w.ResetsAt <= 0 ? "" : "resets " + reset.ToString(weekly ? "ddd h:mm tt" : "h:mm tt", CultureInfo.InvariantCulture);
        SetMeter(m, expired ? 0f : w.Utilization, expired ? "reset" : when);
    }

    private void SetContext(SessionInfo s)
    {
        if (s == null || s.ContextSize <= 0) { SetMeter(_context, null, null); return; }
        SetMeter(_context, (float)s.ContextUsed / s.ContextSize, $"{Tokens(s.ContextUsed)} / {Tokens(s.ContextSize)}");
    }

    private static string Tokens(long n) =>
        n >= 1_000_000 ? (n / 1_000_000f).ToString(n % 1_000_000 == 0 ? "0" : "0.#", CultureInfo.InvariantCulture) + "M"
        : n >= 1000 ? (n / 1000f).ToString("0", CultureInfo.InvariantCulture) + "k"
        : n.ToString(CultureInfo.InvariantCulture);

    private void UpdateHud()
    {
        string text = null;
        var key = SuitAiConfig.Hotkey.Value.ToString();
        var waiting = SuitAiNet.IsHost ? SuitAiAccess.Waiting.FirstOrDefault() : null;
        if (!_open && waiting != null)
        {
            text = $"<color=#FFA040>{Dot}</color>  Suit AI  ·  {Ui.Escape(waiting.SteamName ?? waiting.GameName)} wants access  ·  {key}";
        }
        else if (!_open)
        {
            if (_ai.PendingApprovals > 0) text = $"<color=#FFA040>{Dot}</color>  Suit AI  ·  approval needed  ·  {key}";
            else if (_ai.Busy) text = $"<color=#6FC3FF>{Dot}</color>  Suit AI  ·  working…";
            else if (_unseenReply) text = $"<color=#7DDC7D>{Dot}</color>  Suit AI  ·  reply ready  ·  {key}";
        }
        bool show = text != null && InGame();
        if (_hud.gameObject.activeSelf != show) _hud.gameObject.SetActive(show);
        if (show && _hudText.text != text) _hudText.text = text;
    }

    private void SetPopup(Popup p)
    {
        _popup = p;
        _renaming = null;
        _confirmDelete = null;
        _confirmForget = 0;
        if (!_built) return;
        _chatScroll.gameObject.SetActive(p == Popup.None);
        _listScroll.gameObject.SetActive(p != Popup.None);
        if (p == Popup.None) { _dirty = true; _forceScroll = true; }
        else _listDirty = true;
    }

    private void FocusInput()
    {
        if (!_input) return;
        try
        {
            EventSystem.current?.SetSelectedGameObject(_input.gameObject);
            _input.ActivateInputField();
        }
        catch { }
    }

    private void SendInput()
    {
        if (_ai.Busy || _input == null) return;
        var text = _input.text;
        if (string.IsNullOrWhiteSpace(text)) return;
        _input.text = "";
        _ai.Send(text);
        SetPopup(Popup.None);
        _forceScroll = true;
        _dirty = true;
        FocusInput();
    }

    private void ClampWindow()
    {
        var parent = _window.parent as RectTransform;
        if (!parent) return;
        var half = parent.rect.size / 2f;
        var size = _window.sizeDelta;
        size.x = Mathf.Min(size.x, parent.rect.width);
        size.y = Mathf.Min(size.y, parent.rect.height);
        _window.sizeDelta = size;
        var p = _window.anchoredPosition;
        p.x = Mathf.Clamp(p.x, -half.x, half.x - size.x);
        p.y = Mathf.Clamp(p.y, -half.y + size.y, half.y);
        _window.anchoredPosition = p;
    }

    private void ScrollToBottom()
    {
        _forceScroll = false;
        Canvas.ForceUpdateCanvases();
        _chatScroll.verticalNormalizedPosition = 0f;
    }

    // ---------- chat ----------

    private void SyncChat()
    {
        var s = _ai.Active;
        if (s != _viewSession)
        {
            foreach (var v in _views.Values) if (v.Root) Destroy(v.Root);
            _views.Clear();
            _viewSession = s;
        }
        var log = s?.Log;
        _emptyHint.gameObject.SetActive(log == null || log.Count == 0);
        if (log == null) return;

        bool showSteps = SuitAiConfig.ShowSteps.Value;
        foreach (var e in log)
        {
            if (!_views.TryGetValue(e, out var v))
            {
                v = CreateView(e);
                _views[e] = v;
            }
            if (v.Version != e.Version)
            {
                v.Version = e.Version;
                v.Text.text = Format(e);
            }
            if (v.Buttons) v.Buttons.SetActive(e.Approval != null && !e.Approval.Resolved);
            bool show = e.Kind != EntryKind.Tool || showSteps;
            if (v.Root.activeSelf != show) v.Root.SetActive(show);
        }
    }

    private EntryView CreateView(ChatEntry e)
    {
        float k = _k;
        var v = new EntryView();
        switch (e.Kind)
        {
            case EntryKind.User:
            {
                var row = Ui.Rect("User", _chatContent);
                Ui.Row(row, 0, new RectOffset((int)(140 * k), 0, 0, 0), TextAnchor.UpperRight, false);
                var bubble = Ui.Rect("Bubble", row);
                Ui.Panel(bubble, GameStyle.ButtonSprite, Color.Lerp(GameStyle.AccentBlue, GameStyle.ButtonColor, 0.35f), GameStyle.ButtonType, GameStyle.ButtonPpu);
                Ui.Column(bubble, 0, new RectOffset((int)(16 * k), (int)(16 * k), (int)(10 * k), (int)(10 * k)));
                Ui.Layout(bubble, flexW: 1);
                v.Text = Ui.Text(bubble, "", GameStyle.BodySize, Color.white);
                v.Root = row.gameObject;
                break;
            }
            case EntryKind.Approval:
            {
                var card = Ui.Rect("Approval", _chatContent);
                Ui.Panel(card, GameStyle.FieldSprite, Color.Lerp(GameStyle.Accent, Color.black, 0.72f));
                Ui.Column(card, 10 * k, new RectOffset((int)(16 * k), (int)(16 * k), (int)(12 * k), (int)(12 * k)));
                v.Text = Ui.Text(card, "", GameStyle.SmallSize, new Color(1f, 0.87f, 0.7f));
                var buttons = Ui.Rect("Buttons", card);
                Ui.Row(buttons, 10 * k);
                float h = GameStyle.BodySize * 2f;
                Ui.Layout(buttons, minH: h, prefH: h);
                var entry = e;
                var a = Ui.Button(buttons, "Approve", () => _ai.Resolve(entry, true), Ui.Tone.Accent);
                a.Layout.preferredWidth = 160 * k;
                var d = Ui.Button(buttons, "Deny", () => _ai.Resolve(entry, false), Ui.Tone.Danger);
                d.Layout.preferredWidth = 130 * k;
                var auto = Ui.Button(buttons, "Approve + set Auto", () => { _ai.AutoApprove = true; _ai.Resolve(entry, true); });
                auto.Layout.preferredWidth = 260 * k;
                var flex = Ui.Rect("Flex", buttons);
                Ui.Layout(flex, flexW: 1);
                v.Buttons = buttons.gameObject;
                v.Root = card.gameObject;
                break;
            }
            default:
            {
                Color color; float size = GameStyle.SmallSize;
                var align = TextAlignmentOptions.TopLeft;
                switch (e.Kind)
                {
                    case EntryKind.Assistant: color = GameStyle.TextColor; size = GameStyle.BodySize; break;
                    case EntryKind.Tool: color = new Color(0.45f, 0.72f, 0.95f); break;
                    case EntryKind.Error: color = new Color(1f, 0.52f, 0.47f); break;
                    default: color = GameStyle.DimColor; align = TextAlignmentOptions.Top; break;
                }
                if (e.Kind == EntryKind.Assistant || e.Kind == EntryKind.Error)
                {
                    // Text plus a small Copy button that puts the entry's plain text on the clipboard.
                    var box = Ui.Rect("Reply", _chatContent);
                    Ui.Column(box, 4 * k);
                    v.Text = Ui.Text(box, "", size, color, align);
                    var bar = Ui.Rect("CopyBar", box);
                    Ui.Row(bar, 0, null, TextAnchor.MiddleLeft, false);
                    float h = GameStyle.SmallSize * 1.7f;
                    Ui.Layout(bar, minH: h, prefH: h);
                    var entry = e;
                    var flex = Ui.Rect("Flex", bar);
                    Ui.Layout(flex, flexW: 1);
                    Ui.Btn copy = null;
                    copy = Ui.Button(bar, "COPY", () => Copy(entry, copy), size: GameStyle.SmallSize * 0.85f);
                    copy.Layout.preferredWidth = 100 * k;
                    copy.Layout.preferredHeight = h;
                    v.Root = box.gameObject;
                    break;
                }
                v.Text = Ui.Text(_chatContent, "", size, color, align);
                if (e.Kind == EntryKind.System) v.Text.fontStyle = FontStyles.Italic;
                v.Root = v.Text.gameObject;
                break;
            }
        }
        v.Root.transform.SetAsLastSibling();
        return v;
    }

    private void Copy(ChatEntry e, Ui.Btn btn)
    {
        try
        {
            GUIUtility.systemCopyBuffer = e.Text ?? "";
            btn.SetText("COPIED");
        }
        catch (Exception ex)
        {
            Log.Warn("Copy failed: " + ex.Message);
            btn.SetText("FAILED");
        }
        StartCoroutine(ResetLabel(btn));
    }

    private static System.Collections.IEnumerator ResetLabel(Ui.Btn btn)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        if (btn.Label) btn.SetText("COPY");
    }

    private static string Format(ChatEntry e) => e.Kind switch
    {
        EntryKind.Assistant => Markdown(e.Text),
        EntryKind.Tool => "› " + Ui.Escape(e.Text),
        _ => Ui.Escape(e.Text),
    };

    // ---------- sessions / models list ----------

    private void RebuildList()
    {
        foreach (Transform c in _listContent) Destroy(c.gameObject);
        float k = _k;
        float h = GameStyle.BodySize * 2.4f;

        if (_popup == Popup.Players)
        {
            BuildPlayers(k, h);
            return;
        }

        if (_popup == Popup.Effort)
        {
            Ui.Text(_listContent, "Thinking effort for this session. Higher thinks longer and uses more of your limits.", GameStyle.SmallSize, GameStyle.DimColor);
            var cur = _ai.Active != null ? _ai.Active.Effort : SuitAiConfig.DefaultEffort.Value;
            if (string.IsNullOrEmpty(cur)) cur = null;
            var agyEffort = SuitAiController.IsAgy(_ai.Active?.Model);
            foreach (var opt in new string[] { null }.Concat(SuitAiController.Efforts))
            {
                var value = opt;
                var label = SuitAiController.EffortLabel(value)
                    + (value == null ? $"   <color=#8A93A3>{(agyEffort ? "Antigravity" : "Claude Code")} default</color>" : "")
                    + (agyEffort && value == "max" ? "   <color=#8A93A3>same as Xhigh in Antigravity</color>" : "");
                var b = Ui.Button(_listContent, label, () =>
                {
                    _ai.SetEffort(value);
                    SuitAiConfig.DefaultEffort.Value = value ?? "";
                    SetPopup(Popup.None);
                    FocusInput();
                }, value == cur ? Ui.Tone.Blue : Ui.Tone.Normal, align: TextAlignmentOptions.MidlineLeft);
                b.Layout.preferredHeight = h;
            }
            return;
        }

        if (_popup == Popup.Models)
        {
            // Only models whose program is installed on this PC. Through the host (HOST PC), the host's Claude models.
            // Antigravity runs on this PC for the local player only, never through the host.
            bool local = _ai is SuitAiController c && c.IsLocal;
            bool claude = !local || SuitAiConfig.ResolveClaudePath() != null;
            bool agy = local && SuitAiConfig.ResolveAgyPath() != null;
            if (!claude && !agy)
            {
                Ui.Text(_listContent, "No AI program found on this PC. Install Claude Code (then run claude and type /login), or the Google Antigravity CLI (then run agy once to sign in). Then reopen this list.",
                    GameStyle.SmallSize, GameStyle.DimColor);
                return;
            }
            Ui.Text(_listContent, claude && agy
                ? "Model for this session. Changing it keeps the conversation; switching between Claude Code and Antigravity starts a new session."
                : "Model for this session. Changing it keeps the conversation.", GameStyle.SmallSize, GameStyle.DimColor);
            var current = _ai.Active?.Model ?? SuitAiConfig.DefaultModel.Value;
            var groups = new List<(string provider, IEnumerable<ModelOption> models)>();
            if (claude) groups.Add(("Claude Code", SuitAiController.Models));
            if (agy) groups.Add(("Antigravity", SuitAiController.AgyModels));
            foreach (var (provider, models) in groups)
            {
                if (groups.Count > 1) Ui.Text(_listContent, $"<b>{provider.ToUpperInvariant()}</b>", GameStyle.SmallSize, GameStyle.DimColor);
                foreach (var m in models) ModelButton(m, provider == "Claude Code" ? m.Alias : "");
            }
            return;

            void ModelButton(ModelOption m, string tag)
            {
                var alias = m.Alias;
                var b = Ui.Button(_listContent, tag.Length == 0 ? m.Label : $"{m.Label}   <color=#8A93A3>{tag}</color>", () =>
                {
                    _ai.SetModel(alias);
                    SuitAiConfig.DefaultModel.Value = alias;
                    SetPopup(Popup.None);
                    FocusInput();
                }, alias == current ? Ui.Tone.Blue : Ui.Tone.Normal, align: TextAlignmentOptions.MidlineLeft);
                b.Layout.preferredHeight = h;
            }
        }

        foreach (var s in _ai.Sessions.ToList())
        {
            var session = s;
            var row = Ui.Rect("Session", _listContent);
            Ui.Row(row, 8 * k);
            Ui.Layout(row, minH: h * 1.15f, prefH: h * 1.15f, flexH: 0);

            if (_renaming == s)
            {
                var field = MakeInputField(row, false, "Session name");
                field.text = s.Name;
                Ui.Layout(field, flexW: 1, prefH: h);
                field.onSubmit.AddListener(t => { _ai.Rename(session, t); _renaming = null; _listDirty = true; });
                var save = Ui.Button(row, "Save", () => { _ai.Rename(session, field.text); _renaming = null; _listDirty = true; }, Ui.Tone.Accent);
                save.Layout.preferredWidth = 110 * k;
                var cancel = Ui.Button(row, "Cancel", () => { _renaming = null; _listDirty = true; });
                cancel.Layout.preferredWidth = 110 * k;
                EventSystem.current?.SetSelectedGameObject(field.gameObject);
                field.ActivateInputField();
            }
            else if (_confirmDelete == s)
            {
                var t = Ui.Text(row, $"Delete \"{Ui.Escape(s.Name)}\" and its Claude transcript?", GameStyle.SmallSize, new Color(1f, 0.8f, 0.75f), TextAlignmentOptions.MidlineLeft);
                Ui.Layout(t, flexW: 1);
                var del = Ui.Button(row, "Delete", () => { _ai.Delete(session); _confirmDelete = null; _listDirty = true; _dirty = true; }, Ui.Tone.Danger);
                del.Layout.preferredWidth = 120 * k;
                var cancel = Ui.Button(row, "Cancel", () => { _confirmDelete = null; _listDirty = true; });
                cancel.Layout.preferredWidth = 110 * k;
            }
            else
            {
                var label = $"{Ui.Escape(s.Name)}\n<size=75%><color=#8A93A3>{SuitAiController.LabelFor(s.Model)}  ·  {s.LastUsed.ToString("MMM d h:mm tt", CultureInfo.InvariantCulture)}</color></size>";
                var main = Ui.Button(row, label, () =>
                {
                    _ai.Select(session);
                    SetPopup(Popup.None);
                    FocusInput();
                }, s == _ai.Active ? Ui.Tone.Selected : Ui.Tone.Normal, align: TextAlignmentOptions.MidlineLeft);
                main.Label.enableWordWrapping = false;
                main.Label.overflowMode = TextOverflowModes.Ellipsis;
                main.Layout.flexibleWidth = 1;
                var rename = Ui.Button(row, "Rename", () => { _renaming = session; _confirmDelete = null; _listDirty = true; });
                rename.Layout.preferredWidth = 120 * k;
                var delete = Ui.Button(row, "Delete", () => { _confirmDelete = session; _renaming = null; _listDirty = true; });
                delete.Layout.preferredWidth = 110 * k;
            }
        }
        if (!_ai.HasSessions)
            Ui.Text(_listContent, "No sessions yet. Use + New or just start typing.", GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.Center);
    }

    // ---------- players (host) ----------

    // One row per player: online ones first, then everyone seen before. Host mode = they may use this PC's Claude.
    private void BuildPlayers(float k, float h)
    {
        _playersVersion = SuitAiAccess.Version;
        Ui.Text(_listContent, "Host mode lets a player use your Claude (your usage and limits). Players using their own Claude only need to join the game.",
            GameStyle.SmallSize, GameStyle.DimColor);

        var online = SuitAiAccess.Verified.ToList();
        var allowed = new HashSet<ulong>(SuitAiAccess.Whitelist);
        var rows = new List<(ulong id, string name, SuitAiAccess.Conn conn, DateTime seen)>();
        foreach (var c in online) rows.Add((c.SteamId, c.Name, c, DateTime.MinValue));
        foreach (var kp in SuitAiPlayers.All())
            if (!online.Any(c => c.SteamId == kp.SteamId)) rows.Add((kp.SteamId, kp.Name, null, kp.LastSeen));

        foreach (var r in rows.OrderBy(x => x.conn == null).ThenBy(x => x.name ?? "~", StringComparer.OrdinalIgnoreCase))
        {
            var id = r.id;
            var conn = r.conn;
            bool always = allowed.Contains(id);
            string mode;
            if (conn != null && conn.State == SuitAiAccess.State.Pending) mode = "<color=#FFA040>ASKING</color>";
            else if (always) mode = "<color=#7DDC7D>ON</color>";
            else if (conn != null && conn.State == SuitAiAccess.State.Allowed) mode = "<color=#7DDC7D>ON (THIS JOIN)</color>";
            else mode = "<color=#9AA3B2>OFF</color>";
            string where = conn != null ? "<color=#7DDC7D>online</color>"
                : r.seen > DateTime.MinValue ? "offline  ·  last seen " + r.seen.ToString("MMM d h:mm tt", CultureInfo.InvariantCulture) : "offline  ·  never seen here";
            var name = string.IsNullOrEmpty(r.name) ? "Unknown player" : Ui.Escape(r.name);

            var row = Ui.Rect("Player", _listContent);
            Ui.Row(row, 8 * k);
            Ui.Layout(row, minH: h * 1.15f, prefH: h * 1.15f, flexH: 0);

            if (_confirmForget == id)
            {
                var t = Ui.Text(row, $"Forget {name}? This also turns host mode off for them.", GameStyle.SmallSize, new Color(1f, 0.8f, 0.75f), TextAlignmentOptions.MidlineLeft);
                Ui.Layout(t, flexW: 1);
                var yes = Ui.Button(row, "Forget", () => { SuitAiPlayers.Forget(id); _confirmForget = 0; _listDirty = true; }, Ui.Tone.Danger);
                yes.Layout.preferredWidth = 120 * k;
                var no = Ui.Button(row, "Cancel", () => { _confirmForget = 0; _listDirty = true; });
                no.Layout.preferredWidth = 110 * k;
                continue;
            }

            var ver = conn != null ? SuitAiNet.ClientVersion(conn.Sender.Key) : null;
            if (ver != null && ver != SuitAiMod.Version) where += $"  ·  <color=#FFA040>Suit AI {Ui.Escape(ver)}, update needed</color>";
            var label = Ui.Text(row, $"{name}  <color=#8A93A3>Steam {id}</color>\n<size=75%><color=#8A93A3>{where}  ·  host mode </color>{mode}</size>",
                GameStyle.SmallSize, GameStyle.TextColor, TextAlignmentOptions.MidlineLeft);
            Ui.Layout(label, flexW: 1);

            if (conn != null && conn.State == SuitAiAccess.State.Pending)
            {
                var once = Ui.Button(row, "This join", () => { SuitAiAccess.Accept(conn, false); _listDirty = true; }, Ui.Tone.Accent);
                once.Layout.preferredWidth = 140 * k;
                var alw = Ui.Button(row, "Always", () => { SuitAiAccess.Accept(conn, true); _listDirty = true; }, Ui.Tone.Blue);
                alw.Layout.preferredWidth = 120 * k;
                var deny = Ui.Button(row, "Deny", () => { SuitAiAccess.Deny(conn); _listDirty = true; }, Ui.Tone.Danger);
                deny.Layout.preferredWidth = 110 * k;
                continue;
            }

            bool on = always || (conn != null && conn.State == SuitAiAccess.State.Allowed);
            if (on && !always)
            {
                var alw = Ui.Button(row, "Always", () => { SuitAiAccess.SetHostMode(id, true); _listDirty = true; }, Ui.Tone.Blue);
                alw.Layout.preferredWidth = 120 * k;
            }
            var toggle = Ui.Button(row, on ? "Turn off" : "Turn on", () => { SuitAiAccess.SetHostMode(id, !on); _listDirty = true; },
                on ? Ui.Tone.Danger : Ui.Tone.Accent);
            toggle.Layout.preferredWidth = 130 * k;
            if (conn == null)
            {
                var forget = Ui.Button(row, "Forget", () => { _confirmForget = id; _listDirty = true; });
                forget.Layout.preferredWidth = 110 * k;
            }
        }

        // Joined players whose Steam ID is not verified here: no Suit AI mod, an old version, or still checking.
        var verifiedConns = new HashSet<long>(online.Select(c => c.Sender.Key));
        foreach (var client in NetworkBase.Clients.ToList())
        {
            if (verifiedConns.Contains(client.connectionId)) continue;
            var c = SuitAiAccess.ForConnection(client.connectionId);
            var v = SuitAiNet.ClientVersion(client.connectionId);
            string why = v != null && v != SuitAiMod.Version ? $"Suit AI {v}, update needed (you have {SuitAiMod.Version})"
                : c == null ? "no Suit AI, or not linked yet"
                : c.State == SuitAiAccess.State.Verifying ? "checking Steam ID"
                : c.State == SuitAiAccess.State.Failed ? "Steam check failed: " + (c.Reason ?? "") : "not verified";
            var t = Ui.Text(_listContent, $"{Ui.Escape(client.name ?? "player")}  <color=#8A93A3>online  ·  {Ui.Escape(why)}</color>", GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.MidlineLeft);
            Ui.Layout(t, minH: h, prefH: h);
        }

        if (rows.Count == 0 && NetworkBase.Clients.Count == 0)
            Ui.Text(_listContent, "No players yet. Players appear here once Suit AI has checked their Steam ID.", GameStyle.SmallSize, GameStyle.DimColor, TextAlignmentOptions.Center);
    }

    // ---------- markdown → TMP rich text ----------

    private static readonly Regex Heading = new Regex(@"^\s*(#{1,6})\s+(.*)$");
    private static readonly Regex Bullet = new Regex(@"^(\s*)[-*+]\s+");
    private static readonly Regex Bold = new Regex(@"\*\*(.+?)\*\*");
    private static readonly Regex Code = new Regex(@"`([^`]+)`");

    private static string Markdown(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder();
        bool inCode = false;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```")) { inCode = !inCode; continue; }
            var line = Ui.Escape(raw);
            if (inCode) { sb.Append("<color=#9FD3FF>").Append(line).Append("</color>\n"); continue; }
            var h = Heading.Match(line);
            if (h.Success) { sb.Append("<b><color=#FF8A3D>").Append(Inline(h.Groups[2].Value)).Append("</color></b>\n"); continue; }
            var b = Bullet.Match(line);
            if (b.Success)
            {
                var indent = 1 + b.Groups[1].Value.Length / 2;
                line = $"<indent={indent}em><space=-0.8em>•<space=0.4em>" + line.Substring(b.Length) + "</indent>";
            }
            sb.Append(Inline(line)).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static string Inline(string s)
    {
        s = Code.Replace(s, "<color=#9FD3FF>$1</color>");
        return Bold.Replace(s, "<b>$1</b>");
    }
}
