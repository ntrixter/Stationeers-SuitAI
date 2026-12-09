using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>
/// Google Antigravity (agy) models, driven over ACP by <see cref="AgyLink"/>. Local player only:
/// agy reads files without asking, so a joining player's sandbox can't be enforced.
/// agy runs in its default mode, which asks before every file write, command and game-changing MCP tool;
/// the same checks and ASK/AUTO setting as Claude Code then decide.
/// </summary>
public sealed partial class SuitAiController
{
    public const string AgyPrefix = "agy:";

    private static readonly ModelOption[] DefaultAgyModels =
    {
        new ModelOption("agy:gemini-4-neon", "Gemini 4 Neon"),
        new ModelOption("agy:gemini-4-carbon", "Gemini 4 Carbon"),
        new ModelOption("agy:gemini-4-hydrogen", "Gemini 4 Hydrogen"),
        new ModelOption("agy:claude-opus-5-5", "Claude Opus 5.5"),
        new ModelOption("agy:claude-sonnet-5-5", "Claude Sonnet 5.5"),
    };

    private static List<ModelOption> _agyModels;

    /// <summary>Antigravity models, as agy last offered them (saved in agy-models.json), else a built-in list.</summary>
    public static IReadOnlyList<ModelOption> AgyModels
    {
        get
        {
            if (_agyModels != null) return _agyModels;
            _agyModels = DefaultAgyModels.ToList();
            try
            {
                var path = AgyModelsPath;
                if (path != null && File.Exists(path))
                {
                    var saved = JsonConvert.DeserializeObject<List<ModelOption>>(File.ReadAllText(path));
                    if (saved != null && saved.Count > 0 && saved.All(m => IsAgy(m.Alias))) _agyModels = saved;
                }
            }
            catch (Exception e) { Log.Warn("Could not read agy-models.json: " + e.Message); }
            return _agyModels;
        }
    }

    private static string AgyModelsPath =>
        SuitAiConfig.DataDir == null ? null : Path.Combine(SuitAiConfig.DataDir, "agy-models.json");

    /// <summary>
    /// The model if its program is installed; otherwise the first model of the other program, if that one is.
    /// With neither installed it is kept, and sending shows what to install.
    /// </summary>
    private static string InstalledModel(string model)
    {
        bool claude = SuitAiConfig.ResolveClaudePath() != null, agy = SuitAiConfig.ResolveAgyPath() != null;
        if (IsAgy(model) && !agy && claude) return Models[0].Alias;
        if (!IsAgy(model) && !claude && agy) return AgyModels[0].Alias;
        return model;
    }

    public static bool IsAgy(string alias) => alias != null && alias.StartsWith(AgyPrefix, StringComparison.Ordinal);
    private static string AgyModelId(string alias) => alias.Substring(AgyPrefix.Length);

    private static string AgyPromptNotes(bool hasClaudeMd) => @"

Running in Google Antigravity (agy), not Claude Code:
- The tool names above are Claude Code's. Use your own equivalents: your file read, search and list tools for Read, Grep and Glob; your web search and page fetch tools for WebSearch and WebFetch; your command tool for Bash (git only, same rules).
- stationeers tool ids (gateway_id, reference_id and other ids) are strings: pass ""123"", not 123.
" + (hasClaudeMd ? "- At the start of a conversation, read CLAUDE.md in the working directory and follow it.\n" : "")
        + "- When an action is denied, your turn ends. Do not retry it.\n";

    // agy's own files (e.g. its copy of each MCP tool's schema, read before calling the tool). Not shown as steps.
    private static readonly string AgyHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");

    private AgyLink _agy;
    private string _agyModel;
    private bool _agyFailed, _agyDenied, _agyTextAfterDeny;

    private void AgySend(string text)
    {
        if (!_local)
        {
            Add(EntryKind.Error, "Antigravity models are only available to the host player.");
            return;
        }
        if (!EnsureAgy()) return;
        _agyDenied = false;
        _agyTextAfterDeny = false;
        _streaming = null;
        _agy.Prompt(text);
        Busy = true;
        Status = _agy.Ready ? "Thinking" : "Starting";
    }

    private bool EnsureAgy()
    {
        if (_agy != null && _agy.Alive && !_agyFailed && _processSessionId == Active.Id && _agyModel == Active.Model && _processEffort == Active.Effort)
            return true;
        StopProcess();

        var exe = SuitAiConfig.ResolveAgyPath();
        if (exe == null)
        {
            Add(EntryKind.Error, "agy.exe not found. Install the Google Antigravity CLI and sign in by running agy once, or set AgyPath in BepInEx\\config\\" + SuitAiMod.ModId + ".cfg."
                + (SuitAiConfig.ResolveClaudePath() != null ? " Or pick a Claude model in the model list." : ""));
            return false;
        }

        JArray servers;
        string prompt;
        try
        {
            StationpediaDump.Write(force: false);
            servers = ToAcpServers(BuildMcpServers());
            prompt = File.ReadAllText(EnsurePromptFile()) + AgyPromptNotes(File.Exists(Path.Combine(WorkDir, "CLAUDE.md")));
        }
        catch (Exception e)
        {
            Add(EntryKind.Error, "Setup failed: " + e.Message);
            return false;
        }

        var link = new AgyLink { ClientVersion = SuitAiMod.Version };
        link.OnReady = (id, ok) =>
        {
            if (!ok && Active.AgyId != null)
                Add(EntryKind.System, "Antigravity could not resume the earlier conversation, so it starts fresh. The panel keeps the old messages.");
            if (Active.AgyId != id) { Active.AgyId = id; Store.Save(); }
            LastModelName = link.ModelName;
            RememberAgyModels(link.Models);
            RefreshAgyQuota();
            if (Busy && Status == "Starting") Status = "Thinking";
            Changed();
        };
        link.OnText = t =>
        {
            if (_agyDenied) _agyTextAfterDeny = true;
            if (_streaming == null) _streaming = Add(EntryKind.Assistant, "");
            _streaming.Append(t);
            Status = "Responding";
            Changed();
        };
        link.OnToolCall = tc =>
        {
            var (tool, input, isRead) = MapAgyTool(tc);
            if (isRead && AgyPaths(tc).Any(p => p.StartsWith(AgyHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return;
            TagIc(Add(EntryKind.Tool, $"{ToolLabel(tool)} {Trim(Compact(input), 140)}"), tool, input as JObject);
            Status = "Using " + ToolLabel(tool);
            _streaming = null;
        };
        link.OnToolFailed = (name, message) =>
        {
            // A denial is already shown on its approval line.
            if (message != null && message.StartsWith("permission check failed", StringComparison.Ordinal)) return;
            Add(EntryKind.Error, Trim(string.IsNullOrEmpty(message) ? name + " failed." : message, 300));
        };
        link.OnContext = (used, size) =>
        {
            Active.ContextUsed = used;
            Active.ContextSize = size;
            Changed();
        };
        link.OnPermission = OnAgyPermission;
        link.OnTurnEnd = OnAgyTurnEnd;
        link.OnFatal = message =>
        {
            Add(EntryKind.Error, message);
            Busy = false;
            Status = "Offline";
            _agyFailed = true;
        };

        try
        {
            // --process-per-session: agy needs it for HTTP MCP servers given by the client (the suit server).
            var args = new List<string> { "--process-per-session", "--add-dir", StationpediaDump.Dir };
            link.Start(exe, WorkDir, args, Active.AgyId, servers, prompt, AgyModelId(Active.Model), Active.Effort);
        }
        catch (Exception e)
        {
            link.Dispose();
            Add(EntryKind.Error, "Could not start agy: " + e.Message);
            return false;
        }
        _agy = link;
        _agyModel = Active.Model;
        _processSessionId = Active.Id;
        _processEffort = Active.Effort;
        return true;
    }

    private void AgyUpdate()
    {
        _agy.Pump();
        if (_agy == null) return;
        if (_agyFailed) { StopProcess(); Store.SaveLog(Active); return; }
        if (_agy.Alive || _agy.HasOutput) return;

        var err = _agy.DrainStderr();
        if (Busy || !string.IsNullOrEmpty(err))
            Add(EntryKind.Error, "Suit AI link lost (Antigravity)." + (string.IsNullOrEmpty(err) ? "" : "\n" + Trim(err, 600)));
        StopProcess();
        Busy = false;
        Status = "Offline";
        Store.SaveLog(Active);
    }

    private void AgyInterrupt()
    {
        foreach (var e in Active.Log.Where(e => e.Approval != null && !e.Approval.Resolved).ToList())
        {
            e.Approval.Resolved = true;
            e.Text = $"{ToolLabel(e.Approval.ToolName)} — CANCELLED\n{e.Approval.Detail}";
            e.Version++;
        }
        Status = "Stopping";
        _agy.Cancel(); // answers open permission requests "cancelled", then session/cancel
        Changed();
    }

    private void OnAgyPermission(JToken id, JObject toolCall)
    {
        var (tool, input, isRead) = MapAgyTool(toolCall);
        // Allowed without asking, as in Claude Code's settings: reads, and MCP tools that don't change the game.
        // agy asks for every HTTP MCP tool (the suit server), read-only ones included.
        if (isRead || (tool.StartsWith("mcp__", StringComparison.Ordinal) && !WriteTools.Contains(tool)))
        {
            _agy.Answer(id, true);
            return;
        }

        if (tool == "Write" || tool == "Edit")
        {
            var paths = AgyPaths(toolCall).ToList();
            string why = null;
            if (paths.Count == 0) why = "Suit AI could not tell which file this changes.";
            else if (paths.Any(StationpediaDump.Contains)) why = "The Stationpedia folder is read-only. Save device information to the device notes instead.";
            if (why != null)
            {
                _agy.Answer(id, false);
                _agyDenied = true;
                Add(EntryKind.Error, $"Blocked: {ToolLabel(tool)} {Trim(Compact(input), 140)}\n{why}");
                return;
            }
            // A move touches two files: if either is in the mod's repository, ask by hand.
            var modPath = paths.FirstOrDefault(GitGuard.IsInModRepo);
            if (modPath != null) input["file_path"] = modPath;
        }
        Decide(id.ToString(Formatting.None), tool, input);
    }

    private void OnAgyTurnEnd(string stopReason, string error)
    {
        Busy = false;
        _streaming = null;
        if (error != null) Add(EntryKind.Error, Trim(error, 600));
        else if (stopReason == "cancelled") Add(EntryKind.System, Status == "Stopping" ? "Stopped." : "Antigravity stopped.");
        else if (stopReason == "refusal") Add(EntryKind.Error, "The model refused this request.");
        else if (stopReason == "max_tokens" || stopReason == "max_turn_requests") Add(EntryKind.Error, "Stopped: " + stopReason.Replace('_', ' ') + " reached.");
        else if (_agyDenied && !_agyTextAfterDeny) Add(EntryKind.System, "Antigravity ends its turn when an action is denied.");
        Status = "Standby";
        Active.LastUsed = DateTime.Now;
        Store.SaveLog(Active);
        Store.Save();
        RefreshAgyQuota();
        Changed();
    }

    /// <summary>
    /// An agy tool call in Claude Code terms, so GitGuard, the Stationpedia block, the mod-repo rule and the
    /// write-tool list work unchanged: MCP calls become mcp__server__tool, commands become Bash, file changes Write/Edit.
    /// </summary>
    private static (string tool, JObject input, bool isRead) MapAgyTool(JObject tc)
    {
        var name = (string)tc?["name"] ?? (string)tc?["title"] ?? "tool";
        var kind = (string)tc?["kind"] ?? "";
        var raw = AgyLink.RawInput(tc);

        if (name == "call_mcp_tool")
        {
            var server = (string)raw["ServerName"] ?? "";
            var tool = (string)raw["ToolName"] ?? "";
            var args = raw["Arguments"] as JObject ?? new JObject();
            return ($"mcp__{server}__{tool}", args, false);
        }
        var cmd = (string)(raw["CommandLine"] ?? raw["Command"] ?? raw["command"]);
        if (kind == "execute" && cmd != null) return ("Bash", new JObject { ["command"] = cmd }, false);
        if (kind == "edit" || kind == "delete" || kind == "move")
        {
            var input = (JObject)raw.DeepClone();
            input["file_path"] = AgyPaths(tc).FirstOrDefault();
            return (name == "write_file" ? "Write" : "Edit", input, false);
        }
        if (kind == "read" || kind == "search" || kind == "think" || kind == "fetch") return (name, raw, true);
        return (name, raw, false);
    }

    /// <summary>Every file path an agy tool call names: its locations, then path-like arguments.</summary>
    private static IEnumerable<string> AgyPaths(JObject tc)
    {
        var found = new List<string>();
        foreach (var loc in tc?["locations"] as JArray ?? new JArray()) Collect((string)loc["path"]);
        var raw = AgyLink.RawInput(tc);
        foreach (var key in new[] { "Path", "TargetFile", "AbsolutePath", "FilePath", "SourcePath", "DestinationPath", "path", "file_path" })
            Collect((string)raw[key]);
        return found.Distinct(StringComparer.OrdinalIgnoreCase);

        void Collect(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            // agy sometimes writes Windows paths as /C:/Users/...
            if (p.Length > 3 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == ':') p = p.Substring(1);
            try { found.Add(Path.GetFullPath(p)); }
            catch { found.Add(p); }
        }
    }

    /// <summary>Claude Code's mcpServers map in ACP's form: a list with name, and env/headers as name/value pairs.</summary>
    private static JArray ToAcpServers(JObject servers)
    {
        var list = new JArray();
        foreach (var prop in servers.Properties())
        {
            if (!(prop.Value is JObject c)) continue;
            if ((string)c["type"] == "http")
            {
                list.Add(new JObject
                {
                    ["type"] = "http",
                    ["name"] = prop.Name,
                    ["url"] = c["url"],
                    ["headers"] = Pairs(c["headers"] as JObject),
                });
            }
            else
            {
                list.Add(new JObject
                {
                    ["name"] = prop.Name,
                    ["command"] = c["command"],
                    ["args"] = c["args"] as JArray ?? new JArray(),
                    ["env"] = Pairs(c["env"] as JObject),
                });
            }
        }
        return list;

        static JArray Pairs(JObject o) =>
            new JArray((o?.Properties() ?? Enumerable.Empty<JProperty>())
                .Select(p => new JObject { ["name"] = p.Name, ["value"] = (string)p.Value }));
    }

    private static void RememberAgyModels(List<ModelOption> offered)
    {
        if (offered == null || offered.Count == 0) return;
        var list = offered.Select(m => new ModelOption(AgyPrefix + m.Alias, m.Label)).ToList();
        var current = AgyModels;
        if (list.Count == current.Count && list.Zip(current, (a, b) => a.Alias == b.Alias && a.Label == b.Label).All(x => x)) return;
        _agyModels = list;
        try
        {
            if (AgyModelsPath != null) File.WriteAllText(AgyModelsPath, JsonConvert.SerializeObject(list, Formatting.Indented));
        }
        catch (Exception e) { Log.Warn("Could not save agy-models.json: " + e.Message); }
    }

    // ---------- Antigravity quota (agy usage) ----------

    private static volatile JArray _agyQuotaGroups; // the "groups" from `agy usage --json`
    private static int _agyQuotaRunning;
    private static DateTime _agyQuotaAt;

    /// <summary>Reads `agy usage --json` on a background thread, at most every 30 s.</summary>
    private static void RefreshAgyQuota()
    {
        if ((DateTime.UtcNow - _agyQuotaAt).TotalSeconds < 30) return;
        var exe = SuitAiConfig.ResolveAgyPath();
        if (exe == null || System.Threading.Interlocked.Exchange(ref _agyQuotaRunning, 1) == 1) return;
        _agyQuotaAt = DateTime.UtcNow;
        new System.Threading.Thread(() =>
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, "usage --json")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = new System.Text.UTF8Encoding(false),
                };
                using var p = System.Diagnostics.Process.Start(psi);
                p.ErrorDataReceived += (_, __) => { };
                p.BeginErrorReadLine();
                var output = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return; }
                if (JObject.Parse(output)["command"]?["data"]?["groups"] is JArray groups) _agyQuotaGroups = groups;
            }
            catch (Exception e) { Log.Warn("agy usage failed: " + e.Message); }
            finally { System.Threading.Interlocked.Exchange(ref _agyQuotaRunning, 0); }
        }) { IsBackground = true, Name = "SuitAI agy usage" }.Start();
    }

    /// <summary>
    /// The quota window ("5h" or "weekly") of the group the session's model belongs to.
    /// agy groups models (Gemini; Claude and GPT), and each group has its own limits.
    /// </summary>
    private UsageWindow AgyWindow(string window)
    {
        var groups = _agyQuotaGroups;
        if (groups == null || Active == null) return null;
        var w = AgyLink.QuotaWindow(groups, LabelFor(Active.Model), AgyModelId(Active.Model), window);
        return w == null ? null : new UsageWindow { Utilization = w.Value.used, ResetsAt = w.Value.resetsAt };
    }
}
