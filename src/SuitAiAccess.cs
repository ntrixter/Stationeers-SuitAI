using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts;
using Newtonsoft.Json.Linq;
using Steamworks;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Host side. Decides which remote players may use this PC's Suit AI.
/// A player proves their Steam ID with a Steam auth ticket (checked with Steam, works over Steam P2P and IP),
/// then the host accepts them for this join, always (whitelist), or denies them.
/// </summary>
internal static class SuitAiAccess
{
    public enum State { Unverified, Verifying, Pending, Allowed, Denied, Failed }

    public sealed class Conn
    {
        public Sender Sender;
        public ulong SteamId;
        public string SteamName;
        public string GameName;
        public State State;
        public string Reason;
        public float Since;
        public bool AuthOpen;

        public string Label
        {
            get
            {
                var name = string.IsNullOrEmpty(SteamName) ? GameName : SteamName;
                return $"{name} (Steam {SteamId})";
            }
        }
    }

    private static readonly Dictionary<Sender, Conn> Conns = new Dictionary<Sender, Conn>();
    private static bool _events;
    private static float _nextTick;

    /// <summary>Bumped whenever the list of waiting players changes, so the panel can redraw.</summary>
    public static int Version { get; private set; }

    public static IEnumerable<Conn> Waiting => Conns.Values.Where(c => c.State == State.Pending).OrderBy(c => c.Since);

    public static State Check(Sender s) => Conns.TryGetValue(s, out var c) ? c.State : State.Unverified;

    public static Conn Get(Sender s) => Conns.TryGetValue(s, out var c) ? c : null;

    // ---------- auth ----------

    public static void HandleAuth(Sender s, JObject o, string gameName)
    {
        bool dedicated = DedicatedSteam.Needed;
        if (!_events)
        {
            if (dedicated) DedicatedSteam.OnValidate += OnValidate;
            else SteamUser.OnValidateAuthTicketResponse += OnValidate;
            _events = true;
        }

        if (Conns.TryGetValue(s, out var existing) && existing.State != State.Failed && existing.State != State.Unverified)
        {
            SendState(existing); // repeated auth while already known
            return;
        }

        // Dedicated server still logging on to Steam: answer "unverified" so the client sends its ticket again.
        if (dedicated && DedicatedSteam.Error == null && !DedicatedSteam.Ready)
        {
            SendState(s);
            return;
        }

        var conn = new Conn { Sender = s, GameName = gameName ?? "player", Since = Time.realtimeSinceStartup };
        Conns[s] = conn;

        if (!PacketSender.Hooked) { Fail(conn, "The host's Suit AI cannot identify network senders in this game version."); return; }
        if (dedicated && DedicatedSteam.Error != null) { Fail(conn, "This dedicated server cannot check Steam IDs."); return; }
        if (!ulong.TryParse((string)o["sid"], out var sid) || sid == 0) { Fail(conn, "No Steam ID sent."); return; }
        conn.SteamId = sid;

        byte[] ticket;
        try { ticket = Convert.FromBase64String((string)o["t"] ?? ""); }
        catch { Fail(conn, "Bad Steam ticket."); return; }
        if (ticket.Length == 0) { Fail(conn, "No Steam ticket sent."); return; }

        // Over Steam P2P the connection itself is a Steam ID verified by Steam; it must match the ticket.
        if (s.SteamP2P && unchecked((ulong)s.Key) != sid) { Fail(conn, "Steam ID does not match the Steam connection."); return; }
        if (SteamClient.IsValid && sid == SteamClient.SteamId.Value) { Fail(conn, "That is the host's Steam ID."); return; }

        // One connection per Steam ID. Refuse the newcomer rather than replace the existing one, so a copied
        // ticket cannot push the real player out. A real rejoin works once the old connection is gone (Tick).
        if (Conns.Values.Any(c => c != conn && c.SteamId == sid && c.AuthOpen)) { Fail(conn, "That Steam ID is already connected."); return; }

        if (dedicated)
        {
            bool ok;
            try { ok = DedicatedSteam.BeginAuthSession(ticket, sid); }
            catch (Exception e) { Fail(conn, "Steam check failed: " + e.Message); return; }
            if (!ok) { Fail(conn, "Steam rejected the ticket."); return; }
        }
        else
        {
            BeginAuthResult r;
            try { r = SteamUser.BeginAuthSession(ticket, sid); }
            catch (Exception e) { Fail(conn, "Steam check failed: " + e.Message); return; }
            if (r != BeginAuthResult.OK) { Fail(conn, $"Steam rejected the ticket ({r})."); return; }
        }

        conn.AuthOpen = true;
        conn.State = State.Verifying;
        Log.Info($"Checking Steam ticket for {conn.GameName} ({sid}) via {s}.");
        SendState(conn);
    }

    // Steam answers once the ticket is checked, and again if the session later becomes invalid.
    private static void OnValidate(SteamId steamId, SteamId owner, AuthResponse response)
    {
        var conn = Conns.Values.FirstOrDefault(c => c.SteamId == steamId.Value && c.AuthOpen);
        if (conn == null) return;

        if (response != AuthResponse.OK)
        {
            Fail(conn, $"Steam says the ticket is not valid ({response}).");
            return;
        }
        if (conn.State != State.Verifying) return;

        try { conn.SteamName = new Friend(steamId).Name; } catch { }
        if (IsWhitelisted(conn.SteamId))
        {
            conn.State = State.Allowed;
            Log.Info($"{conn.Label} is on the Suit AI allow list.");
        }
        else if (DedicatedSteam.Needed)
        {
            // Nobody is at the panel to accept. Access comes only from AllowedSteamIds in the server's config.
            conn.State = State.Denied;
            conn.Reason = $"Not on this server's Suit AI allow list (Steam {conn.SteamId}).";
            Log.Info($"{conn.Label} is not on the Suit AI allow list; denied (dedicated server).");
        }
        else
        {
            conn.State = State.Pending;
            Log.Info($"{conn.Label} is waiting for Suit AI access.");
            Version++;
        }
        SendState(conn);
    }

    // ---------- host decisions ----------

    public static void Accept(Conn c, bool always)
    {
        if (c == null || c.State != State.Pending) return;
        if (always) AddToWhitelist(c.SteamId);
        c.State = State.Allowed;
        Log.Info($"Suit AI access {(always ? "always allowed" : "allowed for this join")}: {c.Label}");
        Version++;
        SendState(c);
    }

    public static void Deny(Conn c)
    {
        if (c == null || c.State != State.Pending) return;
        c.State = State.Denied;
        Log.Info($"Suit AI access denied: {c.Label}");
        Version++;
        SendState(c);
    }

    // ---------- lifecycle ----------

    /// <summary>Forgets players who left; an accept lasts for one join.</summary>
    public static void Tick()
    {
        DedicatedSteam.Start();
        DedicatedSteam.Pump();
        float now = Time.realtimeSinceStartup;
        if (now < _nextTick) return;
        _nextTick = now + 1f;
        foreach (var c in Conns.Values.ToList())
        {
            bool present = NetworkBase.Clients.Any(x => x.connectionId == c.Sender.Key);
            if (!present) { Drop(c); continue; }
            if (c.State == State.Verifying && now - c.Since > 30f) Fail(c, "Steam did not confirm the ticket in time.");
        }
    }

    public static void Shutdown()
    {
        foreach (var c in Conns.Values.ToList()) Drop(c);
        Conns.Clear();
    }

    private static void Drop(Conn c)
    {
        if (c.AuthOpen)
        {
            EndAuth(c.SteamId);
            c.AuthOpen = false;
        }
        bool wasWaiting = c.State == State.Pending;
        Conns.Remove(c.Sender);
        if (wasWaiting) Version++;
    }

    private static void Fail(Conn c, string why)
    {
        bool wasWaiting = c.State == State.Pending;
        if (c.AuthOpen)
        {
            EndAuth(c.SteamId);
            c.AuthOpen = false;
        }
        c.State = State.Failed;
        c.Reason = why;
        Log.Warn($"Suit AI access refused for {c.GameName} ({c.SteamId}) via {c.Sender}: {why}");
        if (wasWaiting) Version++;
        SendState(c);
    }

    private static void EndAuth(ulong steamId)
    {
        try
        {
            if (DedicatedSteam.Needed) DedicatedSteam.EndAuthSession(steamId);
            else SteamUser.EndAuthSession(steamId);
        }
        catch { }
    }

    public static void SendState(Sender s)
    {
        if (Conns.TryGetValue(s, out var c)) SendState(c);
        else SuitAiNet.SendToClient(s.Key, new JObject { ["op"] = "access", ["s"] = "unverified" });
    }

    private static void SendState(Conn c)
    {
        SuitAiNet.SendToClient(c.Sender.Key, new JObject
        {
            ["op"] = "access",
            ["s"] = c.State.ToString().ToLowerInvariant(),
            ["why"] = c.Reason,
        });
    }

    // ---------- allow list ----------

    public static bool IsWhitelisted(ulong steamId) => ParseList().Contains(steamId);

    private static void AddToWhitelist(ulong steamId)
    {
        var ids = ParseList();
        if (!ids.Add(steamId)) return;
        SuitAiConfig.AllowedSteamIds.Value = string.Join(", ", ids.OrderBy(x => x));
    }

    private static HashSet<ulong> ParseList()
    {
        var set = new HashSet<ulong>();
        foreach (var part in (SuitAiConfig.AllowedSteamIds.Value ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (ulong.TryParse(part.Trim(), out var id) && id != 0) set.Add(id);
        return set;
    }
}
