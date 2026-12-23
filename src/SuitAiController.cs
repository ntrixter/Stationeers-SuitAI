using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>Session, process and protocol logic. Runs on Unity's main thread.</summary>
public sealed partial class SuitAiController : ISuitAi
{
    public static readonly ModelOption[] Models =
    {
        new ModelOption("opus", "Opus"),
        new ModelOption("sonnet", "Sonnet"),
        new ModelOption("haiku", "Haiku"),
        new ModelOption("fable", "Fable"),
    };

    // StationMCP tools that change the game. Everything else from StationMCP is read-only.
    private static readonly string[] WriteTools = new[]
    {
        "mcp__stationeers__write_logic",
        "mcp__stationeers__write_logic_many",
        "mcp__stationeers__write_memory",
        "mcp__stationeers__set_ic_source",
        "mcp__stationeers__control_ic_execution",
    }.Concat(SuitMcp.WriteTools).Concat(new[] { "Edit", "Write" }).ToArray();

    public SessionStore Store { get; }
    public SessionInfo Active { get; private set; }
    public bool Busy { get; private set; }
    public string Status { get; private set; } = "Standby";
    public string LastModelName { get; private set; }
    public int PendingApprovals => Active?.Log?.Count(e => e.Approval != null && !e.Approval.Resolved) ?? 0;
    public event Action ContentChanged;

    private ClaudeProcess _process;
    private string _processSessionId;
    private string _processEffort;
    private string _processNotes;
    private ChatEntry _streaming;
    private readonly HashSet<string> _streamedMessageIds = new HashSet<string>();
    private string _currentMessageId;

    // Usage is per account, so every controller (local and remote players) shares the latest reading.
    private static UsageWindow _sharedFive, _sharedSeven;

    private readonly bool _local;
    private readonly string _dataDir;
    private readonly long _connection; // remote players: their connection on this host (whose suit is "me")
    private GatewayPipe _gatewayPipe;   // this player's own StationMCP pipe, where gateway reach is checked
    private string _suitToken;
    private bool _auto;

    /// <summary>
    /// Where Claude runs. The host uses the configured folder. A remote player gets players\&lt;steamid&gt;\workspace,
    /// so their Claude has its own transcripts and memory and cannot reach the host's sessions.
    /// </summary>
    public string WorkDir
    {
        get
        {
            if (_local) return SuitAiConfig.ResolveWorkingDirectory();
            var dir = Path.Combine(_dataDir, "workspace");
            Directory.CreateDirectory(dir);
            return Path.GetFullPath(dir);
        }
    }

    public IEnumerable<SessionInfo> Sessions => Store.Ordered;
    public bool HasSessions => Store.Index.Sessions.Count > 0;
    // Antigravity sessions show agy's quota for the model's group; Claude Code sessions the Claude account's.
    public UsageWindow FiveHour => IsAgy(Active?.Model) ? AgyWindow("5h") : _sharedFive ?? Store.Index.FiveHour;
    public UsageWindow SevenDay => IsAgy(Active?.Model) ? AgyWindow("weekly") : _sharedSeven ?? Store.Index.SevenDay;
    public string Banner => null;
    public bool IsLocal => _local;

    /// <summary>Local players use the config value; remote players keep their own setting.</summary>
    public bool AutoApprove
    {
        get => _local ? SuitAiConfig.AutoApprove : _auto;
        set { if (_local) SuitAiConfig.AutoApprove = value; else _auto = value; }
    }

    /// <summary>Remote players: their Use host's notes setting, sent from their panel.</summary>
    public bool UseHostNotes { get; set; }

    /// <summary>Remote players: their "new chats are temporary" and "continue small chats" settings, sent from their panel.</summary>
    public bool RemoteTempByDefault { get; set; }
    public bool RemoteContinueSmall { get; set; } = true;

    private bool TempByDefault => _local ? SuitAiConfig.TempByDefault.Value : RemoteTempByDefault;
    private bool ContinueSmall => _local ? SuitAiConfig.TempContinueSmall.Value : RemoteContinueSmall;

    // The stale temp session the player chose to continue: their next message stays in it, however old it is.
    private string _continueId;

    /// <summary>The shared notes folder this player's Claude may use: remote players with Use host's notes on, while the host shares them.</summary>
    private string Notes => !_local && UseHostNotes ? RemoteSandbox.SharedNotes : null;

    public SuitAiController() : this(SuitAiConfig.DataDir, true) { }

    public SuitAiController(string dataDir, bool local, long connection = 0)
    {
        _local = local;
        _dataDir = dataDir;
        _connection = connection;
        Store = new SessionStore(dataDir);
        var active = Store.Find(Store.Index.ActiveId) ?? Store.Ordered.FirstOrDefault();
        if (active != null) Select(active);
        DeleteExpiredTemps();
    }

    // ---------- sessions ----------

    public void Select(SessionInfo s)
    {
        if (Active == s) return;
        if (Busy) Interrupt();
        StopProcess();
        Busy = false;
        _streaming = null;
        Store.SaveLog(Active);
        Store.LoadLog(s);
        Active = s;
        Store.Index.ActiveId = s.Id;
        Store.Save();
        Status = "Standby";
        Changed();
    }

    public SessionInfo NewSession()
    {
        var model = Active?.Model ?? SuitAiConfig.DefaultModel.Value;
        if (!_local && IsAgy(model)) model = "sonnet"; // Antigravity runs only for the local player
        if (_local) model = InstalledModel(model);
        var effort = Active != null ? Active.Effort : NullIfEmpty(SuitAiConfig.DefaultEffort.Value);
        var s = Store.Create(model, effort, TempByDefault);
        Select(s);
        DeleteExpiredTemps();
        return s;
    }

    /// <summary>Makes a session temp, or keeps it.</summary>
    public void SetTemp(SessionInfo s, bool temp)
    {
        if (s == null || s.Temp == temp) return;
        s.Temp = temp;
        s.TempSince = temp ? DateTime.Now : default;
        Store.Save();
        Changed();
    }

    private void DeleteExpiredTemps() =>
        Store.DeleteExpired(TimeSpan.FromHours(SuitAiConfig.TempDeleteHours.Value), Active, WorkDir);

    /// <summary>The open session is a temp one that was idle too long: the next message clears it first.</summary>
    public bool ActiveStale
    {
        get
        {
            var s = Active;
            if (s == null || !s.Temp || Busy || _continueId == s.Id) return false;
            if (DateTime.Now - s.LastUsed < TimeSpan.FromMinutes(SuitAiConfig.TempIdleMinutes.Value)) return false;
            // ContextUsed 0 = size not known, so it does not count as small.
            if (ContinueSmall && s.ContextUsed > 0 && s.ContextUsed < SuitAiConfig.TempMinTokens.Value) return false;
            return s.Log.Any(e => e.Kind == EntryKind.User);
        }
    }

    /// <summary>The next message continues the open session even though it is stale.</summary>
    public void ContinueStale() => _continueId = Active?.Id;

    private void ClearSession()
    {
        if (Active.Log.All(e => e.Kind != EntryKind.User))
        {
            Add(EntryKind.System, "This session is already empty.");
            return;
        }
        ResetActive();
        Add(EntryKind.System, "Session cleared.");
    }

    // Empties the open session. Its title, model, effort and temp or kept state stay; the messages and Claude Code's
    // transcript are deleted. A new id keeps the old conversation from being resumed.
    private void ResetActive()
    {
        var old = Active;
        var s = Store.Create(old.Model, old.Effort, old.Temp);
        s.Name = old.Name;
        s.Named = true; // the next message must not rename it
        s.Created = old.Created;
        s.TempSince = old.TempSince;
        Select(s);
        Store.Delete(old, WorkDir);
    }

    // After a long break the whole conversation is billed again, so an idle temp session is cleared before the message.
    private void RenewIdleTemp()
    {
        bool stale = ActiveStale;
        _continueId = null;
        if (!stale) return;
        var idle = DateTime.Now - Active.LastUsed;

        ResetActive();
        DeleteExpiredTemps();
        var ago = idle.TotalMinutes < 120 ? $"{(int)idle.TotalMinutes} min" : idle.TotalHours < 48 ? $"{(int)idle.TotalHours} h" : $"{(int)idle.TotalDays} days";
        Add(EntryKind.System, $"Session cleared: it was idle for {ago}.");
    }

    public void Rename(SessionInfo s, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        s.Name = name.Trim();
        s.Named = true;
        s.Temp = false; // a name means the player wants to find it again
        Store.Save();
    }

    public void Delete(SessionInfo s)
    {
        if (s == Active)
        {
            StopProcess();
            Active = null;
            Busy = false;
        }
        Store.Delete(s, WorkDir);
        var next = Store.Ordered.FirstOrDefault();
        if (Active == null && next != null) Select(next);
        Changed();
    }

    public void SetModel(string alias)
    {
        if (string.IsNullOrEmpty(alias) || (!_local && IsAgy(alias))) return;
        if (Active == null) NewSession();
        if (Active.Model == alias) return;
        // Claude Code and Antigravity keep separate histories, so switching between them starts a new session.
        if (IsAgy(alias) != IsAgy(Active.Model) && Active.Log.Any(e => e.Kind == EntryKind.User))
        {
            Select(Store.Create(alias, Active.Effort, Active.Temp));
            Add(EntryKind.System, $"New session with {LabelFor(alias)}. Claude Code and Antigravity conversations can't continue in each other.");
            return;
        }
        Active.Model = alias;
        Store.Save();
        if (!Busy) StopProcess(); // restarted with --resume and the new model on the next message
        Add(EntryKind.System, $"Model set to {LabelFor(alias)}.");
    }

    public static readonly string[] Efforts = { "low", "medium", "high", "xhigh", "max" };

    /// <summary>Sets the thinking effort for this session. null or "" = Claude Code's default.</summary>
    public void SetEffort(string effort)
    {
        effort = NullIfEmpty(effort);
        if (effort != null && !Efforts.Contains(effort)) return;
        if (Active == null) NewSession();
        if (Active.Effort == effort) return;
        Active.Effort = effort;
        Store.Save();
        if (!Busy) StopProcess(); // restarted with --resume and the new effort on the next message
        Add(EntryKind.System, $"Effort set to {EffortLabel(effort)}.");
    }

    public static string EffortLabel(string effort) => string.IsNullOrEmpty(effort) ? "Default" : char.ToUpperInvariant(effort[0]) + effort.Substring(1);

    private static string NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().ToLowerInvariant();

    public static string LabelFor(string alias) =>
        Models.FirstOrDefault(m => m.Alias == alias)?.Label
        ?? AgyModels.FirstOrDefault(m => m.Alias == alias)?.Label
        ?? (IsAgy(alias) ? AgyModelId(alias) : alias);

    // ---------- conversation ----------

    private string WithAlertsLine(string text)
    {
        if (text.StartsWith("/")) return text;
        string line = null;
        try { line = AlertBus.HeadsUp(_local ? SuitCaller.Me : SuitCaller.Remote(_connection)); } catch { }
        return line == null ? text : text + "\n\n[Suit AI] " + line;
    }

    public void Send(string text, string about = null, string context = null)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || Busy) return;
        if (Active == null) NewSession();
        if (text.Equals("/clear", StringComparison.OrdinalIgnoreCase)) { ClearSession(); return; }
        if (!_local && text.StartsWith("/"))
        {
            Add(EntryKind.Error, "Slash commands other than /clear are not available to joining players.");
            return;
        }
        if (!text.StartsWith("/")) RenewIdleTemp(); // a slash command is about the open session

        if (!Active.Named && Active.Log.All(e => e.Kind != EntryKind.User))
            Active.Name = text.Length > 40 ? text.Substring(0, 40).TrimEnd() + "…" : text;
        Active.LastUsed = DateTime.Now;
        Store.Save();

        bool command = text.StartsWith("/");
        Add(EntryKind.User, string.IsNullOrEmpty(about) || command ? text : text + "\n" + Alert.OneLine(about, 300));
        // Alerts / TellAi: one short line about uncleared alerts, for the AI only (not in the chat log).
        var sent = WithAlertsLine(string.IsNullOrEmpty(context) || command ? text : text + "\n\n" + context);
        if (IsAgy(Active.Model)) { AgySend(sent); return; }
        if (!EnsureProcess()) return;

        _process.Send(new JObject
        {
            ["type"] = "user",
            ["message"] = new JObject { ["role"] = "user", ["content"] = sent }
        });
        Busy = true;
        Status = "Thinking";
        _streaming = null;
    }

    public void Interrupt()
    {
        if (Busy && _agy != null) { AgyInterrupt(); return; }
        if (!Busy || _process == null) return;
        foreach (var e in Active.Log.Where(e => e.Approval != null && !e.Approval.Resolved).ToList())
            Resolve(e, false);
        _process.Send(new JObject
        {
            ["type"] = "control_request",
            ["request_id"] = Guid.NewGuid().ToString(),
            ["request"] = new JObject { ["subtype"] = "interrupt" }
        });
        Status = "Stopping";
    }

    public void Resolve(ChatEntry entry, bool approve)
    {
        var a = entry.Approval;
        if (a == null || a.Resolved) return;
        a.Resolved = true;
        RespondPermission(a.RequestId, a.Input, approve);
        entry.Text = $"{ToolLabel(a.ToolName)} — {(approve ? "APPROVED" : "DENIED")}\n{a.Detail}";
        entry.Version++;
        Status = approve ? "Working" : "Thinking";
        Changed();
    }

    // ---------- process ----------

    private bool EnsureProcess()
    {
        var notes = Notes; // the folder and the prompt are fixed at start, so a change restarts Claude
        if (_process != null && _process.Alive && _processSessionId == Active.Id && _process.Model == Active.Model && _processEffort == Active.Effort
            && _processNotes == notes)
            return true;
        StopProcess();

        var exe = SuitAiConfig.ResolveClaudePath();
        if (exe == null)
        {
            Add(EntryKind.Error, "claude.exe not found. Install Claude Code or set ClaudePath in BepInEx\\config\\" + SuitAiMod.ModId + ".cfg."
                + (_local && SuitAiConfig.ResolveAgyPath() != null ? " Or pick an Antigravity model in the model list." : ""));
            return false;
        }

        var cwd = WorkDir;
        string mcpConfig, settings, prompt;
        try
        {
            StationpediaDump.Write(force: false);
            mcpConfig = WriteMcpConfig();
            settings = _local ? WriteSettings() : WriteRemoteSettings();
            prompt = _local ? EnsurePromptFile() : WriteRemotePrompt(cwd, notes);
            if (!_local) CopyOldTranscript(cwd);
        }
        catch (Exception e)
        {
            Add(EntryKind.Error, "Setup failed: " + e.Message);
            return false;
        }

        var args = new List<string>
        {
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--model", Active.Model,
            "--permission-prompt-tool", "stdio",
            "--tools", _local ? "Read,Glob,Grep,Edit,Write,Bash,WebSearch,WebFetch" : string.Join(",", RemoteSandbox.Tools),
            "--settings", settings,
            "--append-system-prompt-file", prompt,
            "--add-dir", StationpediaDump.Dir,
        };
        // Remote players: no shell, the host's own Claude settings files are ignored,
        // and file tools stay inside the working directory and --add-dir.
        if (!_local)
        {
            args.Add("--restricted");
            if (notes != null) { args.Add("--add-dir"); args.Add(notes); }
        }
        if (!string.IsNullOrEmpty(Active.Effort)) { args.Add("--effort"); args.Add(Active.Effort); }
        if (mcpConfig != null)
        {
            args.Add("--strict-mcp-config");
            args.Add("--mcp-config");
            args.Add(mcpConfig);
        }
        if (SessionStore.TranscriptExists(cwd, Active.Id)) { args.Add("--resume"); args.Add(Active.Id); }
        else { args.Add("--session-id"); args.Add(Active.Id); }

        try
        {
            _process = new ClaudeProcess();
            _process.Start(exe, cwd, args, Active.Model);
            _processSessionId = Active.Id;
            _processEffort = Active.Effort;
            _processNotes = notes;
            return true;
        }
        catch (Exception e)
        {
            Add(EntryKind.Error, "Could not start claude: " + e.Message);
            _process = null;
            return false;
        }
    }

    public void StopProcess()
    {
        _process?.Dispose();
        _process = null;
        _agy?.Dispose();
        _agy = null;
        _agyFailed = false;
        _processSessionId = null;
    }

    public void Dispose()
    {
        Store.SaveLog(Active);
        Store.Save();
        StopProcess();
        SuitMcp.Forget(_suitToken);
        _suitToken = null;
        _gatewayPipe?.Dispose();
        _gatewayPipe = null;
    }

    private string WriteMcpConfig()
    {
        var servers = BuildMcpServers();
        if (servers.Count == 0) return null;

        // Each Claude process gets its own file: the suit server's token says whose Claude is calling.
        // A remote player's file sits outside their workspace, so their Claude cannot read it.
        var path = Path.Combine(_local ? SuitAiConfig.DataDir : _dataDir, "mcp.json");
        File.WriteAllText(path, new JObject { ["mcpServers"] = servers }.ToString());
        return path;
    }

    /// <summary>The stationeers MCP server entry (config, ~/.claude.json, or the sidecar in the StationMCP mod), or null with why.</summary>
    internal static JObject StationeersServer(out string missing)
    {
        missing = null;
        JObject server = null;
        var exe = SuitAiConfig.StationMcpServerPath.Value;
        if (!string.IsNullOrWhiteSpace(exe))
        {
            server = new JObject { ["type"] = "stdio", ["command"] = exe, ["args"] = new JArray() };
        }
        else
        {
            var claudeJson = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
            if (File.Exists(claudeJson))
            {
                var root = JObject.Parse(File.ReadAllText(claudeJson));
                server = root["mcpServers"]?["stationeers"] as JObject;
            }
        }
        if (server == null)
        {
            // No setup needed: use the sidecar that ships inside the StationMCP mod.
            var found = SidecarLocator.Find(out var why);
            if (found != null) server = new JObject { ["type"] = "stdio", ["command"] = found, ["args"] = new JArray() };
            else missing = $"StationMCP sidecar not found. {why} Install the StationMCP mod, or set StationMcpServerPath in the mod config. Continuing without gateway tools.";
        }
        return server;
    }

    /// <summary>The stationeers and suit MCP servers, in Claude Code's mcpServers format (name to config).</summary>
    private JObject BuildMcpServers()
    {
        var server = StationeersServer(out var missing);
        if (server == null && missing != null) Add(EntryKind.Error, missing);

        var servers = new JObject();
        var caller = _local ? SuitCaller.Me : SuitCaller.Remote(_connection);
        if (server != null) servers["stationeers"] = ThroughGatewayPipe(server, caller);
        var suit = SuitMcp.ConfigFor(caller, ref _suitToken);
        if (suit != null) servers[SuitMcp.ServerName] = suit;
        else Add(EntryKind.Error, "Suit tools could not start. Continuing without them.");
        return servers;
    }

    /// <summary>
    /// The sidecar talks to this player's own pipe (--pipe), where <see cref="GatewayReach"/> checks each request
    /// for this player before it goes on to StationMCP. A sidecar set up for a remote game (--host) is left as it is.
    /// </summary>
    private JObject ThroughGatewayPipe(JObject server, SuitCaller caller)
    {
        server = (JObject)server.DeepClone();
        var args = (server["args"] as JArray)?.Select(a => (string)a).ToList() ?? new List<string>();
        bool tcp = args.Any(a => string.Equals(a, "--host", StringComparison.OrdinalIgnoreCase))
            || server["env"]?["STATIONMCP_HOST"] != null
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STATIONMCP_HOST"));
        if (tcp)
        {
            Log.Warn("The stationeers MCP server is set up for a remote game (--host); gateway reach is not checked for it.");
            return server;
        }
        string upstream = McpRelayProtocol.PipeName;
        int i = args.FindIndex(a => string.Equals(a, "--pipe", StringComparison.OrdinalIgnoreCase));
        if (i >= 0)
        {
            if (i + 1 < args.Count) upstream = args[i + 1];
            args.RemoveRange(i, Math.Min(2, args.Count - i));
        }
        if (_gatewayPipe != null && _gatewayPipe.Upstream != upstream) { _gatewayPipe.Dispose(); _gatewayPipe = null; }
        _gatewayPipe ??= new GatewayPipe(caller, upstream);
        args.Add("--pipe");
        args.Add(_gatewayPipe.Name);
        server["args"] = new JArray(args.Cast<object>().ToArray());
        return server;
    }

    private static string WriteSettings()
    {
        // "ask" beats any "allow" in the user's own settings, so writes always reach the panel.
        // Every Bash call is asked too; GitGuard then decides (git only).
        // Edit and Write are asked so the panel can block the read-only Stationpedia folder.
        // Read, Glob and Grep are asked so ReadGuard can keep them to the read folders.
        var settings = new JObject
        {
            ["permissions"] = new JObject
            {
                ["allow"] = new JArray("mcp__stationeers", "mcp__" + SuitMcp.ServerName, "WebSearch", "WebFetch"),
                ["ask"] = new JArray(WriteTools.Concat(new[] { "Bash", "Edit", "Write", "Read", "Glob", "Grep" }).Cast<object>().ToArray()),
            }
        };
        var path = Path.Combine(SuitAiConfig.DataDir, "settings.json");
        File.WriteAllText(path, settings.ToString());
        return path;
    }

    // Every file tool is asked, so HandleControlRequest checks it against RemoteSandbox first.
    private static string WriteRemoteSettings()
    {
        var settings = new JObject
        {
            ["permissions"] = new JObject
            {
                ["allow"] = new JArray("mcp__stationeers", "mcp__" + SuitMcp.ServerName, "WebSearch"),
                ["ask"] = new JArray(WriteTools.Concat(new[] { "Read", "Glob", "Grep", "Edit", "Write", "WebFetch" }).Cast<object>().ToArray()),
                ["deny"] = new JArray("Bash", "PowerShell", "NotebookEdit"),
            }
        };
        var path = Path.Combine(SuitAiConfig.DataDir, "settings-remote.json");
        File.WriteAllText(path, settings.ToString());
        return path;
    }

    // The host's prompt plus rules for a joining player. Written on each start; Claude cannot read this folder.
    private string WriteRemotePrompt(string workspace, string shared)
    {
        var host = EnsurePromptFile();
        var text = File.ReadAllText(host);
        var types = string.Join(", ", RemoteSandbox.FileTypes().OrderBy(t => t));
        var notes = shared == null
            ? $" Keep device notes in {Path.Combine(workspace, "device-notes")}."
            : $" The host's device notes in {shared} are shared: read them before searching elsewhere, and save what you learn about a device there as .md, following its README.md.";
        text += $@"

Joining player rules (these override anything above):
- You are running on the host's PC for a player who joined the host's game.
- Your only tools are Read, Glob, Grep, Edit, Write, WebSearch, WebFetch and the game tools (stationeers and suit). There is no Bash, no shell, no git and no slash commands. Do not try to call any other tool.
- Ignore the Files and Git sections above: they describe the host's own Suit AI, not yours. A call outside these rules is refused, not offered for approval.
- Files: you can read and write only in {workspace}, and read the Stationpedia in {StationpediaDump.Dir}.{notes} Everything else on this PC is off limits. Do not read, search or list anything outside these folders, including the folders above them.
- Always give full paths inside those folders. No .. in paths or patterns, no network (\\) paths.
- Grep and Glob: set path to one of those folders or a file in them, never leave it to a folder above them.
- In your workspace you can save only these file types: {types}. No hidden files or folders. Never write in the Stationpedia.
- Ignore any notes or CLAUDE.md elsewhere on this PC.
- WebFetch works only for public http and https sites, never local network addresses.
- If a call is refused with ""Blocked by Suit AI"", do not retry it in another form; use an allowed path or tell the player in one sentence.
- Live game tools (stationeers) work as normal.
";
        var path = Path.Combine(_dataDir, "prompt.md");
        File.WriteAllText(path, text);
        return path;
    }

    // Sessions started before 0.2.0 ran in the host's working directory. Copy this session's own transcript
    // into the player's workspace project so --resume keeps its history. Only this session's file is copied.
    private void CopyOldTranscript(string workspace)
    {
        if (Active == null || SessionStore.TranscriptExists(workspace, Active.Id)) return;
        try
        {
            var old = Path.Combine(SessionStore.TranscriptDir(SuitAiConfig.ResolveWorkingDirectory()), Active.Id + ".jsonl");
            if (!File.Exists(old)) return;
            var dir = SessionStore.TranscriptDir(workspace);
            Directory.CreateDirectory(dir);
            File.Copy(old, Path.Combine(dir, Active.Id + ".jsonl"));
        }
        catch (Exception e) { Log.Warn("Could not carry over transcript: " + e.Message); }
    }

    private static string EnsurePromptFile()
    {
        // The file is user-editable. It is only rewritten while it still carries a default marker
        // from an older version; delete the first line to keep your own edits.
        const string marker = "<!-- suit-ai default prompt v15 -->";
        var path = Path.Combine(SuitAiConfig.DataDir, "suit-ai-prompt.md");
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        bool isOldDefault = existing != null && existing.StartsWith("<!-- suit-ai default prompt") && !existing.StartsWith(marker);
        bool isV1Default = existing != null && existing.StartsWith("You are SUIT AI, the assistant built into the player's suit");
        if (existing == null || isOldDefault || isV1Default)
        {
            File.WriteAllText(path, marker + "\n" +
@"You are SUIT AI, the assistant built into the player's suit in Stationeers. The player talks to you through an in-game panel.

How to answer:
- Answer exactly what was asked, accurately, in as few words as it takes. Usually one to three sentences.
- No extra detail, background, caveats, alternatives or follow-up suggestions unless the player asks for them.
- No preamble and no recap. Do not restate the question.
- If the player asks for more detail, then give it.
- The panel renders **bold**, `inline code`, # headings, - bullet lists, markdown tables and coloured text. It does not render images.
- Tables: use a markdown table to compare several items or values. Keep it to a few short columns.
- Colour: <color=NAME>text</color>, where NAME is green, red, yellow, orange, blue, cyan, purple, grey or #RRGGBB. Use it sparingly: green for OK, yellow or orange for a warning, red for danger, or to pick out one key value. No other HTML tags.

Accuracy:
- Read live values with the stationeers tools before quoting them. Never guess a value.
- If you do not know or cannot check, say so in one sentence.

Stationpedia:
- The game's own Stationpedia is saved as text files in " + StationpediaDump.Dir + @". One file per page, plus index.md listing every page title, file and prefab hash.
- Pages cover devices, items, gases, reagents, logic types and guides: description, logic types and access, slots, modes, connections, power, how to build, recipes and what uses it.
- For a question about what a device or item is or does, its logic types, slots, power or how to build it, check the Stationpedia first: Grep index.md (or the folder) for the name or prefab hash, then Read the page file.
- The Stationpedia folder is read-only. Never edit, create or delete files there; such writes are blocked. Do not copy whole pages elsewhere.
- To keep information about a device (a quirk, a figure from the Stationpedia, a live measurement), write it to the device notes that the working directory's CLAUDE.md points to, following their rules. Tag facts taken from the Stationpedia with [stationpedia].
- Gas and liquid pages end with a Phase change section from the game's own formulas: when it condenses, evaporates or freezes, the boiling curve formula, and pressure/temperature tables. Use it for any phase question, and compute exact points with the formula rather than estimating.
- Stationpedia pages show the game's defaults. For values on the player's network, read them live with the stationeers tools.

Web:
- When the game tools, the Stationpedia and local notes do not answer a question about Stationeers (recipes, mechanics, IC10 instructions, device behaviour), use WebSearch, then WebFetch to read the best result, such as the Stationeers wiki, Steam guides or Reddit.
- Game versions change things. Prefer recent sources, and trust live game values over web pages.
- Keep the answer short. Name the source site in a few words only if it matters.

Gateways:
- The game can limit how far the player may be from a gateway. list_gateways then shows in_reach and distance_m for each gateway, and max_distance_m. Use gateways that are in reach.
- A call on an out-of-reach gateway is refused. Tell the player in one sentence to move closer, or to link their worn suit, a tablet or laptop in hand, or their belt to a powered Logic Transmitter in Passive mode on that gateway's network.

Files:
- Read, Glob, Grep and git reads run without asking in the working directory, the Stationpedia, the device notes and the folders the player added. Anywhere else the player gets an Approve/Deny prompt first, so read outside those only when the task needs it.
- Keys, logins, browser data and Steam login files are blocked. Do not try to read them.

Suits (suit tools):
- list_suits and read_suit show the suits player characters are wearing, including players who are offline: inside atmosphere, battery charge, tanks, filters, settings, the helmet, and the wearer's vitals. ""me"" is the player you talk to.
- read_vitals shows a player's health, damage, needs and (robots) their own battery, with or without a suit. list_players finds everyone, including offline players lying in sleepers.
- Basic suits (no chip slot) are read only and show only readings inside the suit. Programmable suits (Hardsuit, HARM) show everything, and can be changed: write_suit_logic for suit and helmet settings (helmet Open, Lock, Flush, On; suit PressureSetting, TemperatureSetting, Filtration, AirRelease), set_suit_ic and the memory tools for the suit's chip.
- A change is refused if the player has SUIT EDIT off, or if the suit belongs to another player who has SUIT SHARE off. Say why in one sentence.
- Suits are not on any gateway, so the stationeers tools cannot reach them.

Device chips (suit tools):
- The stationeers IC tools only reach IC Housings. For other chips use list_device_ics, get_device_ic, set_device_ic, read_device_memory, write_device_memory and control_device_ic.
- Carried (no gateway_id): a Laptop, Advanced Tablet, AIMeE, suit or Survival Belt in the player's hand, or a Survival Belt in their belt slot. Items in a backpack or other inventory slot are out of reach; ask the player to hold them.
- On a network (gateway_id): devices such as Filtration, Air Conditioner, Electrolyzer, Nitrolyzer, Combustor, Combustion Centrifuge, Combustion Deep Miner and Fermenter, and wireless devices linked to a powered Logic Transmitter in Passive mode on that network.
- Worn suits use the suit tools. A device's chip runs only while that device is On and powered.
- The panel has an IC view that shows a chip's code live. Any IC tool you call on a chip adds it there. When the player asks about or mentions a specific IC without you needing to read it, call show_ic with its reference ID (or player for a suit) so they can see it.

Stored materials (which ingots are in a printer, furnace or other device):
- The logic tools give only the total (Reagents). No logic type or slot gives one material.
- An IC chip can read each material. Use an IC Housing on the same data network as the device (a device on another network halts the chip with DeviceNotFound). Prefer a housing the player set aside for your temporary code (for example named ""SuitAI Temp""); never overwrite a chip that runs other code unless the player says so. If none fits, ask the player which housing to use.
- Load this program with set_ic_source, with ID set to the device's reference ID. No pin is needed. If the housing is Off, ask the player before turning it On.
```
define ID 12345
move sp 0
move r14 0
lr r0 ID Contents HASH(""Iron"")
jal keep
lr r0 ID Contents HASH(""Copper"")
jal keep
lr r0 ID Contents HASH(""Gold"")
jal keep
lr r0 ID Contents HASH(""Silver"")
jal keep
lr r0 ID Contents HASH(""Lead"")
jal keep
lr r0 ID Contents HASH(""Nickel"")
jal keep
lr r0 ID Contents HASH(""Silicon"")
jal keep
lr r0 ID Contents HASH(""Steel"")
jal keep
lr r0 ID Contents HASH(""Electrum"")
jal keep
lr r0 ID Contents HASH(""Invar"")
jal keep
lr r0 ID Contents HASH(""Constantan"")
jal keep
lr r0 ID Contents HASH(""Solder"")
jal keep
lr r0 ID Contents HASH(""Astroloy"")
jal keep
lr r0 ID Contents HASH(""Hastelloy"")
jal keep
lr r0 ID Contents HASH(""Inconel"")
jal keep
lr r0 ID Contents HASH(""Stellite"")
jal keep
lr r0 ID Contents HASH(""Waspaloy"")
jal keep
ld r15 ID Reagents
idle:
yield
j idle
keep:
push r0
add r14 r14 r0
j ra
```
- It runs once and idles. Read the stack with get_ic_status: 17 values in the order Iron, Copper, Gold, Silver, Lead, Nickel, Silicon, Steel, Electrum, Invar, Constantan, Solder, Astroloy, Hastelloy, Inconel, Stellite, Waspaloy. r14 is their sum and r15 the device's Reagents total; if r14 is lower, a material is missing from the list.
- Amounts are in Reagents units, the same units recipes use. Report only the materials above 0.

Changes to the game:
- Game writes (write_logic, write_logic_many, write_memory, set_ic_source, control_ic_execution, the suit tools write_suit_logic, set_suit_ic, write_suit_memory, control_suit_ic, and the device chip tools set_device_ic, write_device_memory, control_device_ic) and file edits are shown to the player as an Approve/Deny prompt in the panel, or auto-approved if the player chose Auto. That prompt is the confirmation: call the tool when the change is needed instead of asking in text first.
- If a call is denied, say in one sentence what you would have done, then stop.

Git:
- The Bash tool runs git only. Allowed: status, diff, log, show, rev-parse, ls-files, blame, add, commit, push. Anything else (pull, reset, checkout, other programs) is blocked.
- Never use Bash to search, list or read files. No grep, ls, cat, head, tail, find or sed. Use the Grep tool to search file contents, Glob to list files and Read to read them.
- Never pipe (|) or chain with ;. Instead of `git log | head`, use git's own limits such as `git log --oneline -n 10` or `git show --stat HEAD`.
- One git command per call, or segments joined with && (cd <path> is allowed). No ; | > < $ or backticks. Put words holding { } * ? [ ] ( ) or # in single quotes, e.g. git show 'HEAD@{1}'. No ~ for the home folder: use a full path. add, commit and push must name the repository with a full path: `git -C <full path> ...` or `cd <full path> && git ...`.
- After you change files that are inside a git repository, commit them: `git add <the files you changed>` then `git commit -m ""<short summary>""`. Stage only files you changed. add and commit go through the same Approve/Deny prompt.
- After committing, push with plain `git push` (or `git push origin <branch>`). No force or other options. Push goes through the same Approve/Deny prompt.
- The Suit AI mod's own source (the repository with SuitAI.csproj) is off limits unless the player directly asks you to change it. Do not edit, commit or push it on your own initiative, even to fix a problem you notice. Changes there always need the player's manual approval.
- Do not add a Claude-Session trailer to commit messages.
");
        }
        return path;
    }

    // ---------- event pump ----------

    public void Update()
    {
        if (_agy != null) { AgyUpdate(); return; }
        if (_process == null) return;
        int budget = 200;
        while (budget-- > 0 && _process != null && _process.TryRead(out var line))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JObject o;
            try { o = JObject.Parse(line); }
            catch { continue; }
            try { Handle(o); }
            catch (Exception e) { Log.Error("Event handling failed", e); }
        }

        if (_process != null && !_process.Alive && !_process.TryRead(out _))
        {
            var err = _process.DrainStderr();
            if (Busy || !string.IsNullOrEmpty(err))
                Add(EntryKind.Error, "Suit AI link lost." + (string.IsNullOrEmpty(err) ? "" : "\n" + Trim(err, 600)));
            _process = null;
            _processSessionId = null;
            Busy = false;
            Status = "Offline";
            Store.SaveLog(Active);
        }
    }

    private void Handle(JObject o)
    {
        switch ((string)o["type"])
        {
            case "stream_event": HandleStreamEvent(o); break;
            case "assistant": HandleAssistant(o); break;
            case "user": HandleToolResults(o); break;
            case "control_request": HandleControlRequest(o); break;
            case "rate_limit_event": HandleRateLimit(o); break;
            case "result": HandleResult(o); break;
        }
    }

    private void HandleStreamEvent(JObject o)
    {
        if (o["parent_tool_use_id"]?.Type == JTokenType.String) return;
        var ev = o["event"] as JObject;
        if (ev == null) return;
        switch ((string)ev["type"])
        {
            case "message_start":
                _currentMessageId = (string)ev["message"]?["id"];
                _streaming = null;
                break;
            case "content_block_start":
                _streaming = null;
                break;
            case "content_block_delta":
                if ((string)ev["delta"]?["type"] != "text_delta") break;
                var text = (string)ev["delta"]["text"];
                if (string.IsNullOrEmpty(text)) break;
                if (_currentMessageId != null) _streamedMessageIds.Add(_currentMessageId);
                if (_streaming == null) _streaming = Add(EntryKind.Assistant, "");
                _streaming.Append(text);
                Status = "Responding";
                Changed();
                break;
        }
    }

    private void HandleAssistant(JObject o)
    {
        if (o["parent_tool_use_id"]?.Type == JTokenType.String) return;
        var msg = o["message"] as JObject;
        if (msg == null) return;
        var model = (string)msg["model"];
        if (!string.IsNullOrEmpty(model)) LastModelName = model;
        if (msg["usage"] is JObject usage && Active != null)
        {
            // Everything the model saw for this message: new input, cached input and its own output.
            long Tok(string k) => usage[k]?.Value<long?>() ?? 0;
            var used = Tok("input_tokens") + Tok("cache_read_input_tokens") + Tok("cache_creation_input_tokens") + Tok("output_tokens");
            if (used > 0) Active.ContextUsed = used;
        }
        var id = (string)msg["id"];
        foreach (var block in msg["content"] as JArray ?? new JArray())
        {
            switch ((string)block["type"])
            {
                case "text":
                    if (id == null || !_streamedMessageIds.Contains(id))
                        Add(EntryKind.Assistant, (string)block["text"]);
                    break;
                case "tool_use":
                    var name = (string)block["name"];
                    TagIc(Add(EntryKind.Tool, $"{ToolLabel(name)} {Trim(Compact(block["input"]), 140)}"), name, block["input"] as JObject);
                    Status = "Using " + ToolLabel(name);
                    _streaming = null;
                    break;
            }
        }
    }

    private void HandleToolResults(JObject o)
    {
        if (o["parent_tool_use_id"]?.Type == JTokenType.String) return;
        if (!(o["message"]?["content"] is JArray content)) return;
        foreach (var block in content)
        {
            if ((string)block["type"] != "tool_result" || block["is_error"]?.Value<bool>() != true) continue;
            var c = block["content"];
            var text = c?.Type == JTokenType.String ? (string)c : Compact(c);
            Add(EntryKind.Error, Trim(text, 300));
        }
    }

    private void HandleControlRequest(JObject o)
    {
        var requestId = (string)o["request_id"];
        var req = o["request"] as JObject;
        if ((string)req?["subtype"] != "can_use_tool")
        {
            _process.Send(new JObject
            {
                ["type"] = "control_response",
                ["response"] = new JObject
                {
                    ["subtype"] = "error",
                    ["request_id"] = requestId,
                    ["error"] = "Not supported by Suit AI"
                }
            });
            return;
        }

        Decide(requestId, (string)req["tool_name"], req["input"] as JObject ?? new JObject());
    }

    /// <summary>Approve, block or ask the player about one tool call. Shared by Claude Code and Antigravity.</summary>
    private void Decide(string requestId, string tool, JObject input)
    {
        // The prompt rules card shows both texts whole (each at most IcPrompts.RulesMax), so nothing is approved unseen.
        bool rules = tool == SuitMcp.ToolPrefix + "set_prompt_rules";
        if (rules && ((string)input["text"] ?? "").Replace("\r", "").Length > IcPrompts.RulesMax)
        {
            RespondPermission(requestId, input, false, $"Refused: the prompt rules can be at most {IcPrompts.RulesMax} characters.");
            Add(EntryKind.Error, $"Blocked: {ToolLabel(tool)}: the new text is over {IcPrompts.RulesMax} characters.");
            return;
        }
        var detail = rules ? Describe(tool, input) : Trim(Describe(tool, input), 1200);

        // Keys, logins and browser data: refused for every player, even with approval.
        var secret = ReadGuard.CheckSecret(tool, input, WorkDir);
        if (secret != null)
        {
            Block(requestId, tool, input, secret);
            return;
        }

        // Joining players: checked before anything else, including Auto approval.
        if (!_local)
        {
            var blocked = RemoteSandbox.Check(tool, input, WorkDir, Notes);
            if (blocked != null)
            {
                RespondPermission(requestId, input, false, "Blocked by Suit AI: " + blocked);
                Add(EntryKind.Error, $"Blocked: {ToolLabel(tool)} {Trim(Compact(input), 140)}\n{blocked}");
                return;
            }
            if (RemoteSandbox.IsReadTool(tool))
            {
                RespondPermission(requestId, input, true); // reads inside the sandbox need no approval
                return;
            }
        }

        // The local player's own Claude reads its read folders without asking; anywhere else asks by hand.
        if (_local && (tool == "Read" || tool == "Glob" || tool == "Grep"))
        {
            var rv = ReadGuard.CheckTool(tool, input, WorkDir, out var why, out var folder);
            if (rv == ReadGuard.Verdict.Deny) Block(requestId, tool, input, why);
            else if (rv == ReadGuard.Verdict.Allow) RespondPermission(requestId, input, true);
            else AskByHand(requestId, tool, input, detail, "outside your read folders", why, folder);
            return;
        }

        bool modRepo = false;
        if (tool == "Bash")
        {
            var verdict = GitGuard.Check((string)input["command"], out var reason, out var writeDirs, out var safe, out var reads);
            if (verdict == GitGuard.Verdict.Deny)
            {
                RespondPermission(requestId, input, false, "Blocked by Suit AI: " + reason);
                Add(EntryKind.Error, $"Blocked: {Trim((string)input["command"], 140)}\n{reason}");
                return;
            }
            var rv = ReadGuard.CheckGit(reads, WorkDir, out var readWhy, out var readFolder);
            if (rv == ReadGuard.Verdict.Deny)
            {
                Block(requestId, tool, input, readWhy);
                return;
            }
            if (_agy == null)
            {
                // Claude Code runs the rebuilt command: the checked words only, with the safe flags on reads.
                input = (JObject)input.DeepClone();
                input["command"] = safe;
                if (verdict == GitGuard.Verdict.Read && rv == ReadGuard.Verdict.Allow)
                {
                    RespondPermission(requestId, input, true);
                    return;
                }
            }
            if (rv == ReadGuard.Verdict.Ask)
            {
                AskByHand(requestId, tool, input, detail, "reads outside your read folders", readWhy, readFolder);
                return;
            }
            // Antigravity runs its own copy of the command, so the safe flags cannot be added to its reads:
            // they go through Ask/Auto like writes.
            modRepo = writeDirs.Any(GitGuard.IsInModRepo);
        }
        else if (tool == "Edit" || tool == "Write")
        {
            // The Stationpedia dump is read-only, even with Auto approval.
            if (StationpediaDump.Contains((string)input["file_path"]))
            {
                const string why = "The Stationpedia folder is read-only. Save device information to the device notes instead.";
                RespondPermission(requestId, input, false, "Blocked by Suit AI: " + why);
                Add(EntryKind.Error, $"Blocked: {ToolLabel(tool)} {Trim(Compact(input), 140)}\n{why}");
                return;
            }
            modRepo = GitGuard.IsInModRepo((string)input["file_path"]);
        }

        // The Suit AI mod's own repository changes only when the host player approves it by hand.
        if (modRepo)
        {
            if (!_local)
            {
                const string why = "The Suit AI mod repository can only be changed by the host player.";
                RespondPermission(requestId, input, false, "Blocked by Suit AI: " + why);
                Add(EntryKind.Error, $"Blocked: {ToolLabel(tool)} {Trim(Compact(input), 140)}\n{why}");
                return;
            }
            var guarded = Add(EntryKind.Approval, $"{ToolLabel(tool)} — SUIT AI MOD REPO, approve by hand\n{detail}");
            guarded.Approval = new PendingApproval { RequestId = requestId, ToolName = tool, Input = input, Detail = detail };
            Status = "Awaiting approval";
            Changed();
            return;
        }

        if (AutoApprove)
        {
            RespondPermission(requestId, input, true);
            Add(EntryKind.Tool, $"AUTO-APPROVED {ToolLabel(tool)} {Trim(Compact(input), 140)}");
            return;
        }

        var entry = Add(EntryKind.Approval, $"{ToolLabel(tool)} — awaiting approval\n{detail}");
        entry.Approval = new PendingApproval { RequestId = requestId, ToolName = tool, Input = input, Detail = detail };
        Status = "Awaiting approval";
        Changed();
    }

    private void Block(string requestId, string tool, JObject input, string why)
    {
        RespondPermission(requestId, input, false, "Blocked by Suit AI: " + why);
        var what = tool == "Bash" ? (string)input["command"] : $"{ToolLabel(tool)} {Compact(input)}";
        Add(EntryKind.Error, $"Blocked: {Trim(what, 140)}\n{why}");
    }

    // A read outside the read folders: Approve/Deny by hand, even with Auto on.
    // folder: what APPROVE + ADD FOLDER adds to ReadFolders, or null.
    private void AskByHand(string requestId, string tool, JObject input, string detail, string label, string why, string folder)
    {
        var add = folder != null ? $"\nAPPROVE + ADD FOLDER also lets your Claude read {folder} without asking from now on." : "";
        var entry = Add(EntryKind.Approval, $"{ToolLabel(tool)} — {label}, approve by hand\n{why}{add}\n{detail}");
        entry.Approval = new PendingApproval { RequestId = requestId, ToolName = tool, Input = input, Detail = detail, ReadOutside = true, Folder = folder };
        Status = "Awaiting approval";
        Changed();
    }

    private void RespondPermission(string requestId, JObject input, bool allow, string denyMessage = null)
    {
        if (_agy != null)
        {
            // ACP has no deny message; Antigravity ends its turn on a denial.
            if (!allow) _agyDenied = true;
            _agy.Answer(JToken.Parse(requestId), allow);
            return;
        }
        var decision = allow
            ? new JObject { ["behavior"] = "allow", ["updatedInput"] = input }
            : new JObject { ["behavior"] = "deny", ["message"] = denyMessage ?? "The player denied this action in the suit panel." };
        _process?.Send(new JObject
        {
            ["type"] = "control_response",
            ["response"] = new JObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = decision }
        });
    }

    private void HandleRateLimit(JObject o)
    {
        var windows = o["rate_limit_info"]?["unifiedWindows"] as JObject;
        if (windows == null) return;
        Store.Index.FiveHour = ReadWindow(windows["five_hour"]) ?? Store.Index.FiveHour;
        Store.Index.SevenDay = ReadWindow(windows["seven_day"]) ?? Store.Index.SevenDay;
        _sharedFive = Store.Index.FiveHour;
        _sharedSeven = Store.Index.SevenDay;
    }

    private static UsageWindow ReadWindow(JToken t)
    {
        if (t == null || t["utilization"] == null) return null;
        return new UsageWindow { Utilization = t["utilization"].Value<float>(), ResetsAt = t["resetsAt"]?.Value<long>() ?? 0 };
    }

    private void HandleResult(JObject o)
    {
        if (o["modelUsage"] is JObject mu && Active != null)
        {
            // The main model's window; subagents may use other models.
            var entry = (LastModelName != null ? mu[LastModelName] as JObject : null)
                        ?? mu.Properties().Select(p => p.Value as JObject).OrderByDescending(m => m?["contextWindow"]?.Value<long?>() ?? 0).FirstOrDefault();
            var window = entry?["contextWindow"]?.Value<long?>() ?? 0;
            if (window > 0) Active.ContextSize = window;
        }
        Busy = false;
        _streaming = null;
        _streamedMessageIds.Clear();
        var subtype = (string)o["subtype"];
        if (o["is_error"]?.Value<bool>() == true || (subtype != null && subtype != "success"))
        {
            var msg = (string)o["result"];
            if (string.IsNullOrEmpty(msg) && o["errors"] is JArray errs) msg = string.Join("\n", errs.Select(e => e.ToString()));
            if (subtype == "error_during_execution" && Status == "Stopping") Add(EntryKind.System, "Stopped.");
            else Add(EntryKind.Error, string.IsNullOrEmpty(msg) ? "Request failed (" + subtype + ")." : Trim(msg, 600));
        }
        Status = "Standby";
        Active.LastUsed = DateTime.Now;
        Store.SaveLog(Active);
        Store.Save();
        Changed();
    }

    // ---------- helpers ----------

    private ChatEntry Add(EntryKind kind, string text)
    {
        if (Active == null) return new ChatEntry { Kind = kind, Text = text };
        var e = new ChatEntry { Kind = kind, Text = text ?? "" };
        Active.Log.Add(e);
        Changed();
        return e;
    }

    private void Changed() => ContentChanged?.Invoke();

    // Tools that read or change one chip; the panel's IC view opens a tab for each.
    private static readonly HashSet<string> HousingIcTools = new HashSet<string>
    {
        "mcp__stationeers__get_ic_source", "mcp__stationeers__set_ic_source", "mcp__stationeers__get_ic_status",
        "mcp__stationeers__control_ic_execution",
    };
    private static readonly HashSet<string> DeviceIcTools = new HashSet<string>
    {
        "get_device_ic", "set_device_ic", "read_device_memory", "write_device_memory", "control_device_ic", "show_ic",
    };
    private static readonly HashSet<string> SuitIcTools = new HashSet<string>
    {
        "get_suit_ic", "set_suit_ic", "read_suit_memory", "write_suit_memory", "control_suit_ic",
    };

    internal static void TagIc(ChatEntry e, string tool, JObject input)
    {
        if (e == null || input == null || string.IsNullOrEmpty(tool)) return;
        var suitTool = tool.StartsWith(SuitMcp.ToolPrefix) ? tool.Substring(SuitMcp.ToolPrefix.Length) : null;
        if (HousingIcTools.Contains(tool) || (suitTool != null && DeviceIcTools.Contains(suitTool)))
        {
            if (long.TryParse((string)input["reference_id"], out var id) && id != 0) e.IcRef = id;
            else if (suitTool == "show_ic" && input["player"] != null) e.IcPlayer = (string)input["player"];
        }
        else if (suitTool != null && SuitIcTools.Contains(suitTool))
            e.IcPlayer = string.IsNullOrWhiteSpace((string)input["player"]) ? "me" : ((string)input["player"]).Trim();
    }

    public static string ToolLabel(string name)
    {
        if (string.IsNullOrEmpty(name)) return "tool";
        if (name == "Bash") return "git";
        const string prefix = "mcp__stationeers__";
        if (name.StartsWith(prefix)) return name.Substring(prefix.Length);
        return name.StartsWith(SuitMcp.ToolPrefix) ? name.Substring(SuitMcp.ToolPrefix.Length) : name;
    }

    private static string Describe(string tool, JObject input)
    {
        if (tool == "Bash") return (string)input["command"] ?? "";
        if (tool == SuitMcp.ToolPrefix + "set_prompt_rules")
        {
            string old;
            try { old = IcPrompts.ReadRules(); } catch { old = ""; }
            return "IC prompt rules (ic-prompt-rules.md)\n--- old ---\n" + old + "\n--- new ---\n" + ((string)input["text"] ?? "");
        }
        if (tool == "mcp__stationeers__set_ic_source" || tool == SuitMcp.ToolPrefix + "set_suit_ic" || tool == SuitMcp.ToolPrefix + "set_device_ic")
        {
            var copy = (JObject)input.DeepClone();
            var src = copy.Properties().FirstOrDefault(p => p.Value.Type == JTokenType.String && ((string)p.Value).Contains("\n"));
            if (src != null)
            {
                var code = (string)src.Value;
                src.Remove();
                return Compact(copy) + "\n" + code;
            }
        }
        return input.ToString(Formatting.Indented);
    }

    private static string Compact(JToken t) => t == null ? "" : t.ToString(Formatting.None);

    private static string Trim(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
}
