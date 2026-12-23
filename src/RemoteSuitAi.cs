using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Steamworks;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Used when this game is a client of someone else's game. It always keeps the encrypted link to the host's
/// Suit AI, proves this player's Steam ID, and relays StationMCP requests from this PC's own Claude
/// (<see cref="McpGuestPipe"/>). In host mode ("HOST PC") Claude runs on the host's PC; this mirrors the
/// host's state for this player and forwards the panel's actions.
/// </summary>
internal sealed class RemoteSuitAi : ISuitAi
{
    private readonly List<SessionInfo> _sessions = new List<SessionInfo>();
    private SessionInfo _active;
    private bool _connected;
    private float _started, _nextHello;

    // Access: the host checks this player's Steam ticket, then the host player accepts or denies.
    private Task<AuthTicket> _ticketTask;
    private AuthTicket _ticket;
    private bool _noTicket;
    private bool _heardHost;
    private string _access = "connecting";
    private string _why;
    private int _authTries;
    private bool _mayManagePrompts;

    /// <summary>The host lets this player see and change its IC prompt settings (host mode, on its allow list).</summary>
    public bool MayManagePrompts => _mayManagePrompts && _access == "allowed" && SuitAiNet.ClientEncrypted && !VersionMismatch;

    // Encryption: an RSA key pair for this join; the host answers with session keys (see CryptoSession).
    private Task<System.Security.Cryptography.RSA> _rsaTask;
    private bool _rsaFailLogged;
    private System.Security.Cryptography.RSA _rsa;
    private float _nextKey;

    // Game tools for this PC's own Claude, relayed to the host's game.
    private readonly McpGuestPipe _relay = new McpGuestPipe();

    // The host's Suit AI version, from its key reply (null until then).
    private string _hostVersion;
    private bool VersionMismatch => _hostVersion != null && _hostVersion != SuitAiMod.Version;
    private string VersionText => $"HOST HAS SUIT AI {_hostVersion.ToUpperInvariant()}, YOU HAVE {SuitAiMod.Version}";

    // SUIT EDIT / SUIT SHARE as last sent to the host (null = not sent on this link yet).
    private bool? _sentEdit, _sentShare;

    // Use host's notes as last sent to the host in host mode (null = not sent since access was granted).
    private bool? _sentNotes;

    // The two temp session settings as last sent to the host in host mode.
    private bool _sentTemp, _sentSmall;

    /// <summary>From the host's state: whether it shares its device notes (null = not heard yet).</summary>
    public bool? HostSharesNotes { get; private set; }

    // Host mode was asked for in this join (asked again only when the player chooses HOST PC or sends a message).
    private bool _askedHost;

    public event Action ContentChanged;

    public SessionInfo Active => _active;
    public IEnumerable<SessionInfo> Sessions => _sessions.OrderByDescending(s => s.LastUsed);
    public bool HasSessions => _sessions.Count > 0;
    public bool Busy { get; private set; }
    public string Status { get; private set; } = "Connecting";
    public string LastModelName { get; private set; }
    public int PendingApprovals => _active?.Log?.Count(e => e.Approval != null && !e.Approval.Resolved) ?? 0;
    public bool ActiveStale { get; private set; }
    public UsageWindow FiveHour { get; private set; }
    public UsageWindow SevenDay { get; private set; }

    public string Banner
    {
        get
        {
            if (VersionMismatch) return VersionText;
            if (_connected && _access == "allowed") return "HOST PC";
            if (_noTicket) return "NO STEAM TICKET";
            if (_rsaTask != null && _rsaTask.IsFaulted) return "ENCRYPTION UNAVAILABLE";
            switch (_access)
            {
                case "verifying": return "CHECKING STEAM ID";
                case "verified": return "HOST MODE OFF";
                case "pending": return "WAITING FOR HOST TO ACCEPT";
                case "denied": return "HOST DENIED HOST MODE";
                case "failed": return "STEAM CHECK FAILED";
            }
            return !_heardHost && Time.realtimeSinceStartup - _started > 30f ? "HOST HAS NO SUIT AI" : "CONNECTING";
        }
    }

    public bool AutoApprove
    {
        get => SuitAiConfig.AutoApprove;
        set
        {
            SuitAiConfig.AutoApprove = value;
            SuitAiNet.SendToHost(new JObject { ["op"] = "auto", ["on"] = value });
        }
    }

    /// <summary>For the panel in MY PC mode: the state of the game-tool link to the host.</summary>
    public string RelayBanner
    {
        get
        {
            if (_rsaTask != null && _rsaTask.IsFaulted) return "MY PC  ·  NO LINK TO HOST (ENCRYPTION UNAVAILABLE)";
            if (VersionMismatch) return "MY PC  ·  " + VersionText;
            if (SuitAiNet.ClientEncrypted) return "MY PC";
            return !_heardHost && Time.realtimeSinceStartup - _started > 30f ? "MY PC  ·  HOST HAS NO SUIT AI (NO GAME TOOLS)" : "MY PC  ·  LINKING TO HOST";
        }
    }

    private string RelayDownReason =>
        VersionMismatch
            ? $"The host has Suit AI {_hostVersion} and you have {SuitAiMod.Version}. Both need the same version for game tools to reach the host's game."
            : !_heardHost && Time.realtimeSinceStartup - _started > 30f
            ? "The host does not have the Suit AI mod (or an older version), so game tools cannot reach their game."
            : "Suit AI is still linking to the host's game. Try again in a few seconds.";

    public RemoteSuitAi()
    {
        _started = Time.realtimeSinceStartup;
        SuitAiNet.Clear();
        PromptAdmin.ResetClient();
        try { _relay.Start(); }
        catch (Exception e) { Log.Warn("MCP relay could not start: " + e.Message); }
    }

    /// <summary>The player chose HOST PC (true) or MY PC (false) in the panel.</summary>
    public void SetUseHost(bool useHost)
    {
        SuitAiConfig.UseHostClaude = useHost;
        if (useHost) { _askedHost = false; AskHostIfNeeded(); }
        ContentChanged?.Invoke();
    }

    private void AskHostIfNeeded()
    {
        if (_askedHost || _access != "verified" || !SuitAiConfig.UseHostClaude) return;
        _askedHost = true;
        SuitAiNet.SendToHost(new JObject { ["op"] = "want-host" });
    }

    public void Update()
    {
        PollTicket();
        PollKey();
        float now = Time.realtimeSinceStartup;

        if (!SuitAiNet.ClientEncrypted)
        {
            // Start encryption first. A host without the mod cannot decode the message, so stop after 30 seconds of silence.
            if (_rsa != null && now >= _nextKey && (_heardHost || now - _started < 30f))
            {
                _nextKey = now + 3f;
                SuitAiNet.SendToHost(new JObject { ["op"] = "key", ["v"] = 3, ["mv"] = SuitAiMod.Version, ["pub"] = CryptoSession.PublicKeyJson(_rsa) });
            }
        }
        // Then send the Steam ticket (encrypted) until the host answers. After a refusal, retry a few times
        // (e.g. an old connection was still open).
        else if (_ticket != null && now >= _nextHello &&
                 (_access == "connecting" || _access == "unverified" || (_access == "failed" && _authTries < 4)))
        {
            _nextHello = now + (_access == "failed" ? 5f : 3f);
            _authTries++;
            SuitAiNet.SendToHost(new JObject
            {
                ["op"] = "auth",
                ["v"] = 2,
                ["sid"] = SteamClient.SteamId.Value.ToString(),
                ["t"] = Convert.ToBase64String(_ticket.Data),
            });
        }

        SuitAiNet.Pump((_, o) =>
        {
            switch ((string)o["op"])
            {
                case "key": ApplyKey(o); break;
                case "key-needed": RestartKey(); break;
                case "access": ApplyAccess(o); break;
                case "state": if (_access == "allowed") Apply(o); break;
                case "mcp-r": _relay.Complete((int?)o["id"] ?? 0, (string)o["r"]); break;
                case "suit-r": SuitMcp.CompleteRelayed(o); break;
                case "ic-lines": IcWatch.ApplyFromHost(o); break;
                case "prompts": if (MayManagePrompts) PromptAdmin.ApplyFromHost(o); break;
                case "alert":
                case "alert-up":
                case "alerts-save": if (!VersionMismatch) AlertBus.HandleHost(o); break;
            }
        });
        bool linked = SuitAiNet.ClientEncrypted && !VersionMismatch;
        _relay.Pump(linked, RelayDownReason);
        SuitMcp.RelayDown = linked ? null : RelayDownReason;
        SendSuitPrefs();
        SendNotesPref();
        SendTempPrefs();
    }

    // The host creates this player's sessions, so it needs both settings.
    private void SendTempPrefs()
    {
        if (_access != "allowed") return; // hello carries them first
        bool temp = SuitAiConfig.TempByDefault.Value, small = SuitAiConfig.TempContinueSmall.Value;
        if (_sentTemp == temp && _sentSmall == small) return;
        _sentTemp = temp;
        _sentSmall = small;
        SuitAiNet.SendToHost(new JObject { ["op"] = "temp-pref", ["temp"] = temp, ["small"] = small });
    }

    // The host's Claude for this player uses the shared notes only while this is on.
    private void SendNotesPref()
    {
        if (_access != "allowed" || _sentNotes == null) return; // hello carries it first
        bool on = SuitAiConfig.UseHostNotes.Value;
        if (_sentNotes == on) return;
        _sentNotes = on;
        SuitAiNet.SendToHost(new JObject { ["op"] = "notes", ["on"] = on });
    }

    // The host enforces both settings, so it needs this player's current values.
    private void SendSuitPrefs()
    {
        if (!SuitAiNet.ClientEncrypted) return;
        bool edit = SuitAiConfig.SuitEdit.Value, share = SuitAiConfig.SuitShare.Value;
        if (_sentEdit == edit && _sentShare == share) return;
        _sentEdit = edit;
        _sentShare = share;
        SuitAiNet.SendToHost(new JObject { ["op"] = "suit-pref", ["edit"] = edit, ["share"] = share });
    }

    private void PollKey()
    {
        if (_rsa != null) return;
        if (_rsaTask == null) { _rsaTask = Task.Run(CryptoSession.NewClientKey); return; }
        if (!_rsaTask.IsCompleted) return;
        if (_rsaTask.IsFaulted)
        {
            if (!_rsaFailLogged) Log.Error("Could not make an encryption key", _rsaTask.Exception?.GetBaseException());
            _rsaFailLogged = true;
            return;
        }
        _rsa = _rsaTask.Result;
    }

    private void ApplyKey(JObject o)
    {
        if (_rsa == null) return;
        try { SuitAiNet.SetClientSession(CryptoSession.ClientAccept(_rsa, (string)o["k"])); }
        catch (Exception e) { Log.Warn("Bad key reply from host: " + e.Message); return; }
        _heardHost = true;
        var hv = (string)o["mv"] ?? SuitAiNet.OlderVersion;
        if (hv != _hostVersion && hv != SuitAiMod.Version) Log.Warn($"The host has Suit AI {hv}; you have {SuitAiMod.Version}. Both need the same version.");
        _hostVersion = hv;
        _sentEdit = _sentShare = null; // new session on the host: send the suit settings again
        _nextHello = 0; // send the Steam ticket now
        if (_access != "allowed") _access = "connecting";
    }

    // The host lost or rejected our session (e.g. its Suit AI restarted). Start over.
    private void RestartKey()
    {
        _heardHost = true;
        SuitAiNet.SetClientSession(null);
        _relay.FailAll("The link to the host's Suit AI restarted. Try again.");
        SuitMcp.FailRelayed("The link to the host's Suit AI restarted. Try again.");
        _sentEdit = _sentShare = null;
        _nextKey = 0;
        _connected = false;
        _access = "connecting";
        _authTries = 0;
        ContentChanged?.Invoke();
    }

    private void PollTicket()
    {
        if (_ticket != null || _noTicket) return;
        try
        {
            if (_ticketTask == null) { _ticketTask = SteamUser.GetAuthSessionTicketAsync(); return; }
            if (!_ticketTask.IsCompleted) return;
            _ticket = _ticketTask.IsFaulted ? null : _ticketTask.Result;
        }
        catch (Exception e) { Log.Warn("Steam ticket failed: " + e.Message); _ticket = null; }
        if (_ticket == null) { _noTicket = true; ContentChanged?.Invoke(); }
    }

    private void ApplyAccess(JObject o)
    {
        _heardHost = true;
        var state = (string)o["s"] ?? "unverified";
        var was = _access;
        _access = state;
        _why = (string)o["why"];
        _mayManagePrompts = (bool?)o["ps"] == true;
        if (state == "allowed")
        {
            if (was != "allowed")
            {
                _authTries = 0;
                // Full resend of this player's sessions from the host.
                _sentNotes = SuitAiConfig.UseHostNotes.Value;
                _sentTemp = SuitAiConfig.TempByDefault.Value;
                _sentSmall = SuitAiConfig.TempContinueSmall.Value;
                SuitAiNet.SendToHost(new JObject
                {
                    ["op"] = "hello", ["v"] = 2, ["auto"] = SuitAiConfig.AutoApprove, ["notes"] = _sentNotes,
                    ["temp"] = _sentTemp, ["small"] = _sentSmall,
                });
            }
        }
        else
        {
            _connected = false;
            _sentNotes = null;
            HostSharesNotes = null;
            if (state == "failed" && was != "failed") Log.Warn("Host refused Suit AI access: " + _why);
            if (state != "failed") _authTries = 0;
            if (state == "verified" && was == "verifying") AskHostIfNeeded();
        }
        if (was != state) ContentChanged?.Invoke();
    }

    private void Apply(JObject o)
    {
        if (!_connected) { _connected = true; Status = "Standby"; }
        if (o["h"] is JObject h)
        {
            Busy = (bool?)h["busy"] == true;
            Status = (string)h["status"] ?? "Standby";
            LastModelName = (string)h["model"];
            ActiveStale = (bool?)h["stale"] == true;
            FiveHour = ReadWindow(h["five"]);
            SevenDay = ReadWindow(h["seven"]);
            var auto = (bool?)h["auto"];
            if (auto.HasValue && auto.Value != SuitAiConfig.AutoApprove) SuitAiConfig.AutoApprove = auto.Value;
            HostSharesNotes = (bool?)h["notes"];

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
                s.ContextUsed = (long?)t["cu"] ?? 0;
                s.ContextSize = (long?)t["cs"] ?? 0;
                s.Temp = (bool?)t["tmp"] == true;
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
                e.IcRef = long.TryParse((string)t["ic"], out var icRef) ? icRef : 0;
                e.IcPlayer = (string)t["ip"];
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
        if (_connected && _access == "allowed") return true;
        LocalNote(NotReadyText());
        return false;
    }

    private string NotReadyText()
    {
        if (_noTicket) return "Could not get a Steam ticket to prove your Steam ID. Is Steam running?";
        switch (_access)
        {
            case "verifying": return "The host is checking your Steam ID.";
            case "verified": return (string.IsNullOrEmpty(_why) ? "Host mode is off for you." : _why) + " Send a message to ask the host again, or switch to MY PC to use your own Claude.";
            case "pending": return "Waiting for the host to accept you.";
            case "denied": return "The host denied you host mode" + (string.IsNullOrEmpty(_why) ? "." : ": " + _why) + " Switch to MY PC to use your own Claude.";
            case "failed": return "The host could not verify your Steam ID" + (string.IsNullOrEmpty(_why) ? "." : ": " + _why);
        }
        return "Not connected to the host's Suit AI. Both players need the Suit AI mod.";
    }

    private void LocalNote(string text)
    {
        if (_active?.Log == null) return;
        _active.Log.Add(new ChatEntry { Kind = EntryKind.Error, Text = text });
        ContentChanged?.Invoke();
    }

    public void Send(string text, string about = null, string context = null)
    {
        if (string.IsNullOrWhiteSpace(text) || Busy) return;
        if (!_connected || _access != "allowed")
        {
            if (_active == null) { _active = new SessionInfo { Id = "", Name = "Not connected", Log = new List<ChatEntry>() }; }
            if (_access == "verified")
            {
                _askedHost = false;
                AskHostIfNeeded();
                LocalNote("Asked the host to let you use their Claude.");
                return;
            }
            Ready();
            return;
        }
        SuitAiNet.SendToHost(new JObject { ["op"] = "send", ["text"] = text.Trim(), ["about"] = about, ["ctx"] = context });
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

    public void ContinueStale()
    {
        if (_active == null || !Ready()) return;
        SuitAiNet.SendToHost(new JObject { ["op"] = "continue", ["id"] = _active.Id });
    }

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

    public void SetTemp(SessionInfo s, bool temp)
    {
        if (s == null || !Ready()) return;
        s.Temp = temp; // the host's next state confirms it
        SuitAiNet.SendToHost(new JObject { ["op"] = "temp", ["id"] = s.Id, ["on"] = temp });
        ContentChanged?.Invoke();
    }

    public void SetModel(string alias) { if (Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "model", ["alias"] = alias }); }

    public void SetEffort(string effort) { if (Ready()) SuitAiNet.SendToHost(new JObject { ["op"] = "effort", ["effort"] = effort ?? "" }); }

    public void Dispose()
    {
        try { _relay.Dispose(); } catch (Exception e) { Log.Warn("MCP relay stop failed: " + e.Message); }
        SuitMcp.FailRelayed("Left the game.");
        SuitMcp.RelayDown = null;
        try { _ticket?.Cancel(); } catch { }
        _ticket = null;
        try { _rsa?.Dispose(); } catch { }
        _rsa = null;
        SuitAiNet.Clear();
    }
}
