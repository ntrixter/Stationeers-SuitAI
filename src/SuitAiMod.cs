using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using StationeersMods.Interface;
using UnityEngine;

namespace SuitAI;

[StationeersMod(ModId, DisplayName, Version)]
public sealed class SuitAiMod : ModBehaviour
{
    public const string ModId = "com.local.suitai";
    public const string DisplayName = "Suit AI";
    public const string Version = "0.5.1";

    /// <summary>AppDomain data key naming the copy that started. Other copies look for this field to see that they have the check.</summary>
    public const string LoadGuardKey = "SuitAI.LoadedFrom";

    public override void OnLoaded(ContentHandler contentHandler)
    {
        base.OnLoaded(contentHandler);
        try
        {
            if (!ClaimLoad()) return;
            SuitAiConfig.Load();
            PatchEach(new Harmony(ModId));
            var host = new GameObject("SuitAI");
            DontDestroyOnLoad(host);
            host.AddComponent<SuitAiPanel>();
            Log.Info($"Loaded {Version}. Hotkey: {SuitAiConfig.Hotkey.Value}");
        }
        catch (Exception e)
        {
            Log.Error("Failed to initialise", e);
        }
    }

    // Two copies of Suit AI (e.g. a hand-copied mods\SuitAI and a LaunchPad repo install) would patch the game twice.
    // Both copies' message-type patches then read a byte each, so every network message is misread and joining fails.
    // Only one copy may start. LaunchPad loads every mod assembly before it starts any of them, so all copies are visible here.
    private static bool ClaimLoad()
    {
        var me = typeof(SuitAiMod).Assembly;
        var here = Where(me);
        var started = AppDomain.CurrentDomain.GetData(LoadGuardKey) as string;
        if (started != null)
        {
            Log.Error($"Suit AI is installed twice. Using the copy in {started}; not starting the copy in {here}. Delete one of them.");
            return false;
        }

        // Copies older than 0.5.1 have no check and start anyway, so this copy steps aside for them.
        foreach (var other in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (other == me || other.GetName().Name != me.GetName().Name) continue;
            if (other.GetType("SuitAI.SuitAiMod")?.GetField(nameof(LoadGuardKey)) != null) continue;
            Log.Error($"Suit AI is installed twice. An older copy in {Where(other)} starts on its own, so the copy in {here} " +
                      "is not started. Delete the older copy (usually Documents\\My Games\\Stationeers\\mods\\SuitAI).");
            return false;
        }

        AppDomain.CurrentDomain.SetData(LoadGuardKey, here);
        return true;
    }

    private static string Where(System.Reflection.Assembly a)
    {
        try { return string.IsNullOrEmpty(a.Location) ? a.FullName : Path.GetDirectoryName(a.Location); }
        catch { return a.FullName; }
    }

    // Patch class by class, so one patch broken by a game update cannot stop the rest of the mod.
    private static void PatchEach(Harmony harmony)
    {
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(SuitAiMod).Assembly))
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
            try { harmony.CreateClassProcessor(type).Patch(); }
            catch (Exception e) { Log.Error("Patch failed: " + type.Name, e); }
        }
        Log.Info(PacketSender.Hooked
            ? "Network sender hook active (Steam P2P and IP)."
            : "Network sender hook NOT active: remote players cannot use this host's Suit AI.");
    }
}

public static class Log
{
    public static void Info(string m) => Debug.Log("[SuitAI] " + m);
    public static void Warn(string m) => Debug.LogWarning("[SuitAI] " + m);
    public static void Error(string m, Exception e = null) => Debug.LogError("[SuitAI] " + m + (e != null ? ": " + e : ""));
}

public static class SuitAiConfig
{
    public static ConfigFile File;
    public static ConfigEntry<KeyboardShortcut> Hotkey;
    public static ConfigEntry<string> ClaudePath;
    public static ConfigEntry<string> WorkingDirectory;
    public static ConfigEntry<string> StationMcpServerPath;
    public static ConfigEntry<string> DefaultModel;
    public static ConfigEntry<string> DefaultEffort;
    public static ConfigEntry<string> WriteApproval;
    public static ConfigEntry<float> UiScale;
    public static ConfigEntry<bool> ShowSteps;
    public static ConfigEntry<string> FontName;
    public static ConfigEntry<string> AllowedSteamIds;
    public static ConfigEntry<string> RemoteFileTypes;
    public static ConfigEntry<string> SharedNotesDir;
    public static ConfigEntry<string> GuestClaude;
    public static ConfigEntry<bool> SuitEdit;
    public static ConfigEntry<bool> SuitShare;

    public static string DataDir { get; private set; }

    public static void Load()
    {
        File = new ConfigFile(Path.Combine(Paths.ConfigPath, SuitAiMod.ModId + ".cfg"), true);
        Hotkey = File.Bind("General", "Hotkey", new KeyboardShortcut(KeyCode.F6), "Opens and closes the suit AI panel.");
        ClaudePath = File.Bind("General", "ClaudePath", "",
            "Full path to claude.exe. Empty = %USERPROFILE%\\.local\\bin\\claude.exe, then PATH.");
        WorkingDirectory = File.Bind("General", "WorkingDirectory", "",
            "Folder Claude runs in. Its CLAUDE.md and docs are loaded. Empty = BepInEx\\config\\SuitAI\\workspace.");
        StationMcpServerPath = File.Bind("General", "StationMcpServerPath", "",
            "Full path to StationMCP.Server.exe. Empty = copy the 'stationeers' server from %USERPROFILE%\\.claude.json.");
        DefaultModel = File.Bind("General", "DefaultModel", "sonnet", "Model alias for new sessions: opus, sonnet, haiku or fable.");
        DefaultEffort = File.Bind("General", "DefaultEffort", "",
            "Thinking effort for new sessions: low, medium, high, xhigh or max. Empty = Claude Code's default.");
        WriteApproval = File.Bind("General", "WriteApproval", "Ask",
            new ConfigDescription("Ask = Approve/Deny prompt for writes. Auto = approve writes automatically.",
                new AcceptableValueList<string>("Ask", "Auto")));
        UiScale = File.Bind("Appearance", "UiScale", 1f, "Panel scale.");
        ShowSteps = File.Bind("Appearance", "ShowSteps", true, "Show Claude's tool steps (the blue lines) in the chat.");
        FontName = File.Bind("Appearance", "FontName", "",
            "Name of a game font to use for the panel. Empty = auto. Available names are logged at startup.");

        AllowedSteamIds = File.Bind("Multiplayer", "AllowedSteamIds", "",
            "Steam IDs (comma separated) that may use your Suit AI when they join, without asking. ALWAYS in the panel adds to this list. Everyone else needs ACCEPT on each join.");

        RemoteFileTypes = File.Bind("Multiplayer", "RemoteFileTypes", ".md, .txt, .ic10, .csv, .json",
            "File types a joining player's Suit AI may save in their workspace (BepInEx\\config\\SuitAI\\players\\<steamid>\\workspace).");

        SharedNotesDir = File.Bind("Multiplayer", "SharedNotesDir", "",
            "Your device notes folder, shared with joining players' Suit AI (they can read it and save .md files there). Empty = not shared.");

        GuestClaude = File.Bind("Multiplayer", "GuestClaude", "Auto",
            new ConfigDescription("When you join someone else's game: Mine = your own Claude Code on this PC (game tools reach the host's game through Suit AI). Host = the host's Claude (the host must allow you). Auto = Mine if Claude Code is installed here, else Host. The MY PC / HOST PC button in the panel sets this.",
                new AcceptableValueList<string>("Auto", "Mine", "Host")));

        SuitEdit = File.Bind("Suits", "SuitEdit", true,
            "SUIT EDIT in the panel. On = your Suit AI may change programmable suits (Hardsuit, HARM): suit and helmet settings, IC code and memory. Each change still goes through ASK/AUTO. Basic suits are always read only.");
        SuitShare = File.Bind("Suits", "SuitShare", true,
            "SUIT SHARE in the panel. On = other players' Suit AI may change your programmable suit. Off = they can only read it.");

        DataDir = Path.Combine(Paths.ConfigPath, "SuitAI");
        Directory.CreateDirectory(DataDir);
    }

    public static bool AutoApprove
    {
        get => string.Equals(WriteApproval.Value, "Auto", StringComparison.OrdinalIgnoreCase);
        set => WriteApproval.Value = value ? "Auto" : "Ask";
    }

    private static bool? _claudeFound;

    /// <summary>As a joining player: true = use the host's Claude, false = this PC's own Claude.</summary>
    public static bool UseHostClaude
    {
        get
        {
            var v = GuestClaude.Value ?? "Auto";
            if (string.Equals(v, "Host", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(v, "Mine", StringComparison.OrdinalIgnoreCase)) return false;
            _claudeFound ??= ResolveClaudePath() != null;
            return !_claudeFound.Value;
        }
        set => GuestClaude.Value = value ? "Host" : "Mine";
    }

    public static string ResolveWorkingDirectory()
    {
        var dir = WorkingDirectory.Value;
        if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(DataDir, "workspace");
        Directory.CreateDirectory(dir);
        return Path.GetFullPath(dir);
    }

    public static string ResolveClaudePath()
    {
        var p = ClaudePath.Value;
        if (!string.IsNullOrWhiteSpace(p)) return System.IO.File.Exists(p) ? p : null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Path.Combine(home, ".local", "bin", "claude.exe");
        if (System.IO.File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var c = Path.Combine(dir.Trim(), "claude.exe");
                if (System.IO.File.Exists(c)) return c;
            }
            catch { }
        }
        return null;
    }
}
