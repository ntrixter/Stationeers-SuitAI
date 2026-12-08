using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace SuitAI;

/// <summary>
/// Host side. Every player whose Steam ID was verified here, with the name and time last seen, so the
/// players menu can list them while they are offline. Host mode itself lives in AllowedSteamIds.
/// Stored in BepInEx\config\SuitAI\players.json.
/// </summary>
internal static class SuitAiPlayers
{
    public sealed class Known
    {
        public ulong SteamId;
        public string Name;
        public DateTime LastSeen;
    }

    private static Dictionary<ulong, Known> _known;

    private static string FilePath => Path.Combine(SuitAiConfig.DataDir, "players.json");

    private static Dictionary<ulong, Known> Map
    {
        get
        {
            if (_known != null) return _known;
            _known = new Dictionary<ulong, Known>();
            try
            {
                if (File.Exists(FilePath))
                    foreach (var k in JsonConvert.DeserializeObject<List<Known>>(File.ReadAllText(FilePath)) ?? new List<Known>())
                        if (k != null && k.SteamId != 0) _known[k.SteamId] = k;
            }
            catch (Exception e) { Log.Warn("Could not read players.json: " + e.Message); }
            return _known;
        }
    }

    public static void Seen(ulong steamId, string name)
    {
        if (steamId == 0) return;
        if (!Map.TryGetValue(steamId, out var k)) Map[steamId] = k = new Known { SteamId = steamId };
        if (!string.IsNullOrEmpty(name)) k.Name = name;
        k.LastSeen = DateTime.Now;
        Save();
        SuitAiAccess.Changed();
    }

    /// <summary>Removes a player from the list and turns host mode off for them.</summary>
    public static void Forget(ulong steamId)
    {
        SuitAiAccess.SetHostMode(steamId, false);
        if (Map.Remove(steamId)) Save();
        SuitAiAccess.Changed();
    }

    /// <summary>Known players plus allow-list entries never seen here (added in the config by hand).</summary>
    public static List<Known> All()
    {
        var list = Map.Values.ToList();
        foreach (var id in SuitAiAccess.Whitelist)
            if (!Map.ContainsKey(id)) list.Add(new Known { SteamId = id });
        return list;
    }

    private static void Save()
    {
        try { File.WriteAllText(FilePath, JsonConvert.SerializeObject(Map.Values.OrderBy(k => k.SteamId).ToList(), Formatting.Indented)); }
        catch (Exception e) { Log.Warn("Could not save players.json: " + e.Message); }
    }
}
