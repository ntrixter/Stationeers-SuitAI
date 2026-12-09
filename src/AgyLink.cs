using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>
/// One `agy acp` process (Google Antigravity CLI) speaking ACP: JSON-RPC 2.0, one message per line on stdin/stdout.
/// Holds one ACP session. No Unity types, so it can be tested outside the game.
/// Callbacks run inside <see cref="Pump"/>, on the caller's thread.
/// </summary>
public sealed class AgyLink : IDisposable
{
    public const int ProtocolVersion = 1;

    private readonly ClaudeProcess _pipe = new ClaudeProcess();
    private readonly Dictionary<long, Action<JToken, JObject>> _pending = new Dictionary<long, Action<JToken, JObject>>();
    private readonly Dictionary<string, JArray> _permissionOptions = new Dictionary<string, JArray>();
    private readonly HashSet<string> _seenToolCalls = new HashSet<string>();
    private long _nextId;
    private bool _replaying;
    private string _queuedPrompt;
    private string _cwd, _resumeId, _promptAppend, _model, _effort;
    private JArray _mcpServers;

    /// <summary>Sent to agy in initialize.</summary>
    public string ClientVersion { get; set; } = "0";
    public string SessionId { get; private set; }
    public bool Ready { get; private set; }
    public bool InTurn { get; private set; }
    public bool Alive => _pipe.Alive;
    public bool HasOutput => _pipe.HasLines;
    /// <summary>Base model ids (e.g. gemini-4-neon) and names, as agy offered them for this session.</summary>
    public List<ModelOption> Models { get; } = new List<ModelOption>();
    public string ModelName { get; private set; }

    /// <summary>Session is ready. resumed = false when an earlier conversation could not be loaded.</summary>
    public Action<string, bool> OnReady;
    public Action<string> OnText;
    /// <summary>A new tool call (the ACP tool_call update: name, kind, rawInput, locations, title).</summary>
    public Action<JObject> OnToolCall;
    /// <summary>A tool call failed: (name, message).</summary>
    public Action<string, string> OnToolFailed;
    /// <summary>The agent asks before running a tool: (request id, toolCall).</summary>
    public Action<JToken, JObject> OnPermission;
    /// <summary>A prompt turn ended: (stopReason, error message or null).</summary>
    public Action<string, string> OnTurnEnd;
    /// <summary>Context window use: (tokens used, window size).</summary>
    public Action<long, long> OnContext;
    /// <summary>Setup failed; the link is unusable.</summary>
    public Action<string> OnFatal;

    public void Start(string exe, string cwd, IList<string> extraArgs, string resumeId, JArray mcpServers,
        string promptAppend, string model, string effort)
    {
        _cwd = cwd;
        _resumeId = resumeId;
        _mcpServers = mcpServers ?? new JArray();
        _promptAppend = promptAppend;
        _model = model;
        _effort = effort;
        var args = new List<string> { "acp" };
        if (extraArgs != null) args.AddRange(extraArgs);
        _pipe.Start(exe, cwd, args, model);
        Request("initialize", new JObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["clientCapabilities"] = new JObject(),
            ["clientInfo"] = new JObject { ["name"] = "SuitAI", ["version"] = ClientVersion },
        }, (result, error) =>
        {
            if (error != null) { Fatal("Antigravity did not start: " + ErrorText(error)); return; }
            var v = result?["protocolVersion"]?.Value<int?>();
            if (v != ProtocolVersion) { Fatal($"Antigravity speaks ACP version {v}; Suit AI needs {ProtocolVersion}."); return; }
            if (_resumeId != null) LoadSession(); else NewSession(true);
        });
    }

    private JObject SessionParams()
    {
        var p = new JObject { ["cwd"] = _cwd, ["mcpServers"] = _mcpServers.DeepClone() };
        if (!string.IsNullOrEmpty(_promptAppend))
            p["_meta"] = new JObject { ["antigravity"] = new JObject { ["systemPrompt"] = new JObject { ["append"] = _promptAppend } } };
        return p;
    }

    private void LoadSession()
    {
        var p = SessionParams();
        p["sessionId"] = _resumeId;
        _replaying = true; // session/load replays the history as updates; the panel already has it
        Request("session/load", p, (result, error) =>
        {
            _replaying = false;
            if (error != null)
            {
                Log.Warn("Antigravity could not load session " + _resumeId + ": " + ErrorText(error));
                NewSession(false);
                return;
            }
            SessionId = _resumeId;
            ReadOptions(result as JObject);
            ApplyOptions(true);
        });
    }

    private void NewSession(bool asked)
    {
        Request("session/new", SessionParams(), (result, error) =>
        {
            if (error != null) { Fatal("Antigravity could not start a session: " + ErrorText(error)); return; }
            SessionId = (string)result?["sessionId"];
            if (SessionId == null) { Fatal("Antigravity returned no session id."); return; }
            ReadOptions(result as JObject);
            ApplyOptions(asked);
        });
    }

    private void ReadOptions(JObject result)
    {
        if (result?["configOptions"] is not JArray opts) return;
        var model = opts.FirstOrDefault(o => (string)o["id"] == "model");
        if (model?["options"] is JArray list)
        {
            Models.Clear();
            foreach (var o in list)
            {
                var id = (string)o["value"];
                if (!string.IsNullOrEmpty(id)) Models.Add(new ModelOption(id, (string)o["name"] ?? id));
            }
        }
        var cur = (string)model?["currentValue"];
        ModelName = Models.FirstOrDefault(m => m.Alias == cur)?.Label ?? cur;
    }

    // Mode, model, then effort, then ready. Unknown values are skipped with a warning.
    private void ApplyOptions(bool resumedOrNew)
    {
        void Done()
        {
            Ready = true;
            OnReady?.Invoke(SessionId, resumedOrNew);
            if (_queuedPrompt != null) { var t = _queuedPrompt; _queuedPrompt = null; Prompt(t); }
        }
        void Effort()
        {
            if (string.IsNullOrEmpty(_effort)) { Done(); return; }
            SetOption("thought_level", _effort == "max" ? "xhigh" : _effort, Done);
        }
        void Model()
        {
            if (string.IsNullOrEmpty(_model) || (Models.Count > 0 && Models.All(m => m.Alias != _model))) { Effort(); return; }
            SetOption("model", _model, () =>
            {
                ModelName = Models.FirstOrDefault(m => m.Alias == _model)?.Label ?? _model;
                Effort();
            });
        }
        // Default mode asks before every file write, command and game-changing MCP tool. Never agy's auto
        // mode, even if the player's agy settings make it the default: Suit AI's own checks must see each one.
        SetOption("mode", "default", Model);
    }

    private void SetOption(string id, string value, Action next)
    {
        Request("session/set_config_option", new JObject { ["sessionId"] = SessionId, ["configId"] = id, ["value"] = value },
            (result, error) =>
            {
                if (error != null) Log.Warn($"Antigravity refused {id}={value}: {ErrorText(error)}");
                next();
            });
    }

    /// <summary>Sends a prompt, or queues it until the session is ready. One turn at a time.</summary>
    public void Prompt(string text)
    {
        if (!Ready) { _queuedPrompt = text; InTurn = true; return; }
        InTurn = true;
        Request("session/prompt", new JObject
        {
            ["sessionId"] = SessionId,
            ["prompt"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
        }, (result, error) =>
        {
            InTurn = false;
            _seenToolCalls.Clear();
            OnTurnEnd?.Invoke((string)result?["stopReason"] ?? "error", error != null ? ErrorText(error) : null);
        });
    }

    public void Cancel()
    {
        if (!Ready)
        {
            if (_queuedPrompt != null) { _queuedPrompt = null; InTurn = false; OnTurnEnd?.Invoke("cancelled", null); }
            return;
        }
        // ACP: pending permission requests must be answered "cancelled".
        foreach (var id in _permissionOptions.Keys.ToList()) Answer(JToken.Parse(id), null);
        Notify("session/cancel", new JObject { ["sessionId"] = SessionId });
    }

    /// <summary>Answers a permission request. allow = null answers "cancelled".</summary>
    public void Answer(JToken id, bool? allow)
    {
        var key = id.ToString(Newtonsoft.Json.Formatting.None);
        if (!_permissionOptions.TryGetValue(key, out var options)) return;
        _permissionOptions.Remove(key);
        JObject outcome;
        if (allow == null) outcome = new JObject { ["outcome"] = "cancelled" };
        else
        {
            var kind = allow.Value ? "allow_once" : "reject_once";
            var opt = options.FirstOrDefault(o => (string)o["kind"] == kind)
                      ?? options.FirstOrDefault(o => ((string)o["kind"] ?? "").StartsWith(allow.Value ? "allow" : "reject"));
            outcome = opt == null
                ? new JObject { ["outcome"] = "cancelled" }
                : new JObject { ["outcome"] = "selected", ["optionId"] = opt["optionId"] };
        }
        _pipe.Send(new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JObject { ["outcome"] = outcome } });
    }

    public void Pump(int budget = 200)
    {
        while (budget-- > 0 && _pipe.TryRead(out var line))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JObject msg;
            try { msg = JObject.Parse(line); }
            catch { continue; }
            try { Handle(msg); }
            catch (Exception e) { Log.Error("Antigravity message handling failed", e); }
        }
    }

    public string DrainStderr() => _pipe.DrainStderr();

    private void Handle(JObject msg)
    {
        var method = (string)msg["method"];
        var id = msg["id"];
        if (method == null)
        {
            if (id == null || id.Type != JTokenType.Integer) return;
            var key = id.Value<long>();
            if (!_pending.TryGetValue(key, out var cb)) return;
            _pending.Remove(key);
            cb(msg["result"], msg["error"] as JObject);
            return;
        }
        if (id != null)
        {
            if (method == "session/request_permission") HandlePermission(id, msg["params"] as JObject);
            else _pipe.Send(new JObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id,
                ["error"] = new JObject { ["code"] = -32601, ["message"] = "Not supported by Suit AI: " + method },
            });
            return;
        }
        if (method == "session/update" && !_replaying) HandleUpdate(msg["params"]?["update"] as JObject);
    }

    private void HandlePermission(JToken id, JObject p)
    {
        var toolCall = p?["toolCall"] as JObject ?? new JObject();
        _permissionOptions[id.ToString(Newtonsoft.Json.Formatting.None)] = p?["options"] as JArray ?? new JArray();
        if (OnPermission == null) Answer(id, false);
        else OnPermission(id, toolCall);
    }

    private void HandleUpdate(JObject u)
    {
        if (u == null) return;
        switch ((string)u["sessionUpdate"])
        {
            case "agent_message_chunk":
                var text = (string)u["content"]?["text"];
                if (!string.IsNullOrEmpty(text)) OnText?.Invoke(text);
                break;
            case "tool_call":
            {
                var tcId = (string)u["toolCallId"];
                if (tcId == null || !_seenToolCalls.Add(tcId)) break;
                OnToolCall?.Invoke(u);
                break;
            }
            case "usage_update":
                var size = u["size"]?.Value<long?>() ?? 0;
                if (size > 0) OnContext?.Invoke(u["used"]?.Value<long?>() ?? 0, size);
                break;
            case "tool_call_update":
                if ((string)u["status"] == "failed")
                    OnToolFailed?.Invoke((string)u["name"] ?? (string)u["title"], OutputText(u));
                break;
        }
    }

    public static JObject RawInput(JObject toolCall) =>
        toolCall?["rawInput"] as JObject ?? toolCall?["args"] as JObject ?? new JObject();

    private static string OutputText(JObject u)
    {
        var raw = u["rawOutput"];
        if (raw?.Type == JTokenType.String) return (string)raw;
        if (raw is JObject o && o.Count > 0) return o.ToString(Newtonsoft.Json.Formatting.None);
        var texts = (u["content"] as JArray)?.Select(c => (string)c["content"]?["text"]).Where(t => !string.IsNullOrEmpty(t));
        return texts == null ? "" : string.Join("\n", texts);
    }

    private void Request(string method, JObject p, Action<JToken, JObject> cb)
    {
        var id = ++_nextId;
        _pending[id] = cb;
        _pipe.Send(new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p });
    }

    private void Notify(string method, JObject p) =>
        _pipe.Send(new JObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p });

    private void Fatal(string message)
    {
        Ready = false;
        InTurn = false;
        OnFatal?.Invoke(message);
    }

    private static string ErrorText(JObject error)
    {
        var m = (string)error?["message"] ?? "unknown error";
        var data = error?["data"];
        return data == null ? m : m + " " + data.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>
    /// One quota window ("5h" or "weekly") from `agy usage --json` (command.data.groups) for a model:
    /// the group whose description names the model, else the Gemini or non-Gemini group by model id.
    /// used = fraction used (0..1); resetsAt = unix seconds, 0 if unknown.
    /// </summary>
    public static (float used, long resetsAt)? QuotaWindow(JArray groups, string modelLabel, string modelId, string window)
    {
        if (groups == null) return null;
        bool gemini = (modelId ?? "").StartsWith("gemini", StringComparison.OrdinalIgnoreCase);
        var group = groups.FirstOrDefault(g => !string.IsNullOrEmpty(modelLabel) && ((string)g["description"] ?? "").IndexOf(modelLabel, StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? groups.FirstOrDefault(g => (((string)g["name"] ?? "").IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0) == gemini);
        var bucket = (group?["buckets"] as JArray)?.FirstOrDefault(b => (string)b["window"] == window);
        var remaining = bucket?["remaining_fraction"]?.Value<float?>();
        if (remaining == null) return null;
        long resets = 0;
        var rt = bucket["reset_time"];
        if (rt?.Type == JTokenType.Date) // Json.NET parses ISO dates by default
            resets = new DateTimeOffset(rt.Value<DateTime>().ToUniversalTime()).ToUnixTimeSeconds();
        else if (rt != null && DateTimeOffset.TryParse((string)rt, System.Globalization.CultureInfo.InvariantCulture,
                     System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
            resets = at.ToUnixTimeSeconds();
        return (1f - remaining.Value, resets);
    }

    public void Dispose() => _pipe.Dispose();
}
