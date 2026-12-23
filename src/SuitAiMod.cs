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
    public const string Version = "0.12.2";

    public override void OnLoaded(ContentHandler contentHandler)
    {
        base.OnLoaded(contentHandler);
        try
        {
            SuitAiConfig.Load(Config);
            PatchEach(new Harmony(ModId));
            IcAlerts.Init();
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
    public static ConfigEntry<float> AlarmVolume;
    public static ConfigEntry<float> AlarmRepeatSeconds;
    public static ConfigEntry<string> AlertNotify;
    public static ConfigEntry<int> AlertHistoryMax;
    public static ConfigEntry<bool> AlertsTellAi;
    public static ConfigEntry<bool> StoppedChipCheck;
    public static ConfigEntry<bool> PromptsEnabled;
    public static ConfigEntry<bool> AllowIcPrompts;
    public static ConfigEntry<string> PromptModel;
    public static ConfigEntry<int> PromptMinEvery;
    public static ConfigEntry<int> PromptMaxPerHour;
    public static ConfigEntry<int> PromptTimeoutSeconds;
    public static ConfigEntry<bool> StormWatch;
    public static ConfigEntry<KeyboardShortcut> StormHotkey;
    public static ConfigEntry<float> IcWidth;
    public static ConfigEntry<string> WindowRect;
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
        bool shared = modConfig != null && string.Equals(Path.GetFullPath(modConfig.ConfigFilePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        SettingsBackup.BeforeBind(path, Path.Combine(Paths.ConfigPath, "SuitAI", "alert-settings.json"));
        if (shared) ReadAgain(modConfig, path);
        File = shared ? modConfig : new ConfigFile(path, true);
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
            new ConfigDescription("Volume of the reply sound and of the chime for info alerts, AI results and approvals. 1 = 100%, up to 3 = 300%. The game's own volume settings only apply to the reply sound, up to 100%.", new AcceptableValueRange<float>(0f, 3f)));
        AlarmVolume = File.Bind("Alerts", "AlarmVolume", 1.5f,
            new ConfigDescription("Volume of the alarm sound for alarm alerts (#!A lines, a stopped chip). 1 = 100%, up to 3 = 300%.", new AcceptableValueRange<float>(0f, 3f)));
        AlarmRepeatSeconds = File.Bind("Alerts", "AlarmRepeatSeconds", 10f,
            new ConfigDescription("Default repeat for alarm sounds, in seconds, until the panel is opened or gets focus, the alert is cleared, or a stopped chip runs again. 0 = once. Each player can change it per alert type in the ALERTS settings.", new AcceptableValueRange<float>(0f, 600f)));
        AlertNotify = File.Bind("Alerts", "Notify", "Range",
            new ConfigDescription("Host: who hears an IC alert when its line has no notify= key. Range = players in range of a StationMCP Gateway on the chip's data network (Gateways / MaxDistance). All = everyone.",
                new AcceptableValueList<string>("Range", "All")));
        AlertHistoryMax = File.Bind("Alerts", "HistoryMax", 200,
            new ConfigDescription("Alerts kept in the ALERTS tab per save.", new AcceptableValueRange<int>(10, 5000)));
        AlertsTellAi = File.Bind("Alerts", "TellAi", true,
            "Add one short line about uncleared alerts to each chat message, so your AI knows about them without being asked.");
        StoppedChipCheck = File.Bind("Alerts", "StoppedChipCheck", true,
            "Host: raise an alarm when a chip with #! alert lines, on a network with a StationMCP Gateway, has a compile error, stops on an error, or loses power while its housing is On.");
        PromptsEnabled = File.Bind("Prompts", "Enabled", true,
            "Host: AI prompt runs from #!P lines. Off = no prompt runs at all, even with AllowIcPrompts on.");
        AllowIcPrompts = File.Bind("Prompts", "AllowIcPrompts", false,
            "Host only; players in host mode (AllowedSteamIds) can change it from their panel too. Any player can write IC code, and a #!P line runs this PC's AI. Off (default) = a reached #!P line only raises an info alert that prompts are off.");
        PromptModel = File.Bind("Prompts", "Model", "",
            "Host: model for #!P prompt runs: haiku, sonnet, opus or fable. Empty = the cheapest (haiku). A model named on the line (#!P sonnet: ...) overrides it for that line.");
        PromptMinEvery = File.Bind("Prompts", "MinEvery", 60,
            new ConfigDescription("Host: shortest cooldown, in seconds, a #!P line can set with cd=.", new AcceptableValueRange<int>(10, 86400)));
        PromptMaxPerHour = File.Bind("Prompts", "MaxPerHour", 20,
            new ConfigDescription("Host: most #!P prompt runs per hour for the whole game. Past it, a reached line raises an info alert instead.", new AcceptableValueRange<int>(1, 1000)));
        PromptTimeoutSeconds = File.Bind("Prompts", "TimeoutSeconds", 120,
            new ConfigDescription("Host: a #!P prompt run is stopped after this many seconds.", new AcceptableValueRange<int>(20, 900)));
        Toasts = File.Bind("Alerts", "Toasts", true, "Show short one-line notices at the top of the screen while the panel is closed. Alerts also show while it is pinned and you are playing.");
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
        WindowRect = File.Bind("Appearance", "WindowRect", "",
            "Position and size of the panel (x, y, width, height). Set by moving or resizing it. Empty = default.");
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

        File.Bind(SettingsBackupCore.MarkerSection, SettingsBackupCore.MarkerKey, SettingsBackupCore.MarkerValue,
            new ConfigDescription("Do not remove. Shows Suit AI that this file is whole. Without it, Suit AI puts back its last copy from %LOCALAPPDATA%\\SuitAI\\settings-backup.",
                null, new System.Collections.Generic.KeyValuePair<string, bool>("Visible", false)));

        DataDir = Path.Combine(Paths.ConfigPath, "SuitAI");
        Directory.CreateDirectory(DataDir);
        SettingsBackup.Watch(File);
    }

    // StationeersMods read the file when it made the object, some time before this, so read it as it is now.
    // Reload empties the object before it reads, and every Bind saves: binding after a failed read would write the
    // defaults over the player's file. So on failure nothing is saved for this session.
    private static void ReadAgain(ConfigFile file, string path)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                if (System.IO.File.Exists(path)) file.Reload();
                return;
            }
            catch (Exception e)
            {
                if (i < 5) { System.Threading.Thread.Sleep(100); continue; }
                file.SaveOnConfigSet = false;
                Log.Error("The settings file cannot be read. Using defaults until the next start; the file is left as it is", e);
                return;
            }
        }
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
