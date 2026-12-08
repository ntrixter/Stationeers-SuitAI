using System;
using Assets.Scripts;
using Steamworks;

namespace SuitAI;

/// <summary>
/// Steam ticket checks on a dedicated server. The game skips SteamClient.Init in batch mode and never
/// starts a Steam game server, so nothing on a dedicated server can ask Steam about a player. The game's
/// own join check takes the Steam ID the client sends without checking it.
/// Suit AI starts an anonymous, unlisted Steam game server for the game's app ID and checks tickets with it.
/// </summary>
internal static class DedicatedSteam
{
    private const uint AppId = 544550; // Stationeers. Client tickets are issued for this app.

    private static bool _tried;

    /// <summary>True on a host where the Steam client is not running (a dedicated server).</summary>
    public static bool Needed => GameManager.IsBatchMode && !SteamClient.IsValid;

    public static bool Ready => SteamServer.IsValid && SteamServer.LoggedOn;

    public static string Error { get; private set; }

    public static event Action<SteamId, SteamId, AuthResponse> OnValidate;

    /// <summary>Starts once per game process. Safe to call every frame.</summary>
    public static void Start()
    {
        if (_tried || !Needed) return;
        _tried = true;
        try
        {
            var init = new SteamServerInit("rocketstation", "Stationeers")
            {
                Secure = false,          // authentication only, no VAC
                DedicatedServer = true,
                VersionString = SuitAiMod.Version,
            }.WithQueryShareGamePort();  // Steam opens no query port of its own
            SteamServer.Init(AppId, init, asyncCallbacks: false); // callbacks run on the main thread, in Pump
            SteamServer.AutomaticHeartbeats = false; // stay out of server browsers
            SteamServer.OnValidateAuthTicketResponse += (id, owner, r) => OnValidate?.Invoke(id, owner, r);
            SteamServer.OnSteamServersConnected += () => Log.Info("Steam game server logged on; dedicated-server ticket checks are ready.");
            SteamServer.OnSteamServerConnectFailure += (r, retrying) => Log.Warn($"Steam game server logon failed ({r}, retrying: {retrying}).");
            SteamServer.OnSteamServersDisconnected += r => Log.Warn($"Steam game server disconnected ({r}).");
            SteamServer.LogOnAnonymous();
            Log.Info("Dedicated server: started a Steam game server for ticket checks.");
        }
        catch (Exception e)
        {
            Error = e.Message;
            Log.Error("Dedicated server: could not start a Steam game server, so joining players' Steam IDs cannot be checked. Host-mode Suit AI is unavailable to them", e);
        }
    }

    public static void Pump()
    {
        if (!SteamServer.IsValid) return;
        try { SteamServer.RunCallbacks(); }
        catch (Exception e) { Log.Warn("Steam game server callbacks failed: " + e.Message); }
    }

    public static bool BeginAuthSession(byte[] ticket, ulong steamId) => SteamServer.BeginAuthSession(ticket, steamId);

    public static void EndAuthSession(ulong steamId)
    {
        if (SteamServer.IsValid) SteamServer.EndSession(steamId);
    }
}
