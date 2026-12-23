using System;
using System.IO;
using System.Linq;
using System.Threading;
using BepInEx.Configuration;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Copies of the settings file and alert-settings.json outside the game folder
/// (%LOCALAPPDATA%\SuitAI\settings-backup, the last 5), and the check that puts them back when the settings file was
/// lost. After an update, settings that went back to their default are put back too, once right after the settings are
/// read and once a few seconds later. Never on a dedicated server. Nothing here may stop the mod from loading: every entry point is wrapped.
/// </summary>
internal static class SettingsBackup
{
    private const string Restored = "Your SuitAI settings were reset, so I put your saved settings back.";

    /// <summary>The text for the one notice.</summary>
    public static string Notice =>
        Left.Count == 0 ? Restored
        : (_putBack ? Restored : "Some SuitAI settings went back to their default with the update.") +
          " Not restored, check them yourself: " + string.Join(", ", Left.Select(k => k.Substring(k.IndexOf('.') + 1))) + ".";

    private static readonly System.Collections.Generic.List<string> Left = new System.Collections.Generic.List<string>();
    private static bool _putBack;

    private static readonly object Gate = new object();
    private static string _cfgPath, _alertsPath;
    private static DateTime _due = DateTime.MaxValue;
    private static bool _warned, _notice;
    private static ConfigFile _file;
    private static string _before;                          // the old version's settings, until they are checked
    private static DateTime _checkAt = DateTime.MaxValue;

    private static string Dir
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(local) ? null : Path.Combine(local, "SuitAI", "settings-backup");
        }
    }

    /// <summary>True once after settings were put back, for the one notice.</summary>
    public static bool TakeNotice()
    {
        if (!_notice || _checkAt != DateTime.MaxValue) return false;
        _notice = false;
        return true;
    }

    /// <summary>Before the first Bind: puts the newest backup back if the settings file is missing or has no marker.</summary>
    public static void BeforeBind(string cfgPath, string alertsPath)
    {
        try
        {
            if (Application.isBatchMode || Dir == null) return;
            _cfgPath = cfgPath;
            _alertsPath = alertsPath;
            var info = new FileInfo(cfgPath);
            var found = info.Exists ? $"{info.Length} bytes, last written {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}" : "missing";
            var outcome = SettingsBackupCore.Check(cfgPath, alertsPath, Dir);
            Log.Info($"Settings file {found}; {outcome.ToString().ToLowerInvariant()}.");
            _before = SettingsBackupCore.BeforeUpdate(Dir, SuitAiMod.Version);
            if (_before != null) Log.Info("First start of this version: checking the settings against the last backup of the version before.");
            if (outcome == SettingsBackupCore.Outcome.Restored)
            {
                _notice = _putBack = true;
                Log.Warn(Restored + $" The file that was there is kept as {SettingsBackupCore.ReplacedName} in {Dir}.");
                return;
            }
            // Every change is backed up, so a difference here was made outside the game, or in its last seconds.
            var newest = SettingsBackupCore.Newest(Dir);
            if (newest == null) return;
            var diff = SettingsBackupCore.Diff(SettingsBackupCore.ReadOrNull(Path.Combine(newest, SettingsBackupCore.CfgName)), SettingsBackupCore.ReadOrNull(cfgPath));
            if (diff.Count > 0) Log.Info($"{diff.Count} settings differ from the last backup: {string.Join(", ", diff.Take(12))}.");
        }
        catch (Exception e) { Log.Warn("Settings check failed, using the settings file as it is: " + e.Message); }
    }

    /// <summary>After the last Bind.</summary>
    public static void Watch(ConfigFile file)
    {
        try
        {
            if (_cfgPath == null) return;
            _file = file;
            PutBackLost("in the settings file");
            file.SettingChanged += (_, __) => Touch();
            Touch();
            _checkAt = DateTime.UtcNow.AddSeconds(4); // before the first backup, which waits 5 s
        }
        catch (Exception e) { Log.Warn("Settings backup is off: " + e.Message); }
    }

    // Names are logged, never values: some settings are paths or Steam IDs.
    private static void PutBackLost(string where)
    {
        if (_before == null) return;
        var entries = _file.Select(kv => kv.Value).Where(e => e != null).ToList();
        var lost = SettingsBackupCore.Lost(_before, entries.Select(e => new SettingsBackupCore.Live
        {
            Key = KeyOf(e),
            Value = e.GetSerializedValue(),
            Default = DefaultOf(e),
        }));
        if (lost.Count == 0) { Log.Info($"No settings lost {where}."); return; }
        _notice = true;
        bool Held(System.Collections.Generic.KeyValuePair<string, string> kv) =>
            SettingsBackupCore.GivesAccess(kv.Key, kv.Value, DefaultOf(entries.First(e => KeyOf(e) == kv.Key)));
        var left = lost.Where(Held).Select(kv => kv.Key).Where(k => !Left.Contains(k)).ToList();
        Left.AddRange(left);
        if (left.Count > 0) Log.Warn($"Back at their default {where} after the update, not restored because they give access: {string.Join(", ", left)}.");
        lost.RemoveAll(Held);
        if (lost.Count == 0) return;
        _putBack = true;
        foreach (var kv in lost) entries.First(e => KeyOf(e) == kv.Key).SetSerializedValue(kv.Value);
        Log.Warn($"{lost.Count} settings were back at their default {where} after the update and were put back: {string.Join(", ", lost.Select(kv => kv.Key))}.");
    }

    private static string DefaultOf(ConfigEntryBase e) => TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType);

    private static string KeyOf(ConfigEntryBase e) => e.Definition.Section + "." + e.Definition.Key;

    private static void CheckAgain()
    {
        _checkAt = DateTime.MaxValue;
        try
        {
            PutBackLost("a few seconds after the start");
            _before = null;
            if (_file.SaveOnConfigSet) SettingsBackupCore.SetLastRun(Dir, SuitAiMod.Version); // not when the file could not be read
        }
        catch (Exception e) { Log.Warn("Settings check after the update failed: " + e.Message); }
    }

    /// <summary>Settings changed: back them up once they have been left alone for a few seconds.</summary>
    public static void Touch()
    {
        if (_cfgPath != null) _due = DateTime.UtcNow.AddSeconds(5);
    }

    /// <summary>Main thread, every frame.</summary>
    public static void Tick()
    {
        if (DateTime.UtcNow >= _checkAt) CheckAgain();
        if (_due == DateTime.MaxValue || DateTime.UtcNow < _due) return;
        Run(false);
    }

    /// <summary>Leaving the game: do not wait for the delay.</summary>
    public static void Flush()
    {
        if (_due != DateTime.MaxValue) Run(true);
    }

    private static void Run(bool now)
    {
        _due = DateTime.MaxValue;
        try
        {
            // Read here, where the settings file is also written, so a half-written file is never copied.
            var cfg = SettingsBackupCore.ReadOrNull(_cfgPath);
            var alerts = SettingsBackupCore.ReadOrNull(_alertsPath);
            var dir = Dir;
            if (now) Store(cfg, alerts, dir);
            else ThreadPool.QueueUserWorkItem(_ => Store(cfg, alerts, dir));
        }
        catch (Exception e) { Warn(e); }
    }

    private static void Store(string cfg, string alerts, string dir)
    {
        try { lock (Gate) SettingsBackupCore.Backup(cfg, alerts, dir, DateTime.Now, SuitAiMod.Version); }
        catch (Exception e) { Warn(e); }
    }

    private static void Warn(Exception e)
    {
        if (_warned) return;
        _warned = true;
        Log.Warn("Settings backup failed (further failures not logged): " + e.Message);
    }
}
