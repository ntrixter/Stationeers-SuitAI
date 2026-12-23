using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts;
using Newtonsoft.Json.Linq;
using Steamworks;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Host side. Decides which remote players may use this PC's Claude ("host mode").
/// Every joining player with Suit AI proves their Steam ID with a Steam auth ticket (checked with Steam, works
/// over Steam P2P and IP; on a dedicated server through <see cref="DedicatedSteam"/>). Verifying asks the host
/// nothing. Host mode is on for players in AllowedSteamIds; a verified player who asks for it otherwise waits
/// for the host to accept them for this join, always, or deny them. The host can turn host mode on or off for
/// any known player, online or offline (<see cref="SuitAiPlayers"/>).
/// Players using their own Claude need none of this: the MCP relay only needs a joined, encrypted connection.
/// </summary>
internal static class SuitAiAccess
{
    public enum State { Unverified, Verifying, Verified, Pending, Allowed, Denied, Failed }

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

        public string Name => string.IsNullOrEmpty(SteamName) ? GameName : SteamName;
        public string Label => $"{Name} (Steam {SteamId})";
    }

    private static readonly Dictionary<Sender, Conn> Conns = new Dictionary<Sender, Conn>();
    private static bool _events;
    private static float _nextTick;

    /// <summary>Bumped whenever a player's access or the known-player list changes, so the panel can redraw.</summary>
    public static int Version { get; private set; }

    public static void Changed() => Version++;

    public static IEnumerable<Conn> Waiting => Conns.Values.Where(c => c.State == State.Pending).OrderBy(c => c.Since);

    /// <summary>Connected players whose Steam ID Steam has confirmed.</summary>
    public static IEnumerable<Conn> Verified => Conns.Values.Where(c => c.SteamId != 0 && c.State >= State.Verified && c.State != State.Failed);

    public static State Check(Sender s) => Conns.TryGetValue(s, out var c) ? c.State : State.Unverified;

    public static Conn Get(Sender s) => Conns.TryGetValue(s, out var c) ? c : null;

    public static Conn ForConnection(long connectionId) => Conns.Values.FirstOrDefault(c => c.Sender.Key == connectionId);

    /// <summary>
    /// May this sender see and change the host's IC prompt settings? Only a player whose Steam ID Steam has confirmed,
    /// whose host mode is on, and who is on AllowedSteamIds: accepted for one join is not enough. Checked on every message.
    /// </summary>
    public static bool MayManage(Sender s) => MayManage(Get(s));

    private static bool MayManage(Conn c) =>
        c != null && c.State == State.Allowed && c.SteamId != 0 && IsWhitelisted(c.SteamId);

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

        try { if (SteamClient.IsValid) conn.SteamName = new Friend(steamId).Name; } catch { }
        SuitAiPlayers.Seen(conn.SteamId, conn.Name);
        if (IsWhitelisted(conn.SteamId))
        {
            conn.State = State.Allowed;
            Log.Info($"{conn.Label} verified; host mode is on for them.");
        }
        else
        {
            conn.State = State.Verified;
            Log.Info($"{conn.Label} verified; host mode is off for them.");
        }
        Version++;
        SendState(conn);
    }

    /// <summary>A verified player asks to use this PC's Claude.</summary>
    public static void RequestHost(Sender s)
    {
        if (!Conns.TryGetValue(s, out var c)) { SendState(s); return; }
        if (c.State != State.Verified) { SendState(c); return; }

        if (DedicatedSteam.Needed)
        {
            // Nobody is at the panel to accept. Host mode comes only from AllowedSteamIds in the server's config.
            c.State = State.Denied;
            c.Reason = $"Not on this server's Suit AI allow list (Steam {c.SteamId}).";
            Log.Info($"{c.Label} asked for host mode; not on the allow list (dedicated server).");
        }
        else
        {
            c.State = State.Pending;
            c.Since = Time.realtimeSinceStartup;
            Log.Info($"{c.Label} is asking to use your Claude.");
        }
        Version++;
        SendState(c);
    }

    // ---------- host decisions ----------

    public static void Accept(Conn c, bool always)
    {
        if (c == null || c.State != State.Pending) return;
        if (always) AddToWhitelist(c.SteamId);
        c.State = State.Allowed;
        c.Reason = null;
        Log.Info($"Host mode {(always ? "always on" : "on for this join")}: {c.Label}");
        Version++;
        SendState(c);
    }

    public static void Deny(Conn c)
    {
        if (c == null || c.State != State.Pending) return;
        c.State = State.Denied;
        c.Reason = null;
        Log.Info($"Host mode denied: {c.Label}");
        Version++;
        SendState(c);
    }

    /// <summary>Host mode on (always) or off for a Steam ID. Applies at once if they are connected.</summary>
    public static void SetHostMode(ulong steamId, bool on)
    {
        if (steamId == 0) return;
        if (on) AddToWhitelist(steamId);
        else RemoveFromWhitelist(steamId);

        foreach (var c in Conns.Values.Where(x => x.SteamId == steamId).ToList())
        {
            if (on && (c.State == State.Verified || c.State == State.Pending || c.State == State.Denied))
            {
                c.State = State.Allowed;
                c.Reason = null;
            }
            else if (!on && (c.State == State.Allowed || c.State == State.Pending))
            {
                c.State = State.Verified;
                c.Reason = "The host turned off host mode for you.";
            }
            else
            {
                if (on && c.State == State.Allowed) SendState(c); // accepted for this join, now on the list: PROMPTS shows
                continue;
            }
            Log.Info($"Host mode turned {(on ? "on" : "off")} for {c.Label}.");
            SendState(c);
        }
        Version++;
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
        if (c.SteamId != 0 && c.State >= State.Verified && c.State != State.Failed) SuitAiPlayers.Seen(c.SteamId, c.Name);
        Conns.Remove(c.Sender);
        Version++;
    }

    private static void Fail(Conn c, string why)
    {
        if (c.AuthOpen)
        {
            EndAuth(c.SteamId);
            c.AuthOpen = false;
        }
        c.State = State.Failed;
        c.Reason = why;
        Log.Warn($"Suit AI access refused for {c.GameName} ({c.SteamId}) via {c.Sender}: {why}");
        Version++;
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
            ["ps"] = MayManage(c), // their panel shows PROMPTS; the host still checks every message
        });
    }

    // ---------- allow list ----------

    public static bool IsWhitelisted(ulong steamId) => ParseList().Contains(steamId);

    public static IEnumerable<ulong> Whitelist => ParseList();

    private static void AddToWhitelist(ulong steamId)
    {
        var ids = ParseList();
        if (!ids.Add(steamId)) return;
        SaveList(ids);
    }

    private static void RemoveFromWhitelist(ulong steamId)
    {
        var ids = ParseList();
        if (!ids.Remove(steamId)) return;
        SaveList(ids);
    }

    private static void SaveList(HashSet<ulong> ids) =>
        SuitAiConfig.AllowedSteamIds.Value = string.Join(", ", ids.OrderBy(x => x));

    private static HashSet<ulong> ParseList()
    {
        var set = new HashSet<ulong>();
        foreach (var part in (SuitAiConfig.AllowedSteamIds.Value ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (ulong.TryParse(part.Trim(), out var id) && id != 0) set.Add(id);
        return set;
    }
}
