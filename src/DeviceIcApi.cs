using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Clothing;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Items;
using Assets.Scripts.Objects.Motherboards;
using Assets.Scripts.Objects.Pipes;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Objects.Pipes;
using static SuitAI.SuitApi;

namespace SuitAI;

/// <summary>
/// Chips outside IC Housings (StationMCP only reaches IC Housings). A chip holder is reachable when:
/// - hand: it is in one of the caller's own hands (Laptop, Advanced Tablet, AIMeE, a suit, a Survival Belt, ...);
/// - belt: it is the Survival Belt in the caller's own belt slot;
/// - network: it is on a data network connected to a StationMCP Gateway (Filtration, Air Conditioner, Electrolyzer, ...) (D1);
/// - wireless: a powered Logic Transmitter in Passive mode on such a network is linked to it.
/// A suit someone is wearing is left to the suit tools, which apply SUIT EDIT and SUIT SHARE.
/// SuitAI does not reference StationMCP.dll, so the gateway is matched by type name.
/// Runs on the authoritative game, main thread.
/// </summary>
internal static class DeviceIcApi
{
    private const string GatewayType = "StationMCP.StationMcpGateway";

    private static readonly AccessTools.FieldRef<ProgrammableChip, double[]> Registers =
        AccessTools.FieldRefAccess<ProgrammableChip, double[]>("_Registers");
    private static readonly AccessTools.FieldRef<ProgrammableChip, int> NextAddr =
        AccessTools.FieldRefAccess<ProgrammableChip, int>("_NextAddr");

    /// <summary>Chips paused by Suit AI (host only, until the game restarts). Shared with the suit tools.</summary>
    public static HashSet<long> PausedChips => SuitApi.PausedChips;

    public static readonly string[] Tools =
    {
        "list_device_ics", "get_device_ic", "set_device_ic", "read_device_memory", "write_device_memory", "control_device_ic",
    };

    private sealed class Target
    {
        public Thing Thing;
        public string Route;          // hand, belt, network, wireless
        public LogicUnitBase Gateway; // network and wireless
        public Thing Transmitter;     // wireless
    }

    public static JObject Call(SuitCaller c, string tool, JObject args)
    {
        if (tool == "list_device_ics") return List(c, args);
        var t = Resolve(c, args);
        var chip = RequireChip(t.Thing);
        switch (tool)
        {
            case "get_device_ic": return Get(t, chip);
            case "set_device_ic": return Set(t, chip, args);
            case "read_device_memory": return ReadMemory(t, chip, args);
            case "write_device_memory": return WriteMemory(t, chip, args);
            case "control_device_ic": return Control(t, chip, args);
        }
        throw new ToolError("Unknown device chip tool: " + tool);
    }

    // ---------- scope ----------

    private static long RefId(JToken t, string name)
    {
        if (t != null && (t.Type == JTokenType.String || t.Type == JTokenType.Integer) && long.TryParse(t.ToString().Trim(), out var id)) return id;
        throw new ToolError(name + " must be a reference ID (from list_gateways or list_device_ics).");
    }

    private static bool HasValue(JToken t) => t != null && t.Type != JTokenType.Null && !(t.Type == JTokenType.String && string.IsNullOrWhiteSpace((string)t));

    private static LogicUnitBase RequireGateway(JToken arg)
    {
        long id = RefId(arg, "gateway_id");
        var t = Referencable.Find<Thing>(id);
        if (t == null || t.GetType().FullName != GatewayType || !(t is LogicUnitBase gw))
            throw new ToolError($"No StationMCP Gateway has reference ID {id}.");
        if (!gw.IsStructureCompleted) throw new ToolError($"Gateway {id} is unavailable: incomplete.");
        if (gw.InputNetwork1 == null && gw.OutputNetwork1 == null) throw new ToolError($"Gateway {id} is unavailable: no data network.");
        return gw;
    }

    private static bool IsChipHolder(Thing t) => t is ICircuitHolder && !(t is CircuitHousing) && !(t is SuitBase sb && !sb.HasChipSlot);

    private static bool IsWornSuit(Thing t) =>
        t is ISuit && Human.AllHumans.Any(h => h != null && h.SuitSlot?.Get() == t);

    internal static ProgrammableChip ChipOf(Thing t)
    {
        if (t?.Slots == null) return null;
        foreach (var s in t.Slots)
        {
            var c = s?.Get<ProgrammableChip>();
            if (c != null) return c;
        }
        return null;
    }

    private static ProgrammableChip RequireChip(Thing t) =>
        ChipOf(t) ?? throw new ToolError($"The chip slot of {t.DisplayName} ({t.ReferenceId}) is empty.");

    /// <summary>Chip holders the caller carries: either hand, and a Survival Belt in the belt slot.</summary>
    private static IEnumerable<Target> Carried(SuitCaller c)
    {
        var me = CallerHuman(c);
        if (me == null) yield break;
        foreach (var slot in new[] { me.LeftHandSlot, me.RightHandSlot })
        {
            var t = slot?.Get();
            if (t != null && IsChipHolder(t)) yield return new Target { Thing = t, Route = "hand" };
        }
        if (me.ToolbeltSlot?.Get() is SurvivalToolbelt belt) yield return new Target { Thing = belt, Route = "belt" };
    }

    private static IEnumerable<Target> OnNetwork(LogicUnitBase gw)
    {
        var seen = new HashSet<long>();
        foreach (var net in new[] { gw.InputNetwork1, gw.OutputNetwork1 })
        {
            var list = net?.DataDeviceList;
            if (list == null) continue;
            foreach (var d in list.ToList())
            {
                if (d == null) continue;
                if (IsChipHolder(d) && seen.Add(d.ReferenceId))
                    yield return new Target { Thing = d, Route = "network", Gateway = gw };
                // Passive Logic Transmitter linked to a wireless device (tablet, laptop, AIMeE, belt, suit, ...).
                if (d is LogicTransmitter tx && !tx.IsActiveTransmitter && tx.Powered && tx.CurrentDevice is Thing linked
                    && IsChipHolder(linked) && seen.Add(linked.ReferenceId))
                    yield return new Target { Thing = linked, Route = "wireless", Gateway = gw, Transmitter = tx };
            }
        }
    }

    private static Target Resolve(SuitCaller c, JObject args)
    {
        long id = RefId(args["reference_id"], "reference_id");
        var t = Carried(c).FirstOrDefault(x => x.Thing.ReferenceId == id);
        if (t == null)
        {
            if (!HasValue(args["gateway_id"]))
                throw new ToolError($"Device {id} is not in your hands or belt slot. For a device on a network, give gateway_id.");
            var gw = RequireGateway(args["gateway_id"]);
            GatewayReach.Require(c, gw);
            t = OnNetwork(gw).FirstOrDefault(x => x.Thing.ReferenceId == id);
            if (t == null)
            {
                var thing = Referencable.Find<Thing>(id);
                if (thing is CircuitHousing) throw new ToolError($"Device {id} is an IC Housing. Use the stationeers IC tools (get_ic_source, set_ic_source) for housings.");
                throw new ToolError($"Device {id} is not a chip holder in your hands or belt slot, on a data network of gateway {gw.ReferenceId}, or linked to a powered passive Logic Transmitter on it.");
            }
        }
        if (IsWornSuit(t.Thing)) throw new ToolError("That suit is being worn. Use the suit tools (get_suit_ic, set_suit_ic) for worn suits.");
        return t;
    }

    // ---------- tools ----------

    private static JToken Logic(Thing t, LogicType lt)
    {
        try { return t is ILogicable l && l.CanLogicRead(lt) ? Num(l.GetLogicValue(lt)) : null; }
        catch { return null; }
    }

    private static JObject Summary(Target t)
    {
        var chip = ChipOf(t.Thing);
        var o = new JObject
        {
            ["reference_id"] = t.Thing.ReferenceId.ToString(),
            ["name"] = t.Thing.DisplayName,
            ["prefab"] = t.Thing.PrefabName,
            ["route"] = t.Route,
            ["on"] = Logic(t.Thing, LogicType.On),
            ["power"] = Logic(t.Thing, LogicType.Power),
            ["chip_inserted"] = chip != null,
        };
        if (t.Transmitter != null) o["transmitter_id"] = t.Transmitter.ReferenceId.ToString();
        if (chip != null)
        {
            o["compilation_error"] = chip.CompilationError;
            o["error_code"] = chip.GetErrorCode()?.ToString();
            o["paused_by_suit_ai"] = PausedChips.Contains(t.Thing.ReferenceId);
        }
        return o;
    }

    private static JObject State(Target t, ProgrammableChip chip)
    {
        var o = Summary(t);
        if (t.Gateway != null) o["gateway_id"] = t.Gateway.ReferenceId.ToString();
        o["line_number"] = chip.LineNumber;
        o["error_line"] = chip.ErrorLineNumberString;
        o["error_type"] = chip.ErrorTypeString;
        try
        {
            o["next_address"] = NextAddr(chip);
            var regs = new JObject();
            var r = Registers(chip);
            for (int i = 0; i < r.Length; i++) regs[i == 16 ? "sp" : i == 17 ? "ra" : "r" + i] = Num(r[i]);
            o["registers"] = regs;
        }
        catch { }
        return o;
    }

    private static JObject List(SuitCaller c, JObject args)
    {
        var carried = new JArray();
        foreach (var t in Carried(c)) if (!IsWornSuit(t.Thing)) carried.Add(Summary(t));
        var o = new JObject { ["carried"] = carried };
        if (HasValue(args["gateway_id"]))
        {
            var gw = RequireGateway(args["gateway_id"]);
            GatewayReach.Require(c, gw);
            var net = new JArray();
            foreach (var t in OnNetwork(gw).OrderBy(x => x.Thing.ReferenceId))
            {
                var s = Summary(t);
                if (IsWornSuit(t.Thing)) s["note"] = "Worn suit: use the suit tools.";
                net.Add(s);
            }
            o["gateway_id"] = gw.ReferenceId.ToString();
            o["network"] = net;
        }
        return o;
    }

    private static JObject Get(Target t, ProgrammableChip chip)
    {
        var o = State(t, chip);
        o["source"] = ((ICircuitHolder)t.Thing).GetSourceCode();
        return o;
    }

    private static JObject Set(Target t, ProgrammableChip chip, JObject args)
    {
        if (args["source"]?.Type != JTokenType.String) throw new ToolError("source must be a string.");
        var holder = (ICircuitHolder)t.Thing;
        holder.SetSourceCode((string)args["source"]);
        chip.LineNumber = 0.0;
        chip.SendUpdate();
        var o = State(t, chip);
        o["source"] = holder.GetSourceCode();
        return o;
    }

    private static JObject ReadMemory(Target t, ProgrammableChip chip, JObject args)
    {
        int size = chip.GetStackSize();
        int start = Int(args["start_address"], "start_address", 0, size - 1);
        int count = Int(args["count"] ?? 16, "count", 1, size);
        if (start + count > size) throw new ToolError($"start_address + count must be at most {size}.");
        var values = new JArray();
        for (int i = 0; i < count; i++) values.Add(Num(chip.ReadMemory(start + i)));
        return new JObject { ["reference_id"] = t.Thing.ReferenceId.ToString(), ["start_address"] = start, ["values"] = values };
    }

    private static JObject WriteMemory(Target t, ProgrammableChip chip, JObject args)
    {
        int size = chip.GetStackSize();
        int start = Int(args["start_address"], "start_address", 0, size - 1);
        if (!(args["values"] is JArray arr) || arr.Count == 0) throw new ToolError("values must be a non-empty array of numbers.");
        if (start + arr.Count > size) throw new ToolError($"start_address + values must be at most {size}.");
        var nums = arr.Select((v, i) => Finite(v, $"values[{i}]")).ToList();
        for (int i = 0; i < nums.Count; i++) chip.WriteMemory(start + i, nums[i]);
        return new JObject { ["reference_id"] = t.Thing.ReferenceId.ToString(), ["start_address"] = start, ["written"] = nums.Count };
    }

    private static JObject Control(Target t, ProgrammableChip chip, JObject args)
    {
        var action = ((string)args["action"])?.Trim().ToLowerInvariant();
        if (action == "pause") PausedChips.Add(t.Thing.ReferenceId);
        else if (action == "resume") PausedChips.Remove(t.Thing.ReferenceId);
        else throw new ToolError("action must be pause or resume.");
        var o = State(t, chip);
        o["action"] = action;
        return o;
    }
}

// Suit AI's pause for chips outside housings: skip the holder's chip tick while paused.
[HarmonyPatch(typeof(DeviceInputOutputCircuit), nameof(DeviceInputOutputCircuit.Execute))]
internal static class DeviceInputOutputCircuitExecutePatch
{
    private static bool Prefix(DeviceInputOutputCircuit __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(DeviceInputOutputImportExportCircuit), nameof(DeviceInputOutputImportExportCircuit.Execute))]
internal static class DeviceInputOutputImportExportCircuitExecutePatch
{
    private static bool Prefix(DeviceInputOutputImportExportCircuit __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(DeviceInputOutputImportCircuit), nameof(DeviceInputOutputImportCircuit.Execute))]
internal static class DeviceInputOutputImportCircuitExecutePatch
{
    private static bool Prefix(DeviceInputOutputImportCircuit __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(Laptop), nameof(Laptop.Execute))]
internal static class LaptopExecutePatch
{
    private static bool Prefix(Laptop __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(AdvancedTablet), nameof(AdvancedTablet.Execute))]
internal static class AdvancedTabletExecutePatch
{
    private static bool Prefix(AdvancedTablet __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(RobotMining), nameof(RobotMining.Execute))]
internal static class RobotMiningExecutePatch
{
    private static bool Prefix(RobotMining __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(SurvivalToolbelt), nameof(SurvivalToolbelt.Execute))]
internal static class SurvivalToolbeltExecutePatch
{
    private static bool Prefix(SurvivalToolbelt __instance) => !DeviceIcApi.PausedChips.Contains(__instance.ReferenceId);
}
