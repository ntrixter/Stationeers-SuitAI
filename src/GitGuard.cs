using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SuitAI;

/// <summary>
/// Decides what the Bash tool may run. Only git is allowed: read commands run without a prompt
/// (for the local player only inside the read folders, see <see cref="ReadGuard"/>),
/// add/commit/push go through Approve/Deny (or Auto), everything else is refused.
/// The command that runs is rebuilt from the checked words (see <see cref="Check(string, out string, out List{string}, out string)"/>),
/// so bash cannot expand it into something that was not checked.
/// </summary>
internal static class GitGuard
{
    public enum Verdict { Deny, Read, Write }

    /// <summary>One read command: the folder it runs in and its words after the subcommand.</summary>
    public sealed class GitRead
    {
        /// <summary>Full path from cd or -C, or null when none was given or it could not be resolved.</summary>
        public string Dir;
        /// <summary>True when cd or -C named a folder that could not be resolved (relative to an unknown folder).</summary>
        public bool DirUnknown;
        public List<string> Args;
    }

    private static readonly HashSet<string> ReadCommands = new HashSet<string>(StringComparer.Ordinal)
        { "status", "diff", "log", "show", "rev-parse", "ls-files", "blame" };

    private static readonly HashSet<string> WriteCommands = new HashSet<string>(StringComparer.Ordinal)
        { "add", "commit" };

    // Options that write files, run external programs or skip hooks.
    private static readonly string[] BannedOptions =
        { "--output", "--ext-diff", "--textconv", "--no-verify", "--exec", "--upload-pack", "--receive-pack", "--amend" };

    // Put before every read command, so a repository's own config cannot make a read run a program:
    // no index write (so no post-index-change hook), no fsmonitor, no lazy fetch, default signature programs.
    private static readonly string[] ReadPrefix =
    {
        "--no-pager", "--no-optional-locks",
        "-c", "core.fsmonitor=false",
        "-c", "protocol.allow=never",
        "-c", "gpg.program=gpg",
        "-c", "gpg.ssh.program=ssh-keygen",
        "-c", "gpg.x509.program=gpgsm",
    };

    // Put after the subcommand: no external diff program, no textconv filter.
    private static readonly Dictionary<string, string[]> ReadSuffix = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["diff"] = new[] { "--no-ext-diff", "--no-textconv" },
        ["log"] = new[] { "--no-ext-diff", "--no-textconv" },
        ["show"] = new[] { "--no-ext-diff", "--no-textconv" },
        ["blame"] = new[] { "--no-textconv" },
    };

    public static Verdict Check(string command, out string reason) => Check(command, out reason, out _, out _);

    public static Verdict Check(string command, out string reason, out List<string> writeDirs) =>
        Check(command, out reason, out writeDirs, out _);

    /// <param name="writeDirs">For each add/commit/push, the full path of the folder it runs in.</param>
    /// <param name="safeCommand">
    /// The command to run in place of the original: the same words, each in single quotes so bash expands
    /// nothing, with <see cref="ReadPrefix"/> and <see cref="ReadSuffix"/> added to read commands. Null when denied.
    /// </param>
    public static Verdict Check(string command, out string reason, out List<string> writeDirs, out string safeCommand) =>
        Check(command, out reason, out writeDirs, out safeCommand, out _);

    /// <param name="reads">Each read command, for <see cref="ReadGuard.CheckGit"/>.</param>
    public static Verdict Check(string command, out string reason, out List<string> writeDirs, out string safeCommand, out List<GitRead> reads)
    {
        reads = new List<GitRead>();
        reason = null;
        safeCommand = null;
        writeDirs = new List<string>();
        if (string.IsNullOrWhiteSpace(command)) return Deny(out reason, "Empty command.");

        if (!Split(command, out var segments, out reason)) return Verdict.Deny;

        var verdict = Verdict.Read;
        bool sawGit = false;
        string cwd = null; // unknown: the Bash tool keeps its folder between calls
        bool cwdGiven = false;
        var rebuilt = new List<List<string>>();
        foreach (var args in segments)
        {
            if (args.Count == 0) return Deny(out reason, "Empty command segment.");
            if (args[0] == "cd")
            {
                if (args.Count != 2) return Deny(out reason, "cd takes one path.");
                if (IsNetworkPath(args[1])) return Deny(out reason, "Network paths are not allowed.");
                cwd = Resolve(cwd, args[1]);
                cwdGiven = true;
                rebuilt.Add(args);
                continue;
            }
            if (args[0] != "git") return Deny(out reason, "Only git commands are allowed.");
            sawGit = true;

            string dir = cwd;
            bool dirGiven = cwdGiven;
            var globals = new List<string>(); // the -C options, in order
            int i = 1;
            while (i < args.Count && args[i].StartsWith("-"))
            {
                if (args[i] == "-C" && i + 1 < args.Count)
                {
                    if (IsNetworkPath(args[i + 1])) return Deny(out reason, "Network paths are not allowed.");
                    dir = Resolve(dir, args[i + 1]);
                    dirGiven = true;
                    globals.Add("-C");
                    globals.Add(args[i + 1]);
                    i += 2;
                    continue;
                }
                if (args[i] == "--no-pager") { i++; continue; }
                return Deny(out reason, $"git option {args[i]} is not allowed.");
            }
            if (i >= args.Count) return Deny(out reason, "Missing git subcommand.");

            var sub = args[i];
            var rest = args.Skip(i + 1).ToList();
            foreach (var a in rest)
                if (BannedOptions.Any(b => a == b || a.StartsWith(b + "=")))
                    return Deny(out reason, $"git option {a} is not allowed.");

            if (ReadCommands.Contains(sub))
            {
                foreach (var a in rest)
                    if (IsNetworkPath(a)) return Deny(out reason, "Network paths are not allowed.");
                var line = new List<string> { "git" };
                line.AddRange(ReadPrefix);
                line.AddRange(globals);
                line.Add(sub);
                if (ReadSuffix.TryGetValue(sub, out var suffix)) line.AddRange(suffix);
                line.AddRange(rest);
                rebuilt.Add(line);
                reads.Add(new GitRead { Dir = dir, DirUnknown = dir == null && dirGiven, Args = rest });
                continue;
            }
            rebuilt.Add(new List<string> { "git", "--no-pager" }.Concat(globals).Append(sub).Concat(rest).ToList());
            if (WriteCommands.Contains(sub) || sub == "push")
            {
                if (dir == null)
                    return Deny(out reason, "Name the repository with a full path: `git -C <full path> " + sub + " ...` or `cd <full path> && git " + sub + " ...`.");
                writeDirs.Add(dir);
            }
            if (WriteCommands.Contains(sub))
            {
                if (sub == "commit" && rest.Any(a => a.IndexOf("Claude-Session", StringComparison.OrdinalIgnoreCase) >= 0))
                    return Deny(out reason, "Commit messages must not carry a Claude-Session trailer.");
                verdict = Verdict.Write;
                continue;
            }
            if (sub == "push")
            {
                // Plain push only: `git push`, `git push origin` or `git push origin <branch>`.
                // No options, so no force, delete, mirror or other remotes.
                if (rest.Count > 2 || (rest.Count >= 1 && rest[0] != "origin") || (rest.Count == 2 && !IsBranchName(rest[1])))
                    return Deny(out reason, "Only `git push`, `git push origin` or `git push origin <branch>` is allowed. No force, delete or other options.");
                verdict = Verdict.Write;
                continue;
            }
            return Deny(out reason, $"git {sub} is not allowed. Allowed: {string.Join(", ", ReadCommands.Concat(WriteCommands))}, push.");
        }
        if (!sawGit) return Deny(out reason, "Only git commands are allowed.");
        safeCommand = string.Join(" && ", rebuilt.Select(words => string.Join(" ", words.Select(Quote))));
        return verdict;
    }

    // In single quotes bash expands nothing: no braces, globs, tilde, variables or aliases.
    private static string Quote(string word) => "'" + word.Replace("'", "'\\''") + "'";

    // \\server\share or //server/share, also after "=" or a short option (-O//server/x): opening one sends
    // the Windows login (NTLM) to that server.
    private static bool IsNetworkPath(string word)
    {
        if (string.IsNullOrEmpty(word)) return false;
        if (StartsNetwork(word)) return true;
        int eq = word.IndexOf('=');
        if (eq >= 0 && StartsNetwork(word.Substring(eq + 1))) return true;
        return word.Length > 2 && word[0] == '-' && word[1] != '-' && StartsNetwork(word.Substring(2));
    }

    private static bool StartsNetwork(string s) =>
        s.Length >= 2 && (s[0] == '\\' || s[0] == '/') && (s[1] == '\\' || s[1] == '/');

    /// <summary>
    /// Full path for a cd or -C argument, or null when it cannot be known (relative to an unknown folder).
    /// Accepts C:\x, C:/x and Git Bash /c/x.
    /// </summary>
    private static string Resolve(string baseDir, string path)
    {
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(path, @"^/([A-Za-z])(/.*)?$");
            if (m.Success) path = m.Groups[1].Value + ":" + (m.Groups[2].Success ? m.Groups[2].Value : "/");
            if (System.Text.RegularExpressions.Regex.IsMatch(path, @"^[A-Za-z]:[\\/]")) return System.IO.Path.GetFullPath(path);
            if (baseDir == null || path.StartsWith("/") || path.StartsWith("\\") || path.StartsWith("~")) return null;
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, path));
        }
        catch { return null; }
    }

    /// <summary>True when the path is inside the git repository that holds the Suit AI mod's own source.</summary>
    public static bool IsInModRepo(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var p = Resolve(null, path);
            if (p == null) return false;
            var dir = System.IO.Directory.Exists(p) ? new System.IO.DirectoryInfo(p) : new System.IO.FileInfo(p).Directory;
            while (dir != null && !dir.Exists) dir = dir.Parent;
            for (; dir != null; dir = dir.Parent)
            {
                var git = System.IO.Path.Combine(dir.FullName, ".git");
                if (System.IO.Directory.Exists(git) || System.IO.File.Exists(git))
                    return System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "SuitAI.csproj"));
            }
        }
        catch { }
        return false;
    }

    private static bool IsBranchName(string s) =>
        s.Length > 0 && s[0] != '-' && !s.Contains("..") && s.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == '/');

    private static Verdict Deny(out string reason, string why)
    {
        reason = why;
        return Verdict.Deny;
    }

    /// <summary>
    /// Shell-style split into '&&'-joined segments of words. Refuses anything that could run another
    /// program: ; | & < > outside quotes, and $ or ` outside single quotes. Also refuses, outside quotes,
    /// everything bash would expand or drop: { } (brace expansion), * ? [ ] (file names), ( ), ~ (home folder)
    /// and # (comment). The rebuilt command quotes every word anyway; this keeps Antigravity, which runs
    /// the original text, to the same words.
    /// </summary>
    private static bool Split(string cmd, out List<List<string>> segments, out string reason)
    {
        segments = new List<List<string>>();
        reason = null;
        var words = new List<string>();
        var word = new StringBuilder();
        bool inWord = false;
        char quote = '\0';

        for (int i = 0; i < cmd.Length; i++)
        {
            char c = cmd[i];
            if (quote == '\'')
            {
                if (c == '\'') quote = '\0'; else word.Append(c);
                continue;
            }
            if (c == '$' || c == '`') { reason = "Shell expansion ($ or `) is not allowed. Use -m with a quoted message."; return false; }
            if (quote == '"')
            {
                if (c == '"') quote = '\0';
                else if (c == '\\' && i + 1 < cmd.Length && (cmd[i + 1] == '"' || cmd[i + 1] == '\\')) word.Append(cmd[++i]);
                else word.Append(c);
                continue;
            }
            switch (c)
            {
                case '\'':
                case '"':
                    quote = c; inWord = true; break;
                case ' ':
                case '\t':
                    if (inWord) { words.Add(word.ToString()); word.Clear(); inWord = false; }
                    break;
                case '&':
                    if (i + 1 < cmd.Length && cmd[i + 1] == '&')
                    {
                        if (inWord) { words.Add(word.ToString()); word.Clear(); inWord = false; }
                        segments.Add(words);
                        words = new List<string>();
                        i++;
                        break;
                    }
                    reason = "Background (&) is not allowed."; return false;
                case ';': case '|': case '<': case '>': case '\n': case '\r':
                    reason = $"Shell operator '{(c == '\n' || c == '\r' ? "newline" : c.ToString())}' is not allowed."; return false;
                case '\\':
                    if (i + 1 < cmd.Length) word.Append(cmd[++i]);
                    inWord = true;
                    break;
                case '{': case '}': case '*': case '?': case '[': case ']': case '(': case ')':
                    reason = $"'{c}' outside quotes is not allowed. Put that word in single quotes."; return false;
                case '~' when !inWord || (word.Length > 0 && (word[word.Length - 1] == '=' || word[word.Length - 1] == ':')):
                    reason = "'~' outside quotes is not allowed. Use a full path."; return false;
                case '#' when !inWord:
                    reason = "'#' outside quotes is not allowed. Put that word in single quotes."; return false;
                default:
                    word.Append(c); inWord = true; break;
            }
        }
        if (quote != '\0') { reason = "Unclosed quote."; return false; }
        if (inWord) words.Add(word.ToString());
        segments.Add(words);
        return true;
    }
}
