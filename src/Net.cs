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

    [ThreadStatic] internal static long CurrentSender;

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
        SuitAiNet.Receive(CurrentSender, Id, Part, Count, Data);
    }
}

internal static class SuitAiNet
{
    private const int PartChars = 380; // ≤ 1140 UTF-8 bytes, under the 1400-byte cap with headers

    private sealed class Pending { public string[] Parts; public int Have; public float Started; }

    private static readonly ConcurrentQueue<(long sender, string json)> Inbox = new ConcurrentQueue<(long, string)>();
    private static readonly Dictionary<(long, int), Pending> Partial = new Dictionary<(long, int), Pending>();
    private static readonly object Lock = new object();
    private static int _nextId = new Random().Next();

    public static bool IsHost => NetworkManager.IsServer;
    public static bool IsClient => NetworkManager.IsClient;

    internal static void Receive(long sender, int id, int part, int count, string data)
    {
        if (count <= 0 || part >= count) return;
        if (count == 1) { Inbox.Enqueue((sender, data)); return; }
        lock (Lock)
        {
            var key = (sender, id);
            if (!Partial.TryGetValue(key, out var p))
                Partial[key] = p = new Pending { Parts = new string[count], Started = UnityEngine.Time.realtimeSinceStartup };
            if (p.Parts.Length != count || p.Parts[part] != null) return;
            p.Parts[part] = data ?? "";
            if (++p.Have < count) return;
            Partial.Remove(key);
            Inbox.Enqueue((sender, string.Concat(p.Parts)));
        }
    }

    /// <summary>Drains complete payloads on the main thread.</summary>
    public static void Pump(Action<long, JObject> handler)
    {
        while (Inbox.TryDequeue(out var item))
        {
            JObject o;
            try { o = JObject.Parse(item.json); }
            catch (Exception e) { Log.Warn("Bad network payload: " + e.Message); continue; }
            try { handler(item.sender, o); }
            catch (Exception e) { Log.Error("Network payload handling failed", e); }
        }
        lock (Lock)
        {
            if (Partial.Count == 0) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            var stale = new List<(long, int)>();
            foreach (var kv in Partial) if (now - kv.Value.Started > 30f) stale.Add(kv.Key);
            foreach (var k in stale) Partial.Remove(k);
        }
    }

    public static void Clear()
    {
        while (Inbox.TryDequeue(out _)) { }
        lock (Lock) Partial.Clear();
    }

    /// <summary>
    /// The game passes its own host id, not the sender's, when it delivers a client's message,
    /// so every client payload carries the sender's client id ("cid").
    /// </summary>
    public static void SendToHost(JObject payload)
    {
        payload["cid"] = NetworkManager.LocalClientId.ToString();
        Send(payload, null);
    }

    public static void SendToClient(long connectionId, JObject payload) => Send(payload, connectionId);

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
    private static bool Prefix(RocketBinaryReader __instance, ref Type __result)
    {
        byte index = __instance.ReadByte();
        __result = index == SuitAiNetMessage.TypeIndex ? typeof(SuitAiNetMessage) : MessageFactory.GetTypeFromIndex(index);
        return false;
    }
}

[HarmonyPatch(typeof(RocketBinaryWriter), nameof(RocketBinaryWriter.WriteMessageType))]
internal static class WriteMessageTypePatch
{
    private static bool Prefix(RocketBinaryWriter __instance, Type value)
    {
        if (value != typeof(SuitAiNetMessage)) return true;
        __instance.WriteByte(SuitAiNetMessage.TypeIndex);
        return false;
    }
}

// Records which connection a message came from, so the host knows which player sent it.
[HarmonyPatch(typeof(NetworkBase), nameof(NetworkBase.DeserializeReceivedData))]
internal static class DeserializeReceivedDataPatch
{
    private static void Prefix(long hostId) => SuitAiNetMessage.CurrentSender = hostId;
}
