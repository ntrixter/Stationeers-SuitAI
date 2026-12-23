using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SuitAI;

/// <summary>
/// Removes the host's account email and home folder path from text that goes to other players.
/// </summary>
internal static class HostPrivacy
{
    private static readonly Regex AnyEmail = new Regex(@"[A-Za-z0-9._%+\-]+\s*(@|\(at\)|\[at\])\s*[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex UserFolder = new Regex(@"[A-Za-z]:[\\/]+Users[\\/]+[^\\/\s""']+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex AccountField = new Regex(@"""emailAddress""\s*:\s*""([^""\\]{3,254})""", RegexOptions.CultureInvariant);

    private static string _email;
    private static DateTime _readAt = DateTime.MinValue, _fileTime;

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Compared with, never logged. Looked at again every 10 minutes, and read again only when the file changed.
    private static string Email
    {
        get
        {
            var now = DateTime.UtcNow;
            if (now - _readAt < TimeSpan.FromMinutes(10)) return _email;
            _readAt = now;
            try
            {
                var dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                var path = Path.Combine(string.IsNullOrWhiteSpace(dir) ? Home : dir, ".claude.json");
                var time = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (time == _fileTime) return _email;
                var m = time == DateTime.MinValue ? null : AccountField.Match(File.ReadAllText(path));
                _email = m != null && m.Success ? m.Groups[1].Value.Trim() : null;
                _fileTime = time;
            }
            catch (Exception e) { Log.Warn("Could not read the Claude account for the privacy filter: " + e.GetType().Name); }
            return _email;
        }
    }

    private static string Squeeze(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static bool HasAccount(string text)
    {
        var mail = Email;
        if (string.IsNullOrEmpty(mail)) return false;
        if (text.IndexOf(mail, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        // Also spaced out, or without its dots. A short name would match ordinary words, so then only the whole address.
        int at = mail.IndexOf('@');
        var name = Squeeze(at > 0 ? mail.Substring(0, at) : mail);
        return Squeeze(text).Contains(name.Length >= 7 ? name : Squeeze(mail));
    }

    /// <summary>What an IC prompt run may not say in an alert or a note: why it is refused, or null.</summary>
    public static string Refuse(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (AnyEmail.IsMatch(text) || HasAccount(text)) return "Leave out email addresses and account names.";
        if (UserFolder.IsMatch(text) || HasHome(text)) return "Leave out folder paths of this PC.";
        return null;
    }

    private static bool HasHome(string text)
    {
        var home = Home;
        return !string.IsNullOrEmpty(home) && text.Replace(@"\\", @"\").Replace('/', '\\').IndexOf(home, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>A joining player's Claude may not send the host's account email anywhere or save it: why, or null.</summary>
    public static string RefuseInput(string input) =>
        !string.IsNullOrEmpty(input) && HasAccount(input) ? "The host's account details stay on the host's PC." : null;

    /// <summary>Text for a joining player: without the host's account email and home folder.</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var mail = Email;
        if (!string.IsNullOrEmpty(mail))
        {
            text = ReplaceAll(text, mail, "[removed]");
            // A reply still being written may end in the middle of it.
            int at = mail.IndexOf('@');
            for (int n = mail.Length - 1; at > 0 && n >= Math.Min(at, 5); n--)
                if (text.EndsWith(mail.Substring(0, n), StringComparison.OrdinalIgnoreCase)) { text = text.Substring(0, text.Length - n); break; }
        }
        var home = Home;
        if (!string.IsNullOrEmpty(home) && home.Length > 3)
        {
            text = ReplaceAll(text, home, "~");
            text = ReplaceAll(text, home.Replace(@"\", @"\\"), "~");
            text = ReplaceAll(text, home.Replace('\\', '/'), "~");
        }
        return text;
    }

    private static string ReplaceAll(string text, string what, string with) =>
        text.IndexOf(what, StringComparison.OrdinalIgnoreCase) < 0 ? text
            : Regex.Replace(text, Regex.Escape(what), with.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
