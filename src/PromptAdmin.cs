using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BepInEx.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// The IC prompt settings for joined players in host mode: they see the host's PROMPTS list and change
/// AllowIcPrompts, the model, the hourly limit and the shortest cooldown. Host and joining player side.
/// The host checks every message: verified Steam ID, access allowed, and on AllowedSteamIds (not only accepted for
/// this join). Everything the joining player gets from the host is capped, and escaped where it is shown.
/// </summary>
internal static class PromptAdmin
{
    public const int MaxPerHourLow = 1, MaxPerHourHigh = 1000, MinEveryLow = 10, MinEveryHigh = 86400;
    private const int StatsSent = 20;

    public sealed class Line
    {
        public string Chip, Text, Result;
        public int Number, Runs, Raised, Skipped;
        public long Tokens;
        public double Cost;
    }

    public sealed class State
    {
        public bool Allow, Enabled = true, ClaudeFound = true, Running;
        public string Model = "";
        public int MaxPerHour = 20, MinEvery = 60, Queued;
        public readonly List<Line> Lines = new List<Line>();
    }

    /// <summary>Bumped when a joining player's copy changes, or when a joined player changed this host's settings.</summary>
    public static int Version { get; private set; }

    // ---------- host ----------

    private static bool _claudeFound;
    private static float _claudeCheckAt = -1f, _nextRefusalLog;

    /// <summary>Host, main thread: prompts-get and prompts-set from a joined player.</summary>
    public static void HandleClient(Sender from, JObject o, string op)
    {
        if (!AlertBus.AllowRate(from.Key, "prompts", 5)) return;
        if (!SuitAiAccess.MayManage(from))
        {
            float now = Time.realtimeSinceStartup;
            bool say = op == "prompts-set" && now >= _nextRefusalLog; // one log line in 10 s, however often they try
            if (say) _nextRefusalLog = now + 10f;
            if (say) Log.Warn($"IC prompt setting change refused for {from}: not in host mode on the allow list.");
            SuitAiAccess.SendState(from); // their panel hides PROMPTS again
            return;
        }
        if (op == "prompts-set")
        {
            var who = Alert.OneLine(SuitAiAccess.Get(from).Label, 120);
            string refused = Apply(o["k"]?.Type == JTokenType.String ? (string)o["k"] : null, o["v"], out var change);
            if (refused != null) Log.Warn($"IC prompt setting change by {who} refused: {refused}");
            else if (change != null) Log.Info($"IC prompt setting changed by {who}: {change}");
            Version++;
            SendState(from, null, refused);
            return;
        }
        SendState(from, o["h"]?.Type == JTokenType.String ? (string)o["h"] : null, null);
    }

    // Checks the value, sets it on the host's config entry (BepInEx saves the file) and says what changed.
    private static string Apply(string key, JToken v, out string change)
    {
        change = null;
        switch (key)
        {
            case "allow":
                if (v?.Type != JTokenType.Boolean) return "bad value for AllowIcPrompts";
                return Set(SuitAiConfig.AllowIcPrompts, (bool)v, out change);
            case "model":
                var m = v?.Type == JTokenType.String ? (string)v : null;
                if (m == null || (m != "" && !IcTag.PromptModels.Contains(m))) return "bad value for Model";
                return Set(SuitAiConfig.PromptModel, m, out change);
            case "max":
                if (!Whole(v, MaxPerHourLow, MaxPerHourHigh, out var max)) return "bad value for MaxPerHour";
                return Set(SuitAiConfig.PromptMaxPerHour, max, out change);
            case "min":
                if (!Whole(v, MinEveryLow, MinEveryHigh, out var min)) return "bad value for MinEvery";
                return Set(SuitAiConfig.PromptMinEvery, min, out change);
            default:
                return "unknown setting";
        }
    }

    private static bool Whole(JToken t, int low, int high, out int value)
    {
        value = 0;
        if (t?.Type != JTokenType.Integer || !(((JValue)t).Value is long l) || l < low || l > high) return false;
        value = (int)l;
        return true;
    }

    private static string Set<T>(ConfigEntry<T> entry, T value, out string change)
    {
        change = null;
        var old = entry.Value;
        if (EqualityComparer<T>.Default.Equals(old, value)) return null;
        change = $"{entry.Definition.Key} \"{old}\" -> \"{value}\"";
        try
        {
            entry.Value = value;
        }
        catch (Exception e) { change += " (in use now, but the host's settings file could not be saved: " + e.Message + ")"; }
        return null;
    }

    private static void SendState(Sender to, string haveHash, string refused)
    {
        float now = Time.realtimeSinceStartup;
        if (_claudeCheckAt < 0f || now - _claudeCheckAt > 30f)
        {
            _claudeCheckAt = now;
            _claudeFound = SuitAiConfig.ResolveClaudePath() != null;
        }
        var lines = new JArray();
        foreach (var s in IcPrompts.AllStats.Take(StatsSent))
            lines.Add(new JObject
            {
                ["c"] = s.Chip, ["l"] = s.Line, ["t"] = s.Text, ["r"] = s.Runs, ["a"] = s.Raised, ["s"] = s.Skipped,
                ["tok"] = s.Tokens, ["usd"] = Math.Round(s.Cost, 4), ["res"] = Alert.OneLine(s.LastResult, 200),
            });
        var st = new JObject
        {
            ["allow"] = SuitAiConfig.AllowIcPrompts.Value,
            ["on"] = SuitAiConfig.PromptsEnabled.Value,
            ["model"] = (SuitAiConfig.PromptModel.Value ?? "").Trim().ToLowerInvariant(),
            ["max"] = SuitAiConfig.PromptMaxPerHour.Value,
            ["min"] = SuitAiConfig.PromptMinEvery.Value,
            ["exe"] = _claudeFound,
            ["run"] = IcPrompts.Running,
            ["q"] = IcPrompts.Queued,
            ["lines"] = lines,
        };
        var hash = IcTag.HashOf(st.ToString(Formatting.None));
        if (refused == null && haveHash == hash) return; // nothing new since their last answer
        SuitAiNet.SendToClient(to.Key, new JObject { ["op"] = "prompts", ["h"] = hash, ["st"] = st, ["no"] = refused });
    }

    // ---------- joining player ----------

    /// <summary>The host's settings as last heard, or null.</summary>
    public static State Remote { get; private set; }
    /// <summary>Why the host refused the last change, or null.</summary>
    public static string Refused { get; private set; }

    private static string _hash;
    private static float _nextAsk;
    private static bool _asking;

    public static void ResetClient()
    {
        Remote = null;
        Refused = null;
        _hash = null;
        _asking = false;
        Version++;
    }

    /// <summary>Every frame: asks the host for changes every few seconds while the PROMPTS section is on show.</summary>
    public static void ClientTick(bool showing)
    {
        float now = Time.realtimeSinceStartup;
        if (!showing) { _asking = false; return; }
        if (_asking && now < _nextAsk) return;
        _asking = true;
        _nextAsk = now + 5f;
        SuitAiNet.SendToHost(new JObject { ["op"] = "prompts-get", ["h"] = _hash });
    }

    /// <summary>Changes one setting on the host. Shown at once; the host's answer is what counts.</summary>
    public static void Ask(string key, JToken value)
    {
        if (Remote == null) return;
        switch (key)
        {
            case "allow": Remote.Allow = (bool)value; break;
            case "model": Remote.Model = (string)value; break;
            case "max": Remote.MaxPerHour = (int)value; break;
            case "min": Remote.MinEvery = (int)value; break;
        }
        Refused = null;
        _hash = null; // if the answer is lost, the next request gets the whole state
        Version++;
        SuitAiNet.SendToHost(new JObject { ["op"] = "prompts-set", ["k"] = key, ["v"] = value });
    }

    public static void ApplyFromHost(JObject o)
    {
        if (!(o["st"] is JObject st)) return;
        var s = new State
        {
            Allow = Flag(st["allow"]),
            Enabled = Flag(st["on"]),
            ClaudeFound = Flag(st["exe"]),
            Running = Flag(st["run"]),
            Model = Text(st["model"], 40),
            MaxPerHour = Number(st["max"]),
            MinEvery = Number(st["min"]),
            Queued = Number(st["q"]),
        };
        foreach (var l in (st["lines"] as JArray)?.OfType<JObject>().Take(StatsSent) ?? Enumerable.Empty<JObject>())
            s.Lines.Add(new Line
            {
                Chip = Text(l["c"], Alert.MaxName), Text = Text(l["t"], Alert.MaxLine), Result = Text(l["res"], 200),
                Number = Number(l["l"]), Runs = Number(l["r"]), Raised = Number(l["a"]), Skipped = Number(l["s"]),
                Tokens = (long)Real(l["tok"]), Cost = Real(l["usd"]),
            });
        Remote = s;
        _hash = Text(o["h"], 20);
        var no = Text(o["no"], 200);
        Refused = no.Length > 0 ? no : null;
        Version++;
    }

    private static bool Flag(JToken t) => t?.Type == JTokenType.Boolean && (bool)t;
    private static string Text(JToken t, int max) => t?.Type == JTokenType.String ? Alert.OneLine((string)t, max) : "";
    private static double Real(JToken t) => t != null && (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) ? Math.Max(0, Math.Min(1e15, (double)t)) : 0;
    private static int Number(JToken t) => (int)Math.Min(1e9, Real(t));

    /// <summary>One line of the PROMPTS list, for the host's own panel and a joined player's.</summary>
    public static IEnumerable<Line> HostLines => IcPrompts.AllStats.Take(30).Select(s => new Line
    {
        Chip = s.Chip, Text = s.Text, Result = s.LastResult, Number = s.Line, Runs = s.Runs, Raised = s.Raised,
        Skipped = s.Skipped, Tokens = s.Tokens, Cost = s.Cost,
    });
}
