using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>
/// Limits for a remote player's Claude on the host's PC. Their file tools reach only their own workspace
/// (read and write) and the Stationpedia dump (read). Writes are limited to a few text file types.
/// This backs up Claude Code's --restricted mode; every file tool call is checked here first.
/// </summary>
internal static class RemoteSandbox
{
    public const long MaxFileBytes = 1L * 1024 * 1024;        // one written file
    public const long MaxWorkspaceBytes = 100L * 1024 * 1024; // whole workspace

    public static readonly string[] Tools = { "Read", "Glob", "Grep", "Edit", "Write", "WebSearch", "WebFetch" };
    private static readonly HashSet<string> ReadTools = new HashSet<string> { "Read", "Glob", "Grep", "WebFetch" };

    public static bool IsReadTool(string tool) => ReadTools.Contains(tool);

    /// <summary>
    /// The host's device notes folder while Share notes is on, or null. A joining player's Claude uses it
    /// (read, and write .md) only when that player also has Use host's notes on.
    /// </summary>
    public static string SharedNotes
    {
        get
        {
            if (SuitAiConfig.ShareNotes?.Value != true) return null;
            var dir = SuitAiConfig.SharedNotesDir?.Value;
            if (string.IsNullOrWhiteSpace(dir)) return null;
            try
            {
                var full = Path.GetFullPath(dir.Trim());
                return Directory.Exists(full) ? full.TrimEnd('\\', '/') : null;
            }
            catch { return null; }
        }
    }

    public static HashSet<string> FileTypes()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (SuitAiConfig.RemoteFileTypes.Value ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var ext = part.Trim();
            if (!ext.StartsWith(".")) ext = "." + ext;
            if (ext.Length > 1) set.Add(ext);
        }
        return set;
    }

    /// <summary>Null when the call may go ahead; otherwise why it is blocked.</summary>
    /// <param name="shared">The shared notes folder for this player, or null when they don't use it.</param>
    public static string Check(string tool, JObject input, string workspace, string shared)
    {
        if (tool != null && (tool.StartsWith("mcp__stationeers__") || tool.StartsWith(SuitMcp.ToolPrefix))) return null; // game tools, not files
        if (tool == "WebSearch") return null;
        if (tool == "WebFetch") return CheckUrl((string)input["url"]);

        var roots = shared == null ? new[] { workspace, StationpediaDump.Dir } : new[] { workspace, StationpediaDump.Dir, shared };
        switch (tool)
        {
            case "Read":
                return InRoots((string)input["file_path"], workspace, roots) ? null : Outside(shared);
            case "Glob":
            {
                var pattern = (string)input["pattern"] ?? "";
                if (HasParentStep(pattern)) return "Paths with .. are not allowed.";
                if (IsRooted(pattern) && !InRoots(RootOfPattern(pattern), workspace, roots)) return Outside(shared);
                var path = (string)input["path"];
                return string.IsNullOrEmpty(path) || InRoots(path, workspace, roots) ? null : Outside(shared);
            }
            case "Grep":
            {
                if (HasParentStep((string)input["glob"])) return "Paths with .. are not allowed.";
                var path = (string)input["path"];
                return string.IsNullOrEmpty(path) || InRoots(path, workspace, roots) ? null : Outside(shared);
            }
            case "Edit":
            case "Write":
                return CheckWrite(tool, input, workspace, shared);
        }
        return $"{tool} is not available to joining players.";
    }

    private static string CheckWrite(string tool, JObject input, string workspace, string shared)
    {
        var path = (string)input["file_path"];
        string root;
        if (InRoots(path, workspace, new[] { workspace })) root = workspace;
        else if (shared != null && InRoots(path, workspace, new[] { shared })) root = shared;
        else return "Joining players can only save files in their own workspace" + (shared != null ? " or the shared device notes" : "") + ".";

        var full = Full(path, workspace);
        var rel = full.Substring(Path.GetFullPath(root).TrimEnd('\\', '/').Length).TrimStart('\\', '/');
        if (rel.Length == 0) return "Not a file.";
        // No hidden files or folders (e.g. .claude settings), no alternate data streams.
        if (rel.Split('\\', '/').Any(seg => seg.StartsWith("."))) return "Hidden files and folders are not allowed.";
        if (rel.Contains(":")) return "Not a valid file name.";

        var ext = Path.GetExtension(full);
        if (root == shared)
        {
            if (!string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)) return "Only .md files can be saved in the shared device notes.";
        }
        else
        {
            var types = FileTypes();
            if (string.IsNullOrEmpty(ext) || !types.Contains(ext))
                return $"Joining players can only save these file types: {string.Join(", ", types.OrderBy(t => t))}.";
        }

        long size = tool == "Write"
            ? System.Text.Encoding.UTF8.GetByteCount((string)input["content"] ?? "")
            : FileSize(full) + System.Text.Encoding.UTF8.GetByteCount((string)input["new_string"] ?? "");
        if (size > MaxFileBytes) return $"File too large (limit {MaxFileBytes / 1024} KB).";
        if (DirSize(root) - FileSize(full) + size > MaxWorkspaceBytes) return $"Workspace is full (limit {MaxWorkspaceBytes / (1024 * 1024)} MB).";
        return null;
    }

    // WebFetch runs on the host's PC, so keep joining players off the host's own network.
    private static string CheckUrl(string url)
    {
        if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return "Only http and https web addresses are allowed.";
        var host = uri.IdnHost.Trim('[', ']').ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local") || host.EndsWith(".lan") || !host.Contains("."))
            return "Local network addresses are not allowed.";
        if (System.Net.IPAddress.TryParse(host, out var ip) && IsPrivate(ip))
            return "Local network addresses are not allowed.";
        return null;
    }

    private static bool IsPrivate(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
            return b[0] == 10 || b[0] == 127 || b[0] == 0
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
    }

    private static string Outside(string shared) =>
        "Joining players can only use files in their own workspace" + (shared != null ? ", the Stationpedia and the shared device notes." : " and the Stationpedia.");

    private static bool InRoots(string path, string workspace, string[] roots)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.StartsWith(@"\\") || path.StartsWith("//")) return false; // UNC and device paths
        string full;
        try { full = Full(path, workspace); }
        catch { return false; }
        foreach (var root in roots)
        {
            var r = Path.GetFullPath(root).TrimEnd('\\', '/');
            if (!full.Equals(r, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase)) continue;
            return !CrossesLink(r, full);
        }
        return false;
    }

    private static string Full(string path, string workspace)
    {
        // Git Bash style /c/x is not expected here; treat it as relative and so inside the workspace check.
        var p = Path.IsPathRooted(path) ? path : Path.Combine(workspace, path);
        return Path.GetFullPath(p).TrimEnd('\\', '/');
    }

    // A junction or symlink inside a root could point anywhere; refuse paths through one.
    private static bool CrossesLink(string root, string full)
    {
        try
        {
            var dir = full;
            while (dir.Length > root.Length)
            {
                if ((File.Exists(dir) || Directory.Exists(dir)) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return true;
                dir = Path.GetDirectoryName(dir);
                if (dir == null) break;
            }
        }
        catch { return true; }
        return false;
    }

    private static bool HasParentStep(string s) =>
        !string.IsNullOrEmpty(s) && s.Replace('\\', '/').Split('/').Any(seg => seg == "..");

    private static bool IsRooted(string pattern) =>
        pattern.StartsWith("/") || pattern.StartsWith("\\") || (pattern.Length > 1 && pattern[1] == ':');

    // The fixed folder part of a glob pattern, e.g. C:/a/b/**/*.md -> C:/a/b
    private static string RootOfPattern(string pattern)
    {
        var parts = pattern.Replace('\\', '/').Split('/');
        var fixedParts = parts.TakeWhile(p => p.IndexOfAny(new[] { '*', '?', '[', '{' }) < 0).ToArray();
        var root = string.Join("/", fixedParts);
        return root.Length == 0 ? "/" : root;
    }

    private static long FileSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static long DirSize(string dir)
    {
        try { return Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
        catch { return long.MaxValue / 2; }
    }
}
