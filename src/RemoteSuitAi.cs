using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Used when this game is a client of someone else's game. Claude runs on the host's PC; this mirrors
/// the host's state for this player and forwards the panel's actions.
/// </summary>
internal sealed class RemoteSuitAi : ISuitAi
{
    private readonly List<SessionInfo> _sessions = new List<SessionInfo>();
    private SessionInfo _active;
    private bool _connected;
    private float _started, _nextHello;

    public event Action ContentChanged;

    public SessionInfo Active => _active;
    public IEnumerable<SessionInfo> Sessions => _sessions.OrderByDescending(s => s.LastUsed);
    public bool HasSessions => _sessions.Count > 0;
    public bool Busy { get; private set; }
    public string Status { get; private set; } = "Connecting";
    public string LastModelName { get; private set; }
    public int PendingApprovals => _active?.Log?.Count(e => e.Approval != null && !e.Approval.Resolved) ?? 0;
    public UsageWindow FiveHour { get; private set; }
    public UsageWindow SevenDay { get; private set; }

    public string Banner => _connected ? "HOST PC"
        : Time.realtimeSinceStartup - _started > 30f ? "HOST HAS NO SUIT AI" : "CONNECTING";

    public bool AutoApprove
    {
        get => SuitAiConfig.AutoApprove;
        set
        {
            SuitAiConfig.AutoApprove = value;
            SuitAiNet.SendToHost(new JObject { ["op"] = "auto", ["on"] = value });
        }
    }

    public RemoteSuitAi()
    {
        _started = Time.realtimeSinceStartup;
        SuitAiNet.Clear();
    }

    public void Update()
    {
        // A host without the mod cannot decode the message, so stop asking after a few tries.
        if (!_connected && Time.realtimeSinceStartup >= _nextHello && Time.realtimeSinceStartup - _started < 30f)
        {
            _nextHello = Time.realtimeSinceStartup + 3f;
            SuitAiNet.SendToHost(new JObject { ["op"] = "hello", ["v"] = 1, ["auto"] = SuitAiConfig.AutoApprove });
        }
        SuitAiNet.Pump((_, o) => { if ((string)o["op"] == "state") Apply(o); });
    }

    private void Apply(JObject o)
    {
        if (!_connected) { _connected = true; Status = "Standby"; }
        if (o["h"] is JObject h)
        {
            Busy = (bool?)h["busy"] == true;
            Status = (string)h["status"] ?? "Standby";
            LastModelName = (string)h["model"];
            FiveHour = ReadWindow(h["five"]);
            SevenDay = ReadWindow(h["seven"]);
            var auto = (bool?)h["auto"];
            if (auto.HasValue && auto.Value != SuitAiConfig.AutoApprove) SuitAiConfig.AutoApprove = auto.Value;

            var byId = _sessions.ToDictionary(s => s.Id);
            _sessions.Clear();
            foreach (var t in h["sessions"] as JArray ?? new JArray())
            {
                var id = (string)t["id"];
                if (!byId.TryGetValue(id, out var s)) s = new SessionInfo { Id = id };
                s.Name = (string)t["name"];
                s.Model = (string)t["model"];
                s.Effort = (string)t["effort"];
                s.LastUsed = (DateTime?)t["used"] ?? DateTime.Now;
                _sessions.Add(s);
            }

            var activeId = (string)h["active"];
            var next = _sessions.FirstOrDefault(s => s.Id == activeId);
            if (next != _active || (bool?)o["reset"] == true)
            {
                if (_active != null) _active.Log = null;
                _active = next;
                if (_active != null) _active.Log = new List<ChatEntry>();
            }
        }

        var log = _active?.Log;
        if (log != null)
        {
            foreach (var t in o["e"] as JArray ?? new JArray())
            {
                int i = (int)t["i"];
                while (log.Count <= i) log.Add(new ChatEntry { Kind = EntryKind.System, Text = "", Version = -2 });
                var e = log[i];
                e.Kind = (EntryKind)(int)t["k"];
                e.Text = (string)t["t"] ?? "";
                e.Version = (int)t["v"];
                bool pending = (bool?)t["a"] == true;
                if (pending) e.Approval ??= new PendingApproval();
                else if (e.Approval != null) e.Approval.Resolved = true;
            }
        }
        ContentChanged?.Invoke();
    }

    private static UsageWindow ReadWindow(JToken t) =>
        t is JObject o ? new UsageWindow { Utilization = (float)o["u"], ResetsAt = (long)o["r"] } : null;

    private bool Ready()
    {
        if (_connected) return true;
        LocalNote("Not connected to the host's Suit AI. Both players need the Suit AI mod.");
        return false;
    }

    private void LocalNote(string text)
    {
        if (_active?.Log == null) return;
        _active.Log.Add(new ChatEntry { Kind = EntryKind.Error, Text = text });
        ContentChanged?.Invoke();
    }

    public void Send(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Busy) return;
        if (!_connected)
        {
            if (_active == null) { _active = new SessionInfo { Id = "", Name = "Not connected", Log = new List<ChatEntry>() }; }
            Ready();
            return;
        }
        SuitAiNet.SendToHost(new JObject { ["op"] = "send", ["text"] = text.Trim() });
        Busy = true;
        Status = "Sending";
    }

    public void Interrupt() { if (Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "interrupt" }); }

    public void Resolve(ChatEntry entry, bool approve)
    {
        var i = _active?.Log?.IndexOf(entry) ?? -1;
        if (i < 0 || entry.Approval == null || entry.Approval.Resolved || !Ready()) return;
        entry.Approval.Resolved = true; // hide the buttons until the host confirms
        SuitAiNet.SendToHost(new JObject { ["op"] = "resolve", ["i"] = i, ["approve"] = approve });
        ContentChanged?.Invoke();
    }

    public void Select(SessionInfo s) { if (s != null && Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "select", ["id"] = s.Id }); }

    public SessionInfo NewSession()
    {
        if (Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "new" });
        return null;
    }

    public void Rename(SessionInfo s, string name)
    {
        if (s == null || string.IsNullOrWhiteSpace(name) || !Ready()) return;
        s.Name = name.Trim();
        SuitAiNet.SendToHost(new JObject { ["op"] = "rename", ["id"] = s.Id, ["name"] = s.Name });
    }

    public void Delete(SessionInfo s) { if (s != null && Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "delete", ["id"] = s.Id }); }

    public void SetModel(string alias) { if (Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "model", ["alias"] = alias }); }

    public void SetEffort(string effort) { if (Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "effort", ["effort"] = effort ?? "" }); }

    public void Dispose() => SuitAiNet.Clear();
}
