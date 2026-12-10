using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Lets a joining player's own Claude use StationMCP's game tools on the host's game, over Suit AI's encrypted
/// game-message channel (no extra port). StationMCP's local protocol is one JSON line in, one JSON line out,
/// one request per pipe connection, on \\.\pipe\StationMCP.
/// Guest: StationMCP opens that pipe only on the authoritative game, so on a client Suit AI opens it instead
/// (<see cref="McpGuestPipe"/>) and the player's usual sidecar setup works unchanged.
/// Host: <see cref="McpHostRelay"/> passes each request to the real pipe and returns the answer.
/// </summary>
internal static class McpRelayProtocol
{
    public const string PipeName = "StationMCP";
    public const int MaxRequestChars = 256 * 1024;
    public const int MaxResponseChars = 400 * 1024;   // ~1100 message parts after encryption; under SuitAiNet's cap
    public const float GuestTimeoutSeconds = 32f;      // StationMCP's own game timeout is 30 s; the sidecar waits 35 s
    public const int MaxInFlightPerPlayer = 4;
    public const int MaxHostQueue = 32;

    /// <summary>An error in StationMCP's own response shape, so the sidecar reports it like any game error.</summary>
    public static string Error(string requestLine, string code, string message)
    {
        string id = null;
        try { id = JObject.Parse(requestLine ?? "{}").Value<string>("id"); } catch { }
        return JsonConvert.SerializeObject(new { id, ok = false, error = new { code, message } });
    }

    /// <summary>One request on a StationMCP pipe of this PC. StationMCP answers within its own 30 s game timeout.</summary>
    public static string CallPipe(string pipeName, string line)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        pipe.Connect(5000);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), true, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        writer.WriteLine(line);
        return reader.ReadLine();
    }
}

/// <summary>Guest side: serves \\.\pipe\StationMCP on this PC and forwards each request to the host.</summary>
internal sealed class McpGuestPipe : IDisposable
{
    private const int Listeners = 4;

    private sealed class Pending
    {
        public int Id;
        public string Line;
        public float Deadline;
        public string Response;
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
    }

    private readonly ConcurrentQueue<Pending> _outbox = new ConcurrentQueue<Pending>();
    private readonly Dictionary<int, Pending> _inFlight = new Dictionary<int, Pending>();
    private readonly List<Thread> _threads = new List<Thread>();
    private readonly List<NamedPipeServerStream> _pipes = new List<NamedPipeServerStream>();
    private volatile bool _stopping;
    private int _nextId;
    private bool _failedLogged;

    public bool Running { get; private set; }

    public void Start()
    {
        if (Running) return;
        Running = true;
        for (int i = 0; i < Listeners; i++)
        {
            var t = new Thread(Listen) { IsBackground = true, Name = "SuitAI MCP relay pipe " + i };
            _threads.Add(t);
            t.Start();
        }
        Log.Info(@"MCP relay: serving \\.\pipe\StationMCP on this PC for the host's game.");
    }

    private void Listen()
    {
        while (!_stopping)
        {
            NamedPipeServerStream pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(McpRelayProtocol.PipeName, PipeDirection.InOut, Listeners, PipeTransmissionMode.Byte, PipeOptions.None);
                lock (_pipes) _pipes.Add(pipe);
                pipe.WaitForConnection();
                if (_stopping) break;

                using var reader = new StreamReader(pipe, new UTF8Encoding(false), true, 4096, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                var line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line)) continue;

                string response;
                if (line.Length > McpRelayProtocol.MaxRequestChars)
                    response = McpRelayProtocol.Error(line, "relay_error", "Request too large for the Suit AI relay.");
                else
                {
                    var p = new Pending { Id = Interlocked.Increment(ref _nextId), Line = line };
                    _outbox.Enqueue(p);
                    response = p.Done.Wait(TimeSpan.FromSeconds(McpRelayProtocol.GuestTimeoutSeconds + 2f))
                        ? p.Response
                        : McpRelayProtocol.Error(line, "relay_timeout", "The host did not answer through the Suit AI relay in time.");
                }
                writer.WriteLine(response);
            }
            catch (Exception e)
            {
                if (_stopping) break;
                if (!_failedLogged) { _failedLogged = true; Log.Warn("MCP relay pipe failed: " + e.Message); }
                Thread.Sleep(1000); // e.g. the pipe name is taken; do not spin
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

    /// <summary>Main thread. Sends queued requests to the host, or fails them if there is no link yet.</summary>
    public void Pump(bool linked, string notLinkedReason)
    {
        float now = Time.realtimeSinceStartup;
        while (_outbox.TryDequeue(out var p))
        {
            if (!linked) { Finish(p, McpRelayProtocol.Error(p.Line, "relay_unavailable", notLinkedReason)); continue; }
            p.Deadline = now + McpRelayProtocol.GuestTimeoutSeconds;
            _inFlight[p.Id] = p;
            SuitAiNet.SendToHost(new JObject { ["op"] = "mcp", ["id"] = p.Id, ["q"] = p.Line });
        }
        if (_inFlight.Count == 0) return;
        List<int> late = null;
        foreach (var kv in _inFlight) if (now > kv.Value.Deadline) (late ??= new List<int>()).Add(kv.Key);
        if (late == null) return;
        foreach (var id in late)
        {
            var p = _inFlight[id];
            _inFlight.Remove(id);
            Finish(p, McpRelayProtocol.Error(p.Line, "relay_timeout", "The host did not answer through the Suit AI relay in time."));
        }
    }

    /// <summary>Main thread. The host's answer to request <paramref name="id"/>.</summary>
    public void Complete(int id, string response)
    {
        if (!_inFlight.TryGetValue(id, out var p)) return;
        _inFlight.Remove(id);
        Finish(p, string.IsNullOrEmpty(response) ? McpRelayProtocol.Error(p.Line, "relay_error", "Empty answer from the host.") : response);
    }

    /// <summary>Main thread. The link to the host dropped; fail what is waiting.</summary>
    public void FailAll(string why)
    {
        foreach (var p in _inFlight.Values) Finish(p, McpRelayProtocol.Error(p.Line, "relay_unavailable", why));
        _inFlight.Clear();
    }

    private static void Finish(Pending p, string response)
    {
        p.Response = response;
        p.Done.Set();
    }

    public void Dispose()
    {
        if (!Running) return;
        _stopping = true;
        FailAll("Left the game.");
        while (_outbox.TryDequeue(out var p)) Finish(p, McpRelayProtocol.Error(p.Line, "relay_unavailable", "Left the game."));
        // Wake listeners blocked in WaitForConnection by connecting to them; then close what is left.
        for (int i = 0; i < Listeners; i++)
        {
            try { using var c = new NamedPipeClientStream(".", McpRelayProtocol.PipeName, PipeDirection.InOut); c.Connect(100); }
            catch { }
        }
        lock (_pipes) foreach (var pipe in _pipes) { try { pipe.Dispose(); } catch { } }
        foreach (var t in _threads) { try { t.Join(500); } catch { } }
        _threads.Clear();
        Running = false;
        Log.Info("MCP relay: stopped serving the pipe.");
    }
}

/// <summary>Host side: runs relayed requests against this PC's StationMCP pipe, one at a time, off the main thread.</summary>
internal static class McpHostRelay
{
    private sealed class Job
    {
        public Sender From;
        public int Id;
        public string Line;
        public bool ListGateways;
        public string Response;
    }

    private static readonly BlockingCollection<Job> Queue = new BlockingCollection<Job>(new ConcurrentQueue<Job>());
    private static readonly ConcurrentQueue<Job> Done = new ConcurrentQueue<Job>();
    private static readonly Dictionary<Sender, int> InFlight = new Dictionary<Sender, int>();
    private static Thread _worker;

    /// <summary>Main thread. A joined, encrypted player sent a request. No host-mode access is needed.</summary>
    public static void Handle(Sender from, JObject o)
    {
        int id = (int?)o["id"] ?? 0;
        var line = (string)o["q"];
        if (id == 0 || string.IsNullOrEmpty(line)) return;

        if (line.Length > McpRelayProtocol.MaxRequestChars) { Reply(from, id, McpRelayProtocol.Error(line, "relay_error", "Request too large for the Suit AI relay.")); return; }
        InFlight.TryGetValue(from, out var n);
        if (n >= McpRelayProtocol.MaxInFlightPerPlayer || Queue.Count >= McpRelayProtocol.MaxHostQueue)
        {
            Reply(from, id, McpRelayProtocol.Error(line, "relay_busy", "The host's Suit AI relay is busy. Try again."));
            return;
        }

        // Gateway reach is checked here, on the host, with the player's character on the host.
        string blocked;
        try { blocked = GatewayReach.CheckRequest(SuitCaller.Remote(from.Key), line); }
        catch (Exception e) { blocked = McpRelayProtocol.Error(line, "gateway_check_failed", "The host could not check the gateway's distance: " + e.Message); }
        if (blocked != null) { Reply(from, id, blocked); return; }

        InFlight[from] = n + 1;
        EnsureWorker();
        Queue.Add(new Job { From = from, Id = id, Line = line, ListGateways = GatewayReach.IsListGateways(line) });
    }

    /// <summary>Main thread. Sends finished answers back.</summary>
    public static void Pump()
    {
        while (Done.TryDequeue(out var j))
        {
            if (InFlight.TryGetValue(j.From, out var n)) { if (n <= 1) InFlight.Remove(j.From); else InFlight[j.From] = n - 1; }
            var r = j.Response ?? McpRelayProtocol.Error(j.Line, "relay_error", "No answer from StationMCP on the host.");
            if (j.ListGateways) r = GatewayReach.Annotate(SuitCaller.Remote(j.From.Key), r);
            if (r.Length > McpRelayProtocol.MaxResponseChars)
                r = McpRelayProtocol.Error(j.Line, "relay_error", "The answer is too large for the Suit AI relay. Ask for less at once (e.g. filter a snapshot).");
            Reply(j.From, j.Id, r);
        }
    }

    public static void Forget(Func<Sender, bool> keep)
    {
        foreach (var s in new List<Sender>(InFlight.Keys)) if (!keep(s)) InFlight.Remove(s);
    }

    private static void Reply(Sender to, int id, string response) =>
        SuitAiNet.SendToClient(to.Key, new JObject { ["op"] = "mcp-r", ["id"] = id, ["r"] = response });

    private static void EnsureWorker()
    {
        if (_worker != null && _worker.IsAlive) return;
        _worker = new Thread(Work) { IsBackground = true, Name = "SuitAI MCP host relay" };
        _worker.Start();
    }

    private static void Work()
    {
        foreach (var j in Queue.GetConsumingEnumerable())
        {
            try { j.Response = McpRelayProtocol.CallPipe(McpRelayProtocol.PipeName, j.Line); }
            catch (TimeoutException) { j.Response = McpRelayProtocol.Error(j.Line, "relay_unavailable", "StationMCP is not answering on the host (is the StationMCP mod installed and in game?)."); }
            catch (Exception e) { j.Response = McpRelayProtocol.Error(j.Line, "relay_error", "Host relay failed: " + e.Message); }
            Done.Enqueue(j);
        }
    }
}
