using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace SuitAI;

public enum EntryKind { User, Assistant, Tool, Error, System, Approval }

public sealed class ChatEntry
{
    public EntryKind Kind;
    public string Text;
    /// <summary>Tool steps that touch an IC: the chip holder's reference ID (housing, device, suit), or 0.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public long IcRef;
    /// <summary>Suit tool steps: the player argument ('me', a name or a reference ID), resolved where the panel shows it.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public string IcPlayer;

    [JsonIgnore] public PendingApproval Approval;
    [JsonIgnore] public int Version;
    [JsonIgnore] public string RenderCache;
    [JsonIgnore] public int RenderVersion = -1;

    public void Append(string s) { Text += s; Version++; }
}

public sealed class PendingApproval
{
    public string RequestId;
    public string ToolName;
    public Newtonsoft.Json.Linq.JObject Input;
    public string Detail;
    public bool Resolved;
    /// <summary>A read outside the read folders: no Auto, and APPROVE + ADD FOLDER instead of APPROVE + SET AUTO.</summary>
    public bool ReadOutside;
    /// <summary>The folder APPROVE + ADD FOLDER adds to ReadFolders, or null.</summary>
    public string Folder;
}

public sealed class SessionInfo
{
    public string Id;
    public string Name;
    public string Model;
    /// <summary>Thinking effort passed as --effort; null = Claude Code's default.</summary>
    public string Effort;
    /// <summary>Antigravity's own id for this conversation (agy assigns it); null for Claude Code sessions.</summary>
    public string AgyId;
    /// <summary>Context window: tokens in use after the last reply, and the window size. 0 = not known yet.</summary>
    public long ContextUsed;
    public long ContextSize;
    public DateTime Created;
    public DateTime LastUsed;
    public bool Named;
    /// <summary>Temp session: a message after a long break starts a fresh one, and this one is deleted later.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Temp;
    /// <summary>When a kept session was made temp, so an old one still gets the full time before it is deleted.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public DateTime TempSince;
    /// <summary>IC tabs the player closed in this session's IC view.</summary>
    public List<long> ClosedIcs;

    [JsonIgnore] public List<ChatEntry> Log;
}

public sealed class UsageWindow
{
    public float Utilization;
    public long ResetsAt;
}

public sealed class StoreIndex
{
    public List<SessionInfo> Sessions = new List<SessionInfo>();
    public string ActiveId;
    public UsageWindow FiveHour;
    public UsageWindow SevenDay;
}

public sealed class SessionStore
{
    private readonly string _dir;
    private readonly string _indexPath;
    public StoreIndex Index { get; private set; } = new StoreIndex();

    public SessionStore(string dataDir)
    {
        _dir = Path.Combine(dataDir, "sessions");
        Directory.CreateDirectory(_dir);
        _indexPath = Path.Combine(dataDir, "sessions.json");
        try
        {
            if (File.Exists(_indexPath))
                Index = JsonConvert.DeserializeObject<StoreIndex>(File.ReadAllText(_indexPath)) ?? new StoreIndex();
        }
        catch (Exception e) { Log.Error("Could not read sessions.json", e); }
    }

    public IEnumerable<SessionInfo> Ordered => Index.Sessions.OrderByDescending(s => s.LastUsed);

    public SessionInfo Find(string id) => Index.Sessions.FirstOrDefault(s => s.Id == id);

    public SessionInfo Create(string model, string effort = null, bool temp = false)
    {
        var s = new SessionInfo
        {
            Id = Guid.NewGuid().ToString(),
            Name = "New session",
            Model = model,
            Effort = effort,
            Temp = temp,
            Created = DateTime.Now,
            LastUsed = DateTime.Now,
            Log = new List<ChatEntry>()
        };
        Index.Sessions.Add(s);
        Save();
        return s;
    }

    public void LoadLog(SessionInfo s)
    {
        if (s.Log != null) return;
        var path = LogPath(s.Id);
        try
        {
            s.Log = File.Exists(path)
                ? JsonConvert.DeserializeObject<List<ChatEntry>>(File.ReadAllText(path)) ?? new List<ChatEntry>()
                : new List<ChatEntry>();
        }
        catch (Exception e)
        {
            Log.Error("Could not read session log " + s.Id, e);
            s.Log = new List<ChatEntry>();
        }
    }

    public void SaveLog(SessionInfo s)
    {
        if (s?.Log == null) return;
        try
        {
            var persisted = s.Log.Where(e => e.Kind != EntryKind.Approval || e.Approval == null || e.Approval.Resolved).ToList();
            File.WriteAllText(LogPath(s.Id), JsonConvert.SerializeObject(persisted));
        }
        catch (Exception e) { Log.Error("Could not save session log", e); }
    }

    public void Save()
    {
        try { File.WriteAllText(_indexPath, JsonConvert.SerializeObject(Index, Formatting.Indented)); }
        catch (Exception e) { Log.Error("Could not save sessions.json", e); }
    }

    /// <summary>Removes the session from the list, its panel log, and Claude Code's transcript for it.</summary>
    public void Delete(SessionInfo s, string workingDirectory)
    {
        Index.Sessions.Remove(s);
        if (Index.ActiveId == s.Id) Index.ActiveId = null;
        Save();
        TryDelete(LogPath(s.Id));
        var projectDir = TranscriptDir(workingDirectory);
        TryDelete(Path.Combine(projectDir, s.Id + ".jsonl"));
        var sideDir = Path.Combine(projectDir, s.Id);
        try { if (Directory.Exists(sideDir)) Directory.Delete(sideDir, true); }
        catch (Exception e) { Log.Warn("Could not delete " + sideDir + ": " + e.Message); }
    }

    /// <summary>Deletes temp sessions not used for the given time. Never the open one.</summary>
    public void DeleteExpired(TimeSpan age, SessionInfo open, string workingDirectory)
    {
        var now = DateTime.Now;
        foreach (var s in Index.Sessions.Where(s => s.Temp && s != open && s.Id != Index.ActiveId
                     && now - s.LastUsed > age && now - s.TempSince > age).ToList())
        {
            Log.Info($"Deleted temp session {s.Id}, last used {s.LastUsed:yyyy-MM-dd HH:mm}.");
            Delete(s, workingDirectory);
        }
    }

    public static string TranscriptDir(string workingDirectory)
    {
        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(configDir))
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var encoded = Regex.Replace(Path.GetFullPath(workingDirectory).TrimEnd('\\', '/'), "[^A-Za-z0-9]", "-");
        return Path.Combine(configDir, "projects", encoded);
    }

    public static bool TranscriptExists(string workingDirectory, string id) =>
        File.Exists(Path.Combine(TranscriptDir(workingDirectory), id + ".jsonl"));

    private string LogPath(string id) => Path.Combine(_dir, id + ".json");

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) { Log.Warn("Could not delete " + path + ": " + e.Message); }
    }
}
