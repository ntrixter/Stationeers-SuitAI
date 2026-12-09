using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Assets.Scripts;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SuitAI;

/// <summary>
/// Drag-select on one TMP text and Ctrl+C to copy what is selected. One selection exists at a time across
/// the panel. While something is selected the game's keys are held off (Typing state) so Ctrl+C does not
/// also reach the game. Table cells are padded with no-break spaces; a copy turns those runs into tabs.
/// </summary>
internal sealed class SelectableText : MonoBehaviour, IPointerDownHandler, IDragHandler, IInitializePotentialDragHandler
{
    private const string InputStateKey = "SuitAI-select";
    private static SelectableText _active;

    public static Color HighlightColor = new Color(0.3f, 0.8f, 0.75f, 0.35f);
    /// <summary>Called after a copy with the copied text, e.g. to flash a "copied" note.</summary>
    public Action<string> Copied;

    private TMP_Text _text;
    private int _anchor = -1, _caret = -1;
    private RectTransform _layer;
    private readonly List<Image> _quads = new List<Image>();

    public static bool HasSelection => _active != null && _active._anchor >= 0 && _active._anchor != _active._caret;

    private void Awake()
    {
        _text = GetComponent<TMP_Text>();
        _text.raycastTarget = true;
    }

    private void OnDisable()
    {
        if (_active == this) ClearActive();
    }

    public static void ClearActive()
    {
        var a = _active;
        _active = null;
        if (a) a.Clear();
        try { KeyManager.RemoveInputState(InputStateKey); } catch { }
    }

    private void Clear()
    {
        _anchor = _caret = -1;
        foreach (var q in _quads) if (q) q.gameObject.SetActive(false);
    }

    public void OnInitializePotentialDrag(PointerEventData e) => e.useDragThreshold = false; // select from the first pixel

    public void OnPointerDown(PointerEventData e)
    {
        if (e.button != PointerEventData.InputButton.Left) return;
        if (_active != this) ClearActive();
        _active = this;
        int i = CharAt(e.position, e.pressEventCamera);
        if (e.clickCount >= 2 && i >= 0) { SelectWord(i); return; }
        _anchor = _caret = i;
        Redraw();
        try { KeyManager.SetInputState(InputStateKey, KeyInputState.Typing); } catch { }
    }

    public void OnDrag(PointerEventData e)
    {
        if (_active != this || _anchor < 0 || e.button != PointerEventData.InputButton.Left) return;
        int i = CharAt(e.position, e.pressEventCamera);
        if (i < 0) return;
        _caret = i;
        Redraw();
    }

    private void Update()
    {
        if (_active != this || !HasSelection) return;
        bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        if (ctrl && Input.GetKeyDown(KeyCode.C)) Copy();
        if (Input.GetKeyDown(KeyCode.Escape)) ClearActive();
    }

    private int CharAt(Vector2 screen, Camera cam)
    {
        if (_text.textInfo == null || _text.textInfo.characterCount == 0) return -1;
        int i = TMP_TextUtilities.FindNearestCharacter(_text, screen, cam, false);
        if (i < 0) return -1;
        // Past the middle of a character: the caret goes after it.
        var ci = _text.textInfo.characterInfo[i];
        RectTransformUtility.ScreenPointToLocalPointInRectangle(_text.rectTransform, screen, cam, out var local);
        float mid = (ci.bottomLeft.x + ci.topRight.x) / 2f;
        return local.x > mid ? i + 1 : i;
    }

    private void SelectWord(int i)
    {
        var info = _text.textInfo;
        int n = info.characterCount;
        i = Mathf.Clamp(i, 0, n - 1);
        int a = i, b = i;
        while (a > 0 && IsWord(info.characterInfo[a - 1].character)) a--;
        while (b < n && IsWord(info.characterInfo[b].character)) b++;
        _anchor = a;
        _caret = b;
        Redraw();
        try { KeyManager.SetInputState(InputStateKey, KeyInputState.Typing); } catch { }
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-';

    private void Redraw()
    {
        foreach (var q in _quads) if (q) q.gameObject.SetActive(false);
        if (_anchor < 0 || _caret < 0 || _anchor == _caret) return;
        var info = _text.textInfo;
        int a = Mathf.Min(_anchor, _caret), b = Mathf.Min(Mathf.Max(_anchor, _caret), info.characterCount);
        if (!_layer)
        {
            _layer = Ui.Rect("Selection", _text.transform);
            Ui.Stretch(_layer);
            _layer.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        }
        int used = 0;
        int line = -1;
        float x0 = 0, x1 = 0;
        for (int i = a; i < b; i++)
        {
            var ci = info.characterInfo[i];
            if (ci.lineNumber != line)
            {
                if (line >= 0) Quad(ref used, line, x0, x1);
                line = ci.lineNumber;
                x0 = ci.bottomLeft.x;
                x1 = ci.topRight.x;
            }
            else
            {
                x0 = Mathf.Min(x0, ci.bottomLeft.x);
                x1 = Mathf.Max(x1, ci.topRight.x);
            }
        }
        if (line >= 0) Quad(ref used, line, x0, x1);
    }

    private void Quad(ref int used, int line, float x0, float x1)
    {
        var li = _text.textInfo.lineInfo[line];
        if (x1 <= x0) x1 = x0 + _text.fontSize * 0.3f; // an empty line: a sliver
        Image q;
        if (used < _quads.Count) q = _quads[used];
        else
        {
            var rt = Ui.Rect("Quad", _layer);
            q = rt.gameObject.AddComponent<Image>();
            q.raycastTarget = false;
            _quads.Add(q);
        }
        used++;
        q.color = HighlightColor;
        q.gameObject.SetActive(true);
        var r = q.rectTransform;
        // characterInfo is in the text's local space; the layer is stretched over the text with the same pivot.
        var pivot = _text.rectTransform.pivot;
        r.anchorMin = r.anchorMax = pivot;
        r.pivot = new Vector2(0, 0);
        r.anchoredPosition = new Vector2(x0, li.descender);
        r.sizeDelta = new Vector2(x1 - x0, li.ascender - li.descender);

    }

    private static readonly Regex Padding = new Regex(" {2,}");

    public string SelectedText()
    {
        if (!HasSelection) return "";
        var info = _text.textInfo;
        int a = Mathf.Min(_anchor, _caret), b = Mathf.Min(Mathf.Max(_anchor, _caret), info.characterCount);
        var sb = new StringBuilder();
        int lastLine = -1;
        for (int i = a; i < b; i++)
        {
            var ci = info.characterInfo[i];
            // A wrapped line has no line feed of its own; keep a space there.
            if (lastLine >= 0 && ci.lineNumber != lastLine && sb.Length > 0 && sb[sb.Length - 1] != '\n' && sb[sb.Length - 1] != ' ' && ci.character != '\n' && ci.character != ' ')
                sb.Append(' ');
            lastLine = ci.lineNumber;
            sb.Append(ci.character);
        }
        var s = Padding.Replace(sb.ToString(), "\t").Replace(' ', ' ');
        s = Regex.Replace(s, "[ \t]+\n", "\n");
        return s.TrimEnd();
    }

    private void Copy()
    {
        var s = SelectedText();
        if (s.Length == 0) return;
        try
        {
            GUIUtility.systemCopyBuffer = s;
            Copied?.Invoke(s);
        }
        catch (Exception e) { Log.Warn("Copy failed: " + e.Message); }
    }
}
