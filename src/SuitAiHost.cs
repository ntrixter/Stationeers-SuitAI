using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assets.Scripts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Runs on the host. Each remote player who opens Suit AI gets their own controller (own sessions,
/// own Claude process, own Ask/Auto setting) on this PC. Their panel mirrors it over the network.
/// </summary>
internal static class SuitAiHost
{
    private sealed class Player
    {
        public long Connection;
        public ulong ClientId;
        public string Name;
        public SuitAiController Ai;
        public bool Dirty = true;
        public string SentSessionId;
        public string SentHeader;
        public readonly Dictionary<ChatEntry, int> Sent = new Dictionary<ChatEntry, int>();
    }

    private static readonly Dictionary<long, Player> Players = new Dictionary<long, Player>();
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

        float now = Time.realtimeSinceStartup;
        if (now >= _nextCheck)
        {
            _nextCheck = now + 1f;
            foreach (var p in Players.Values.ToList())
            {
                if (NetworkBase.Clients.Any(c => c.connectionId == p.Connection)) continue;
                Log.Info($"Remote player {p.Name} left; stopping their Suit AI.");
                p.Ai.Dispose();
                Players.Remove(p.Connection);
            }
        }

        foreach (var p in Players.Values) p.Ai.Update();

        if (now < _nextSend) return;
        _nextSend = now + 0.15f;
        foreach (var p in Players.Values)
            if (NetworkBase.Clients.Any(c => c.connectionId == p.Connection && c.state == ClientState.Ready)) Push(p);
    }

    public static void Shutdown()
    {
        foreach (var p in Players.Values) p.Ai.Dispose();
        Players.Clear();
        SuitAiNet.Clear();
    }

    private static void Handle(long _, JObject o)
    {
        // The sender is identified by the client id in the payload (see SuitAiNet.SendToHost).
        if (!ulong.TryParse((string)o["cid"], out var clientId))
        {
            Log.Warn("Suit AI message without a client id ignored.");
            return;
        }
        var client = NetworkBase.Clients.FirstOrDefault(c => c.ClientId == clientId);
        if (client == null)
        {
            Log.Warn($"Suit AI message from unknown client {clientId} ignored.");
            return;
        }
        var p = GetPlayer(client.connectionId);
        if (p == null)
        {
            Log.Info($"Suit AI message from {client.name} ignored: still joining ({client.state}).");
            return;
        }
        var ai = p.Ai;
        switch ((string)o["op"])
        {
            case "hello":
                p.SentSessionId = null; // full resend
                p.SentHeader = null;
                p.Sent.Clear();
                if (o["auto"] != null) ai.AutoApprove = (bool)o["auto"];
                break;
            case "send": ai.Send((string)o["text"]); break;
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
            case "new": ai.NewSession(); break;
            case "rename": { var s = ai.Store.Find((string)o["id"]); if (s != null) ai.Rename(s, (string)o["name"]); break; }
            case "delete": { var s = ai.Store.Find((string)o["id"]); if (s != null) ai.Delete(s); break; }
            case "model": { var m = (string)o["alias"]; if (SuitAiController.Models.Any(x => x.Alias == m)) ai.SetModel(m); break; }
            case "effort": ai.SetEffort((string)o["effort"]); break;
        }
        p.Dirty = true;
    }

    private static Player GetPlayer(long connection)
    {
        if (Players.TryGetValue(connection, out var p)) return p;
        var client = NetworkBase.Clients.FirstOrDefault(c => c.connectionId == connection);
        // Ignore players who are still joining; they say hello again once in the world.
        if (client == null || client.state != ClientState.Ready) return null;

        var dir = Path.Combine(SuitAiConfig.DataDir, "players", client.ClientId.ToString());
        Directory.CreateDirectory(dir);
        p = new Player
        {
            Connection = connection,
            ClientId = client.ClientId,
            Name = client.name,
            Ai = new SuitAiController(dir, false),
        };
        var player = p;
        p.Ai.ContentChanged += () => player.Dirty = true;
        Players[connection] = p;
        Log.Info($"Remote player {p.Name} ({p.ClientId}) connected to Suit AI.");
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
            ["active"] = ai.Active?.Id,
            ["five"] = Window(ai.FiveHour),
            ["seven"] = Window(ai.SevenDay),
            ["sessions"] = new JArray(ai.Sessions.Select(s => new JObject
            {
                ["id"] = s.Id, ["name"] = s.Name, ["model"] = s.Model, ["effort"] = s.Effort, ["used"] = s.LastUsed,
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
                    ["t"] = e.Text,
                    ["v"] = e.Version,
                    ["a"] = e.Approval != null && !e.Approval.Resolved,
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
