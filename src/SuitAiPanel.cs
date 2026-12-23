using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Assets.Scripts;
using Assets.Scripts.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// The Suit AI window in the mod's own "Suit HUD" style (see docs/ui-facelift.md). Colours come from
/// <see cref="Theme"/>; the game supplies only its font and canvas.
/// Registers as an IModal while open so the game keeps the cursor free, like the Stationpedia.
/// Pinned (PIN in the header): the window stays on screen while the player walks. It frees the cursor only while it
/// has focus. Holding the game's Mouse Control key (Left Alt by default) frees the cursor as usual; a click on the
/// window then gives it focus, and a click outside it gives control back to the game.
/// </summary>
public sealed partial class SuitAiPanel : MonoBehaviour, IModal
{
    private const string InputStateKey = "SuitAI";

    public static SuitAiPanel Instance { get; private set; }
    // The game re-checks this every frame (MouseModeController.Check): while pinned and not focused, the cursor stays
    // locked so the player can walk, look and use their hands.
    public bool UnlockCursor => _open && (!Pinned || _focused);
    private static bool Pinned => SuitAiConfig.Pinned.Value;
    private bool _focused, _clickOutside;
    /// <summary>Open and taking the player's input (not pinned in the background).</summary>
    private bool HasFocus => _open && (!Pinned || _focused);

    private ISuitAi _ai;
    private SuitAiController _local;
    private RemoteSuitAi _remote;
    private bool _open, _built, _wasBusy, _sendRequested, _forceScroll, _dirty, _listDirty, _settingsOpen, _icOpen, _settingsDirty;
    private string _folderError; // why the last Read folders ADD failed
    private float _anim;
    private int _lastApprovals;
    private readonly HashSet<ulong> _accessToasted = new HashSet<ulong>();

    private enum Popup { None, Sessions, Players, Alerts }
    private Popup _popup;
    private SessionInfo _renaming, _confirmDelete;
    private ulong _confirmForget;

    // UI
    private GameObject _canvasGo;
    private RectTransform _window;
    private CanvasGroup _group;
    private Image _statusDot;
    private TextMeshProUGUI _status;
    private LayoutElement _statusLayout;
    private sealed class Meter
    {
        public RectTransform Bar;
        public Image Fill;
        public TextMeshProUGUI Label, Detail;
        public LayoutElement Holder, DetailLayout;
        public string Full = "", Short = ""; // with and without the reset time or token count
    }
    private string _metersKey;
    private bool _resizing;
    private Meter _five, _seven, _context;
    private Ui.Btn _pinBtn;
    private Ui.Btn _sessionBtn, _tempBtn, _newBtn, _aiBtn, _writesBtn, _sendBtn, _icBtn, _gearBtn, _stormBtn, _alertsBtn;
    private string _stormLine; // answer to a STORM press, shown in the status line for a while
    private float _stormLineUntil;
    private int _playersVersion = -1;
    private string _sessionsKey = "";
    private ScrollRect _chatScroll, _listScroll;
    private RectTransform _chatContent, _listContent, _chatBox;
    private RectTransform _settingsPane, _settingsNav, _settingsContent, _usageRow, _inputRow, _nextGroup;
    private ScrollRect _settingsScroll;
    private string _section = "PANEL"; // the settings section on show
    private DropMenu _menu;
    private Ui.Btn _menuOwner; // lit while its menu is open
    private Ui.Tone _menuOwnerTone; // its tone before that
    private IcView _icView;
    private TextMeshProUGUI _emptyHint;
    private RectTransform _staleBar;
    private TMP_InputField _input;
    private Toasts _toasts;
    private RectTransform _accessBar;
    private int _accessVersion = -1;
    private Vector2? _savedPos, _savedSize;
    private float _k = 1f; // spacing scale relative to the game font size
    private int _tableChars = 60, _themeVersion = -1;

    private sealed class EntryView
    {
        public GameObject Root;
        public TextMeshProUGUI Text;
        public GameObject Buttons;
        public Ui.Btn Copy;
        public Ui.Btn Speak;
        public int Version = -1;
        // A run of tool steps: one collapsed line, expandable.
        public Ui.Btn StepsHeader;
        public TextMeshProUGUI StepsDetail;
        public bool Expanded;
        public string StepsKey;
    }
    private readonly Dictionary<ChatEntry, EntryView> _views = new Dictionary<ChatEntry, EntryView>();
    private SessionInfo _viewSession;
    private ChatEntry _speakingEntry;
    private Ui.Btn _speakLabelBtn;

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
        try { AlertBus.Flush(); } catch { }
        try { SaveWindow(true); } catch { }
        SettingsBackup.Flush();
        try { IcPrompts.Shutdown(); } catch { }
        SuitVoice.Shutdown();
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
        _wasBusy = _ai.Busy;
        _dirty = _listDirty = _forceScroll = true;
    }

    private void Update()
    {
        // Each step is isolated so one failure (logged once) cannot stop the hotkey or the panel.
        Guard("backend", PickBackend);
        Guard("host relay", SuitAiHost.Update);
        Guard("remote", () => _remote?.Update());
        Guard("update", () => _local.Update());
        Guard("voice", SuitVoice.Pump);
        Guard("suit tools", SuitMcp.Pump);
        Guard("gateway pipes", GatewayPipe.Pump);
        Guard("ic alerts", IcAlerts.Pump);
        Guard("ic prompts", IcPrompts.Pump);
        Guard("alerts", AlertBus.Update);
        Guard("settings backup", SettingsBackup.Tick);

        if (_built && !_canvasGo)
        {
            _built = false;
            if (_open) Close();
            _views.Clear();
            _viewSession = null;
            _accessVersion = -1;
        }
        // Back at the main menu, or the server connection is gone: nothing left for the panel to work on.
        if (_open && !InWorld()) Close();
        if (_built && Theme.Refresh()) Guard("palette", Rebuild);
        if (!_built && InGame()) TryBuild();

        bool pressed;
        try { pressed = HotkeyDown(SuitAiConfig.Hotkey.Value); }
        catch { pressed = false; }
        bool stormPressed;
        try { stormPressed = HotkeyDown(SuitAiConfig.StormHotkey.Value) && CanOpen(); }
        catch { stormPressed = false; }
        if (stormPressed) StormCheck.Start(true);

        if (pressed)
        {
            // Pinned in the background: the hotkey gives the panel focus, so the player can type straight away.
            if (_open && !HasFocus) Focus(true);
            else if (_open) Close();
            else if (CanOpen()) Open();
            else Log.Info($"Hotkey ignored: inGame={InGame()} built={_built} inputState={SafeInputState()}");
        }

        if (_sendRequested)
        {
            _sendRequested = false;
            SendInput();
        }

        if (!_built) { _wasBusy = _ai.Busy; return; }
        Guard("storm", UpdateStorm);
        Guard("alerts", UpdateAlerts);
        Guard("voice auto", UpdateVoice);
        Guard("voice button", UpdateSpeakButton);
        _wasBusy = _ai.Busy;
        Guard("ic view", () =>
        {
            _icView.Sync(_ai.Active);
            _icView.Update();
            IcWatch.ClientTick(_open ? _icView.Watched() : Enumerable.Empty<long>());
        });
        if (_accessVersion != SuitAiAccess.Version) RebuildAccess();
        if (_popup == Popup.Players && _playersVersion != SuitAiAccess.Version) _listDirty = true;
        if (_open && _popup == Popup.Alerts && AlertListStale()) _listDirty = true;
        // Through the host, delete and rename take effect when the host's reply arrives, after the list was rebuilt.
        // Rebuild when the list changes; not while a name is being typed, which a rebuild would reset.
        if (_open && _popup == Popup.Sessions && _renaming == null && SessionsKey() != _sessionsKey) _listDirty = true;
        Guard("prompts settings", UpdatePrompts);
        if (!_open) return;
        Guard("pin", UpdatePin);
        Guard("window", () => SaveWindow(false));

        if (_anim < 1f)
        {
            _anim = Mathf.Min(1f, _anim + Time.unscaledDeltaTime / 0.14f);
            float e = 1f - (1f - _anim) * (1f - _anim);
            _group.alpha = e;
            _window.localScale = Vector3.one * Scale * Mathf.Lerp(0.965f, 1f, e);
        }
        RefreshChrome();
    }

    private void LateUpdate()
    {
        if (!_open || !_built) return;
        int chars = TableChars();
        // Laying out every table again is slow, so it waits until the mouse lets go of the window's corner.
        if (chars != _tableChars && !_resizing)
        {
            _tableChars = chars;
            foreach (var v in _views.Values) v.Version = -1; // tables re-laid out for the new width
            _dirty = true;
        }
        if (_dirty)
        {
            bool stick = _forceScroll || _chatScroll.verticalNormalizedPosition <= 0.02f;
            _dirty = false;
            SyncChat();
            if (stick) ScrollToBottom();
        }
        // A rebuild between press and release would destroy the button under the mouse, and the click with it.
        if (_listDirty && !(_popup == Popup.Alerts && MouseBusy)) { _listDirty = false; RebuildList(); }
        if (_settingsDirty) { _settingsDirty = false; RebuildSettings(); }
    }

    private static bool MouseBusy => UnityEngine.Input.GetMouseButton(0) || UnityEngine.Input.GetMouseButtonUp(0);

    private static float Scale => Mathf.Clamp(SuitAiConfig.UiScale.Value, 0.6f, 1.6f);

    private static bool InGame()
    {
        try { return GameManager.GameState == Assets.Scripts.GridSystem.GameState.Running; }
        catch { return false; }
    }

    /// <summary>In a loaded game, paused or not. False at the main menu and on loading screens.</summary>
    private static bool InWorld()
    {
        try
        {
            var state = GameManager.GameState;
            return state == Assets.Scripts.GridSystem.GameState.Running || state == Assets.Scripts.GridSystem.GameState.Paused;
        }
        catch { return false; }
    }

    // The game font lacks ● ▼ ■, so use the bullet it has and a rotated chevron.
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

    // KeyboardShortcut.IsDown also fails while any other key reads as held. Unity can keep a key held after
    // Alt+Tab or a screenshot shortcut, which blocked F6 until that key was pressed again, and it blocked F6
    // while walking. Only the shortcut's own keys count here.
    private static bool HotkeyDown(BepInEx.Configuration.KeyboardShortcut k)
    {
        var input = BepInEx.UnityInput.Current;
        if (k.MainKey == KeyCode.None || !input.GetKeyDown(k.MainKey)) return false;
        foreach (var m in k.Modifiers)
            if (!input.GetKey(m)) return false;
        return true;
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

    /// <summary>Open and taking input. A pinned panel in the background does not count, so Enter opens the game's chat.</summary>
    public static bool IsOpen => Instance != null && Instance.HasFocus;

    public static bool ConsumeEscape()
    {
        var p = Instance;
        if (p == null || !p.HasFocus) return false;
        if (p._menu != null) { p.CloseMenu(); return true; }
        if (SelectableText.HasSelection) { SelectableText.ClearActive(); return true; }
        if (p._popup != Popup.None) { p.SetPopup(Popup.None); p.FocusInput(); return true; }
        if (p._settingsOpen) { p.SetSettings(false); p.FocusInput(); return true; }
        if (Pinned) { p.Unfocus(); return true; }
        p.Close();
        return true;
    }

    private void Open()
    {
        if (!_built && !TryBuild()) { Log.Warn("Panel could not be built yet."); return; }
        _open = true;
        _resizing = false;
        _focused = true;
        _clickOutside = false;
        _anim = 0f;
        _group.alpha = 0f;
        _window.gameObject.SetActive(true);
        _window.SetAsLastSibling();
        ClampWindow();
        try { MouseModeController.AddModal(this); }
        catch (Exception e) { Log.Warn("AddModal failed: " + e.Message); }
        _toasts.RemoveWhere(k => k == "reply"); // seen
        AlertsSeen();
        _dirty = true;
        _forceScroll = true;
        SetPopup(Popup.None);
        FocusInput();
    }

    private void Close()
    {
        _open = false;
        _focused = false;
        if (_group) _group.blocksRaycasts = true;
        SetPopup(Popup.None);
        if (_settingsOpen) SetSettings(false); // F6 opens on the chat
        SelectableText.ClearActive();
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

    // ---------- pin ----------

    private void UpdatePin()
    {
        if (!Pinned)
        {
            if (!_focused) AlertsSeen(); // unpinned in the background: a normal open panel now
            _focused = true;
            _clickOutside = false;
            _group.blocksRaycasts = true;
            return;
        }
        // The game's input module reads the mouse at the crosshair while the cursor is locked, so a background
        // window would catch clicks meant for the game. It takes clicks only while the cursor is free.
        bool cursorFree = UnityEngine.Cursor.visible;
        _group.blocksRaycasts = _focused || cursorFree;

        var over = PointerOverWindow();
        if (!_focused)
        {
            if (cursorFree && UnityEngine.Input.GetMouseButtonDown(0) && over) Focus(false);
            return;
        }
        // Focused: a click outside the window gives control back. Act on release, so the press is not also
        // the game's primary action once the cursor locks.
        if (UnityEngine.Input.GetMouseButtonDown(0) && !over) _clickOutside = true;
        if (_clickOutside && !UnityEngine.Input.GetMouseButton(0)) { _clickOutside = false; Unfocus(); }
    }

    private bool PointerOverWindow()
    {
        var canvas = _window.GetComponentInParent<Canvas>();
        var root = canvas ? canvas.rootCanvas : null;
        Camera cam = root && root.renderMode != RenderMode.ScreenSpaceOverlay ? root.worldCamera : null;
        return RectTransformUtility.RectangleContainsScreenPoint(_window, UnityEngine.Input.mousePosition, cam);
    }

    private void Focus(bool typing)
    {
        if (!_open) return;
        _focused = true;
        _clickOutside = false;
        _group.blocksRaycasts = true;
        AlertsSeen();
        if (typing) FocusInput();
    }

    /// <summary>Pinned: stay on screen but give the keyboard and mouse back to the game.</summary>
    private void Unfocus()
    {
        _focused = false;
        _clickOutside = false;
        SetPopup(Popup.None);
        SelectableText.ClearActive();
        try
        {
            var es = EventSystem.current;
            if (es && es.currentSelectedGameObject && es.currentSelectedGameObject.transform.IsChildOf(_window))
                es.SetSelectedGameObject(null);
            if (_input) _input.DeactivateInputField();
            KeyManager.RemoveInputState(InputStateKey);
        }
        catch (Exception e) { Log.Warn("Unfocus cleanup failed: " + e.Message); }
    }

    /// <summary>The game's Mouse Control key (frees the cursor while held). Players can rebind it.</summary>
    private static string MouseControlKey()
    {
        try { return KeyMap.MouseControl.ToString(); }
        catch { return "LeftAlt"; }
    }

    private void TogglePin()
    {
        SuitAiConfig.Pinned.Value = !SuitAiConfig.Pinned.Value;
        _focused = true; // pinning keeps focus until the player clicks outside; unpinning is the normal open panel
        _clickOutside = false;
    }

    // ---------- build ----------

    private bool TryBuild()
    {
        try
        {
            GameStyle.TryResolve();
            Theme.Refresh();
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

    /// <summary>A new palette: build everything again with the new colours, keeping what was open.</summary>
    private void Rebuild()
    {
        bool wasOpen = _open, wasFocused = _focused, wasSettings = _settingsOpen;
        float scroll = wasSettings && _settingsScroll ? _settingsScroll.verticalNormalizedPosition : 1f;
        var typed = _input ? _input.text : "";
        if (_open) Close();
        if (_window) { _savedPos = _window.anchoredPosition; _savedSize = _window.sizeDelta; }
        if (_canvasGo) DestroyImmediate(_canvasGo);
        _canvasGo = null;
        _built = false;
        _views.Clear();
        _viewSession = null;
        _accessVersion = -1;
        if (!TryBuild()) return;
        _input.text = typed;
        if (!wasOpen) return;
        Open();
        // A colour or opacity pick should look like a change, not like the panel closing and opening again.
        _anim = 1f;
        _group.alpha = 1f;
        _window.localScale = Vector3.one * Scale;
        if (wasSettings)
        {
            SetSettings(true);
            _settingsDirty = false;
            RebuildSettings();
            Canvas.ForceUpdateCanvases();
            _settingsScroll.verticalNormalizedPosition = scroll;
        }
        if (!wasFocused) Unfocus();
    }

    // Window position and size, kept in the settings file. Written once the mouse is let go, not on every drag step.
    private bool _windowMoved;

    private void SaveWindow(bool now)
    {
        if (!_windowMoved || !_window || (!now && MouseBusy)) return;
        _windowMoved = false;
        var p = _window.anchoredPosition;
        var s = _window.sizeDelta;
        SuitAiConfig.WindowRect.Value = string.Join(", ", new[] { p.x, p.y, s.x, s.y }.Select(v => Mathf.Round(v).ToString("0", CultureInfo.InvariantCulture)));
    }

    private void LoadWindow()
    {
        if (_savedPos != null || _savedSize != null) return;
        var parts = (SuitAiConfig.WindowRect.Value ?? "").Split(',');
        if (parts.Length != 4) return;
        var v = new float[4];
        for (int i = 0; i < 4; i++)
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !(Mathf.Abs(v[i]) < 20000f)) return;
        // Open() moves and shrinks it to fit the screen.
        _savedPos = new Vector2(v[0], v[1]);
        _savedSize = new Vector2(Mathf.Max(MinWindow.x, v[2]), Mathf.Max(MinWindow.y, v[3]));
    }

    private static readonly Vector2 MinWindow = new Vector2(640, 420);

    private void Build()
    {
        _themeVersion = Theme.Version;
        _k = Mathf.Max(0.6f, GameStyle.BodySize / 22f);
        float k = _k;
        SelectableText.HighlightColor = Theme.WithAlpha(Theme.Accent, 0.30f);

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

        _toasts = new Toasts(canvasRt);

        // Window: dark glass, 1px line, corner brackets.
        _window = Ui.Rect("SuitAI Window", canvasRt);
        _window.anchorMin = _window.anchorMax = new Vector2(0.5f, 0.5f);
        _window.pivot = new Vector2(0f, 1f);
        LoadWindow();
        var size = _savedSize ?? new Vector2(Mathf.Clamp(GameStyle.DefaultSize.x * 1.05f, 720f, 1500f), Mathf.Clamp(GameStyle.DefaultSize.y * 0.9f, 480f, 1300f));
        _window.sizeDelta = size;
        _window.anchoredPosition = _savedPos ?? new Vector2(-size.x / 2f, size.y / 2f);
        _window.localScale = Vector3.one * Scale;
        Ui.Box(_window, Theme.Bg, Theme.Line);
        var brackets = Ui.Rect("Brackets", _window);
        Ui.Stretch(brackets, -3, -3, -3, -3);
        brackets.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        var bImg = brackets.gameObject.AddComponent<Image>();
        bImg.sprite = Sprites.Brackets;
        bImg.type = Image.Type.Sliced;
        bImg.fillCenter = false;
        bImg.color = Theme.WithAlpha(Theme.Accent, 0.75f);
        bImg.raycastTarget = false;

        _group = _window.gameObject.AddComponent<CanvasGroup>();
        Ui.Column(_window, 8 * k, new RectOffset((int)(14 * k), (int)(14 * k), (int)(10 * k), (int)(10 * k)));

        BuildHeader(k);
        BuildAccess(k);
        BuildBody(k);
        BuildStale(k);
        BuildAsk(k);
        BuildInput(k);
        BuildUsage(k);
        BuildResizeHandles(k);

        _window.gameObject.SetActive(false);
        _settingsDirty = true;
        Log.Info($"Panel built (palette {Theme.Current.Id}).");
    }

    private float ChipH => GameStyle.SmallSize * 1.9f;

    private void BuildHeader(float k)
    {
        var bar = Ui.Rect("Header", _window);
        Ui.Row(bar, 6 * k, expandHeight: false);
        float h = ChipH;
        Ui.Layout(bar, minH: h + 6 * k, prefH: h + 6 * k, flexH: 0);
        var hit = bar.gameObject.AddComponent<Image>();
        hit.color = new Color(0, 0, 0, 0.001f);
        var mover = bar.gameObject.AddComponent<DragMover>();
        mover.Target = _window;
        mover.Changed = () => { ClampWindow(); _savedPos = _window.anchoredPosition; _windowMoved = true; };

        var title = Ui.Text(bar, "SUIT·AI", GameStyle.BodySize * 1.05f, Theme.Accent, TextAlignmentOptions.MidlineLeft, false, "Title");
        title.characterSpacing = 12f;
        title.fontStyle = FontStyles.Bold;
        Ui.Layout(title, minW: title.preferredWidth + 6 * k, prefW: title.preferredWidth + 6 * k);

        var dot = Ui.Rect("StatusDot", bar);
        _statusDot = dot.gameObject.AddComponent<Image>();
        _statusDot.sprite = Sprites.Dot;
        _statusDot.raycastTarget = false;
        Ui.Layout(_statusDot, minW: 8 * k, prefW: 8 * k, minH: 8 * k, prefH: 8 * k);
        _status = Ui.Text(bar, "", GameStyle.SmallSize * 0.9f, Theme.Dim, TextAlignmentOptions.MidlineLeft, false, "Status");
        _status.characterSpacing = 4f;
        _status.overflowMode = TextOverflowModes.Ellipsis;
        _statusLayout = Ui.Layout(_status, minW: 70 * k, prefW: 110 * k);

        _sessionBtn = Chip(bar, "", () => SetPopup(_popup == Popup.Sessions ? Popup.None : Popup.Sessions), Ui.Tone.Normal, "Session");
        _sessionBtn.Label.overflowMode = TextOverflowModes.Ellipsis;
        _sessionBtn.Layout.flexibleWidth = 0.0001f;
        Ui.AddArrow(_sessionBtn, k);

        // A small button of its own at the left of the session button: a click on the word switches the open chat.
        _tempBtn = Ui.Button(_sessionBtn.Button.transform, "", () =>
        {
            var s = _ai.Active;
            if (s != null) _ai.SetTemp(s, !s.Temp);
        }, Ui.Tone.Warn, GameStyle.SmallSize * 0.8f, name: "Temp");
        var tempRt = (RectTransform)_tempBtn.Button.transform;
        tempRt.anchorMin = new Vector2(0, 0);
        tempRt.anchorMax = new Vector2(0, 1);
        tempRt.pivot = new Vector2(0, 0.5f);
        tempRt.anchoredPosition = new Vector2(3 * k, 0);
        _tempBtn.Button.gameObject.SetActive(false);

        _newBtn = Chip(bar, "+ NEW", () => { _ai.NewSession(); SetPopup(Popup.None); SetSettings(false); FocusInput(); }, Ui.Tone.Accent, "New");
        _newBtn.FitWidth(10 * k);

        var spacer = Ui.Rect("Spacer", bar);
        Ui.Layout(spacer, flexW: 1, minW: 6 * k);

        _alertsBtn = Chip(bar, "ALERTS", () => SetPopup(_popup == Popup.Alerts ? Popup.None : Popup.Alerts), Ui.Tone.Normal, "Alerts");
        _alertsBtn.FitWidth(10 * k);
        _stormBtn = Chip(bar, "STORM", () => StormCheck.Start(true), Ui.Tone.Normal, "Storm");
        _stormBtn.FitWidth(10 * k);
        _icBtn = Chip(bar, "IC", () => SetIc(_settingsOpen || !_icOpen), Ui.Tone.Normal, "IC");
        _icBtn.FitWidth(12 * k, 52 * k);
        _pinBtn = Chip(bar, "PIN", TogglePin, Ui.Tone.Normal, "Pin");
        _pinBtn.FitWidth(10 * k, 44 * k);

        _gearBtn = Ui.IconButton(bar, Sprites.Sliders, () => { SetSettings(!_settingsOpen); FocusInput(); }, h, Ui.Tone.Normal, "Settings");
        var close = Ui.IconButton(bar, Sprites.Cross, Close, h, Ui.Tone.Ghost, "Close");
        _ = close;
    }

    private const float ChatMinW = 340f;

    private Ui.Btn Chip(Transform parent, string label, Action onClick, Ui.Tone tone, string name)
    {
        var b = Ui.Button(parent, label, onClick, tone, GameStyle.SmallSize * 0.85f, name: name);
        b.Layout.preferredHeight = b.Layout.minHeight = ChipH;
        return b;
    }

    // Host only: one row per joining player waiting for Suit AI access.
    private void BuildAccess(float k)
    {
        _accessBar = Ui.Rect("Access", _window);
        Ui.Column(_accessBar, 6 * k);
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
        float h = ChipH;
        string dim = Theme.Hex(Theme.Dim);
        foreach (var c in waiting)
        {
            var conn = c;
            var card = Ui.Rect("Request", _accessBar);
            Ui.LeftBar(card, Theme.WithAlpha(Color.Lerp(Theme.Current.Bg, Theme.Warn, 0.12f), 1f), Theme.Warn);
            Ui.Row(card, 8 * k, new RectOffset((int)(14 * k), (int)(10 * k), (int)(6 * k), (int)(6 * k)), TextAnchor.MiddleLeft, false);
            Ui.Layout(card, minH: h + 14 * k, prefH: h + 14 * k);
            var steamName = string.IsNullOrEmpty(c.SteamName) ? "" : Ui.Escape(c.SteamName);
            var gameName = Ui.Escape(c.GameName ?? "");
            var who = steamName.Length > 0 && steamName != gameName ? $"{steamName} <color={dim}>(in game: {gameName})</color>" : (steamName.Length > 0 ? steamName : gameName);
            var label = Ui.Text(card, $"{who}  <color={dim}>Steam {c.SteamId}</color>\nwants to use your Suit AI", GameStyle.SmallSize, Theme.Text);
            Ui.Layout(label, flexW: 1);
            var accept = Chip(card, "ACCEPT", () => SuitAiAccess.Accept(conn, false), Ui.Tone.Accent, "Accept");
            accept.FitWidth(12 * k);
            var always = Chip(card, "ALWAYS", () => SuitAiAccess.Accept(conn, true), Ui.Tone.Normal, "Always");
            always.FitWidth(12 * k);
            var deny = Chip(card, "DENY", () => SuitAiAccess.Deny(conn), Ui.Tone.Danger, "Deny");
            deny.FitWidth(12 * k);
        }
    }

    private void BuildBody(float k)
    {
        var body = Ui.Rect("Body", _window);
        Ui.Layout(body, flexH: 1, minH: 120);
        var row = Ui.Row(body, 8 * k, expandHeight: true);
        row.childForceExpandHeight = true;

        _chatBox = Ui.Rect("ChatBox", body);
        Ui.Layout(_chatBox, flexW: 1, minW: ChatMinW * k);
        Ui.Box(_chatBox, Theme.Pane(Color.Lerp(Theme.Current.Bg, Color.black, 0.25f)), Theme.Faint);

        var chatHost = Ui.Rect("Chat", _chatBox);
        Ui.Stretch(chatHost, 4 * k, 4 * k, 4 * k, 4 * k);
        _chatScroll = Ui.Scroll(chatHost, out _chatContent);
        Ui.Column(_chatContent, 10 * k, new RectOffset((int)(12 * k), (int)(14 * k), (int)(10 * k), (int)(10 * k)));

        var key = SuitAiConfig.Hotkey.Value.ToString();
        _emptyHint = Ui.Text(_chatContent, $"Suit AI online. Ask about your base, devices or IC code.\nEnter sends  ·  Shift+Enter new line  ·  Esc or {key} closes\n/clear empties this chat",
            GameStyle.SmallSize, Theme.Dim, TextAlignmentOptions.Center, true, "Hint");

        var listHost = Ui.Rect("List", _chatBox);
        Ui.Stretch(listHost, 4 * k, 4 * k, 4 * k, 4 * k);
        _listScroll = Ui.Scroll(listHost, out _listContent);
        Ui.Column(_listContent, 6 * k, new RectOffset((int)(10 * k), (int)(14 * k), (int)(10 * k), (int)(10 * k)));
        listHost.gameObject.SetActive(false);

        // The settings page takes the whole body while open: sections on the left, the chosen one on the right.
        _settingsPane = Ui.Rect("Settings", body);
        Ui.Box(_settingsPane, Theme.Pane(Theme.Raised), Theme.Line);
        Ui.Layout(_settingsPane, flexW: 1);
        float navW = 150 * k;
        _settingsNav = Ui.Rect("Sections", _settingsPane);
        _settingsNav.anchorMin = new Vector2(0, 0);
        _settingsNav.anchorMax = new Vector2(0, 1);
        _settingsNav.pivot = new Vector2(0, 0.5f);
        _settingsNav.sizeDelta = new Vector2(navW, 0);
        _settingsNav.anchoredPosition = Vector2.zero;
        Ui.Column(_settingsNav, 2 * k, new RectOffset((int)(4 * k), (int)(4 * k), (int)(8 * k), (int)(8 * k)));
        var navLine = Ui.Rect("NavLine", _settingsPane);
        navLine.anchorMin = new Vector2(0, 0);
        navLine.anchorMax = new Vector2(0, 1);
        navLine.sizeDelta = new Vector2(1, 0);
        navLine.anchoredPosition = new Vector2(navW, 0);
        Ui.Fill(navLine, Theme.Line).raycastTarget = false;
        var sHost = Ui.Rect("Scroll", _settingsPane);
        Ui.Stretch(sHost, navW + 2, 2, 2, 2);
        _settingsScroll = Ui.Scroll(sHost, out _settingsContent);
        Ui.Column(_settingsContent, 2 * k, new RectOffset((int)(18 * k), (int)(18 * k), (int)(10 * k), (int)(10 * k)));
        _settingsPane.gameObject.SetActive(_settingsOpen);
        _chatBox.gameObject.SetActive(!_settingsOpen);

        _icView = new IcView(body, k);
        if (SuitAiConfig.IcWidth.Value > 0) _icView.Width = SuitAiConfig.IcWidth.Value;
        BuildIcSplitter(body, k);
        _icView.SetVisible(_icOpen && !_settingsOpen);
        _icView.Sync(_ai.Active);
    }

    // Drag handle in the gap between the chat and the IC view. Sits on the IC view's left edge, so it shows and hides with it.
    private void BuildIcSplitter(RectTransform body, float k)
    {
        var handle = Ui.Rect("Splitter", _icView.Root);
        handle.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        handle.anchorMin = new Vector2(0, 0);
        handle.anchorMax = new Vector2(0, 1);
        handle.pivot = new Vector2(0.5f, 0.5f);
        handle.sizeDelta = new Vector2(14 * k, 0);
        handle.anchoredPosition = new Vector2(-4 * k, 0);
        handle.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0.001f);

        var grip = Ui.Rect("Grip", handle);
        grip.anchorMin = grip.anchorMax = new Vector2(0.5f, 0.5f);
        grip.sizeDelta = new Vector2(Mathf.Max(2f, 2 * k), 48 * k);
        var gripImg = Ui.Fill(grip, Theme.Line);
        gripImg.raycastTarget = false;

        var s = handle.gameObject.AddComponent<PaneSplitter>();
        s.Space = body;
        s.Grip = gripImg;
        s.Normal = Theme.Line;
        s.Hot = Theme.Accent;
        s.GetWidth = () => _icView.Width;
        s.SetWidth = w =>
        {
            // Keep the chat at its minimum width.
            float max = body.rect.width - ChatMinW * k - 8 * k;
            _icView.Width = Mathf.Clamp(w, _icView.MinWidth, Mathf.Max(_icView.MinWidth, max));
        };
        s.Done = () => SuitAiConfig.IcWidth.Value = Mathf.Round(_icView.Width);
    }

    // Above the input while the open temp session is stale, so the fresh start is no surprise.
    private void BuildStale(float k)
    {
        _staleBar = Ui.Rect("Stale", _window);
        Ui.LeftBar(_staleBar, Theme.WithAlpha(Color.Lerp(Theme.Current.Bg, Theme.Warn, 0.12f), 1f), Theme.Warn);
        Ui.Row(_staleBar, 8 * k, new RectOffset((int)(14 * k), (int)(10 * k), (int)(4 * k), (int)(4 * k)), TextAnchor.MiddleLeft, false);
        Ui.Layout(_staleBar, minH: ChipH + 8 * k, prefH: ChipH + 8 * k, flexH: 0);
        var label = Ui.Text(_staleBar, "This temp chat is stale. Your next message clears it first.", GameStyle.SmallSize, Theme.Text, TextAlignmentOptions.MidlineLeft);
        Ui.Layout(label, flexW: 1);
        var go = Chip(_staleBar, "CONTINUE THIS ONE", () => { _ai.ContinueStale(); FocusInput(); }, Ui.Tone.Normal, "Continue");
        go.FitWidth(12 * k);
        _staleBar.gameObject.SetActive(false);
    }

    private void BuildInput(float k)
    {
        var row = Ui.Rect("InputRow", _window);
        _inputRow = row;
        Ui.Row(row, 8 * k);
        float h = GameStyle.BodySize * 3.2f;
        Ui.Layout(row, minH: h, prefH: h, flexH: 0);

        _input = MakeInputField(row, true, "Ask the suit…");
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

        _sendBtn = Ui.Button(row, "SEND", () =>
        {
            if (_ai.Busy) { _ai.Interrupt(); SuitVoice.Stop(); }
            else SendInput();
        }, Ui.Tone.Accent, GameStyle.SmallSize, name: "Send");
        _sendBtn.Layout.preferredWidth = 110 * k;
        _sendBtn.Layout.preferredHeight = h;
    }

    private void BuildUsage(float k)
    {
        var row = Ui.Rect("Usage", _window);
        Ui.Row(row, 14 * k, expandHeight: false);
        Ui.Layout(row, minH: ChipH, prefH: ChipH, flexH: 0);
        _usageRow = row;
        _five = UsageMeter(row, "5H", k);
        _seven = UsageMeter(row, "7D", k);
        _context = UsageMeter(row, "CTX", k);

        var spacer = Ui.Rect("Spacer", row);
        Ui.Layout(spacer, flexW: 1);

        // What applies to the next message sits under SEND: which PC, model and effort, and whether writes ask first.
        var right = Ui.Rect("Next", row);
        _nextGroup = right;
        Ui.Row(right, 6 * k, expandHeight: false);
        _aiBtn = Chip(right, "", OpenAiMenu, Ui.Tone.Normal, "Ai");
        _aiBtn.Label.overflowMode = TextOverflowModes.Ellipsis;
        Ui.AddArrow(_aiBtn, k);
        _writesBtn = Chip(right, "WRITES: ASK", () => _ai.AutoApprove = !_ai.AutoApprove, Ui.Tone.Normal, "Writes");
    }

    // Label, a thin bar, and the percentage with its reset time or token count.
    private Meter UsageMeter(RectTransform row, string label, float k)
    {
        var group = Ui.Rect(label + "Meter", row);
        Ui.Row(group, 6 * k, expandHeight: false);
        Ui.Layout(group, flexW: 0, minH: GameStyle.SmallSize * 1.3f, prefH: GameStyle.SmallSize * 1.3f);

        var l = Ui.Text(group, label, GameStyle.SmallSize * 0.8f, Theme.Dim, TextAlignmentOptions.MidlineLeft, false, "Label");
        l.characterSpacing = 4f;
        Ui.Layout(l, minW: l.preferredWidth + 2, prefW: l.preferredWidth + 2);

        var holder = Ui.Rect("BarHolder", group);
        var holderLayout = Ui.Layout(holder, minW: 30 * k, prefW: 56 * k, prefH: GameStyle.SmallSize * 1.3f);
        var bar = Ui.Rect("Bar", holder);
        bar.anchorMin = new Vector2(0, 0.5f);
        bar.anchorMax = new Vector2(1, 0.5f);
        bar.sizeDelta = new Vector2(0, Mathf.Max(4f, 5f * k));
        Ui.Fill(bar, Theme.Faint);

        var f = Ui.Rect("Fill", bar);
        f.anchorMin = Vector2.zero;
        f.anchorMax = new Vector2(0, 1);
        f.offsetMin = f.offsetMax = Vector2.zero;
        var fill = Ui.Fill(f, Theme.Accent);

        var detail = Ui.Text(group, "no data yet", GameStyle.SmallSize * 0.8f, Theme.Dim, TextAlignmentOptions.MidlineLeft, false, "Detail");
        var detailLayout = Ui.Layout(detail, prefW: 60 * k);
        detail.overflowMode = TextOverflowModes.Ellipsis;

        return new Meter { Bar = bar, Fill = fill, Label = l, Detail = detail, Holder = holderLayout, DetailLayout = detailLayout };
    }

    /// <summary>u = fraction used (0..1), or null for no data.</summary>
    private static void SetMeter(Meter m, float? u, string detail)
    {
        if (u == null)
        {
            m.Fill.enabled = false;
            m.Full = detail ?? "no data yet";
            m.Short = "-";
            return;
        }
        float v = Mathf.Clamp01(u.Value);
        m.Fill.enabled = v > 0f;
        float barW = m.Bar.rect.width;
        float shown = barW > 0 ? Mathf.Max(v, v > 0f ? 3f / barW : 0f) : v;
        m.Fill.rectTransform.anchorMax = new Vector2(Mathf.Clamp01(shown), 1);
        m.Fill.color = v < 0.6f ? Theme.Accent : v < 0.85f ? Theme.Warn : Theme.Danger;
        var pct = Mathf.RoundToInt(v * 100f) + "%";
        m.Short = $"<color={Theme.Hex(Theme.Text)}>{pct}</color>";
        m.Full = string.IsNullOrEmpty(detail) ? m.Short : $"{m.Short}  ·  {detail}";
    }

    /// <summary>Shows the reset times and token count while they fit beside the buttons; only the percentages when not.</summary>
    private void FitMeters()
    {
        float k = _k, bar = 56 * k, gap = 14 * k;
        float room = _usageRow.rect.width - _aiBtn.FitWant - _writesBtn.Layout.preferredWidth - 6 * k - 4 * gap;
        var key = $"{Mathf.RoundToInt(room)}|{_five.Full}|{_seven.Full}|{_context.Full}";
        if (key == _metersKey) return;
        _metersKey = key;
        var meters = new[] { _five, _seven, _context };
        float full = 0f;
        foreach (var m in meters) full += m.Label.preferredWidth + bar + 12 * k + m.Detail.GetPreferredValues(m.Full).x + 2;
        bool small = full > room;
        foreach (var m in meters)
        {
            var text = small ? m.Short : m.Full;
            float w = m.Detail.GetPreferredValues(text).x + 2;
            m.Detail.text = text;
            m.DetailLayout.minWidth = m.DetailLayout.preferredWidth = w;
            m.Holder.preferredWidth = small ? 30 * k : bar;
        }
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
                // Keep only the field's text area; the look is our own.
                foreach (var img in go.GetComponentsInChildren<Image>(true))
                {
                    if (img.gameObject == go) continue;
                    if (field.textViewport && img.transform.IsChildOf(field.textViewport)) continue;
                    img.enabled = false;
                }
                if (field.textViewport) Ui.Stretch(field.textViewport, 12 * _k, 12 * _k, 8 * _k, 8 * _k);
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
        }
        if (field.image)
        {
            field.image.sprite = null;
            field.image.type = Image.Type.Simple;
            field.image.color = Color.white;
            field.transition = Selectable.Transition.ColorTint;
            var cb = ColorBlock.defaultColorBlock;
            var fill = Theme.Pane(Theme.Raised);
            cb.normalColor = fill;
            cb.highlightedColor = Theme.Pane(Color.Lerp(Theme.Raised, Theme.Line, 0.5f));
            cb.selectedColor = fill;
            cb.pressedColor = fill;
            cb.colorMultiplier = 1f;
            field.colors = cb;
            Ui.Outline((RectTransform)field.transform, Theme.Line);
        }
        field.caretColor = Theme.Accent;
        field.customCaretColor = true;
        field.selectionColor = Theme.WithAlpha(Theme.Accent, 0.35f);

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
            field.textComponent.color = Theme.Text;
            if (multiLine)
            {
                // Lines past the box must still be laid out (not truncated) so the field can scroll to the caret;
                // the viewport mask hides them.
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
            ph.color = Theme.Dim;
            ph.fontStyle = FontStyles.Normal;
            ph.alignment = multiLine ? TextAlignmentOptions.TopLeft : TextAlignmentOptions.MidlineLeft;
            ph.enableWordWrapping = multiLine;
        }
        field.pointSize = GameStyle.BodySize;
        return field;
    }

    // Every corner resizes. Each has two strips along the edges, as wide as the window's padding, so they never cover a button.
    private void BuildResizeHandles(float k)
    {
        foreach (var left in new[] { true, false })
        foreach (var top in new[] { true, false })
        {
            Strip(left, top, new Vector2(28 * k, 10 * k));
            Strip(left, top, new Vector2(14 * k, 28 * k));
        }

        void Strip(bool left, bool top, Vector2 size)
        {
            var handle = Ui.Rect("Resize", _window);
            handle.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            handle.anchorMin = handle.anchorMax = handle.pivot = new Vector2(left ? 0 : 1, top ? 1 : 0);
            handle.sizeDelta = size;
            handle.anchoredPosition = Vector2.zero;
            Ui.Fill(handle, new Color(0, 0, 0, 0.001f));
            var r = handle.gameObject.AddComponent<DragResizer>();
            r.Target = _window;
            r.Left = left;
            r.Top = top;
            r.Min = MinWindow;
            r.Started = () => _resizing = true;
            r.Ended = () =>
            {
                _resizing = false;
                if (!_window) return;
                ClampWindow();
                _savedSize = _window.sizeDelta;
                _savedPos = _window.anchoredPosition;
                _windowMoved = true;
            };
        }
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
        Color dot = _ai.PendingApprovals > 0 ? Theme.Warn : _ai.Busy ? Theme.Accent : Color.Lerp(Theme.Dim, Theme.Accent, 0.5f);
        if (_ai.Busy && _ai.PendingApprovals == 0) dot.a = 0.45f + 0.55f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * 3f));
        _statusDot.color = dot;
        var banner = HeaderBanner(_ai == _local && _remote != null ? _remote.RelayBanner : _ai.Banner);
        var status = _ai.PendingApprovals > 0 ? "APPROVAL" : _ai.Status.ToUpperInvariant();
        var statusText = banner == null ? status : $"{status}  <color={Theme.Hex(Theme.Warn)}>{Ui.Escape(banner)}</color>";
        if (_stormLine != null && Time.unscaledTime < _stormLineUntil) statusText = _stormLine.ToUpperInvariant();
        if (_status.text != statusText)
        {
            // The label was a fixed 110 wide, so a banner after the status (HOST PC, LINKING TO HOST) ran on under the
            // session chip. Size it to its text, up to a limit, and cut the rest with an ellipsis.
            _status.text = statusText;
            _statusLayout.preferredWidth = Mathf.Min(_status.GetPreferredValues(statusText).x + 4 * _k, 360 * _k);
        }
        _status.color = _ai.PendingApprovals > 0 ? Theme.Warn : Theme.Dim;

        bool joined = _remote != null;

        var name = _ai.Active?.Name ?? "No session";
        if (name.Length > 34) name = name.Substring(0, 33) + "…";
        bool stale = OpenChatTemp && _ai.ActiveStale;
        // Hidden for players who don't use temp sessions.
        bool showTemp = OpenChatTemp;
        bool shown = _tempBtn.Button.gameObject.activeSelf;
        if (shown != showTemp) _tempBtn.Button.gameObject.SetActive(showTemp);
        if (showTemp)
        {
            var word = _ai.Active.Temp ? "TEMP" : "KEEP";
            if (!shown || _tempBtn.Label.text != word)
            {
                _tempBtn.SetText(word);
                _tempBtn.FitWidth(6 * _k);
            }
            _tempBtn.SetTone(_ai.Active.Temp ? Ui.Tone.Warn : Ui.Tone.Accent);
            ((RectTransform)_tempBtn.Button.transform).sizeDelta = new Vector2(_tempBtn.Layout.preferredWidth, -6 * _k);
        }
        _sessionBtn.PadLeft = showTemp ? _tempBtn.Layout.preferredWidth : 0f;
        _sessionBtn.SetText(Ui.Escape(name));
        _sessionBtn.FitWidth(10 * _k);
        _sessionBtn.Layout.minWidth = 60 * _k + _sessionBtn.PadLeft;
        _sessionBtn.SetTone(_popup == Popup.Sessions ? Ui.Tone.Selected : Ui.Tone.Normal);
        _newBtn.SetInteractable(!_ai.Busy);

        bool showStale = stale && ChatShown;
        if (_staleBar.gameObject.activeSelf != showStale) _staleBar.gameObject.SetActive(showStale);

        var alias = _ai.Active?.Model ?? SuitAiConfig.DefaultModel.Value;
        var effort = _ai.Active != null ? _ai.Active.Effort : SuitAiConfig.DefaultEffort.Value;
        var pc = joined ? (SuitAiConfig.UseHostClaude ? "HOST PC  ·  " : "MY PC  ·  ") : "";
        var aiText = $"{pc}{SuitAiController.LabelFor(alias).ToUpperInvariant()}  ·  {SuitAiController.EffortLabel(effort).ToUpperInvariant()}";
        if (_aiBtn.Label.text != aiText)
        {
            _aiBtn.SetText(aiText);
            _aiBtn.FitWidth(10 * _k);
        }
        _aiBtn.FitWant = _aiBtn.Layout.preferredWidth;
        _aiBtn.Layout.minWidth = Mathf.Min(_aiBtn.FitWant, 110 * _k); // long names are cut in a narrow window
        _aiBtn.SetTone(_menuOwner == _aiBtn ? Ui.Tone.Selected : Ui.Tone.Normal);

        var stormText = StormCheck.Chip();
        if (_stormBtn.Label.text != stormText) { _stormBtn.SetText(stormText); _stormBtn.FitWidth(10 * _k); }
        var storm = StormCheck.Last?.Kind;
        _stormBtn.SetTone(storm == StormCheck.Kind.InStorm ? Ui.Tone.Danger : storm == StormCheck.Kind.Incoming ? Ui.Tone.Warn : Ui.Tone.Normal);

        RefreshAlertsChip();

        _icBtn.SetText(_icView.TabCount > 0 ? $"IC <color={Theme.Hex(Theme.Dim)}>{_icView.TabCount}</color>" : "IC");
        _icBtn.FitWidth(12 * _k, 52 * _k);
        _icBtn.SetTone(_icOpen && !_settingsOpen ? Ui.Tone.Selected : _icView.Fresh ? Ui.Tone.Accent : Ui.Tone.Normal);

        bool auto = _ai.AutoApprove;
        _writesBtn.SetText(auto ? "WRITES: AUTO" : "WRITES: ASK");
        _writesBtn.FitWidth(10 * _k);
        _writesBtn.SetTone(auto ? Ui.Tone.Warn : Ui.Tone.Normal);
        _gearBtn.SetTone(_settingsOpen ? Ui.Tone.Selected : Ui.Tone.Normal);
        _pinBtn.SetTone(Pinned ? Ui.Tone.Selected : Ui.Tone.Normal);

        _sendBtn.SetText(_ai.Busy ? "STOP" : "SEND");
        _sendBtn.SetTone(_ai.Busy ? Ui.Tone.Danger : Ui.Tone.Accent);

        SetUsage(_five, _ai.FiveHour, false);
        SetUsage(_seven, _ai.SevenDay, true);
        SetContext(_ai.Active);
        FitMeters();
    }

    /// <summary>The open chat is one the temp switch applies to. False for players who don't use temp sessions.</summary>
    private bool OpenChatTemp
    {
        get
        {
            var a = _ai.Active;
            return !string.IsNullOrEmpty(a?.Id) && (a.Temp || SuitAiConfig.TempByDefault.Value);
        }
    }

    /// <summary>The AI button already says which Claude is in use, so the header does not repeat it.</summary>
    private static string HeaderBanner(string banner)
    {
        if (banner == null || banner == "HOST PC" || banner == "MY PC") return null;
        const string mine = "MY PC  ·  ";
        return banner.StartsWith(mine, StringComparison.Ordinal) ? banner.Substring(mine.Length) : banner;
    }

    private static void SetUsage(Meter m, UsageWindow w, bool weekly)
    {
        if (w == null) { SetMeter(m, null, null); return; }
        var reset = DateTimeOffset.FromUnixTimeSeconds(w.ResetsAt).ToLocalTime();
        bool expired = w.ResetsAt > 0 && reset < DateTimeOffset.Now;
        string when = w.ResetsAt <= 0 ? "" : "resets " + reset.ToString(weekly ? "ddd h:mm tt" : "h:mm tt", CultureInfo.InvariantCulture);
        // The window has ended. The next reset time is only known once the AI replies again.
        SetMeter(m, expired ? 0f : w.Utilization, expired ? "" : when);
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

    // ---------- alerts: toasts and sounds while the panel is closed ----------

    private void UpdateAlerts()
    {
        var key = SuitAiConfig.Hotkey.Value.ToString();
        bool noticesOn = SuitAiConfig.Toasts.Value, inGame = InGame(), open = _open, focus = HasFocus;
        _toasts.SetFilter(k =>
            inGame && (k == "settings" || (noticesOn && (!open
                || k.StartsWith("test:", StringComparison.Ordinal)
                || (!focus && (k == "storm" || k.StartsWith("alert:", StringComparison.Ordinal)))))));
        _toasts.Place(_open ? _window : null);
        if (inGame && SettingsBackup.TakeNotice()) _toasts.Show("settings", SettingsBackup.Notice, Theme.Warn, 25f);

        // A reply finished.
        if (_wasBusy && !_ai.Busy && !HasFocus)
        {
            var last = _ai.Active?.Log?.LastOrDefault(e => e.Kind == EntryKind.Assistant || e.Kind == EntryKind.Error);
            bool error = last?.Kind == EntryKind.Error;
            if (!_open) // a pinned panel shows the reply itself
                _toasts.Show("reply", Toasts.FirstLine(last?.Text) + $"  ·  <color={Theme.Hex(Theme.Dim)}>{key}</color>",
                    error ? Theme.Danger : Theme.Accent, SuitAiConfig.ToastSeconds.Value);
            AlertSound.Play(AlertSound.Kind.Reply);
        }

        if (_ai.Busy && _ai.PendingApprovals == 0) _toasts.Show("busy", "working…", Theme.Accent, 0);
        else _toasts.Remove("busy");

        int approvals = _ai.PendingApprovals;
        if (approvals > 0)
        {
            var pending = _ai.Active?.Log?.FirstOrDefault(e => e.Approval != null && !e.Approval.Resolved);
            var what = pending?.Approval?.ToolName != null ? SuitAiController.ToolLabel(pending.Approval.ToolName) : FirstWord(pending?.Text);
            _toasts.Show("approval", $"approval needed: {Ui.Escape(what)}  ·  <color={Theme.Hex(Theme.Dim)}>{key}</color>", Theme.Warn, 0);
            if (approvals > _lastApprovals && !HasFocus) AlertSound.Play(AlertSound.Kind.Attention);
        }
        else _toasts.Remove("approval");
        _lastApprovals = approvals;

        var waiting = SuitAiNet.IsHost ? SuitAiAccess.Waiting.ToList() : new List<SuitAiAccess.Conn>();
        var ids = new HashSet<ulong>(waiting.Select(w => w.SteamId));
        foreach (var w in waiting)
        {
            _toasts.Show("access:" + w.SteamId, $"{Ui.Escape(w.SteamName ?? w.GameName ?? "a player")} wants access  ·  <color={Theme.Hex(Theme.Dim)}>{key}</color>", Theme.Warn, 0);
            if (_accessToasted.Add(w.SteamId) && !HasFocus) AlertSound.Play(AlertSound.Kind.Attention);
        }
        _accessToasted.RemoveWhere(id => !ids.Contains(id));
        _toasts.RemoveWhere(k => k.StartsWith("access:") && !ids.Contains(ulong.TryParse(k.Substring(7), out var id) ? id : 0));

        Guard("alert toasts", UpdateAlertToasts);
        _toasts.Update();
    }

    private void UpdateVoice()
    {
        if (!SuitAiConfig.Voice.Value) return;
        if (!_wasBusy || _ai.Busy) return;
        if (SuitAiConfig.VoiceOnlyWhenClosed.Value && HasFocus) return;
        // Only a reply that finished this turn: nothing when the turn was stopped or failed (a System or Error
        // line after the reply) or produced no new reply (the last Assistant entry is older than the last User one).
        var log = _ai.Active?.Log;
        if (log == null) return;
        int lastUser = log.FindLastIndex(e => e.Kind == EntryKind.User);
        int lastReply = log.FindLastIndex(e => e.Kind == EntryKind.Assistant);
        if (lastReply < 0 || lastReply < lastUser) return;
        for (int i = lastReply + 1; i < log.Count; i++)
            if ((log[i].Kind == EntryKind.System || log[i].Kind == EntryKind.Error) && !string.IsNullOrEmpty(log[i].Text)) return;
        var last = log[lastReply];
        if (!string.IsNullOrWhiteSpace(last.Text))
        {
            _speakingEntry = last;
            SuitVoice.Speak(last.Text);
        }
    }

    // The SPEAK button of the reply being read: cycling dots while the voice is prepared, STOP while it plays.
    private void UpdateSpeakButton()
    {
        // SPEAK only shows when voice readback is on and the voice pack is installed.
        bool avail = SuitVoice.Available;
        foreach (var view in _views.Values)
            if (view.Speak != null && view.Speak.Button.gameObject.activeSelf != avail) view.Speak.Button.gameObject.SetActive(avail);

        Ui.Btn btn = null;
        if (_speakingEntry != null && SuitVoice.IsSpeaking && !SuitVoice.SpeakingAlert && _views.TryGetValue(_speakingEntry, out var v)) btn = v.Speak;
        if (_speakLabelBtn != null && _speakLabelBtn != btn && _speakLabelBtn.Label) _speakLabelBtn.SetText("SPEAK");
        _speakLabelBtn = btn;
        if (btn == null || !btn.Label) return;
        if (SuitVoice.IsPreparing)
        {
            int dots = 1 + (int)(Time.unscaledTime * 3f) % 3;
            btn.SetText("SPEAK" + new string('.', dots).PadRight(3, '\u00A0'));
        }
        else btn.SetText("STOP");
    }

    // Storm check without Claude (StormCheck): the STORM button, the storm hotkey and the storm watch.
    // Storm alerts are read aloud when voice readback and ReadAlerts are on, after any reply being read.
    private void SpeakAlert(string text)
    {
        if (!SuitAiConfig.VoiceAlerts.Value || !SuitVoice.Available) return;
        SuitVoice.SpeakWhenFree(text);
    }

    // Whole minutes only: "about 3 minutes", "less than a minute".
    private static string SpokenTime(float seconds)
    {
        int m = Mathf.RoundToInt(Mathf.Max(0f, seconds) / 60f);
        return seconds < 60f ? "less than a minute" : m == 1 ? "about 1 minute" : "about " + m + " minutes";
    }

    private void UpdateStorm()
    {
        if (InGame()) StormCheck.Watch(SuitAiConfig.StormWatch.Value);
        var r = StormCheck.Last;
        if (!StormCheck.Pump(out var prev))
        {
            // Count an incoming storm down in its notice.
            if (r != null && r.Kind == StormCheck.Kind.Incoming && _toasts.Has("storm"))
                _toasts.Show("storm", Ui.Escape(StormCheck.Line(r)), Theme.Warn, 0);
            if (_stormLine != null && r != null && r.Kind == StormCheck.Kind.Incoming && Time.unscaledTime < _stormLineUntil)
                _stormLine = StormCheck.Line(r);
            return;
        }
        r = StormCheck.Last;
        bool manual = StormCheck.ManualDone;
        StormCheck.ClearManual();
        var line = Ui.Escape(StormCheck.Line(r));
        var was = prev?.Kind;
        bool changed = was != r.Kind;
        if (manual)
        {
            _stormLine = StormCheck.Line(r);
            _stormLineUntil = Time.unscaledTime + 10f;
        }
        // Changes go into the ALERTS history; a press only answers the press. Storm type settings (ALERTS) apply.
        if (changed && !manual)
        {
            if (r.Kind == StormCheck.Kind.Incoming || r.Kind == StormCheck.Kind.InStorm) StormToHistory(r.Kind, StormCheck.Line(r));
            else if (r.Kind == StormCheck.Kind.None && (was == StormCheck.Kind.Incoming || was == StormCheck.Kind.InStorm)) StormToHistory(r.Kind, "Storm over  ·  " + r.Station);
        }
        bool toast = manual || StormToast, sound = StormSound, voice = manual || StormVoice;
        switch (r.Kind)
        {
            case StormCheck.Kind.Incoming:
                if ((manual || changed) && toast) _toasts.Show("storm", line, Theme.Warn, 0);
                if (changed && !manual && sound) AlertSound.Play(AlertSound.Kind.Attention);
                if ((manual || changed) && voice) SpeakAlert("Storm incoming in " + SpokenTime(r.StartsAt - Time.time) + ".");
                break;
            case StormCheck.Kind.InStorm:
                if ((manual || changed) && toast) _toasts.Show("storm", line, Theme.Danger, manual ? SuitAiConfig.ToastSeconds.Value : 30f);
                if (changed && !manual && sound) AlertSound.Play(AlertSound.Kind.Attention);
                if ((manual || changed) && voice) SpeakAlert("Storm now.");
                break;
            case StormCheck.Kind.None:
                if (was == StormCheck.Kind.Incoming || was == StormCheck.Kind.InStorm)
                {
                    if (toast) _toasts.Show("storm", "Storm over  ·  " + Ui.Escape(r.Station), Theme.Accent, SuitAiConfig.ToastSeconds.Value);
                    else _toasts.Remove("storm");
                    if (voice) SpeakAlert("Storm over.");
                }
                else if (manual) { _toasts.Show("storm", line, Theme.Accent, SuitAiConfig.ToastSeconds.Value); SpeakAlert("No storm warning."); }
                break;
            default: // the watch stays quiet when it cannot read a station; a press says why
                if (manual) _toasts.Show("storm", line, Theme.Dim, SuitAiConfig.ToastSeconds.Value);
                else if (was == StormCheck.Kind.Incoming) _toasts.Remove("storm");
                break;
        }
    }

    private static string FirstWord(string s)
    {
        if (string.IsNullOrEmpty(s)) return "a change";
        var w = s.Split(new[] { ' ', '\n' }, 2)[0];
        return w.Length > 40 ? w.Substring(0, 40) : w;
    }

    // ---------- popups, settings, IC view ----------

    private void SetPopup(Popup p)
    {
        CloseMenu();
        if (p != Popup.None && _settingsOpen) SetSettings(false);
        _popup = p;
        _renaming = null;
        _confirmDelete = null;
        _confirmForget = 0;
        if (!_built) return;
        _chatScroll.gameObject.SetActive(p == Popup.None);
        _listScroll.gameObject.SetActive(p != Popup.None);
        ShowChatControls();
        if (p == Popup.None) { _dirty = true; _forceScroll = true; }
        else _listDirty = true;
    }

    /// <summary>
    /// The message box, SEND, the AI button and WRITES show only with the chat. On the session list or in the settings,
    /// a message would go to whichever chat happens to be open.
    /// </summary>
    private void ShowChatControls()
    {
        _inputRow.gameObject.SetActive(ChatShown);
        _nextGroup.gameObject.SetActive(ChatShown);
    }

    private bool ChatShown => _popup == Popup.None && !_settingsOpen;

    private void SetSettings(bool on)
    {
        if (_settingsOpen == on) return;
        CloseMenu();
        if (on)
        {
            SetPopup(Popup.None);
            SelectableText.ClearActive(); // or the first Esc would only clear a selection nobody can see
        }
        _settingsOpen = on;
        if (!_built || !_settingsPane) return;
        _settingsPane.gameObject.SetActive(on);
        _chatBox.gameObject.SetActive(!on);
        _icView?.SetVisible(_icOpen && !on);
        ShowChatControls();
        if (on) _settingsDirty = true;
        else { _dirty = true; _forceScroll = true; }
    }

    // ---------- dropdown menus ----------

    private void OpenMenu(Ui.Btn owner, float width, Action<RectTransform> fill)
    {
        CloseMenu();
        _menu = new DropMenu(_window, (RectTransform)owner.Button.transform, width, _k, fill, CloseMenu);
        _menuOwner = owner;
        _menuOwnerTone = owner.Tone;
        owner.SetTone(Ui.Tone.Selected);
    }

    private void CloseMenu()
    {
        if (_menu == null) return;
        _menu.Destroy();
        _menu = null;
        if (_menuOwner?.Button) _menuOwner.SetTone(_menuOwnerTone);
        _menuOwner = null;
        // A text field in the menu does not report losing focus when it is destroyed.
        try { KeyManager.RemoveInputState(InputStateKey); } catch { }
    }

    private Ui.Btn MenuItem(RectTransform menu, string text, bool selected, bool enabled, Action pick)
    {
        var b = Ui.Button(menu, text, () => { CloseMenu(); pick(); }, selected ? Ui.Tone.Selected : Ui.Tone.Ghost,
            GameStyle.SmallSize * 0.9f, TextAlignmentOptions.MidlineLeft, "Item");
        b.Label.overflowMode = TextOverflowModes.Ellipsis;
        b.Layout.minHeight = b.Layout.preferredHeight = ChipH * 0.92f;
        if (!enabled) b.SetInteractable(false);
        else if (!selected) b.Label.color = Theme.Text;
        return b;
    }

    /// <summary>Which PC (after joining a game), model and thinking effort, for the open chat.</summary>
    private void OpenAiMenu() => OpenMenu(_aiBtn, 400 * _k, menu =>
    {
        float k = _k;
        string dim = Theme.Hex(Theme.Dim);
        bool idle = !_ai.Busy;

        if (_remote != null)
        {
            Heading("RUN ON");
            var row = Segments();
            bool host = SuitAiConfig.UseHostClaude;
            Segment(row, "MY PC", !host, true, () => UseHost(false));
            Segment(row, "HOST PC", host, true, () => UseHost(true));
        }

        // Only models whose program is installed on this PC. Through the host (HOST PC), the host's Claude models.
        // Antigravity runs on this PC for the local player only, never through the host.
        bool local = _ai is SuitAiController c && c.IsLocal;
        bool claude = !local || SuitAiConfig.ResolveClaudePath() != null;
        bool agy = local && SuitAiConfig.ResolveAgyPath() != null;
        Heading("MODEL");
        if (!claude && !agy)
            Small("No AI program found on this PC. Install Claude Code (then run claude and type /login), or the Google Antigravity CLI (then run agy once to sign in). Then reopen this menu.");
        if (!idle) Small("The AI is working. Wait, or press STOP, to change these.");
        var model = _ai.Active?.Model ?? SuitAiConfig.DefaultModel.Value;
        if (claude) Models("CLAUDE CODE", SuitAiController.Models);
        if (agy) Models("ANTIGRAVITY", SuitAiController.AgyModels);
        if (claude && agy) Small("Changing the model keeps the conversation. Switching between Claude Code and Antigravity starts a new session.");

        Heading("THINKING EFFORT");
        var efforts = Segments();
        var cur = _ai.Active != null ? _ai.Active.Effort : SuitAiConfig.DefaultEffort.Value;
        if (string.IsNullOrEmpty(cur)) cur = null;
        foreach (var opt in new string[] { null }.Concat(SuitAiController.Efforts))
        {
            var value = opt;
            Segment(efforts, SuitAiController.EffortLabel(value).ToUpperInvariant(), value == cur, idle, () =>
            {
                if (_ai.Busy) return;
                _ai.SetEffort(value);
                SuitAiConfig.DefaultEffort.Value = value ?? "";
                FocusInput();
            });
        }
        Small("Higher thinks longer and uses more of your limits." + (SuitAiController.IsAgy(model) ? " Max is the same as Xhigh in Antigravity." : ""));

        void UseHost(bool on)
        {
            if (SuitAiConfig.UseHostClaude != on) _remote?.SetUseHost(on);
            _dirty = true;
            _forceScroll = true;
            FocusInput();
        }

        void Models(string provider, IEnumerable<ModelOption> models)
        {
            if (claude && agy) Small(provider);
            foreach (var m in models)
            {
                var alias = m.Alias;
                MenuItem(menu, m.Label, alias == model, idle, () =>
                {
                    if (_ai.Busy) return;
                    _ai.SetModel(alias);
                    SuitAiConfig.DefaultModel.Value = alias;
                    FocusInput();
                });
            }
        }

        void Heading(string title)
        {
            var t = Ui.Text(menu, title, GameStyle.SmallSize * 0.75f, Theme.Accent, TextAlignmentOptions.BottomLeft, false, "Heading");
            t.characterSpacing = 6f;
            Ui.Layout(t, minH: GameStyle.SmallSize * 1.6f, prefH: GameStyle.SmallSize * 1.6f);
        }

        void Small(string text) => Ui.Text(menu, text, GameStyle.SmallSize * 0.75f, Theme.Dim);

        RectTransform Segments()
        {
            var row = Ui.Rect("Segments", menu);
            Ui.Row(row, 4 * k, expandHeight: false);
            Ui.Layout(row, minH: ChipH, prefH: ChipH);
            return row;
        }

        void Segment(RectTransform row, string text, bool on, bool enabled, Action pick)
        {
            var b = Chip(row, text, () => { CloseMenu(); pick(); }, on ? Ui.Tone.Selected : Ui.Tone.Normal, "Segment");
            b.FitWidth(7 * k);
            if (!enabled) b.SetInteractable(false);
        }
    });

    private void SetIc(bool on)
    {
        if (on) SetSettings(false);
        _icOpen = on;
        _icView?.SetVisible(on && !_settingsOpen);
        // Room for the code: widen the window when the IC view opens, if the screen allows.
        if (on && _window && _window.sizeDelta.x < 1150f)
        {
            _window.sizeDelta = new Vector2(1150f, _window.sizeDelta.y);
            ClampWindow();
            _savedSize = _window.sizeDelta;
        }
    }

    private static readonly string[] AllSections = { "PANEL", "SESSIONS", "ALERTS", "PROMPTS", "VOICE", "SUIT", "MULTIPLAYER", "READ FOLDERS" };
    // PROMPTS is the host's, because IC prompts run on the host's Claude. Joined players in host mode get it too.
    private IEnumerable<string> Sections => AllSections.Where(s => s != "PROMPTS" || MayPrompts);
    private static readonly float[] VolumeSteps = { 0f, 0.1f, 0.25f, 0.5f, 0.7f, 1f, 1.5f, 2f, 3f };

    private void RebuildSettings()
    {
        if (!_settingsContent) return;
        CloseMenu();
        if (_section == "PROMPTS" && !MayPrompts) _section = "PANEL";
        foreach (Transform c in _settingsNav) Destroy(c.gameObject);
        foreach (Transform c in _settingsContent) Destroy(c.gameObject);
        float k = _k;

        foreach (var name in Sections)
        {
            var section = name;
            var b = Ui.Button(_settingsNav, section, () =>
            {
                _section = section;
                _settingsDirty = true;
                _settingsScroll.verticalNormalizedPosition = 1f;
            }, section == _section ? Ui.Tone.Selected : Ui.Tone.Ghost, GameStyle.SmallSize * 0.8f, TextAlignmentOptions.MidlineLeft, "Section");
            b.Layout.minHeight = b.Layout.preferredHeight = ChipH;
        }

        Func<float, string> percent = v => Mathf.RoundToInt(v * 100) + "%";
        switch (_section)
        {
            case "PANEL":
                DropButton("Colours", Theme.NameOf(SuitAiConfig.Palette.Value), 300 * k, menu =>
                {
                    foreach (var id in Theme.Ids)
                    {
                        var pick = id;
                        PaletteItem(menu, pick, string.Equals(pick, SuitAiConfig.Palette.Value, StringComparison.OrdinalIgnoreCase), () => SuitAiConfig.Palette.Value = pick);
                    }
                });
                if (string.Equals(SuitAiConfig.Palette.Value, Theme.CustomId, StringComparison.OrdinalIgnoreCase)) CustomColours();
                Drop("Size", Scale, new[] { 0.6f, 0.7f, 0.8f, 0.9f, 1f, 1.1f, 1.25f, 1.4f, 1.6f }, percent, v =>
                {
                    SuitAiConfig.UiScale.Value = v;
                    _window.localScale = Vector3.one * Scale;
                    ClampWindow();
                });
                Drop("Opacity", Theme.Opacity, new[] { 1f, 0.9f, 0.8f, 0.7f, 0.6f, 0.5f, 0.4f, 0.3f }, percent, v => SuitAiConfig.Opacity.Value = v);
                Note($"PIN in the header keeps this window on screen while you play. Hold {MouseControlKey()} and click it to use it; click outside it, or press Esc, to get game control back. {SuitAiConfig.Hotkey.Value} also gives it focus.");
                break;

            case "SESSIONS":
                Toggle("Tool steps", SuitAiConfig.ShowSteps.Value, v => { SuitAiConfig.ShowSteps.Value = v; _dirty = true; },
                    "The line under each reply that lists what the AI did.");
                Toggle("New chats are temporary", SuitAiConfig.TempByDefault.Value, v => { SuitAiConfig.TempByDefault.Value = v; _dirty = true; },
                    "After a break, your next message clears the old ones in that chat first, which uses less of your limits. TEMP on the session button switches the open chat to KEEP. Renaming keeps it too.");
                Drop("Break before a temp chat is cleared", SuitAiConfig.TempIdleMinutes.Value, new[] { 5f, 15f, 30f, 60f, 120f, 240f },
                    v => v < 120 ? $"{v:0} min" : $"{v / 60f:0.#} h", v => SuitAiConfig.TempIdleMinutes.Value = Mathf.RoundToInt(v));
                Drop("Delete temp chats after", SuitAiConfig.TempDeleteHours.Value, new[] { 6f, 12f, 24f, 48f, 72f, 168f },
                    v => v < 48 ? $"{v:0} h" : $"{v / 24f:0.#} days", v => SuitAiConfig.TempDeleteHours.Value = Mathf.RoundToInt(v));
                Toggle("Continue small chats after a break", SuitAiConfig.TempContinueSmall.Value, v => SuitAiConfig.TempContinueSmall.Value = v,
                    "Small temp chats continue instead of being cleared.");
                Drop("Small means under", SuitAiConfig.TempMinTokens.Value, new[] { 20000f, 40000f, 60000f, 100000f },
                    v => Tokens((long)v) + " tokens", v => SuitAiConfig.TempMinTokens.Value = Mathf.RoundToInt(v));
                Note("With HOST PC, the host's times and size apply.");
                break;

            case "ALERTS":
                Toggle("Sounds", SuitAiConfig.Sound.Value, v => SuitAiConfig.Sound.Value = v,
                    "Replies, approvals and alerts. Off: no sounds at all.");
                Drop("Volume", SuitAiConfig.SoundVolume.Value, VolumeSteps, percent, v =>
                {
                    SuitAiConfig.SoundVolume.Value = v;
                    AlertSound.Play(AlertSound.Kind.Reply, true);
                });
                Drop("Alarm volume", SuitAiConfig.AlarmVolume.Value, VolumeSteps, percent, v =>
                {
                    SuitAiConfig.AlarmVolume.Value = v;
                    AlertSound.Play(AlertSound.Kind.Alarm, true);
                });
                Toggle("Notices at top of screen", SuitAiConfig.Toasts.Value, v => SuitAiConfig.Toasts.Value = v);
                Drop("Notice time", SuitAiConfig.ToastSeconds.Value, new[] { 4f, 6f, 10f, 15f, 20f, 30f }, v => $"{v:0.#} s", v => SuitAiConfig.ToastSeconds.Value = v);
                Toggle("Storm watch (no Claude)", SuitAiConfig.StormWatch.Value, v => SuitAiConfig.StormWatch.Value = v);
                Toggle("Tell my AI about alerts", SuitAiConfig.AlertsTellAi.Value, v => SuitAiConfig.AlertsTellAi.Value = v,
                    "Adds one short line to each message when you have uncleared alerts.");
                AlertTypeSettings(Row, Drop, k);
                if (!SuitAiNet.IsClient)
                {
                    Note("Host: IC comment alerts (#!I, #!A, #!P lines in IC code) and the stopped-chip alarm run on this game." +
                         (IcAlerts.Hooked ? "" : " The chip hook did not apply to this game version, so IC alerts are off."));
                    Toggle("Stopped-chip alarm", SuitAiConfig.StoppedChipCheck.Value, v => SuitAiConfig.StoppedChipCheck.Value = v,
                        "Alarm when a chip with #! lines, on a network with a StationMCP Gateway, has an error or loses power while On.");
                    DropButton("Who hears IC alerts", SuitAiConfig.AlertNotify.Value == "All" ? "Everyone" : "Gateway range", 220 * k, menu =>
                    {
                        MenuItem(menu, "Gateway range", SuitAiConfig.AlertNotify.Value != "All", true, () => { SuitAiConfig.AlertNotify.Value = "Range"; _settingsDirty = true; });
                        MenuItem(menu, "Everyone", SuitAiConfig.AlertNotify.Value == "All", true, () => { SuitAiConfig.AlertNotify.Value = "All"; _settingsDirty = true; });
                    });
                    Drop("History kept", SuitAiConfig.AlertHistoryMax.Value, new[] { 50f, 100f, 200f, 500f, 1000f }, v => $"{v:0}", v => SuitAiConfig.AlertHistoryMax.Value = Mathf.RoundToInt(v));
                }
                break;

            case "PROMPTS":
                PromptSettings(Row, Toggle, Drop, DropButton, Note, k);
                break;

            case "VOICE":
                Toggle("Voice readback", SuitAiConfig.Voice.Value, v => { SuitAiConfig.Voice.Value = v; SuitVoice.RefreshAvailable(); if (!v) SuitVoice.Stop(); },
                    "Reads AI replies aloud in-process on CPU via sherpa-onnx Kokoro.");
                Toggle("Read storm alerts", SuitAiConfig.VoiceAlerts.Value, v => SuitAiConfig.VoiceAlerts.Value = v,
                    "Reads storm alerts aloud when voice readback is on.");
                Toggle("Only when panel is closed", SuitAiConfig.VoiceOnlyWhenClosed.Value, v => SuitAiConfig.VoiceOnlyWhenClosed.Value = v);
                Drop("Voice volume", SuitAiConfig.VoiceVolume.Value, new[] { 0f, 0.1f, 0.25f, 0.5f, 0.7f, 0.85f, 1f }, percent, v => SuitAiConfig.VoiceVolume.Value = v);
                Drop("Voice speed", SuitAiConfig.VoiceSpeed.Value, new[] { 0.75f, 0.9f, 1f, 1.1f, 1.2f, 1.35f, 1.5f },
                    v => v.ToString("0.##", CultureInfo.InvariantCulture) + "x", v => SuitAiConfig.VoiceSpeed.Value = v);
                Drop("Read length", Mathf.Max(0, SuitAiConfig.VoiceMaxChars.Value), new[] { 0f, 600f, 1200f, 2400f, 4800f },
                    v => v < 1 ? "Whole reply" : $"{v:0} chars", v => SuitAiConfig.VoiceMaxChars.Value = Mathf.RoundToInt(v));
                VoiceControlsRow();
                Note("Voice status: " + SuitVoice.StatusSummary() + "  ·  Voice: Kokoro am_puck.");
                break;

            case "SUIT":
                Toggle("Suit edit", SuitAiConfig.SuitEdit.Value, v => SuitAiConfig.SuitEdit.Value = v,
                    "Your Suit AI may change programmable suits.");
                Toggle("Suit share", SuitAiConfig.SuitShare.Value, v => SuitAiConfig.SuitShare.Value = v,
                    "Other players' Suit AI may change your suit.");
                break;

            case "MULTIPLAYER":
                if (SuitAiNet.IsHost && _remote == null)
                {
                    var players = Row("Players", "Who may use your Claude (host mode).");
                    var open = Chip(players, "OPEN", () => SetPopup(Popup.Players), Ui.Tone.Normal, "Players");
                    open.FitWidth(10 * k, 58 * k);
                }
                bool hasNotesDir = !string.IsNullOrWhiteSpace(SuitAiConfig.SharedNotesDir.Value) && System.IO.Directory.Exists(SuitAiConfig.SharedNotesDir.Value.Trim());
                Toggle("Share notes", SuitAiConfig.ShareNotes.Value, v => SuitAiConfig.ShareNotes.Value = v,
                    hasNotesDir
                        ? "Your device notes, for joining players who use your Claude. Your Claude reads what they write."
                        : "Set SharedNotesDir in the mod config first.");
                var hostShares = _remote?.HostSharesNotes;
                Toggle("Use host's notes", SuitAiConfig.UseHostNotes.Value, v => SuitAiConfig.UseHostNotes.Value = v,
                    "When you join with HOST PC" + (hostShares == false ? ". This host does not share notes." : ", if the host shares them."));
                break;

            case "READ FOLDERS":
                Note(ReadGuard.Limit
                    ? "Your Claude reads its work folder, the Stationpedia, your device notes and these folders without asking. Anywhere else needs APPROVE, even with Auto. Keys, logins and browser data are always refused."
                    : "Off in the mod settings (LimitReads, main menu): your Claude reads any file without asking. Keys, logins and browser data are still refused.");
                foreach (var dir in ReadGuard.ExtraFolders())
                {
                    var folder = dir;
                    var row = Row(Ui.Escape(folder), null);
                    var rm = Chip(row, "REMOVE", () => { ReadGuard.RemoveFolder(folder); _settingsDirty = true; }, Ui.Tone.Normal, "Remove");
                    rm.FitWidth(10 * k, 58 * k);
                }
                AddFolderRow();
                if (_folderError != null)
                {
                    var err = Ui.Text(_settingsContent, _folderError, GameStyle.SmallSize * 0.8f, Theme.Danger, TextAlignmentOptions.TopLeft, true, "FolderError");
                    Ui.Layout(err, minH: GameStyle.SmallSize * 1.6f);
                }
                break;
        }

        RectTransform Row(string label, string note)
        {
            var row = Ui.Rect("Row", _settingsContent);
            Ui.Row(row, 8 * k, new RectOffset(0, 0, (int)(3 * k), (int)(3 * k)), TextAnchor.MiddleLeft, false);
            // Height follows the label: a note that wraps to several lines used to spill over the row above.
            Ui.Layout(row, minH: ChipH + 6 * k);
            var text = note == null ? label : $"{label}\n<size=80%><color={Theme.Hex(Theme.Dim)}>{note}</color></size>";
            var t = Ui.Text(row, text, GameStyle.SmallSize * 0.95f, Theme.Text, TextAlignmentOptions.MidlineLeft, true, "Label");
            Ui.Layout(t, flexW: 1);
            var line = Ui.Rect("Sep", row);
            line.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            line.anchorMin = new Vector2(0, 0); line.anchorMax = new Vector2(1, 0); line.pivot = new Vector2(0.5f, 0);
            line.sizeDelta = new Vector2(0, 1);
            Ui.Fill(line, Theme.Faint).raycastTarget = false;
            return row;
        }

        void Toggle(string label, bool on, Action<bool> set, string note = null)
        {
            var row = Row(label, note);
            var b = Chip(row, on ? "ON" : "OFF", () => { set(!on); _settingsDirty = true; }, on ? Ui.Tone.Accent : Ui.Tone.Normal, "Toggle");
            b.Layout.minWidth = b.Layout.preferredWidth = 58 * k;
        }

        // A dropdown of numbers. A value set in the config file that is not one of the steps gets its own line.
        void Drop(string label, float value, float[] steps, Func<float, string> show, Action<float> set)
        {
            var list = steps.ToList();
            if (!list.Any(s => Same(s, value)))
            {
                list.Add(value);
                list = (steps[0] <= steps[steps.Length - 1] ? list.OrderBy(s => s) : list.OrderByDescending(s => s)).ToList();
            }
            DropButton(label, show(value), 160 * k, menu =>
            {
                foreach (var step in list)
                {
                    var pick = step;
                    MenuItem(menu, show(pick), Same(pick, value), true, () => { set(pick); _settingsDirty = true; });
                }
            });
        }

        bool Same(float a, float b) => Mathf.Abs(a - b) < 0.004f;

        void DropButton(string label, string value, float width, Action<RectTransform> fill)
        {
            var row = Row(label, null);
            Ui.Btn b = null;
            b = Chip(row, $"{value.ToUpperInvariant()}  {Down}", () => OpenMenu(b, width, fill), Ui.Tone.Normal, "Drop");
            b.FitWidth(10 * k, 58 * k);
        }

        // The seven colours of the Custom palette, each with its own picker.
        void CustomColours()
        {
            DropButton("Start from", "Pick a palette", 300 * k, menu =>
            {
                foreach (var p in Theme.Builtin)
                {
                    var from = p;
                    PaletteItem(menu, from.Id, false, () => SuitAiConfig.CustomPalette.Value = Theme.Join(from.Colours));
                }
            });
            string[] names = { "Background", "Lines", "Text", "Dim text", "Highlight", "Warning", "Danger" };
            var colours = Theme.Preview(Theme.CustomId).Colours;
            for (int i = 0; i < names.Length; i++)
            {
                int index = i;
                var row = Row(names[i], null);
                var swatch = Ui.Rect("Swatch", row);
                Ui.Box(swatch, colours[i], Theme.Line).raycastTarget = false;
                Ui.Layout(swatch, minW: 28 * k, prefW: 28 * k, minH: 16 * k, prefH: 16 * k);
                Ui.Btn b = null;
                b = Chip(row, $"{Theme.Hex(colours[i])}  {Down}", () => OpenMenu(b, 320 * k, menu => ColourPicker(menu, colours[index], picked =>
                {
                    colours[index] = picked;
                    SuitAiConfig.CustomPalette.Value = Theme.Join(colours);
                    _settingsDirty = true;
                })), Ui.Tone.Normal, "Colour");
                b.FitWidth(10 * k, 58 * k);
            }
        }

        // Hue, saturation and brightness bars and a hex field. The panel changes on APPLY, because that rebuilds it.
        void ColourPicker(RectTransform menu, Color start, Action<Color> apply)
        {
            Color.RGBToHSV(start, out float hue, out float sat, out float val);
            var top = Ui.Rect("Top", menu);
            Ui.Row(top, 8 * k, expandHeight: false);
            Ui.Layout(top, minH: ChipH + 4 * k, prefH: ChipH + 4 * k);
            var preview = Ui.Rect("Preview", top);
            var shown = Ui.Box(preview, start, Theme.Line);
            Ui.Layout(preview, flexW: 1, minH: ChipH, prefH: ChipH);
            var hex = MakeInputField(top, false, "#RRGGBB");
            Ui.Layout(hex, minW: 130 * k, prefW: 130 * k, minH: ChipH, prefH: ChipH);
            hex.characterLimit = 7;

            var hueBar = Bar("HUE");
            var satBar = Bar("SATURATION");
            var valBar = Bar("BRIGHTNESS");
            hueBar.Changed = v => { hue = v; Show(true); };
            satBar.Changed = v => { sat = v; Show(true); };
            valBar.Changed = v => { val = v; Show(true); };
            hex.onValueChanged.AddListener(text =>
            {
                if (!Theme.TryParse(text, out var c)) return;
                Color.RGBToHSV(c, out hue, out sat, out val);
                Show(false);
            });

            var buttons = Ui.Rect("Buttons", menu);
            Ui.Row(buttons, 6 * k, expandHeight: false);
            Ui.Layout(buttons, minH: ChipH + 6 * k, prefH: ChipH + 6 * k);
            Action done = () =>
            {
                var c = Color.HSVToRGB(hue, sat, val);
                CloseMenu();
                apply(c);
            };
            var ok = Chip(buttons, "APPLY", done, Ui.Tone.Accent, "Apply");
            ok.FitWidth(12 * k);
            var cancel = Chip(buttons, "CANCEL", CloseMenu, Ui.Tone.Normal, "Cancel");
            cancel.FitWidth(12 * k);
            hex.onSubmit.AddListener(_ => done());
            Show(true);

            void Show(bool writeHex)
            {
                var c = Color.HSVToRGB(hue, sat, val);
                shown.color = c;
                if (writeHex) hex.SetTextWithoutNotify(Theme.Hex(c));
                hueBar.Show(hue, x => Color.HSVToRGB(x, 1f, 1f));
                satBar.Show(sat, x => Color.HSVToRGB(hue, x, Mathf.Max(val, 0.3f)));
                valBar.Show(val, x => Color.HSVToRGB(hue, sat, x));
            }

            ColourBar Bar(string label)
            {
                var row = Ui.Rect("Bar", menu);
                Ui.Row(row, 8 * k, expandHeight: false);
                Ui.Layout(row, minH: ChipH, prefH: ChipH);
                var t = Ui.Text(row, label, GameStyle.SmallSize * 0.75f, Theme.Dim, TextAlignmentOptions.MidlineLeft, false, "Label");
                Ui.Layout(t, minW: 95 * k, prefW: 95 * k);
                return ColourBar.Make(row, 16 * k);
            }
        }

        void PaletteItem(RectTransform menu, string id, bool selected, Action pick)
        {
            var b = MenuItem(menu, id == Theme.CustomId ? "Custom" : $"{id}  {Theme.NameOf(id)}", selected, true,
                () => { pick(); _settingsDirty = true; });
            var row = Ui.Rect("Swatches", b.Button.transform);
            row.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            row.anchorMin = row.anchorMax = row.pivot = new Vector2(1, 0.5f);
            row.sizeDelta = new Vector2(7 * 13 * k, 12 * k);
            row.anchoredPosition = new Vector2(-8 * k, 0);
            Ui.Row(row, 2 * k);
            var p = Theme.Preview(id);
            foreach (var c in p.Colours)
            {
                var s = Ui.Rect("Swatch", row);
                Ui.Box(s, c, Theme.Line).raycastTarget = false;
                Ui.Layout(s, flexW: 1);
            }
        }

        void AddFolderRow()
        {
            var row = Ui.Rect("AddFolder", _settingsContent);
            Ui.Row(row, 8 * k, new RectOffset(0, 0, (int)(3 * k), (int)(3 * k)), TextAnchor.MiddleLeft, false);
            Ui.Layout(row, minH: ChipH + 6 * k, prefH: ChipH + 6 * k);
            var field = MakeInputField(row, false, "Add a folder, e.g. D:\\Notes");
            Ui.Layout(field, flexW: 1, prefH: ChipH);
            void Submit(string text)
            {
                _folderError = ReadGuard.AddFolder(text);
                _settingsDirty = true;
            }
            field.onSubmit.AddListener(Submit);
            var add = Chip(row, "ADD", () => Submit(field.text), Ui.Tone.Normal, "Add");
            add.FitWidth(10 * k, 58 * k);
        }

        void Note(string text)
        {
            var t = Ui.Text(_settingsContent, text, GameStyle.SmallSize * 0.8f, Theme.Dim, TextAlignmentOptions.TopLeft, true, "Note");
            Ui.Layout(t, minH: GameStyle.SmallSize * 3f);
        }

        void VoiceControlsRow()
        {
            var row = Row("Voice playback & runtime", null);
            string runtimeRoot = VoiceRuntimeLocator.ResolveRuntimeRoot(SuitAiConfig.VoiceRuntimeDir.Value);
            bool installed = VoiceRuntimeLocator.IsRuntimeInstalled(runtimeRoot, out _, out _, out _);
            if (!installed && !SuitVoice.IsInstalling)
            {
                var dl = Chip(row, "DOWNLOAD VOICE PACK", () => SuitVoice.StartInstall(() => _settingsDirty = true), Ui.Tone.Accent, "DownloadVoice");
                dl.FitWidth(10 * k, 130 * k);
            }
            var test = Chip(row, "TEST VOICE", () => SuitVoice.Test(), Ui.Tone.Normal, "TestVoice");
            test.FitWidth(10 * k, 86 * k);
            var stop = Chip(row, "STOP", () => SuitVoice.Stop(), Ui.Tone.Danger, "StopVoice");
            stop.FitWidth(10 * k, 56 * k);
        }
    }

    private void FocusInput()
    {
        if (!_input || !_input.gameObject.activeInHierarchy) return;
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
        if (string.IsNullOrWhiteSpace(text) && _askAlert == null) return;
        _input.text = "";
        SendWithAsk(text);
        SetPopup(Popup.None);
        SetSettings(false);
        _forceScroll = true;
        _dirty = true;
        FocusInput();
    }

    private void ClampWindow()
    {
        var parent = _window.parent as RectTransform;
        if (!parent) return;
        var half = parent.rect.size / 2f;
        float s = Scale;
        var size = _window.sizeDelta;
        size.x = Mathf.Min(size.x, parent.rect.width / s);
        size.y = Mathf.Min(size.y, parent.rect.height / s);
        _window.sizeDelta = size;
        var p = _window.anchoredPosition;
        p.x = Mathf.Clamp(p.x, -half.x, half.x - size.x * s);
        p.y = Mathf.Clamp(p.y, -half.y + size.y * s, half.y);
        _window.anchoredPosition = p;
    }

    private void ScrollToBottom()
    {
        _forceScroll = false;
        Canvas.ForceUpdateCanvases();
        _chatScroll.verticalNormalizedPosition = 0f;
    }

    // How many fixed-width characters fit across a reply, for laying out tables.
    private int TableChars()
    {
        if (!_chatContent) return _tableChars;
        float w = _chatContent.rect.width - 30f * _k;
        if (w <= 0) return _tableChars;
        return Mathf.Max(20, (int)(w / (GameStyle.BodySize * ChatMarkdown.MonoEm)));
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
        List<ChatEntry> run = null;
        foreach (var e in log)
        {
            if (e.Kind == EntryKind.Tool)
            {
                (run ??= new List<ChatEntry>()).Add(e);
                continue;
            }
            if (run != null) { SyncSteps(run, showSteps); run = null; }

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
        }
        if (run != null) SyncSteps(run, showSteps);
    }

    // A run of tool steps between messages: "› 4 steps · read · network_snapshot", click to list them.
    private void SyncSteps(List<ChatEntry> run, bool show)
    {
        var first = run[0];
        if (!_views.TryGetValue(first, out var v))
        {
            v = CreateSteps();
            _views[first] = v;
        }
        if (v.Root.activeSelf != show) v.Root.SetActive(show);
        if (!show) return;
        var key = run.Count + ":" + string.Join(",", run.Select(r => r.Version)) + ":" + v.Expanded + ":" + Theme.Version;
        if (key == v.StepsKey) return;
        v.StepsKey = key;

        var labels = new List<string>();
        foreach (var r in run)
        {
            var label = StepLabel(r.Text);
            if (!labels.Contains(label)) labels.Add(label);
        }
        string chevron = v.Expanded ? "<rotate=-90>›</rotate>" : "›";
        string count = run.Count == 1 ? "1 step" : $"{run.Count} steps";
        v.StepsHeader.SetText($"{chevron}  {count}  ·  {Ui.Escape(string.Join("  ·  ", labels))}");
        v.StepsDetail.gameObject.SetActive(v.Expanded);
        if (v.Expanded)
            v.StepsDetail.text = string.Join("\n", run.Select(r => "› " + Ui.Escape(r.Text)));
    }

    private static string StepLabel(string text)
    {
        if (string.IsNullOrEmpty(text)) return "tool";
        if (text.StartsWith("AUTO-APPROVED ")) text = text.Substring(14);
        var w = text.Split(new[] { ' ', '\n' }, 2)[0];
        return w.Length > 32 ? w.Substring(0, 32) : w;
    }

    private EntryView CreateSteps()
    {
        float k = _k;
        var v = new EntryView();
        var box = Ui.Rect("Steps", _chatContent);
        Ui.Column(box, 2 * k);
        var col = box.GetComponent<VerticalLayoutGroup>();
        col.childForceExpandWidth = true;
        EntryView view = v;
        v.StepsHeader = Ui.Button(box, "", () => { view.Expanded = !view.Expanded; view.StepsKey = null; _dirty = true; },
            Ui.Tone.Ghost, GameStyle.SmallSize * 0.85f, TextAlignmentOptions.MidlineLeft, "StepsHeader");
        v.StepsHeader.Label.overflowMode = TextOverflowModes.Ellipsis;
        v.StepsHeader.Label.characterSpacing = 1f;
        Ui.Stretch(v.StepsHeader.Label.rectTransform, 0, 4, 0, 0);
        v.StepsHeader.Layout.minHeight = v.StepsHeader.Layout.preferredHeight = GameStyle.SmallSize * 1.5f;
        v.StepsHeader.Image.color = Color.white;
        v.StepsDetail = Ui.Text(box, "", GameStyle.SmallSize * 0.85f, Theme.Dim, TextAlignmentOptions.TopLeft, true, "StepsDetail");
        v.StepsDetail.gameObject.AddComponent<SelectableText>();
        v.StepsDetail.margin = new Vector4(14 * k, 0, 0, 0);
        v.StepsDetail.gameObject.SetActive(false);
        v.Root = box.gameObject;
        v.Root.transform.SetAsLastSibling();
        return v;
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
                Ui.Row(row, 0, new RectOffset((int)(120 * k), 0, 0, 0), TextAnchor.UpperRight, false);
                var bubble = Ui.Rect("Bubble", row);
                Ui.LeftBar(bubble, Theme.Tint, Theme.Accent);
                Ui.Column(bubble, 0, new RectOffset((int)(14 * k), (int)(12 * k), (int)(7 * k), (int)(7 * k)));
                Ui.Layout(bubble, flexW: 0);
                v.Text = Ui.Text(bubble, "", GameStyle.BodySize, Theme.Text);
                v.Text.gameObject.AddComponent<SelectableText>();
                v.Root = row.gameObject;
                break;
            }
            case EntryKind.Approval:
            {
                var card = Ui.Rect("Approval", _chatContent);
                Ui.Box(card, Color.Lerp(Theme.Current.Bg, Theme.Warn, 0.08f), Color.Lerp(Theme.Current.Bg, Theme.Warn, 0.6f));
                Ui.Column(card, 8 * k, new RectOffset((int)(14 * k), (int)(14 * k), (int)(10 * k), (int)(10 * k)));
                v.Text = Ui.Text(card, "", GameStyle.SmallSize, Theme.Text);
                v.Text.gameObject.AddComponent<SelectableText>();
                var buttons = Ui.Rect("Buttons", card);
                Ui.Row(buttons, 8 * k, expandHeight: false);
                Ui.Layout(buttons, minH: ChipH, prefH: ChipH);
                var entry = e;
                var a = Chip(buttons, "APPROVE", () => _ai.Resolve(entry, true), Ui.Tone.Accent, "Approve");
                a.FitWidth(14 * k);
                var d = Chip(buttons, "DENY", () => _ai.Resolve(entry, false), Ui.Tone.Danger, "Deny");
                d.FitWidth(14 * k);
                var ap = e.Approval;
                if (ap?.Folder != null)
                {
                    var add = Chip(buttons, "APPROVE + ADD FOLDER", () =>
                    {
                        var err = ReadGuard.AddFolder(ap.Folder);
                        if (err != null) Log.Warn("Read folders: " + err);
                        _settingsDirty = true;
                        _ai.Resolve(entry, true);
                    }, Ui.Tone.Normal, "AddFolder");
                    add.FitWidth(14 * k);
                }
                else if (ap == null || !ap.ReadOutside)
                {
                    var auto = Chip(buttons, "APPROVE + SET AUTO", () => { _ai.AutoApprove = true; _ai.Resolve(entry, true); }, Ui.Tone.Normal, "Auto");
                    auto.FitWidth(14 * k);
                }
                var flex = Ui.Rect("Flex", buttons);
                Ui.Layout(flex, flexW: 1);
                v.Buttons = buttons.gameObject;
                v.Root = card.gameObject;
                break;
            }
            case EntryKind.Assistant:
            case EntryKind.Error:
            {
                // Text you can select, with a small copy icon under it for the whole reply.
                var box = Ui.Rect("Reply", _chatContent);
                Ui.Column(box, 2 * k);
                bool err = e.Kind == EntryKind.Error;
                v.Text = Ui.Text(box, "", err ? GameStyle.SmallSize : GameStyle.BodySize, err ? Theme.Danger : Theme.Text);
                v.Text.lineSpacing = 4f;
                v.Text.gameObject.AddComponent<SelectableText>();
                var bar = Ui.Rect("CopyBar", box);
                Ui.Row(bar, 6 * k, null, TextAnchor.MiddleRight, false);
                float h = GameStyle.SmallSize * 1.5f;
                Ui.Layout(bar, minH: h, prefH: h);
                var flex = Ui.Rect("Flex", bar);
                Ui.Layout(flex, flexW: 1);
                var entry = e;
                EntryView view = v;
                v.Speak = Ui.Button(bar, "SPEAK", () =>
                {
                    if (SuitVoice.IsSpeaking && _speakingEntry == entry)
                    {
                        _speakingEntry = null;
                        SuitVoice.Stop();
                    }
                    else
                    {
                        _speakingEntry = entry;
                        SuitVoice.Speak(entry.Text);
                    }
                }, Ui.Tone.Ghost, GameStyle.SmallSize * 0.8f, TextAlignmentOptions.Center, "Speak");
                v.Speak.FitWidth(8 * k, 58 * k); // room for "SPEAK..." so the bar does not shift while loading
                v.Speak.Layout.minHeight = v.Speak.Layout.preferredHeight = h;
                v.Speak.Button.gameObject.SetActive(SuitVoice.Available);
                v.Copy = Ui.IconButton(bar, Sprites.Copy, () => Copy(entry, view.Copy), h, Ui.Tone.Ghost, "Copy");
                v.Root = box.gameObject;
                break;
            }
            default:
            {
                v.Text = Ui.Text(_chatContent, "", GameStyle.SmallSize * 0.9f, Theme.Dim, TextAlignmentOptions.Top);
                v.Text.fontStyle = FontStyles.Italic;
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
            GUIUtility.systemCopyBuffer = ChatMarkdown.StripColor(e.Text);
            btn.SetTone(Ui.Tone.Accent);
        }
        catch (Exception ex)
        {
            Log.Warn("Copy failed: " + ex.Message);
            btn.SetTone(Ui.Tone.Danger);
        }
        StartCoroutine(ResetTone(btn));
    }

    private static System.Collections.IEnumerator ResetTone(Ui.Btn btn)
    {
        yield return new WaitForSecondsRealtime(1.2f);
        if (btn.Button) btn.SetTone(Ui.Tone.Ghost);
    }

    private string Format(ChatEntry e) => e.Kind switch
    {
        EntryKind.Assistant => ChatMarkdown.Render(e.Text, _tableChars),
        _ => Ui.Escape(e.Text),
    };

    // ---------- sessions / models list ----------

    private void RebuildList()
    {
        foreach (Transform c in _listContent) Destroy(c.gameObject);
        float k = _k;
        float h = GameStyle.BodySize * 2.2f;
        string dim = Theme.Hex(Theme.Dim);

        if (_popup == Popup.Players)
        {
            BuildPlayers(k, h);
            return;
        }
        if (_popup == Popup.Alerts)
        {
            BuildAlertList(k);
            return;
        }

        Heading("SESSIONS");
        _sessionsKey = SessionsKey();
        foreach (var s in _ai.Sessions.ToList())
        {
            var session = s;
            var row = Ui.Rect("Session", _listContent);
            Ui.Row(row, 6 * k);
            Ui.Layout(row, minH: h * 1.1f, prefH: h * 1.1f, flexH: 0);

            if (_renaming == s)
            {
                var field = MakeInputField(row, false, "Session name");
                field.text = s.Name;
                Ui.Layout(field, flexW: 1, prefH: h);
                field.onSubmit.AddListener(t => { _ai.Rename(session, t); _renaming = null; _listDirty = true; });
                var save = Ui.Button(row, "SAVE", () => { _ai.Rename(session, field.text); _renaming = null; _listDirty = true; }, Ui.Tone.Accent, GameStyle.SmallSize * 0.85f);
                save.Layout.preferredWidth = 90 * k;
                var cancel = Ui.Button(row, "CANCEL", () => { _renaming = null; _listDirty = true; }, Ui.Tone.Normal, GameStyle.SmallSize * 0.85f);
                cancel.Layout.preferredWidth = 100 * k;
                EventSystem.current?.SetSelectedGameObject(field.gameObject);
                field.ActivateInputField();
            }
            else if (_confirmDelete == s)
            {
                var t = Ui.Text(row, $"Delete \"{Ui.Escape(s.Name)}\" and its Claude transcript?", GameStyle.SmallSize, Theme.Danger, TextAlignmentOptions.MidlineLeft);
                Ui.Layout(t, flexW: 1);
                var del = Ui.Button(row, "DELETE", () => { _ai.Delete(session); _confirmDelete = null; _listDirty = true; _dirty = true; }, Ui.Tone.Danger, GameStyle.SmallSize * 0.85f);
                del.Layout.preferredWidth = 100 * k;
                var cancel = Ui.Button(row, "CANCEL", () => { _confirmDelete = null; _listDirty = true; }, Ui.Tone.Normal, GameStyle.SmallSize * 0.85f);
                cancel.Layout.preferredWidth = 100 * k;
            }
            else
            {
                var temp = s.Temp ? $"<color={Theme.Hex(Theme.Warn)}>TEMP</color>  ·  " : "";
                var label = $"{Ui.Escape(s.Name)}\n<size=75%><color={dim}>{temp}{SuitAiController.LabelFor(s.Model)}  ·  {s.LastUsed.ToString("MMM d h:mm tt", CultureInfo.InvariantCulture)}</color></size>";
                var main = Ui.Button(row, label, () =>
                {
                    _ai.Select(session);
                    SetPopup(Popup.None);
                    FocusInput();
                }, s == _ai.Active ? Ui.Tone.Selected : Ui.Tone.Normal, GameStyle.SmallSize, TextAlignmentOptions.MidlineLeft);
                main.Label.enableWordWrapping = false;
                main.Label.overflowMode = TextOverflowModes.Ellipsis;
                main.Layout.flexibleWidth = 1;
                var rename = Ui.Button(row, "RENAME", () => { _renaming = session; _confirmDelete = null; _listDirty = true; }, Ui.Tone.Normal, GameStyle.SmallSize * 0.85f);
                rename.Layout.preferredWidth = 100 * k;
                var delete = Ui.Button(row, "DELETE", () => { _confirmDelete = session; _renaming = null; _listDirty = true; }, Ui.Tone.Normal, GameStyle.SmallSize * 0.85f);
                delete.Layout.preferredWidth = 100 * k;
            }
        }
        if (!_ai.HasSessions)
            Ui.Text(_listContent, "No sessions yet. Use + NEW or start typing.", GameStyle.SmallSize, Theme.Dim, TextAlignmentOptions.Center);

        void Heading(string title)
        {
            var t = Ui.Text(_listContent, title, GameStyle.SmallSize * 0.8f, Theme.Accent, TextAlignmentOptions.BottomLeft, false, "Heading");
            t.characterSpacing = 6f;
            Ui.Layout(t, minH: GameStyle.SmallSize * 2f, prefH: GameStyle.SmallSize * 2f);
        }
    }

    private string SessionsKey()
    {
        var sb = new System.Text.StringBuilder(_ai.Active?.Id);
        foreach (var s in _ai.Sessions) sb.Append('|').Append(s.Id).Append('/').Append(s.Name).Append('/').Append(s.Model).Append('/').Append(s.LastUsed.Ticks).Append(s.Temp ? "/t" : "");
        return sb.ToString();
    }

    // ---------- players (host) ----------

    // One row per player: online ones first, then everyone seen before. Host mode = they may use this PC's Claude.
    private void BuildPlayers(float k, float h)
    {
        _playersVersion = SuitAiAccess.Version;
        string dim = Theme.Hex(Theme.Dim), acc = Theme.Hex(Theme.Accent), warn = Theme.Hex(Theme.Warn);
        float bs = GameStyle.SmallSize * 0.85f;
        var top = Ui.Rect("Top", _listContent);
        Ui.Row(top, 6 * k, expandHeight: false);
        Ui.Layout(top, minH: ChipH, prefH: ChipH, flexH: 0);
        var back = Chip(top, "BACK TO SETTINGS", () => { _section = "MULTIPLAYER"; SetSettings(true); }, Ui.Tone.Normal, "Back");
        back.FitWidth(12 * k);
        Ui.Text(_listContent, "Host mode lets a player use your Claude (your usage and limits). Players using their own Claude only need to join the game.",
            GameStyle.SmallSize, Theme.Dim);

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
            if (conn != null && conn.State == SuitAiAccess.State.Pending) mode = $"<color={warn}>ASKING</color>";
            else if (always) mode = $"<color={acc}>ON</color>";
            else if (conn != null && conn.State == SuitAiAccess.State.Allowed) mode = $"<color={acc}>ON (THIS JOIN)</color>";
            else mode = $"<color={dim}>OFF</color>";
            string where = conn != null ? $"<color={acc}>online</color>"
                : r.seen > DateTime.MinValue ? "offline  ·  last seen " + r.seen.ToString("MMM d h:mm tt", CultureInfo.InvariantCulture) : "offline  ·  never seen here";
            var name = string.IsNullOrEmpty(r.name) ? "Unknown player" : Ui.Escape(r.name);

            var row = Ui.Rect("Player", _listContent);
            Ui.Row(row, 6 * k);
            Ui.Layout(row, minH: h * 1.1f, prefH: h * 1.1f, flexH: 0);

            if (_confirmForget == id)
            {
                var t = Ui.Text(row, $"Forget {name}? This also turns host mode off for them.", GameStyle.SmallSize, Theme.Danger, TextAlignmentOptions.MidlineLeft);
                Ui.Layout(t, flexW: 1);
                var yes = Ui.Button(row, "FORGET", () => { SuitAiPlayers.Forget(id); _confirmForget = 0; _listDirty = true; }, Ui.Tone.Danger, bs);
                yes.Layout.preferredWidth = 100 * k;
                var no = Ui.Button(row, "CANCEL", () => { _confirmForget = 0; _listDirty = true; }, Ui.Tone.Normal, bs);
                no.Layout.preferredWidth = 100 * k;
                continue;
            }

            var ver = conn != null ? SuitAiNet.ClientVersion(conn.Sender.Key) : null;
            if (ver != null && ver != SuitAiMod.Version) where += $"  ·  <color={warn}>Suit AI {Ui.Escape(ver)}, update needed</color>";
            var label = Ui.Text(row, $"{name}  <color={dim}>Steam {id}</color>\n<size=75%><color={dim}>{where}  ·  host mode </color>{mode}</size>",
                GameStyle.SmallSize, Theme.Text, TextAlignmentOptions.MidlineLeft);
            Ui.Layout(label, flexW: 1);

            if (conn != null && conn.State == SuitAiAccess.State.Pending)
            {
                var once = Ui.Button(row, "THIS JOIN", () => { SuitAiAccess.Accept(conn, false); _listDirty = true; }, Ui.Tone.Accent, bs);
                once.Layout.preferredWidth = 110 * k;
                var alw = Ui.Button(row, "ALWAYS", () => { SuitAiAccess.Accept(conn, true); _listDirty = true; }, Ui.Tone.Normal, bs);
                alw.Layout.preferredWidth = 100 * k;
                var deny = Ui.Button(row, "DENY", () => { SuitAiAccess.Deny(conn); _listDirty = true; }, Ui.Tone.Danger, bs);
                deny.Layout.preferredWidth = 90 * k;
                continue;
            }

            bool on = always || (conn != null && conn.State == SuitAiAccess.State.Allowed);
            if (on && !always)
            {
                var alw = Ui.Button(row, "ALWAYS", () => { SuitAiAccess.SetHostMode(id, true); _listDirty = true; }, Ui.Tone.Normal, bs);
                alw.Layout.preferredWidth = 100 * k;
            }
            var toggle = Ui.Button(row, on ? "TURN OFF" : "TURN ON", () => { SuitAiAccess.SetHostMode(id, !on); _listDirty = true; },
                on ? Ui.Tone.Danger : Ui.Tone.Accent, bs);
            toggle.Layout.preferredWidth = 110 * k;
            if (conn == null)
            {
                var forget = Ui.Button(row, "FORGET", () => { _confirmForget = id; _listDirty = true; }, Ui.Tone.Normal, bs);
                forget.Layout.preferredWidth = 100 * k;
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
            var t = Ui.Text(_listContent, $"{Ui.Escape(client.name ?? "player")}  <color={dim}>online  ·  {Ui.Escape(why)}</color>", GameStyle.SmallSize, Theme.Dim, TextAlignmentOptions.MidlineLeft);
            Ui.Layout(t, minH: h, prefH: h);
        }

        if (rows.Count == 0 && NetworkBase.Clients.Count == 0)
            Ui.Text(_listContent, "No players yet. Players appear here once Suit AI has checked their Steam ID.", GameStyle.SmallSize, Theme.Dim, TextAlignmentOptions.Center);
    }
}
