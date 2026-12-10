using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>
/// File limits for the local player's own Claude. Read, Glob, Grep and git reads inside the read folders
/// run without asking; anywhere else they go to the Approve/Deny prompt, which Auto does not skip.
/// The host can turn that off with LimitReads in the mod settings.
/// Known secret locations (SSH and cloud keys, Claude's login, browser profiles, Steam login files) are
/// refused for every file tool and git read, for every player, even with approval.
/// </summary>
internal static class ReadGuard
{
    public enum Verdict { Allow, Ask, Deny }

    /// <summary>LimitReads in the mod settings (on by default). Off = Ask becomes Allow; refusals stay.</summary>
    public static bool Limit => SuitAiConfig.LimitReads?.Value != false;

    private static Verdict Limited(Verdict v) => v == Verdict.Ask && !Limit ? Verdict.Allow : v;

    // ---------- read folders ----------

    /// <summary>
    /// Folders read without asking: the work folder, its Claude Code project folder (transcripts and saved
    /// tool output), the Stationpedia, the device notes folder and the player's own list.
    /// </summary>
    public static List<string> AllowedFolders(string workDir)
    {
        var list = new List<string>();
        void Add(string dir)
        {
            var full = Full(dir, null);
            if (full != null && !list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
        }
        Add(workDir);
        Add(SessionStore.TranscriptDir(workDir));
        Add(StationpediaDump.Dir);
        Add(SuitAiConfig.SharedNotesDir?.Value);
        foreach (var dir in ExtraFolders()) Add(dir);
        return list;
    }

    /// <summary>The player's own read folders (ReadFolders in the config), as written there.</summary>
    public static List<string> ExtraFolders() =>
        (SuitAiConfig.ReadFolders?.Value ?? "")
            .Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().Trim('"').Trim())
            .Where(s => s.Length > 0)
            .ToList();

    /// <summary>Adds a folder to ReadFolders. Returns why it can't, or null.</summary>
    public static string AddFolder(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "Type a folder path first.";
        dir = dir.Trim().Trim('"').Trim();
        if (HasShortName(dir)) return "Use the full long path, not a short (8.3) name.";
        var full = Full(dir, null);
        if (full == null) return "Use a full local path such as D:\\Notes.";
        if (Secret(full) != null) return "That folder holds keys or logins and can't be added.";
        if (SecretInside(full) is string inside) return $"That folder holds {inside} (keys, logins or browser data). Add a folder inside it instead.";
        var list = ExtraFolders();
        if (!list.Any(d => string.Equals(Full(d, null), full, StringComparison.OrdinalIgnoreCase))) list.Add(full);
        SuitAiConfig.ReadFolders.Value = string.Join("; ", list);
        return null;
    }

    public static void RemoveFolder(string dir)
    {
        var full = Full(dir, null) ?? dir;
        var list = ExtraFolders().Where(d => !string.Equals(Full(d, null) ?? d, full, StringComparison.OrdinalIgnoreCase));
        SuitAiConfig.ReadFolders.Value = string.Join("; ", list);
    }

    // ---------- checks ----------

    /// <summary>Read, Glob or Grep by the local player's Claude.</summary>
    /// <param name="folder">When asking: the folder APPROVE + ADD FOLDER would add, or null.</param>
    public static Verdict CheckTool(string tool, JObject input, string workDir, out string reason, out string folder) =>
        Limited(CheckToolCore(tool, input, workDir, out reason, out folder));

    private static Verdict CheckToolCore(string tool, JObject input, string workDir, out string reason, out string folder)
    {
        reason = null;
        folder = null;
        switch (tool)
        {
            case "Read":
                return CheckPath((string)input["file_path"], workDir, false, out reason, out folder);
            case "Glob":
            {
                var pattern = ((string)input["pattern"] ?? "").Replace('\\', '/');
                var path = (string)input["path"];
                var root = string.IsNullOrEmpty(path) ? workDir : path;
                var fixedPart = FixedPart(pattern, out var tail);
                if (tail.Split('/').Contains("..")) return Ask(out reason, "Glob pattern with .. after a wildcard.");
                if (IsRooted(fixedPart)) root = fixedPart;
                else if (fixedPart.Length > 0) root = Combine(root, fixedPart);
                return CheckPath(root, workDir, false, out reason, out folder);
            }
            case "Grep":
            {
                var glob = ((string)input["glob"] ?? "").Replace('\\', '/');
                if (glob.Split('/').Contains("..")) return Ask(out reason, "Grep glob with .. in it.");
                var path = (string)input["path"];
                return CheckPath(string.IsNullOrEmpty(path) ? workDir : path, workDir, true, out reason, out folder);
            }
        }
        return Verdict.Allow;
    }

    /// <summary>Secret locations for any file tool and any player: why it is refused, or null.</summary>
    public static string CheckSecret(string tool, JObject input, string workDir)
    {
        string path;
        bool search = false;
        switch (tool)
        {
            case "Read": case "Edit": case "Write": path = (string)input["file_path"]; break;
            case "Glob": path = (string)input["path"]; break;
            case "Grep": path = (string)input["path"]; search = true; break;
            default: return null;
        }
        if (string.IsNullOrEmpty(path)) return null;
        var full = Full(path, workDir);
        if (full == null) return null; // the other checks refuse or ask about paths they can't place
        if (Secret(full) != null) return Protected(full);
        if (search && SecretInside(full) is string inside) return Narrower(full, inside);
        return null;
    }

    /// <summary>Git reads by the local player's Claude: the folders they run in and every path they name.</summary>
    public static Verdict CheckGit(List<GitGuard.GitRead> reads, string workDir, out string reason, out string folder) =>
        Limited(CheckGitCore(reads, workDir, out reason, out folder));

    private static Verdict CheckGitCore(List<GitGuard.GitRead> reads, string workDir, out string reason, out string folder)
    {
        reason = null;
        folder = null;
        var verdict = Verdict.Allow;
        string askWhy = null, askFolder = null;
        void Note(string why, string f)
        {
            verdict = Verdict.Ask;
            askWhy ??= why;
            askFolder ??= f;
        }

        foreach (var r in reads)
        {
            if (r.DirUnknown) { Note("git folder given as a relative path.", null); continue; }
            if (r.Dir != null)
            {
                var v = CheckPath(r.Dir, workDir, true, out var why, out _);
                if (v == Verdict.Deny) { reason = why; folder = null; return v; }
                if (v == Verdict.Ask) Note(why, Full(r.Dir, null));
            }
            // With no cd or -C, Claude Code's shell is in the work folder or the Stationpedia: it moves back
            // there after a command that leaves them, so a plain relative path stays inside the read folders.
            var baseDir = r.Dir;
            bool afterDashes = false;
            foreach (var arg in r.Args)
            {
                if (arg == "--") { afterDashes = true; continue; }
                foreach (var p in PathParts(arg, afterDashes))
                {
                    if (p == "/dev/null" || p.Equals("NUL", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Full(p, baseDir ?? workDir) is string named && Secret(named) != null)
                    {
                        reason = Protected(named);
                        folder = null;
                        return Verdict.Deny;
                    }
                    bool rooted = IsRooted(p);
                    bool parent = p.Replace('\\', '/').Split('/').Contains("..");
                    if (!rooted && !parent) continue;
                    if (!rooted && baseDir == null) { Note("git path with .. from an unknown folder.", null); continue; }
                    var v = CheckPath(p, baseDir ?? workDir, false, out var why, out var f);
                    if (v == Verdict.Deny) { reason = why; folder = null; return v; }
                    if (v == Verdict.Ask) Note(why, f);
                }
            }
        }
        reason = askWhy;
        folder = askFolder;
        return verdict;
    }

    // Options whose value is a file git reads. Their value is checked after '=' too.
    private static readonly string[] PathOptions =
        { "--contents", "--orderfile", "--ignore-revs-file", "--exclude-from", "--pathspec-from-file" };

    // The parts of one git word that could name a file: the word itself (not an option), the value of a
    // path option (--contents=x, -Ox).
    private static IEnumerable<string> PathParts(string arg, bool afterDashes)
    {
        if (afterDashes || !arg.StartsWith("-")) { yield return arg; yield break; }
        int eq = arg.IndexOf('=');
        if (eq > 0 && PathOptions.Contains(arg.Substring(0, eq))) yield return arg.Substring(eq + 1);
        else if (arg.StartsWith("-O") && arg.Length > 2) yield return arg.Substring(2);
    }

    private static Verdict CheckPath(string path, string workDir, bool search, out string reason, out string folder)
    {
        reason = null;
        folder = null;
        if (string.IsNullOrWhiteSpace(path)) return Deny(out reason, "No path given.");
        if (HasShortName(path)) return Deny(out reason, "Use the full long path, not a short (8.3) name.");
        var full = Full(path, workDir);
        if (full == null)
            return Deny(out reason, "Use a full local path such as C:\\folder\\file. Network, device and drive-relative paths are not allowed.");
        if (Secret(full) != null) return Deny(out reason, Protected(full));
        if (search && SecretInside(full) is string inside) return Deny(out reason, Narrower(full, inside));

        foreach (var root in AllowedFolders(workDir))
            if (IsUnder(full, root) && !CrossesLink(root, full)) return Verdict.Allow;

        folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        if (folder != null && SecretInside(folder) != null) folder = null; // never offer to add home or a drive
        reason = full + " is outside your read folders.";
        return Verdict.Ask;
    }

    private static string Protected(string full) =>
        $"{full} is a protected location (keys, logins or browser data). Suit AI never reads or writes it.";

    private static string Narrower(string full, string inside) =>
        $"Search a narrower folder: {full} holds {inside}, a protected location.";

    // ---------- secret locations ----------

    private static List<string> _secretPaths;

    // File names refused anywhere: SSH keys, credential files, Steam login files.
    private static readonly HashSet<string> SecretNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "id_ecdsa_sk", "id_ed25519_sk",
        ".git-credentials", ".netrc", "_netrc", ".pgpass", ".npmrc", ".pypirc", ".vault-token",
        "loginusers.vdf", "config.vdf",
    };

    // Key, certificate and password store files.
    private static readonly HashSet<string> SecretExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".pem", ".key", ".pfx", ".p12", ".ppk", ".kdbx", ".jks", ".keystore" };

    /// <summary>Folders and files refused with everything inside them, as full paths.</summary>
    public static List<string> SecretPaths()
    {
        if (_secretPaths != null) return _secretPaths;
        var list = new List<string>();
        void Add(string baseDir, params string[] rels)
        {
            if (string.IsNullOrWhiteSpace(baseDir)) return;
            foreach (var rel in rels)
            {
                var full = Full(Path.Combine(baseDir, rel), null);
                if (full != null && !list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(home, ".ssh", ".aws", ".azure", ".gnupg", ".kube", ".docker", ".config\\gcloud", ".config\\gh",
            ".terraform.d", ".claude.json", ".claude\\.credentials.json", ".codex", ".gemini");
        var claudeDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        Add(claudeDir, ".credentials.json", ".claude.json");

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Add(roaming, "Microsoft\\Credentials", "Microsoft\\Protect", "Microsoft\\Crypto", "Microsoft\\SystemCertificates",
            "Microsoft\\Windows\\PowerShell\\PSReadLine", "Mozilla\\Firefox", "Opera Software", "discord", "discordcanary",
            "discordptb", "Telegram Desktop", "GitHub CLI", "gcloud");

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Add(local, "Google\\Chrome\\User Data", "Google\\Chrome Beta\\User Data", "Microsoft\\Edge\\User Data",
            "BraveSoftware", "Vivaldi\\User Data", "Chromium\\User Data", "Microsoft\\Credentials", "Microsoft\\Vault");

        Add(SteamRoot(), "config");
        _secretPaths = list;
        return list;
    }

    /// <summary>The protected location this path is in, or null.</summary>
    public static string Secret(string full)
    {
        foreach (var s in SecretPaths())
            if (IsUnder(full, s)) return s;
        var name = Path.GetFileName(full);
        if (SecretNames.Contains(name) || SecretExtensions.Contains(Path.GetExtension(name))
            || Regex.IsMatch(name, @"^ssfn\d*$", RegexOptions.IgnoreCase))
            return full;
        return null;
    }

    /// <summary>A protected folder inside this one (for searches), or null.</summary>
    public static string SecretInside(string dir) =>
        SecretPaths().FirstOrDefault(s => IsUnder(s, dir));

    // Steam's own folder (config holds the login tokens), from the registry, else the default install.
    private static string SteamRoot()
    {
        try
        {
            var reg = Type.GetType("Microsoft.Win32.Registry, mscorlib") ?? Type.GetType("Microsoft.Win32.Registry, Microsoft.Win32.Registry");
            var get = reg?.GetMethod("GetValue", new[] { typeof(string), typeof(string), typeof(object) });
            if (get?.Invoke(null, new object[] { @"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null }) is string path
                && !string.IsNullOrWhiteSpace(path))
                return path;
        }
        catch { }
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return string.IsNullOrEmpty(x86) ? null : Path.Combine(x86, "Steam");
    }

    // ---------- paths ----------

    /// <summary>
    /// Full, normalised Windows path, or null when it can't be placed safely: network and device paths
    /// (\\x, //x), drive-relative paths (C:x), a path with no drive (\x), alternate data streams (a:b),
    /// or a relative path with no base folder. Accepts C:\x, C:/x and Git Bash /c/x.
    /// </summary>
    public static string Full(string path, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = path.Trim();
        var m = Regex.Match(path, @"^/([A-Za-z])(/.*)?$");
        if (m.Success) path = m.Groups[1].Value + ":" + (m.Groups[2].Success ? m.Groups[2].Value : "/");
        if (path.StartsWith("\\") || path.StartsWith("/")) return null;
        if (Regex.IsMatch(path, @"^[A-Za-z]:(?![\\/])")) return null;
        if (!Regex.IsMatch(path, @"^[A-Za-z]:[\\/]"))
        {
            if (baseDir == null) return null;
            var b = Full(baseDir, null);
            if (b == null) return null;
            path = b + "\\" + path;
        }
        if (path.IndexOf(':', 2) >= 0) return null;
        try
        {
            var full = Path.GetFullPath(path.Replace('/', '\\'));
            // Windows drops trailing dots and spaces from each name: .ssh. is .ssh.
            var parts = full.Split('\\').Select((p, i) => i == 0 ? p : p.TrimEnd('.', ' ')).ToList();
            while (parts.Count > 1 && parts[parts.Count - 1].Length == 0) parts.RemoveAt(parts.Count - 1);
            if (parts.Skip(1).Any(p => p.Length == 0)) return null;
            return parts.Count == 1 ? parts[0] + "\\" : string.Join("\\", parts);
        }
        catch { return null; }
    }

    private static bool IsUnder(string full, string root)
    {
        var r = root.TrimEnd('\\');
        return full.Equals(r, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // A junction or symlink inside a read folder could point anywhere, so a path through one asks.
    private static bool CrossesLink(string root, string full)
    {
        try
        {
            var dir = full;
            while (dir != null && dir.Length > root.TrimEnd('\\').Length)
            {
                if ((File.Exists(dir) || Directory.Exists(dir)) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return true;
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { return true; }
        return false;
    }

    // 8.3 short names (PROGRA~1) would get past the name checks.
    private static bool HasShortName(string path) => Regex.IsMatch(path, @"~\d");

    private static bool IsRooted(string p) =>
        p.StartsWith("/") || p.StartsWith("\\") || (p.Length > 1 && p[1] == ':');

    private static string Combine(string baseDir, string rel) => baseDir.TrimEnd('\\', '/') + "\\" + rel;

    // The part of a glob pattern before the first wildcard, e.g. C:/a/b/**/*.md -> C:/a/b (tail **/*.md).
    private static string FixedPart(string pattern, out string tail)
    {
        var parts = pattern.Split('/');
        int n = 0;
        while (n < parts.Length && parts[n].IndexOfAny(new[] { '*', '?', '[', '{' }) < 0) n++;
        if (n == parts.Length) n = Math.Max(0, parts.Length - 1); // no wildcard: the last part is the name
        tail = string.Join("/", parts.Skip(n));
        var head = string.Join("/", parts.Take(n));
        if (head.Length == 0 && pattern.StartsWith("/")) head = "/";
        if (head.Length == 2 && head[1] == ':') head += "/";
        return head;
    }

    private static Verdict Deny(out string reason, string why)
    {
        reason = why;
        return Verdict.Deny;
    }

    private static Verdict Ask(out string reason, string why)
    {
        reason = why;
        return Verdict.Ask;
    }
}
