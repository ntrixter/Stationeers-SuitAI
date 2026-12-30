using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.Networking;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Networking;

namespace SuitAI;

/// <summary>
/// The one network message Suit AI adds. It carries a slice of a JSON payload; <see cref="SuitAiNet"/>
/// splits and joins them because the game caps a message at 1400 bytes.
/// Both players need the mod: a game without it cannot decode this message type.
/// </summary>
public sealed class SuitAiNetMessage : MessageBase<SuitAiNetMessage>
{
    public const byte TypeIndex = 249; // the game uses 0..148

    public int Id;
    public ushort Part;
    public ushort Count;
    public string Data;


    public override void Serialize(RocketBinaryWriter writer)
    {
        writer.WriteInt32(Id);
        writer.WriteUInt16(Part);
        writer.WriteUInt16(Count);
        writer.WriteString(Data);
    }

    public override void Deserialize(RocketBinaryReader reader)
    {
        Id = reader.ReadInt32();
        Part = reader.ReadUInt16();
        Count = reader.ReadUInt16();
        Data = reader.ReadString();
        SuitAiNet.Receive(PacketSender.Current, Id, Part, Count, Data);
    }
}

internal static class SuitAiNet
{
    private const int PartChars = 380; // ≤ 1140 UTF-8 bytes, under the 1400-byte cap with headers

    private sealed class Pending { public string[] Parts; public int Have; public float Started; }

    private static readonly ConcurrentQueue<(Sender sender, string json)> Inbox = new ConcurrentQueue<(Sender, string)>();
    private static readonly Dictionary<(Sender, int), Pending> Partial = new Dictionary<(Sender, int), Pending>();
    private static readonly object Lock = new object();
    private static int _nextId = new Random().Next();
    private const int MaxParts = 2000;         // ~760 KB per payload
    private const int MaxPartialPerSender = 16;

    // Encryption: one session per client on the host, one session on a client. See CryptoSession.
    private static CryptoSession _clientSession;
    private static readonly Dictionary<long, CryptoSession> HostSessions = new Dictionary<long, CryptoSession>();
    private static readonly Dictionary<long, float> LastKeyNeeded = new Dictionary<long, float>();

    // Suit AI version each client reported in its key message (0.3.0+); missing = older.
    private static readonly Dictionary<long, string> ClientVersions = new Dictionary<long, string>();
    public const string OlderVersion = "older than 0.3.0";

    public static string ClientVersion(long connectionId) => ClientVersions.TryGetValue(connectionId, out var v) ? v : null;

    /// <summary>Host: an encrypted session with this connection exists, so messages to it are delivered.</summary>
    public static bool HasSession(long connectionId) => HostSessions.ContainsKey(connectionId);

    // The only messages that travel in plain text: the key exchange itself.
    private static bool IsKeyExchange(JObject o)
    {
        var op = (string)o["op"];
        return op == "key" || op == "key-needed";
    }

    public static bool ClientEncrypted => _clientSession != null;
    public static void SetClientSession(CryptoSession s) => _clientSession = s;

    /// <summary>Host: a client sent its public key. Start a new session for that connection and send the keys back.</summary>
    public static bool AcceptClientKey(Sender from, JObject o)
    {
        CryptoSession session;
        string sealedKeys;
        try { session = CryptoSession.HostAccept(o["pub"] as JObject ?? new JObject(), out sealedKeys); }
        catch (Exception e) { Log.Warn($"Bad key from {from}: {e.Message}"); return false; }
        HostSessions[from.Key] = session;
        var mv = (string)o["mv"] ?? OlderVersion;
        if (ClientVersion(from.Key) != mv && mv != SuitAiMod.Version)
            Log.Warn($"Player via {from} has Suit AI {mv}; this host has {SuitAiMod.Version}. They need the same version.");
        ClientVersions[from.Key] = mv;
        Send(new JObject { ["op"] = "key", ["k"] = sealedKeys, ["mv"] = SuitAiMod.Version }, from.Key);
        return true;
    }

    public static void ForgetHostSessions(Func<long, bool> keep)
    {
        foreach (var k in new List<long>(HostSessions.Keys)) if (!keep(k)) { HostSessions.Remove(k); LastKeyNeeded.Remove(k); }
        foreach (var k in new List<long>(ClientVersions.Keys)) if (!keep(k)) ClientVersions.Remove(k);
    }

    public static bool IsHost => NetworkManager.IsServer;
    public static bool IsClient => NetworkManager.IsClient;

    internal static void Receive(Sender sender, int id, int part, int count, string data)
    {
        if (count <= 0 || part >= count || count > MaxParts) return;
        if (count == 1) { Inbox.Enqueue((sender, data)); return; }
        lock (Lock)
        {
            var key = (sender, id);
            if (!Partial.TryGetValue(key, out var p))
            {
                int open = 0;
                foreach (var k in Partial.Keys) if (k.Item1.Equals(sender)) open++;
                if (open >= MaxPartialPerSender) return;
                Partial[key] = p = new Pending { Parts = new string[count], Started = UnityEngine.Time.realtimeSinceStartup };
            }
            if (p.Parts.Length != count || p.Parts[part] != null) return;
            p.Parts[part] = data ?? "";
            if (++p.Have < count) return;
            Partial.Remove(key);
            Inbox.Enqueue((sender, string.Concat(p.Parts)));
        }
    }

    /// <summary>Drains complete payloads on the main thread.</summary>
    public static void Pump(Action<Sender, JObject> handler)
    {
        while (Inbox.TryDequeue(out var item))
        {
            JObject o;
            try { o = JObject.Parse(item.json); }
            catch (Exception e) { Log.Warn("Bad network payload: " + e.Message); continue; }
            o = Unseal(item.sender, o);
            if (o == null) continue;
            try { handler(item.sender, o); }
            catch (Exception e) { Log.Error("Network payload handling failed", e); }
        }
        lock (Lock)
        {
            if (Partial.Count == 0) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            var stale = new List<(Sender, int)>();
            foreach (var kv in Partial) if (now - kv.Value.Started > 30f) stale.Add(kv.Key);
            foreach (var k in stale) Partial.Remove(k);
        }
    }

    // Opens an encrypted payload. Plain text gets through only for the key exchange.
    private static JObject Unseal(Sender sender, JObject o)
    {
        if ((string)o["op"] != "enc") return IsKeyExchange(o) ? o : null;

        CryptoSession session;
        if (IsHost) HostSessions.TryGetValue(sender.Key, out session);
        else session = _clientSession;
        var inner = session?.Open(o);
        if (inner != null) return inner;

        // Host: no session or a bad message. Ask the client to start over (at most every 2 seconds).
        if (IsHost && sender.Known)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!LastKeyNeeded.TryGetValue(sender.Key, out var last) || now - last > 2f)
            {
                LastKeyNeeded[sender.Key] = now;
                Send(new JObject { ["op"] = "key-needed" }, sender.Key);
            }
        }
        return null;
    }

    public static void Clear()
    {
        while (Inbox.TryDequeue(out _)) { }
        lock (Lock) Partial.Clear();
        _clientSession = null;
        HostSessions.Clear();
        LastKeyNeeded.Clear();
        ClientVersions.Clear();
    }

    /// <summary>Encrypted once a session exists. Without one, only the key exchange is sent.</summary>
    public static void SendToHost(JObject payload)
    {
        if (_clientSession != null) Send(_clientSession.Seal(payload), null);
        else if (IsKeyExchange(payload)) Send(payload, null);
    }

    public static void SendToClient(long connectionId, JObject payload)
    {
        if (HostSessions.TryGetValue(connectionId, out var session)) Send(session.Seal(payload), connectionId);
        else if (IsKeyExchange(payload)) Send(payload, connectionId);
    }

    private static void Send(JObject payload, long? connectionId)
    {
        var json = payload.ToString(Formatting.None);
        var parts = new List<string>();
        for (int i = 0; i < json.Length;)
        {
            int len = Math.Min(PartChars, json.Length - i);
            if (len < json.Length - i && char.IsHighSurrogate(json[i + len - 1])) len--;
            parts.Add(json.Substring(i, len));
            i += len;
        }
        if (parts.Count == 0) parts.Add("");
        if (parts.Count > ushort.MaxValue) { Log.Warn("Network payload too large, dropped."); return; }

        int id = ++_nextId;
        for (int p = 0; p < parts.Count; p++)
        {
            var msg = new SuitAiNetMessage { Id = id, Part = (ushort)p, Count = (ushort)parts.Count, Data = parts[p] };
            try
            {
                if (connectionId.HasValue) NetworkServer.SendToClient(msg, NetworkChannel.GeneralTraffic, connectionId.Value);
                else msg.SendToServer();
            }
            catch (Exception e) { Log.Warn("Network send failed: " + e.Message); return; }
        }
    }
}

// The game maps message types to a fixed byte table. These patches add Suit AI's type at index 249.
// Both the table lookups and their callers are patched, in case the small lookups are inlined.
// LaunchPad's networking replaces the two callers as well, once any mod uses it. Every prefix runs, even after one skips
// the original, so ours go last and do nothing when the byte was already read or written. Otherwise nobody can join.
[HarmonyPatch(typeof(MessageFactory), nameof(MessageFactory.GetTypeFromIndex))]
internal static class GetTypeFromIndexPatch
{
    private static bool Prefix(byte index, ref Type __result)
    {
        if (index != SuitAiNetMessage.TypeIndex) return true;
        __result = typeof(SuitAiNetMessage);
        return false;
    }
}

[HarmonyPatch(typeof(MessageFactory), nameof(MessageFactory.GetIndexFromType))]
internal static class GetIndexFromTypePatch
{
    private static bool Prefix(Type type, ref byte __result)
    {
        if (type != typeof(SuitAiNetMessage)) return true;
        __result = SuitAiNetMessage.TypeIndex;
        return false;
    }
}

[HarmonyPatch(typeof(RocketBinaryReader), nameof(RocketBinaryReader.ReadMessageType))]
internal static class ReadMessageTypePatch
{
    [HarmonyPriority(Priority.Last)]
    private static bool Prefix(RocketBinaryReader __instance, ref Type __result, bool __runOriginal)
    {
        if (!__runOriginal) return false;
        byte index = __instance.ReadByte();
        __result = index == SuitAiNetMessage.TypeIndex ? typeof(SuitAiNetMessage) : MessageFactory.GetTypeFromIndex(index);
        return false;
    }
}

[HarmonyPatch(typeof(RocketBinaryWriter), nameof(RocketBinaryWriter.WriteMessageType))]
internal static class WriteMessageTypePatch
{
    [HarmonyPriority(Priority.Last)]
    private static bool Prefix(RocketBinaryWriter __instance, Type value, bool __runOriginal)
    {
        if (!__runOriginal) return false;
        if (value != typeof(SuitAiNetMessage)) return true;
        __instance.WriteByte(SuitAiNetMessage.TypeIndex);
        return false;
    }
}

