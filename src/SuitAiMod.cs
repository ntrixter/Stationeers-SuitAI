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
    public const string Version = "0.11.5";

    public override void OnLoaded(ContentHandler contentHandler)
    {
        base.OnLoaded(contentHandler);
        try
        {
            SuitAiConfig.Load(Config);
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
    public static ConfigEntry<string> AgyPath;
    public static ConfigEntry<string> WorkingDirectory;
    public static ConfigEntry<string> ReadFolders;
    public static ConfigEntry<bool> LimitReads;
    public static ConfigEntry<float> GatewayMaxDistance;
    public static ConfigEntry<string> StationMcpServerPath;
    public static ConfigEntry<string> DefaultModel;
    public static ConfigEntry<string> DefaultEffort;
    public static ConfigEntry<string> WriteApproval;
    public static ConfigEntry<bool> TempByDefault;
    public static ConfigEntry<bool> TempContinueSmall;
    public static ConfigEntry<int> TempMinTokens;
    public static ConfigEntry<int> TempIdleMinutes;
    public static ConfigEntry<int> TempDeleteHours;
    public static ConfigEntry<float> UiScale;
    public static ConfigEntry<float> Opacity;
    public static ConfigEntry<bool> Pinned;
    public static ConfigEntry<bool> ShowSteps;
    public static ConfigEntry<string> FontName;
    public static ConfigEntry<string> AllowedSteamIds;
    public static ConfigEntry<string> RemoteFileTypes;
    public static ConfigEntry<string> SharedNotesDir;
    public static ConfigEntry<bool> ShareNotes;
    public static ConfigEntry<bool> UseHostNotes;
    public static ConfigEntry<string> GuestClaude;
    public static ConfigEntry<bool> SuitEdit;
    public static ConfigEntry<bool> SuitShare;
    public static ConfigEntry<string> Palette;
    public static ConfigEntry<string> CustomPalette;
    public static ConfigEntry<bool> Sound;
    public static ConfigEntry<float> SoundVolume;
    public static ConfigEntry<bool> Toasts;
    public static ConfigEntry<float> ToastSeconds;
    public static ConfigEntry<bool> StormWatch;
    public static ConfigEntry<KeyboardShortcut> StormHotkey;
    public static ConfigEntry<float> IcWidth;
    public static ConfigEntry<bool> Voice;
    public static ConfigEntry<bool> VoiceOnlyWhenClosed;
    public static ConfigEntry<bool> VoiceAlerts;
    public static ConfigEntry<float> VoiceVolume;
    public static ConfigEntry<float> VoiceSpeed;
    public static ConfigEntry<int> VoiceMaxChars;
    public static ConfigEntry<string> VoiceRuntimeDir;
    public static ConfigEntry<string> VoiceProfileDir;

    public static string DataDir { get; private set; }

    /// <param name="modConfig">
    /// The mod's own ConfigFile from StationeersMods. LaunchPad's mod settings at the main menu list only that
    /// object's entries, so bind there. A second ConfigFile on the same file would overwrite its changes.
    /// </param>
    public static void Load(ConfigFile modConfig)
    {
        var path = Path.Combine(Paths.ConfigPath, SuitAiMod.ModId + ".cfg");
        File = modConfig != null && string.Equals(Path.GetFullPath(modConfig.ConfigFilePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
            ? modConfig
            : new ConfigFile(path, true);
        Hotkey = File.Bind("General", "Hotkey", new KeyboardShortcut(KeyCode.F6), "Opens and closes the suit AI panel.");
        ClaudePath = File.Bind("General", "ClaudePath", "",
            "Full path to claude.exe. Empty = %USERPROFILE%\\.local\\bin\\claude.exe, then PATH.");
        AgyPath = File.Bind("General", "AgyPath", "",
            "Full path to agy.exe (Google Antigravity CLI), for the Antigravity models. Empty = %LOCALAPPDATA%\\agy\\bin\\agy.exe, then PATH.");
        WorkingDirectory = File.Bind("General", "WorkingDirectory", "",
            "Folder Claude runs in. Its CLAUDE.md and docs are loaded. Empty = BepInEx\\config\\SuitAI\\workspace.");
        LimitReads = File.Bind("Files", "LimitReads", true,
            "On = your own Claude reads WorkingDirectory, the Stationpedia, SharedNotesDir and ReadFolders without asking; reading anywhere else shows an Approve/Deny prompt, even with Auto. Off = it reads any file on this PC without asking. Keys, logins, browser data and Steam login files are refused either way. Joining players are always limited to their own workspace.");
        GatewayMaxDistance = File.Bind("Gateways", "MaxDistance", 300f,
            new ConfigDescription("Metres a player can be from a StationMCP Gateway for their Suit AI to use it. 0 = no limit. A player whose worn suit, held tablet or laptop, or belt is linked to a powered Logic Transmitter in Passive mode on the gateway's data network reaches it from anywhere. Set by the host: applies to every player's Suit AI in your game, your own included. Other StationMCP clients are not limited.",
                new AcceptableValueRange<float>(0f, 5000f)));
        ReadFolders = File.Bind("Files", "ReadFolders", "",
            "Extra folders your own Claude may read without asking while LimitReads is on, separated by ; (e.g. D:\\Notes; D:\\Projects\\ICcode). APPROVE + ADD FOLDER in the prompt and Read folders in the panel settings add to this list. A folder that holds keys or logins (your user folder, a drive) can't be added.");
        StationMcpServerPath = File.Bind("General", "StationMcpServerPath", "",
            "Full path to StationMCP.Server.exe. Empty = copy the 'stationeers' server from %USERPROFILE%\\.claude.json.");
        DefaultModel = File.Bind("General", "DefaultModel", "sonnet", "Model alias for new sessions: opus, sonnet, haiku or fable, or agy:<model> for Antigravity (e.g. agy:gemini-4-neon).");
        DefaultEffort = File.Bind("General", "DefaultEffort", "",
            "Thinking effort for new sessions: low, medium, high, xhigh or max. Empty = Claude Code's default.");
        WriteApproval = File.Bind("General", "WriteApproval", "Ask",
            new ConfigDescription("Ask = Approve/Deny prompt for writes. Auto = approve writes automatically.",
                new AcceptableValueList<string>("Ask", "Auto")));
        TempByDefault = File.Bind("Sessions", "TempByDefault", false,
            "New chats are temporary. After a break of TempIdleMinutes your next message clears the temp chat first and keeps its title, which uses less of your limits than going back to a long one. TEMP / KEEP on the session button switches the open chat.");
        TempContinueSmall = File.Bind("Sessions", "TempContinueSmall", true,
            "Continue small chats after a break. On = a temp chat smaller than TempMinTokens continues instead of being cleared. Off = every temp chat is cleared after the break.");
        TempMinTokens = File.Bind("Sessions", "TempMinTokens", 40000,
            new ConfigDescription("Context size, in tokens, below which a temp chat counts as small. Set by the host for players using HOST PC.", new AcceptableValueRange<int>(0, 1000000)));
        TempIdleMinutes = File.Bind("Sessions", "TempIdleMinutes", 60,
            new ConfigDescription("Minutes without use after which the next message clears a temp chat first. Set by the host for players using HOST PC.", new AcceptableValueRange<int>(1, 1440)));
        TempDeleteHours = File.Bind("Sessions", "TempDeleteHours", 24,
            new ConfigDescription("Hours after its last use before a temp chat and its Claude transcript are deleted. The open chat is never deleted. Set by the host for players using HOST PC.", new AcceptableValueRange<int>(1, 720)));
        UiScale = File.Bind("Appearance", "UiScale", 1f,
            new ConfigDescription("Panel scale.", new AcceptableValueRange<float>(0.6f, 1.6f)));
        Opacity = File.Bind("Appearance", "Opacity", 1f,
            new ConfigDescription("How solid the panel's background is. 1 = solid; lower lets the game show through. Text stays solid.",
                new AcceptableValueRange<float>(0.25f, 1f)));
        Pinned = File.Bind("Appearance", "Pinned", false,
            "PIN in the panel header. On = the panel stays on screen while you walk and play. Hold the game's Mouse Control key (Left Alt by default) and click it to use it; click outside it or press Esc to get game control back. The hotkey also gives it focus.");
        ShowSteps = File.Bind("Appearance", "ShowSteps", true, "Show the line of tool steps under each reply in the chat.");
        Palette = File.Bind("Appearance", "Palette", "P1",
            new ConfigDescription("Panel colours: P1 Teal visor, P2 Ice blue, P3 Green phosphor, P4 Amber phosphor, P5 Graphite + orange, P6 Violet ops, or Custom (uses CustomPalette).",
                new AcceptableValueList<string>("P1", "P2", "P3", "P4", "P5", "P6", "Custom")));
        CustomPalette = File.Bind("Appearance", "CustomPalette", Theme.DefaultCustom,
            "Seven hex colours for Palette = Custom, in this order: background, line, text, dim, highlight, warning, danger.");
        Sound = File.Bind("Alerts", "Sound", true, "Play a sound when a reply arrives or an approval is waiting while the panel is closed.");
        SoundVolume = File.Bind("Alerts", "SoundVolume", 0.7f,
            new ConfigDescription("Alert sound volume, times the game's own volume.", new AcceptableValueRange<float>(0f, 1f)));
        Toasts = File.Bind("Alerts", "Toasts", true, "Show short one-line notices at the top of the screen while the panel is closed.");
        ToastSeconds = File.Bind("Alerts", "ToastSeconds", 6f,
            new ConfigDescription("How long reply notices stay on screen. Approvals and access requests stay until handled.", new AcceptableValueRange<float>(2f, 30f)));
        StormWatch = File.Bind("Alerts", "StormWatch", true,
            "Check the Weather Station every minute without Claude and show a notice when a storm is incoming, starts and ends. Same rules as the Suit AI: the station must be on the network of a StationMCP Gateway in your reach.");
        StormHotkey = File.Bind("General", "StormHotkey", KeyboardShortcut.Empty,
            "Checks for storms without Claude and shows the answer as a notice. Empty = no hotkey (the STORM button in the panel still works).");
        Voice = File.Bind("Voice", "Enabled", true,
            "Read completed AI replies aloud on the CPU via sherpa-onnx Kokoro.");
        VoiceAlerts = File.Bind("Voice", "ReadAlerts", true,
            "Read storm alerts aloud when voice readback is on.");
        VoiceOnlyWhenClosed = File.Bind("Voice", "OnlyWhenClosed", false,
            "Only auto-read replies when the SuitAI panel is closed or unfocused. Manual SPEAK buttons always work.");
        VoiceVolume = File.Bind("Voice", "Volume", 0.85f,
            new ConfigDescription("Voice readback volume.", new AcceptableValueRange<float>(0f, 1f)));
        VoiceSpeed = File.Bind("Voice", "Rate", 1.1f,
            new ConfigDescription("Voice readback speaking speed.", new AcceptableValueRange<float>(0.75f, 1.60f)));
        VoiceMaxChars = File.Bind("Voice", "ReadLimit", 0,
            new ConfigDescription("Maximum characters to read aloud per reply. 0 = the whole reply.", new AcceptableValueRange<int>(0, 20000)));
        VoiceRuntimeDir = File.Bind("Voice", "RuntimeDir", "",
            "Folder containing sherpa-onnx native DLLs (lib\\) and model files. Empty = %LOCALAPPDATA%\\SuitAI\\Voice.");
        VoiceProfileDir = File.Bind("Voice", "ProfileDir", "",
            "Folder containing voice_profile.json and game-lexicon.txt. Empty = Voice\\ next to SuitAI.dll.");
        IcWidth = File.Bind("Appearance", "IcWidth", 0f,
            "Width of the IC view in the panel. Set by dragging the line between the chat and the IC view. 0 = default.");
        FontName = File.Bind("Appearance", "FontName", "",
            "Name of a game font to use for the panel. Empty = auto. Available names are logged at startup.");

        AllowedSteamIds = File.Bind("Multiplayer", "AllowedSteamIds", "",
            "Steam IDs (comma separated) that may use your Suit AI when they join, without asking. ALWAYS in the panel adds to this list. Everyone else needs ACCEPT on each join.");

        RemoteFileTypes = File.Bind("Multiplayer", "RemoteFileTypes", ".md, .txt, .ic10, .csv, .json",
            "File types a joining player's Suit AI may save in their workspace (BepInEx\\config\\SuitAI\\players\\<steamid>\\workspace).");

        SharedNotesDir = File.Bind("Multiplayer", "SharedNotesDir", "",
            "Your device notes folder, for Share notes. Empty = nothing to share.");
        ShareNotes = File.Bind("Multiplayer", "ShareNotes", false,
            "Share notes in the panel settings. On = joining players who use your Claude (HOST PC) and turn on Use host's notes can read SharedNotesDir and save .md files there. Your own Claude then reads what they wrote. Off = not shared with anyone.");
        UseHostNotes = File.Bind("Multiplayer", "UseHostNotes", false,
            "Use host's notes in the panel settings. When you join a game with HOST PC: On = your Suit AI reads and adds to the host's shared device notes, if the host shares them. Off = it keeps notes in your own workspace on the host's PC.");

        GuestClaude = File.Bind("Multiplayer", "GuestClaude", "Auto",
            new ConfigDescription("When you join someone else's game: Mine = your own Claude Code or Antigravity (agy) on this PC (game tools reach the host's game through Suit AI). Host = the host's Claude Code (the host must allow you). Auto = Mine if Claude Code or agy is installed here, else Host. MY PC / HOST PC in the AI menu (bottom right of the panel) sets this.",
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
            _claudeFound ??= ResolveClaudePath() != null || ResolveAgyPath() != null;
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

    public static string ResolveAgyPath()
    {
        var p = AgyPath.Value;
        if (!string.IsNullOrWhiteSpace(p)) return System.IO.File.Exists(p) ? p : null;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        if (System.IO.File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var c = Path.Combine(dir.Trim(), "agy.exe");
                if (System.IO.File.Exists(c)) return c;
            }
            catch { }
        }
        return null;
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
