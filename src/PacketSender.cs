using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Assets.Scripts.Networking;
using HarmonyLib;
using Steamworks;
using Steamworks.Data;

namespace SuitAI;

/// <summary>
/// Who a received packet really came from, as the transport reports it (not what the packet claims).
/// Steam P2P: the sender's Steam ID, verified by Steam. IP (RakNet): the RakNet connection GUID.
/// Key 0 means unknown; the host refuses those.
/// </summary>
public readonly struct Sender : IEquatable<Sender>
{
    public readonly long Key;
    public readonly bool SteamP2P;

    public Sender(long key, bool steamP2P) { Key = key; SteamP2P = steamP2P; }

    public bool Known => Key != 0;
    public bool Equals(Sender o) => Key == o.Key && SteamP2P == o.SteamP2P;
    public override bool Equals(object o) => o is Sender s && Equals(s);
    public override int GetHashCode() => Key.GetHashCode() * 2 + (SteamP2P ? 1 : 0);
    public override string ToString() => (SteamP2P ? "p2p:" : "ip:") + Key;
}

internal static class PacketSender
{
    // The game reads one packet, then dispatches it, on the main thread, inside ReceiveEvents.
    [ThreadStatic] private static Sender _current;
    [ThreadStatic] private static bool _readP2P;

    public static Sender Current => _current;
    public static bool Hooked { get; private set; }

    public static void Begin() { _current = default; _readP2P = false; }
    public static void Set(long key) => _current = new Sender(key, _readP2P);
    public static void Clear() => _current = default;
    public static void NoteP2PRead(bool got) => _readP2P = got;
    public static void MarkHooked() => Hooked = true;
}

[HarmonyPatch(typeof(NetworkManager), "ReceiveEvents")]
internal static class ReceiveEventsPatch
{
    private static void Prefix() => PacketSender.Begin();

    // NetworkManager passes its own _hostId, not the sender, to HandleGeneralTraffic. The real sender is a
    // local (Steam ID for P2P, RakNet GUID for IP) assigned from Packet.Guid.G. Record that local around the call.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        var guidField = AccessTools.TypeByName("Brutal.RakNetApi.RakNetGUID")?.GetField("G");
        var handle = AccessTools.Method(typeof(NetworkManager), "HandleGeneralTraffic");

        CodeInstruction load = null;
        for (int i = 0; i + 1 < list.Count && load == null; i++)
            if (guidField != null && list[i].LoadsField(guidField)) load = ToLoad(list[i + 1]);

        if (load == null || handle == null)
        {
            Log.Error("Suit AI could not find the packet sender in NetworkManager.ReceiveEvents. Remote players are refused.");
            return list;
        }

        var set = AccessTools.Method(typeof(PacketSender), nameof(PacketSender.Set));
        var clear = AccessTools.Method(typeof(PacketSender), nameof(PacketSender.Clear));
        int patched = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (!list[i].Calls(handle)) continue;
            // The call's own arguments are already on the stack; ldloc + Set(long) leaves it unchanged.
            var before = new[] { load.Clone(), new CodeInstruction(OpCodes.Call, set) };
            list.InsertRange(i, before);
            i += before.Length;
            list.Insert(i + 1, new CodeInstruction(OpCodes.Call, clear));
            i++;
            patched++;
        }
        if (patched == 0)
        {
            Log.Error("Suit AI found no HandleGeneralTraffic call in ReceiveEvents. Remote players are refused.");
            return list;
        }
        PacketSender.MarkHooked();
        return list;
    }

    private static CodeInstruction ToLoad(CodeInstruction store)
    {
        var op = store.opcode;
        if (op == OpCodes.Stloc_0) return new CodeInstruction(OpCodes.Ldloc_0);
        if (op == OpCodes.Stloc_1) return new CodeInstruction(OpCodes.Ldloc_1);
        if (op == OpCodes.Stloc_2) return new CodeInstruction(OpCodes.Ldloc_2);
        if (op == OpCodes.Stloc_3) return new CodeInstruction(OpCodes.Ldloc_3);
        if (op == OpCodes.Stloc_S || op == OpCodes.Stloc) return new CodeInstruction(OpCodes.Ldloc, store.operand);
        return null;
    }
}

// Marks whether this round of ReceiveEvents read a Steam P2P packet, so the sender is known to be a Steam ID.
[HarmonyPatch(typeof(SteamNetworking), nameof(SteamNetworking.ReadP2PPacket), new[] { typeof(int) })]
internal static class ReadP2PPacketPatch
{
    private static void Postfix(P2Packet? __result) => PacketSender.NoteP2PRead(__result.HasValue);
}
