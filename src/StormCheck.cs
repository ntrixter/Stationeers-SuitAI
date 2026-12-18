using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Storm check without Claude: reads the Weather Station through StationMCP the same way the player's Suit AI
/// would, so the same in-game rules apply. The station must be on the data network of a StationMCP Gateway, and
/// the gateway must be in the player's reach (<see cref="GatewayReach"/>: Gateways / MaxDistance, or a passive
/// Logic Transmitter link). On the authoritative game the reach check runs here for this player; on a client the
/// request goes through this PC's StationMCP pipe (<see cref="McpGuestPipe"/>) to the host, which checks it there.
/// Weather Station Mode: 0 no storm, 1 storm incoming (NextWeatherEventTime = seconds to start), 2 in storm.
/// </summary>
internal static class StormCheck
{
    public const int WeatherStationHash = 1997212478; // StructureWeatherStation
    private const float WatchEvery = 60f, WatchEveryIncoming = 20f, WatchEveryFailed = 120f;

    public enum Kind { None, Incoming, InStorm, Failed }

    public sealed class Result
    {
        public Kind Kind;
        public float StartsAt;     // Time.time when an incoming storm starts (Kind Incoming)
        public string Station;     // "Weather Station (163073)"
        public string Why;         // Kind Failed: what is missing
        public string Gateway;     // gateway the station was read through
        public float At;           // Time.realtimeSinceStartup of the reading
    }

    public static Result Last { get; private set; }
    public static bool Running => _task != null;
    /// <summary>True when the last finished check was asked for by the player (button or hotkey), until read.</summary>
    public static bool ManualDone { get; private set; }

    private static Task<Result> _task;
    private static bool _manual;
    private static float _nextWatch;
    private static string _gatewayHint; // gateway where the station was found last time; tried first
    private static int _nextId;

    /// <summary>Main thread. Starts a check unless one is running.</summary>
    public static void Start(bool manual)
    {
        if (_task != null) { _manual |= manual; return; }
        _manual = manual;
        bool authoritative = !SuitAiNet.IsClient;
        var hint = _gatewayHint;
        _task = Task.Run(() => Run(authoritative, hint));
    }

    /// <summary>Main thread, every frame. Returns the previous result when a check just finished, else null.</summary>
    public static bool Pump(out Result previous)
    {
        previous = null;
        if (_task == null || !_task.IsCompleted) return false;
        Result r;
        try { r = _task.Result; }
        catch (Exception e) { r = Fail("Storm check failed: " + (e.InnerException ?? e).Message); }
        _task = null;
        previous = Last;
        _gatewayHint = r.Kind == Kind.Failed ? null : r.Gateway;
        r.At = Time.realtimeSinceStartup;
        if (r.Kind == Kind.Incoming) r.StartsAt = Time.time + r.StartsAt; // seconds from the reading → game time
        Last = r;
        ManualDone = _manual;
        _manual = false;
        _nextWatch = Time.realtimeSinceStartup + (r.Kind == Kind.Incoming ? WatchEveryIncoming : r.Kind == Kind.Failed ? WatchEveryFailed : WatchEvery);
        return true;
    }

    public static void ClearManual() => ManualDone = false;

    /// <summary>Main thread. The storm watch: checks again when due.</summary>
    public static void Watch(bool on)
    {
        if (!on || _task != null) return;
        if (Time.realtimeSinceStartup < _nextWatch) return;
        Start(false);
    }

    /// <summary>Short text for the header chip.</summary>
    public static string Chip()
    {
        if (Last == null) return Running ? "STORM …" : "STORM";
        switch (Last.Kind)
        {
            case Kind.None: return "NO STORM";
            case Kind.Incoming: return "STORM " + Clock(Last.StartsAt - Time.time);
            case Kind.InStorm: return "IN STORM";
            default: return "STORM ?";
        }
    }

    /// <summary>One line for a notice or the status line.</summary>
    public static string Line(Result r)
    {
        if (r == null) return "";
        switch (r.Kind)
        {
            case Kind.None: return "No storm warning  ·  " + r.Station;
            case Kind.Incoming: return "Storm incoming in " + Clock(r.StartsAt - Time.time) + "  ·  " + r.Station;
            case Kind.InStorm: return "Storm now  ·  " + r.Station;
            default: return r.Why;
        }
    }

    public static string Clock(float seconds)
    {
        int s = Mathf.Max(0, Mathf.CeilToInt(seconds));
        return (s / 60).ToString(CultureInfo.InvariantCulture) + ":" + (s % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    private static Result Fail(string why) => new Result { Kind = Kind.Failed, Why = why };

    // ---------- worker thread ----------

    private sealed class Station
    {
        public string Name;
        public double Mode, Next, Power, On, Error;
        public bool HasMode;
        public bool Working => HasMode && On > 0 && Power > 0 && Error == 0; // on, powered, no error
    }

    private static Result Run(bool authoritative, string hint)
    {
        var stations = new List<Station>();
        string lastError = null;

        // The gateway where the station was last found first: one request instead of a full scan.
        if (hint != null && Snapshot(authoritative, hint, stations, ref lastError) && stations.Any(s => s.Working))
            return Decide(stations, hint);

        stations.Clear();
        var list = Call(authoritative, "list_gateways", new JObject(), out var err);
        if (list == null) return Fail(err);
        var gateways = (list["gateways"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
        if (gateways.Count == 0) return Fail("No StationMCP Gateway in this game.");

        string found = null;
        int reachable = 0;
        foreach (var g in gateways)
        {
            var id = Str(g["gateway_id"]);
            if (string.IsNullOrEmpty(id)) continue;
            if (g["in_reach"]?.Type == JTokenType.Boolean && !(bool)g["in_reach"]) continue;
            if (g["available"]?.Type == JTokenType.Boolean && !(bool)g["available"]) continue;
            int before = stations.Count;
            if (!Snapshot(authoritative, id, stations, ref lastError)) continue;
            reachable++;
            if (stations.Count > before && found == null) found = id;
            if (stations.Skip(before).Any(s => s.Working)) { found = id; break; }
        }
        if (reachable == 0)
            return Fail(lastError ?? "No StationMCP Gateway in reach. Move closer, or link your suit, tablet or belt to a passive Logic Transmitter on a gateway's network.");
        if (stations.Count == 0) return Fail("No Weather Station on the network of a gateway in reach.");
        return Decide(stations, found);
    }

    private static Result Decide(List<Station> stations, string gateway)
    {
        var working = stations.Where(s => s.Working).ToList();
        if (working.Count == 0)
        {
            var s = stations[0];
            string what = !s.HasMode ? "cannot be read" : s.Error != 0 ? "has an error" : s.On == 0 ? "is off" : "has no power";
            return Fail($"{s.Name} {what}.");
        }
        var best = working.OrderByDescending(s => s.Mode).First();
        var r = new Result { Station = best.Name, Gateway = gateway };
        if (best.Mode >= 2) r.Kind = Kind.InStorm;
        else if (best.Mode >= 1)
        {
            r.Kind = Kind.Incoming;
            r.StartsAt = (float)best.Next; // seconds from now; made game time in Pump
        }
        else r.Kind = Kind.None;
        return r;
    }

    // network_snapshot of one gateway, Weather Stations only. False when the gateway refused (e.g. out of reach).
    private static bool Snapshot(bool authoritative, string gatewayId, List<Station> into, ref string lastError)
    {
        var p = new JObject
        {
            ["gateway_id"] = gatewayId,
            ["prefab_hash"] = WeatherStationHash,
            ["logic_types"] = new JArray("Mode", "NextWeatherEventTime", "Power", "On", "Error"),
        };
        var res = Call(authoritative, "network_snapshot", p, out var err);
        if (res == null) { lastError = err; return false; }
        foreach (var d in (res["devices"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var dev = d["device"] as JObject;
            if (dev == null) continue;
            var hash = Str(dev["prefab_hash"]);
            var prefab = Str(dev["prefab_name"]);
            if (hash != WeatherStationHash.ToString(CultureInfo.InvariantCulture) && prefab != "StructureWeatherStation") continue;
            var s = new Station { Name = $"{Str(dev["display_name"]) ?? "Weather Station"} ({Str(dev["reference_id"])})" };
            foreach (var v in (d["logic_values"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                if (v["ok"]?.Type == JTokenType.Boolean && !(bool)v["ok"]) continue;
                var t = v["value"];
                if (t == null || (t.Type != JTokenType.Float && t.Type != JTokenType.Integer)) continue;
                double x = (double)t;
                switch (Str(v["logic_type"]))
                {
                    case "Mode": s.Mode = x; s.HasMode = true; break;
                    case "NextWeatherEventTime": s.Next = x; break;
                    case "Power": s.Power = x; break;
                    case "On": s.On = x; break;
                    case "Error": s.Error = x; break;
                }
            }
            into.Add(s);
        }
        return true;
    }

    // One StationMCP request with this player's gateway rules. Returns the result object, or null with an error.
    private static JObject Call(bool authoritative, string method, JObject args, out string error)
    {
        error = null;
        var line = JsonConvert.SerializeObject(new JObject
        {
            ["id"] = "suitai-storm-" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture),
            ["method"] = method,
            ["params"] = args,
        }, Formatting.None);
        string response;
        try
        {
            if (authoritative)
            {
                // Same check as this player's Suit AI gets on its gateway pipe.
                var blocked = GatewayPipe.RunOnMain(() => GatewayReach.CheckRequest(SuitCaller.Me, line),
                    McpRelayProtocol.Error(line, "gateway_check_failed", "Suit AI could not check the gateway's distance."));
                if (blocked != null) return Parse(blocked, out error);
            }
            // Host: StationMCP itself. Client: Suit AI's relay pipe, checked on the host for this player.
            response = McpRelayProtocol.CallPipe(McpRelayProtocol.PipeName, line);
            if (authoritative && method == "list_gateways")
            {
                var raw = response;
                response = GatewayPipe.RunOnMain(() => GatewayReach.Annotate(SuitCaller.Me, raw), raw);
            }
        }
        catch (TimeoutException)
        {
            error = authoritative
                ? "StationMCP is not answering (is the StationMCP mod installed?)."
                : "No link to the host's game for game tools yet.";
            return null;
        }
        catch (Exception e)
        {
            error = "Storm check failed: " + e.Message;
            return null;
        }
        return Parse(response, out error);
    }

    // A field as text: a plain value, or the name of an object such as a logic type ({id, name}). Never throws.
    private static string Str(JToken t)
    {
        if (t == null || t.Type == JTokenType.Null) return null;
        if (t is JObject o) return Str(o["name"]) ?? Str(o["display_name"]);
        if (t is JValue v) return Convert.ToString(v.Value, CultureInfo.InvariantCulture);
        return t.ToString(Formatting.None);
    }

    private static JObject Parse(string response, out string error)
    {
        error = null;
        if (string.IsNullOrEmpty(response)) { error = "No answer from StationMCP."; return null; }
        try
        {
            var o = JObject.Parse(response);
            if ((bool?)o["ok"] == true) return o["result"] as JObject ?? new JObject();
            error = Str((o["error"] as JObject)?["message"]) ?? Str(o["error"]) ?? "StationMCP refused the request.";
            return null;
        }
        catch (Exception e)
        {
            error = "Bad answer from StationMCP: " + e.Message;
            return null;
        }
    }
}
