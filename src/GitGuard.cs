using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SuitAI;

/// <summary>
/// Decides what the Bash tool may run. Only git is allowed: read commands run without a prompt,
/// add/commit go through Approve/Deny (or Auto), everything else is refused.
/// </summary>
internal static class GitGuard
{
    public enum Verdict { Deny, Read, Write }

    private static readonly HashSet<string> ReadCommands = new HashSet<string>(StringComparer.Ordinal)
        { "status", "diff", "log", "show", "rev-parse", "ls-files", "blame" };

    private static readonly HashSet<string> WriteCommands = new HashSet<string>(StringComparer.Ordinal)
        { "add", "commit" };

    // Options that write files, run external programs or skip hooks.
    private static readonly string[] BannedOptions =
        { "--output", "--ext-diff", "--textconv", "--no-verify", "--exec", "--upload-pack", "--receive-pack", "--amend" };

    public static Verdict Check(string command, out string reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(command)) return Deny(out reason, "Empty command.");

        if (!Split(command, out var segments, out reason)) return Verdict.Deny;

        var verdict = Verdict.Read;
        bool sawGit = false;
        foreach (var args in segments)
        {
            if (args.Count == 0) return Deny(out reason, "Empty command segment.");
            if (args[0] == "cd")
            {
                if (args.Count != 2) return Deny(out reason, "cd takes one path.");
                continue;
            }
            if (args[0] != "git") return Deny(out reason, "Only git commands are allowed.");
            sawGit = true;

            int i = 1;
            while (i < args.Count && args[i].StartsWith("-"))
            {
                if (args[i] == "-C" && i + 1 < args.Count) { i += 2; continue; }
                if (args[i] == "--no-pager") { i++; continue; }
                return Deny(out reason, $"git option {args[i]} is not allowed.");
            }
            if (i >= args.Count) return Deny(out reason, "Missing git subcommand.");

            var sub = args[i];
            var rest = args.Skip(i + 1).ToList();
            foreach (var a in rest)
                if (BannedOptions.Any(b => a == b || a.StartsWith(b + "=")))
                    return Deny(out reason, $"git option {a} is not allowed.");

            if (ReadCommands.Contains(sub)) continue;
            if (WriteCommands.Contains(sub))
            {
                if (sub == "commit" && rest.Any(a => a.IndexOf("Claude-Session", StringComparison.OrdinalIgnoreCase) >= 0))
                    return Deny(out reason, "Commit messages must not carry a Claude-Session trailer.");
                verdict = Verdict.Write;
                continue;
            }
            return Deny(out reason, $"git {sub} is not allowed. Allowed: {string.Join(", ", ReadCommands.Concat(WriteCommands))}.");
        }
        if (!sawGit) return Deny(out reason, "Only git commands are allowed.");
        return verdict;
    }

    private static Verdict Deny(out string reason, string why)
    {
        reason = why;
        return Verdict.Deny;
    }

    /// <summary>
    /// Shell-style split into '&&'-joined segments of words. Refuses anything that could run another
    /// program: ; | & < > outside quotes, and $ or ` outside single quotes.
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
