using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assets.Scripts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Runs on the host. Each remote player in host mode gets their own controller (own sessions,
/// own Claude process, own Ask/Auto setting) on this PC. Their panel mirrors it over the network.
/// Players using their own Claude only send "mcp" requests, relayed by <see cref="McpHostRelay"/>.
/// </summary>
internal static class SuitAiHost
{
    private sealed class Player
    {
        public Sender Sender;
        public long Connection => Sender.Key;
        public ulong SteamId;
        public string Name;
        public SuitAiController Ai;
        public bool Dirty = true;
        public string SentSessionId;
        public string SentHeader;
        public readonly Dictionary<ChatEntry, int> Sent = new Dictionary<ChatEntry, int>();
    }

    private static readonly Dictionary<Sender, Player> Players = new Dictionary<Sender, Player>();
    private static float _nextSend, _nextCheck;

    public static int PlayerCount => Players.Count;

    public static void Update()
    {
        if (!SuitAiNet.IsHost)
        {
            if (Players.Count > 0) Shutdown();
            return;
        }

        SuitAiNet.Pump(Handle);
        SuitAiAccess.Tick();
        McpHostRelay.Pump();

        float now = Time.realtimeSinceStartup;
        if (now >= _nextCheck)
        {
            _nextCheck = now + 1f;
            SuitAiNet.ForgetHostSessions(k => NetworkBase.Clients.Any(c => c.connectionId == k));
            McpHostRelay.Forget(s => NetworkBase.Clients.Any(c => c.connectionId == s.Key));
            SuitApi.ForgetPrefs(k => NetworkBase.Clients.Any(c => c.connectionId == k));
            foreach (var p in Players.Values.ToList())
            {
                bool present = NetworkBase.Clients.Any(c => c.connectionId == p.Connection);
                if (present && SuitAiAccess.Check(p.Sender) == SuitAiAccess.State.Allowed) continue;
                Log.Info($"Remote player {p.Name} {(present ? "lost access" : "left")}; stopping their Suit AI.");
                p.Ai.Dispose();
                Players.Remove(p.Sender);
            }
        }

        foreach (var p in Players.Values) p.Ai.Update();
        IcWatch.HostTick(k => NetworkBase.Clients.Any(c => c.connectionId == k && c.state == ClientState.Ready));

        if (now < _nextSend) return;
        _nextSend = now + 0.15f;
        foreach (var p in Players.Values)
            if (NetworkBase.Clients.Any(c => c.connectionId == p.Connection && c.state == ClientState.Ready)) Push(p);
    }

    public static void Shutdown()
    {
        foreach (var p in Players.Values) p.Ai.Dispose();
        Players.Clear();
        McpHostRelay.Forget(_ => false);
        SuitAiAccess.Shutdown();
        SuitAiNet.Clear();
    }

    private static void Handle(Sender from, JObject o)
    {
        // The sender comes from the transport (see PacketSender), never from the payload.
        if (!from.Known)
        {
            Log.Warn("Suit AI message from an unidentified sender ignored.");
            return;
        }
        var client = NetworkBase.Clients.FirstOrDefault(c => c.connectionId == from.Key);
        if (client == null || client.state != ClientState.Ready) return; // still joining; they retry

        var op = (string)o["op"];
        if (op == "key")
        {
            SuitAiNet.AcceptClientKey(from, o); // plain text; everything after this is encrypted
            return;
        }
        if (op == "auth")
        {
            SuitAiAccess.HandleAuth(from, o, client.name);
            return;
        }
        if (op == "mcp")
        {
            // The player's own Claude using game tools: joining the game is enough (no host mode needed).
            McpHostRelay.Handle(from, o);
            return;
        }
        if (op == "suit")
        {
            // The player's own Claude using suit tools; the rules are checked in SuitApi.
            SuitMcp.HandleRelayed(from, o);
            return;
        }
        if (op == "suit-pref")
        {
            SuitApi.SetPrefs(from.Key, (bool?)o["edit"] != false, (bool?)o["share"] != false);
            return;
        }
        if (op == "ic-watch")
        {
            IcWatch.HostAsk(from.Key, o);
            return;
        }
        if (op == "alert-clear" || op == "alert-clear-all")
        {
            // Any player who received the alert; AlertBus checks that, the id and the rate.
            AlertBus.HandleClient(from, o, op);
            return;
        }
        if (op == "prompts-get" || op == "prompts-set")
        {
            // Players in host mode on the allow list only; PromptAdmin checks that, the rate and the values.
            PromptAdmin.HandleClient(from, o, op);
            return;
        }
        if (op == "want-host")
        {
            SuitAiAccess.RequestHost(from);
            return;
        }
        if (SuitAiAccess.Check(from) != SuitAiAccess.State.Allowed)
        {
            SuitAiAccess.SendState(from);
            return;
        }

        var p = GetPlayer(from, SuitAiAccess.Get(from), client.name);
        var ai = p.Ai;
        switch (op)
        {
            case "hello":
                p.SentSessionId = null; // full resend
                p.SentHeader = null;
                p.Sent.Clear();
                if (o["auto"] != null) ai.AutoApprove = (bool)o["auto"];
                ai.UseHostNotes = (bool?)o["notes"] == true;
                SetTempPrefs(ai, o);
                break;
            case "temp-pref": SetTempPrefs(ai, o); break;
            case "notes": ai.UseHostNotes = (bool?)o["on"] == true; break;
            case "send": ai.Send((string)o["text"], Capped(o["about"], 300), Capped(o["ctx"], 10000)); break;
            case "interrupt": ai.Interrupt(); break;
            case "resolve":
            {
                int i = (int?)o["i"] ?? -1;
                var log = ai.Active?.Log;
                if (log != null && i >= 0 && i < log.Count) ai.Resolve(log[i], (bool?)o["approve"] == true);
                break;
            }
            case "auto": ai.AutoApprove = (bool?)o["on"] == true; break;
            case "select": { var s = ai.Store.Find((string)o["id"]); if (s != null) ai.Select(s); break; }
            case "continue": if (ai.Active?.Id == (string)o["id"]) ai.ContinueStale(); break;
            case "new": ai.NewSession(); break;
            case "rename": { var s = ai.Store.Find((string)o["id"]); if (s != null) ai.Rename(s, (string)o["name"]); break; }
            case "delete": { var s = ai.Store.Find((string)o["id"]); if (s != null) ai.Delete(s); break; }
            case "temp": { var s = ai.Store.Find((string)o["id"]); if (s != null) ai.SetTemp(s, (bool?)o["on"] == true); break; }
            case "model": { var m = (string)o["alias"]; if (SuitAiController.Models.Any(x => x.Alias == m)) ai.SetModel(m); break; }
            case "effort": ai.SetEffort((string)o["effort"]); break;
        }
        p.Dirty = true;
    }

    private static string Capped(JToken t, int max)
    {
        var s = t?.Type == JTokenType.String ? (string)t : null;
        return s != null && s.Length > max ? s.Substring(0, max) : s;
    }

    private static void SetTempPrefs(SuitAiController ai, JObject o)
    {
        ai.RemoteTempByDefault = (bool?)o["temp"] == true;
        ai.RemoteContinueSmall = (bool?)o["small"] != false;
    }

    // Only called for an allowed connection, so conn carries a Steam ID verified by Steam.
    private static Player GetPlayer(Sender from, SuitAiAccess.Conn conn, string gameName)
    {
        if (Players.TryGetValue(from, out var p)) return p;

        var dir = Path.Combine(SuitAiConfig.DataDir, "players", conn.SteamId.ToString());
        Directory.CreateDirectory(dir);
        p = new Player
        {
            Sender = from,
            SteamId = conn.SteamId,
            Name = string.IsNullOrEmpty(conn.SteamName) ? gameName : conn.SteamName,
            Ai = new SuitAiController(dir, false, from.Key),
        };
        var player = p;
        p.Ai.ContentChanged += () => player.Dirty = true;
        Players[from] = p;
        Log.Info($"Remote player {p.Name} ({p.SteamId}, {from}) connected to Suit AI.");
        return p;
    }

    /// <summary>Sends the header when it changed, and every chat entry that is new or changed.</summary>
    private static void Push(Player p)
    {
        var ai = p.Ai;
        var header = new JObject
        {
            ["busy"] = ai.Busy,
            ["status"] = ai.Status,
            ["model"] = ai.LastModelName,
            ["auto"] = ai.AutoApprove,
            ["notes"] = RemoteSandbox.SharedNotes != null, // the host shares its notes
            ["active"] = ai.Active?.Id,
            ["stale"] = ai.ActiveStale,
            ["five"] = Window(ai.FiveHour),
            ["seven"] = Window(ai.SevenDay),
            ["sessions"] = new JArray(ai.Sessions.Select(s => new JObject
            {
                ["id"] = s.Id, ["name"] = HostPrivacy.Redact(s.Name), ["model"] = s.Model, ["effort"] = s.Effort, ["used"] = s.LastUsed,
                ["cu"] = s.ContextUsed, ["cs"] = s.ContextSize, ["tmp"] = s.Temp,
            })),
        };
        var headerText = header.ToString(Newtonsoft.Json.Formatting.None);

        bool reset = ai.Active?.Id != p.SentSessionId;
        if (reset) { p.Sent.Clear(); p.SentSessionId = ai.Active?.Id; }

        var entries = new JArray();
        var log = ai.Active?.Log;
        if (log != null && (p.Dirty || reset))
        {
            for (int i = 0; i < log.Count; i++)
            {
                var e = log[i];
                if (p.Sent.TryGetValue(e, out var v) && v == e.Version) continue;
                p.Sent[e] = e.Version;
                entries.Add(new JObject
                {
                    ["i"] = i,
                    ["k"] = (int)e.Kind,
                    ["t"] = HostPrivacy.Redact(e.Text),
                    ["v"] = e.Version,
                    ["a"] = e.Approval != null && !e.Approval.Resolved,
                    ["ic"] = e.IcRef == 0 ? null : (JToken)e.IcRef.ToString(),
                    ["ip"] = e.IcPlayer,
                });
            }
        }
        p.Dirty = false;

        if (!reset && entries.Count == 0 && headerText == p.SentHeader) return;
        p.SentHeader = headerText;
        SuitAiNet.SendToClient(p.Connection, new JObject
        {
            ["op"] = "state",
            ["h"] = header,
            ["reset"] = reset,
            ["e"] = entries,
        });
    }

    private static JToken Window(UsageWindow w) =>
        w == null ? JValue.CreateNull() : new JObject { ["u"] = w.Utilization, ["r"] = w.ResetsAt };
}
