using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SuitAI;

/// <summary>
/// The file work behind <see cref="SettingsBackup"/>, without Unity or BepInEx types so it can be tested on its own.
/// A backup is a folder named by its time, holding the settings file and alert-settings.json. The settings file carries
/// a marker entry in its last section: a file without it was cut short, emptied, or written before 0.12.1.
/// </summary>
internal static class SettingsBackupCore
{
    // Sections are written in name order, so this one comes last: a file cut short has no marker.
    public const string MarkerSection = "ZBackup", MarkerKey = "SettingsMarker";
    public const int MarkerValue = 1;
    public const string CfgName = "settings.cfg", AlertsName = "alert-settings.json", ReplacedName = "replaced-settings.cfg",
        VersionName = "version.txt", LastRunName = "last-version.txt";
    public const int Keep = 5;

    public enum Outcome
    {
        /// <summary>The settings file has its marker: nothing to do.</summary>
        Fine,
        /// <summary>No marker and no backup: a first install, or a file from an older version. Used as it is.</summary>
        Adopted,
        /// <summary>The settings file was missing or had no marker, and the newest backup was put back.</summary>
        Restored,
    }

    private static readonly Regex Stamp = new Regex(@"^\d{8}-\d{6}(-\d{1,3})?$", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    /// <summary>"Section.Key" to value, as BepInEx writes them.</summary>
    public static Dictionary<string, string> Parse(string cfg)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        string section = "";
        foreach (var raw in (cfg ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[' && line[line.Length - 1] == ']') { section = line.Substring(1, line.Length - 2); continue; }
            int eq = line.IndexOf('=');
            if (eq > 0) d[section + "." + line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
        }
        return d;
    }

    /// <summary>"Section.Key" to the default value, from the comment BepInEx writes above each setting.</summary>
    public static Dictionary<string, string> ParseDefaults(string cfg)
    {
        const string mark = "# Default value:";
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        string section = "", def = null;
        foreach (var raw in (cfg ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith(mark, StringComparison.Ordinal)) { def = line.Substring(mark.Length).Trim(); continue; }
            if (line[0] == '#') continue;
            if (line[0] == '[' && line[line.Length - 1] == ']') section = line.Substring(1, line.Length - 2);
            else if (def != null)
            {
                int eq = line.IndexOf('=');
                if (eq > 0) d[section + "." + line.Substring(0, eq).Trim()] = def;
            }
            def = null;
        }
        return d;
    }

    /// <summary>A setting as it is now, written the way BepInEx writes it.</summary>
    public struct Live { public string Key, Value, Default; }

    /// <summary>
    /// Settings the player had changed in the old file and that are at their default now, with the old value. Left out:
    /// settings that are gone, and those whose default is another one now.
    /// </summary>
    public static List<KeyValuePair<string, string>> Lost(string oldCfg, IEnumerable<Live> now)
    {
        var values = Parse(oldCfg);
        var defaults = ParseDefaults(oldCfg);
        var lost = new List<KeyValuePair<string, string>>();
        foreach (var s in now)
        {
            var def = (s.Default ?? "").Trim();
            if (s.Key.StartsWith(MarkerSection + ".", StringComparison.Ordinal)) continue;
            if (!values.TryGetValue(s.Key, out var was) || !defaults.TryGetValue(s.Key, out var wasDefault)) continue;
            if (was != wasDefault && wasDefault == def && (s.Value ?? "").Trim() == def) lost.Add(new KeyValuePair<string, string>(s.Key, was));
        }
        return lost;
    }

    // What these allow may have been taken back by hand in the file during the update, so they are only named.
    private static readonly HashSet<string> Access = new HashSet<string>(StringComparer.Ordinal)
    {
        "Multiplayer.AllowedSteamIds", "Prompts.AllowIcPrompts", "General.WriteApproval", "Files.LimitReads", "Files.ReadFolders",
        "Multiplayer.ShareNotes", "Suits.SuitShare", "Gateways.MaxDistance",
    };

    /// <summary>
    /// True when the saved value would give more access than the default: then it is not put back after an update.
    /// Most of these are at their strictest by default. SUIT SHARE off and a shorter gateway reach are stricter.
    /// </summary>
    public static bool GivesAccess(string key, string saved, string def)
    {
        if (!Access.Contains(key)) return false;
        if (key == "Suits.SuitShare") return !string.Equals(saved, "false", StringComparison.OrdinalIgnoreCase);
        if (key == "Gateways.MaxDistance")
        {
            const System.Globalization.NumberStyles any = System.Globalization.NumberStyles.Float;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return !(float.TryParse(saved, any, inv, out var was) && float.TryParse(def, any, inv, out var now) && was > 0f && was < now); // 0 = no limit
        }
        return true;
    }

    /// <summary>
    /// The settings file of the last backup made by another version than this one, when the last finished start was
    /// another version's too. Null on the same version, so a player's own reset stays.
    /// </summary>
    public static string BeforeUpdate(string dir, string version)
    {
        if ((ReadOrNull(Path.Combine(dir, LastRunName)) ?? "").Trim() == version) return null;
        foreach (var d in Backups(dir))
        {
            try
            {
                if (VersionOf(d) == version) continue;
                var cfg = ReadOrNull(Path.Combine(d, CfgName));
                if (HasMarker(cfg)) return cfg;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    // Empty for backups made by 0.12.1, which did not store it.
    private static string VersionOf(string backup) => (ReadOrNull(Path.Combine(backup, VersionName)) ?? "").Trim();

    /// <summary>This version has started and its settings were checked.</summary>
    public static void SetLastRun(string dir, string version)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, LastRunName), version, Utf8);
    }

    public static bool HasMarker(string cfg) =>
        Parse(cfg).TryGetValue(MarkerSection + "." + MarkerKey, out var v) && v.Length > 0;

    /// <summary>Names of settings whose value differs or is missing in one of the two.</summary>
    public static List<string> Diff(string a, string b)
    {
        var x = Parse(a);
        var y = Parse(b);
        return x.Keys.Union(y.Keys).Where(k => !(x.TryGetValue(k, out var p) && y.TryGetValue(k, out var q) && p == q))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    private static List<string> Backups(string dir)
    {
        if (!Directory.Exists(dir)) return new List<string>();
        return Directory.GetDirectories(dir).Where(d => Stamp.IsMatch(Path.GetFileName(d)))
            .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
    }

    /// <summary>The newest backup with a whole settings file, or null.</summary>
    public static string Newest(string dir)
    {
        foreach (var d in Backups(dir))
        {
            try { if (HasMarker(ReadOrNull(Path.Combine(d, CfgName)))) return d; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    public static string ReadOrNull(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>
    /// Before the settings are read. A settings file that exists but cannot be read throws, and nothing is changed.
    /// </summary>
    public static Outcome Check(string cfgPath, string alertsPath, string dir)
    {
        var cfg = ReadOrNull(cfgPath);
        if (HasMarker(cfg)) return Outcome.Fine;
        var from = Newest(dir);
        if (from == null) return Outcome.Adopted;

        // What is about to be replaced stays next to the backups.
        if (!string.IsNullOrWhiteSpace(cfg)) File.WriteAllText(Path.Combine(dir, ReplacedName), cfg, Utf8);
        Put(cfgPath, File.ReadAllText(Path.Combine(from, CfgName)));

        var alerts = ReadOrNull(Path.Combine(from, AlertsName));
        if (LooksLikeJson(alerts) && !LooksLikeJson(ReadOrNull(alertsPath))) Put(alertsPath, alerts);
        return Outcome.Restored;
    }

    private static bool LooksLikeJson(string s)
    {
        s = s?.Trim('\uFEFF', ' ', '\t', '\r', '\n', '\0');
        return !string.IsNullOrEmpty(s) && s[0] == '{' && s[s.Length - 1] == '}';
    }

    // Written beside the target first, so a full disk is noticed before the target is touched.
    private static void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, Utf8);
        File.Copy(tmp, path, true);
        File.Delete(tmp);
    }

    /// <summary>Keeps a copy, unless the file has no marker or nothing changed since the newest one of this version. Keeps the last few.</summary>
    public static bool Backup(string cfg, string alerts, string dir, DateTime now, string version)
    {
        if (!HasMarker(cfg)) return false;
        if (!LooksLikeJson(alerts)) alerts = null;
        var newest = Newest(dir);
        if (newest != null && ReadOrNull(Path.Combine(newest, CfgName)) == cfg && ReadOrNull(Path.Combine(newest, AlertsName)) == alerts
            && VersionOf(newest) == version) return false;

        Directory.CreateDirectory(dir);
        var name = now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var target = Path.Combine(dir, name);
        for (int i = 2; Directory.Exists(target); i++)
        {
            if (i > 999) return false;
            target = Path.Combine(dir, name + "-" + i.ToString("000", System.Globalization.CultureInfo.InvariantCulture));
        }
        Directory.CreateDirectory(target);
        if (alerts != null) File.WriteAllText(Path.Combine(target, AlertsName), alerts, Utf8);
        File.WriteAllText(Path.Combine(target, VersionName), version, Utf8);
        File.WriteAllText(Path.Combine(target, CfgName), cfg, Utf8); // last: a folder without it is not a backup

        foreach (var old in Backups(dir).Skip(Keep))
        {
            File.Delete(Path.Combine(old, CfgName));
            File.Delete(Path.Combine(old, AlertsName));
            File.Delete(Path.Combine(old, VersionName));
            Directory.Delete(old); // only when empty: anything else in there is not ours
        }
        return true;
    }
}
