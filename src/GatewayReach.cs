using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Motherboards;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// How far from a StationMCP Gateway a player's Suit AI can use it (Gateways / MaxDistance in the mod settings,
/// 0 = no limit). A player whose worn suit, held tablet or laptop, or belt is linked to a powered Logic Transmitter
/// in Passive mode on the gateway's data network reaches it from anywhere: the game's wireless link has no range.
/// Checked on the authoritative game, main thread, for every player's Suit AI: the host's own and HOST PC players
/// through <see cref="GatewayPipe"/>, MY PC players in <see cref="McpHostRelay"/>, and the device chip tools.
/// Other StationMCP clients are not limited.
/// </summary>
internal static class GatewayReach
{
    private const string GatewayType = "StationMCP.StationMcpGateway";

    public static float MaxDistance => Mathf.Max(0f, SuitAiConfig.GatewayMaxDistance?.Value ?? 0f);

    /// <summary>True when this game checks reach: a limit is set and this is the authoritative game.</summary>
    public static bool On => MaxDistance > 0f && !SuitAiNet.IsClient;

    public sealed class Info
    {
        public bool InReach;
        public float? Distance; // metres; null when the player has no character
        public bool Wireless;
    }

    public static Thing FindGateway(long id)
    {
        var t = Referencable.Find<Thing>(id);
        return t != null && t.GetType().FullName == GatewayType ? t : null;
    }

    public static Info Measure(SuitCaller c, Thing gw)
    {
        var me = SuitApi.CallerHuman(c);
        // A dedicated server's own Suit AI has no character and is not limited; anyone else needs one.
        if (me == null) return new Info { InReach = c.Local && Assets.Scripts.GameManager.IsBatchMode };
        float d = Vector3.Distance(me.transform.position, gw.transform.position);
        if (d <= MaxDistance) return new Info { InReach = true, Distance = d };
        if (Linked(me, gw)) return new Info { InReach = true, Distance = d, Wireless = true };
        return new Info { InReach = false, Distance = d };
    }

    // The player's worn suit, either hand or belt, linked to a powered passive Logic Transmitter on the gateway's networks.
    private static bool Linked(Human me, Thing gw)
    {
        if (!(gw is LogicUnitBase unit)) return false;
        var mine = new HashSet<Thing>();
        foreach (var t in new Thing[] { me.SuitSlot?.Get(), me.LeftHandSlot?.Get(), me.RightHandSlot?.Get(), me.ToolbeltSlot?.Get() })
            if (t != null) mine.Add(t);
        if (mine.Count == 0) return false;
        foreach (var net in new[] { unit.InputNetwork1, unit.OutputNetwork1 })
        {
            var list = net?.DataDeviceList;
            if (list == null) continue;
            foreach (var d in list.ToList())
                if (d is LogicTransmitter tx && !tx.IsActiveTransmitter && tx.Powered && tx.CurrentDevice is Thing linked && mine.Contains(linked))
                    return true;
        }
        return false;
    }

    public static string Why(Thing gw, Info i) =>
        i.Distance == null
            ? $"Gateway {gw.DisplayName} ({gw.ReferenceId}) is out of reach: you have no character in the game right now."
            : $"Gateway {gw.DisplayName} ({gw.ReferenceId}) is out of reach right now: you are {i.Distance.Value.ToString("0", CultureInfo.InvariantCulture)} m away and this game allows {MaxDistance.ToString("0", CultureInfo.InvariantCulture)} m. " +
              "Move closer, or link your worn suit, a tablet or laptop in your hand, or your belt to a powered Logic Transmitter in Passive mode on that gateway's network.";

    /// <summary>Device chip tools: throws when the gateway is out of reach.</summary>
    public static void Require(SuitCaller c, Thing gw)
    {
        if (!On) return;
        var i = Measure(c, gw);
        if (!i.InReach) throw new SuitApi.ToolError(Why(gw, i));
    }

    public static bool IsListGateways(string line)
    {
        try { return (string)JObject.Parse(line)["method"] == "list_gateways"; }
        catch { return false; }
    }

    /// <summary>
    /// Main thread. A StationMCP request line from caller c: an error answer when its gateway is out of reach,
    /// else null to pass it on. Reads gateway_id the way StationMCP does, so both see the same gateway.
    /// </summary>
    public static string CheckRequest(SuitCaller c, string line)
    {
        if (!On) return null;
        JObject req;
        try { req = JObject.Parse(line); }
        catch { return null; } // StationMCP refuses it too
        if (!(req["params"] is JObject p)) return null;
        var token = p["gateway_id"];
        var text = token?.Type == JTokenType.String ? token.Value<string>() : token?.ToString(Formatting.None);
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null; // StationMCP refuses it too
        var gw = FindGateway(id);
        if (gw == null) return null; // StationMCP answers "not found"
        var info = Measure(c, gw);
        return info.InReach ? null : McpRelayProtocol.Error(line, "gateway_out_of_reach", Why(gw, info));
    }

    /// <summary>Main thread. Adds in_reach and distance_m to each gateway in a list_gateways answer.</summary>
    public static string Annotate(SuitCaller c, string response)
    {
        if (!On || string.IsNullOrEmpty(response)) return response;
        try
        {
            var o = JObject.Parse(response);
            if (!(o["result"] is JObject result) || !(result["gateways"] is JArray list)) return response;
            foreach (var g in list.OfType<JObject>())
            {
                if (!long.TryParse((string)g["gateway_id"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) continue;
                var gw = FindGateway(id);
                if (gw == null) continue;
                var i = Measure(c, gw);
                g["in_reach"] = i.InReach;
                if (i.Distance != null) g["distance_m"] = Math.Round(i.Distance.Value, 1);
                if (i.Wireless) g["reach"] = "wireless link";
            }
            result["max_distance_m"] = MaxDistance;
            return o.ToString(Formatting.None);
        }
        catch { return response; }
    }
}

/// <summary>
/// One Suit AI's own StationMCP pipe (\\.\pipe\SuitAI-gw-...). The sidecar Suit AI starts for that player's Claude
/// talks to it (--pipe), so each request is checked against <see cref="GatewayReach"/> for that player on the main
/// thread, then passed on to StationMCP's pipe. Works the same for Claude Code and Antigravity.
/// </summary>
internal sealed class GatewayPipe : IDisposable
{
    private const int Listeners = 4;
    private const int MainWaitMs = 30000;

    // Work for the main thread from the pipe threads; run by Pump.
    private static readonly ConcurrentQueue<Action> Main = new ConcurrentQueue<Action>();

    private readonly SuitCaller _caller;
    private readonly List<Thread> _threads = new List<Thread>();
    private readonly List<NamedPipeServerStream> _pipes = new List<NamedPipeServerStream>();
    private volatile bool _stopping;
    private bool _failedLogged;

    public string Name { get; }
    public string Upstream { get; }

    public GatewayPipe(SuitCaller caller, string upstream)
    {
        _caller = caller;
        Upstream = upstream;
        Name = "SuitAI-gw-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        for (int i = 0; i < Listeners; i++)
        {
            var t = new Thread(Listen) { IsBackground = true, Name = "SuitAI gateway pipe " + i };
            _threads.Add(t);
            t.Start();
        }
    }

    /// <summary>Main thread, every frame.</summary>
    public static void Pump()
    {
        while (Main.TryDequeue(out var a)) a();
    }

    private void Listen()
    {
        while (!_stopping)
        {
            NamedPipeServerStream pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, Listeners, PipeTransmissionMode.Byte, PipeOptions.None);
                lock (_pipes) _pipes.Add(pipe);
                pipe.WaitForConnection();
                if (_stopping) break;

                using var reader = new StreamReader(pipe, new UTF8Encoding(false), true, 4096, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                var line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line)) continue;
                writer.WriteLine(Answer(line));
            }
            catch (Exception e)
            {
                if (_stopping) break;
                if (!_failedLogged) { _failedLogged = true; Log.Warn("Gateway pipe failed: " + e.Message); }
                Thread.Sleep(500);
            }
            finally
            {
                if (pipe != null)
                {
                    lock (_pipes) _pipes.Remove(pipe);
                    try { pipe.Dispose(); } catch { }
                }
            }
        }
    }

    private string Answer(string line)
    {
        if (line.Length > McpRelayProtocol.MaxRequestChars)
            return McpRelayProtocol.Error(line, "relay_error", "Request too large.");
        try
        {
            // A failed check refuses the request rather than letting it through.
            var blocked = OnMain(() => GatewayReach.CheckRequest(_caller, line),
                McpRelayProtocol.Error(line, "gateway_check_failed", "Suit AI could not check the gateway's distance."));
            if (blocked != null) return blocked;
            var response = McpRelayProtocol.CallPipe(Upstream, line);
            if (GatewayReach.IsListGateways(line)) response = OnMain(() => GatewayReach.Annotate(_caller, response), response);
            return response ?? McpRelayProtocol.Error(line, "relay_error", "No answer from StationMCP.");
        }
        catch (TimeoutException)
        {
            return McpRelayProtocol.Error(line, "relay_unavailable", "StationMCP or the game is not answering (is the StationMCP mod installed and a world loaded?).");
        }
        catch (Exception e)
        {
            return McpRelayProtocol.Error(line, "relay_error", "Suit AI gateway pipe failed: " + e.Message);
        }
    }

    /// <summary>Off the main thread: runs f on the main thread (<see cref="Pump"/>) and waits. Fallback on an exception.</summary>
    public static string RunOnMain(Func<string> f, string fallback) => OnMain(f, fallback);

    // Runs f on the main thread and waits for it. On an exception the fallback is returned.
    private static string OnMain(Func<string> f, string fallback)
    {
        string result = fallback;
        var done = new ManualResetEventSlim(false);
        Main.Enqueue(() =>
        {
            try { result = f(); }
            catch (Exception e) { Log.Warn("Gateway check failed: " + e.Message); }
            finally { done.Set(); }
        });
        if (!done.Wait(MainWaitMs)) throw new TimeoutException();
        return result;
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        // Wake listeners blocked in WaitForConnection by connecting to them; then close what is left.
        for (int i = 0; i < Listeners; i++)
        {
            try { using var c = new NamedPipeClientStream(".", Name, PipeDirection.InOut); c.Connect(100); }
            catch { }
        }
        lock (_pipes) foreach (var pipe in _pipes) { try { pipe.Dispose(); } catch { } }
        foreach (var t in _threads) { try { t.Join(500); } catch { } }
        _threads.Clear();
    }
}
