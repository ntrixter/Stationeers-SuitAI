using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assets.Scripts;
using Assets.Scripts.Atmospherics;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Clothing;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Items;
using Assets.Scripts.Objects.Motherboards;
using Assets.Scripts.Objects.Pipes;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>How a caller reaches the suit tools.</summary>
internal enum CallerKind
{
    /// <summary>This PC's own player and their own Claude.</summary>
    Own,
    /// <summary>A joining player in host mode (HOST PC): their Claude runs on this host.</summary>
    HostPc,
    /// <summary>A joining player's own Claude (MY PC), relayed to the host.</summary>
    Relayed,
    /// <summary>An IC prompt run (#!P) on the host: read-only tools and raise_alert.</summary>
    Prompt,
}

/// <summary>Who is asking: this PC's own player, or a joining player (by connection) on the host.</summary>
internal readonly struct SuitCaller
{
    public readonly bool Local;
    public readonly long Connection;
    /// <summary>The caller's own SUIT EDIT setting as sent with a relayed request (null = look it up).</summary>
    public readonly bool? Edit;
    public readonly CallerKind Kind;
    /// <summary>Prompt runs: the run this caller belongs to.</summary>
    public readonly int Run;

    private SuitCaller(bool local, long connection, bool? edit, CallerKind kind, int run = 0)
    {
        Local = local; Connection = connection; Edit = edit; Kind = kind; Run = run;
    }

    public static SuitCaller Me => new SuitCaller(true, 0, null, CallerKind.Own);
    public static SuitCaller Remote(long connection, bool? edit = null) => new SuitCaller(false, connection, edit, CallerKind.HostPc);
    public static SuitCaller Relayed(long connection, bool? edit) => new SuitCaller(false, connection, edit, CallerKind.Relayed);
    /// <summary>An IC prompt run on the host. Acts as the host's own player for reads ("me"), never for writes.</summary>
    public static SuitCaller Prompt(int run) => new SuitCaller(true, 0, false, CallerKind.Prompt, run);
}

/// <summary>
/// Suit tools. Runs on the authoritative game (single player, listen host or dedicated server), main thread.
/// Suits worn by any living player character are visible, online or offline (logged off). Dead bodies are not.
/// Basic suits (no chip slot): internal readings only, no writes.
/// Programmable suits (chip slot): every reading; with SUIT EDIT on, writes to the suit, its helmet and its chip.
/// Another player's suit can be changed only while that player has SUIT SHARE on (the default).
/// </summary>
internal static class SuitApi
{
    public sealed class ToolError : Exception
    {
        public ToolError(string message) : base(message) { }
    }

    // ---------- per-player settings (host) ----------

    // SUIT EDIT only matters while the player is connected, so it is kept per connection.
    // SUIT SHARE must still apply after they log off, so it is kept per player and saved
    // in BepInEx\config\SuitAI\suit-share.json.
    private static readonly Dictionary<long, bool> EditByConnection = new Dictionary<long, bool>();
    private static Dictionary<ulong, bool> _shareByClient;
    private static string ShareFile => Path.Combine(SuitAiConfig.DataDir, "suit-share.json");

    private static Dictionary<ulong, bool> ShareByClient
    {
        get
        {
            if (_shareByClient != null) return _shareByClient;
            _shareByClient = new Dictionary<ulong, bool>();
            try
            {
                if (File.Exists(ShareFile))
                    foreach (var kv in JObject.Parse(File.ReadAllText(ShareFile)))
                        if (ulong.TryParse(kv.Key, out var id) && kv.Value?.Type == JTokenType.Boolean) _shareByClient[id] = (bool)kv.Value;
            }
            catch (Exception e) { Log.Warn("Could not read suit-share.json: " + e.Message); }
            return _shareByClient;
        }
    }

    public static void SetPrefs(long connection, bool edit, bool share)
    {
        EditByConnection[connection] = edit;
        var id = ClientOf(connection)?.ClientId ?? 0;
        if (id == 0 || (ShareByClient.TryGetValue(id, out var old) && old == share)) return;
        ShareByClient[id] = share;
        try
        {
            var o = new JObject();
            foreach (var kv in ShareByClient) o[kv.Key.ToString()] = kv.Value;
            File.WriteAllText(ShareFile, o.ToString());
        }
        catch (Exception e) { Log.Warn("Could not save suit-share.json: " + e.Message); }
    }

    public static void ForgetPrefs(Func<long, bool> keep)
    {
        foreach (var k in EditByConnection.Keys.ToList()) if (!keep(k)) EditByConnection.Remove(k);
    }

    private static bool CallerCanEdit(SuitCaller c)
    {
        if (c.Edit.HasValue) return c.Edit.Value;
        if (c.Local) return SuitAiConfig.SuitEdit.Value;
        return !EditByConnection.TryGetValue(c.Connection, out var e) || e;
    }

    // ---------- chip pause (host only, until the game restarts) ----------

    public static readonly HashSet<long> PausedChips = new HashSet<long>();

    // ---------- players and suits ----------

    private sealed class Worn
    {
        public Human Human;
        public Thing Suit;
        public Thing Helmet;
        public Slot ChipSlot;
        public bool Programmable => ChipSlot != null;
        public string Player => Human.DisplayName;
    }

    private static bool Alive(Human h)
    {
        try { return h != null && h.State != EntityState.Dead && h.State != EntityState.Decay; }
        catch { return false; }
    }

    private static bool Online(Human h)
    {
        try { return h == Human.LocalHuman || (h.OrganBrain != null && h.OrganBrain.IsOnline); }
        catch { return false; }
    }

    private static Slot ChipSlotOf(Thing suit)
    {
        if (suit is SuitBase sb) return sb.HasChipSlot ? sb.ChipSlot : null;
        if (suit is AdvancedSuit a) return a.ChipSlot;
        return null;
    }

    private static IEnumerable<Worn> AllWorn()
    {
        foreach (var h in Human.AllHumans.ToList())
        {
            if (!Alive(h)) continue;
            var suit = h.SuitSlot?.Get();
            if (suit == null || !(suit is ISuit)) continue;
            yield return new Worn { Human = h, Suit = suit, Helmet = h.HelmetSlot?.Get(), ChipSlot = ChipSlotOf(suit) };
        }
    }

    private static Client ClientOf(long connection) => NetworkBase.Clients.FirstOrDefault(c => c.connectionId == connection);

    internal static Human CallerHuman(SuitCaller c) => HumanOf(c);

    private static Human HumanOf(SuitCaller c)
    {
        if (c.Local) return Human.LocalHuman;
        var client = ClientOf(c.Connection);
        if (client == null) return null;
        // After a respawn the old body may still be registered; prefer the living character this client owns.
        return Human.AllHumans.FirstOrDefault(h => h.OwnerClientId == client.ClientId && Alive(h)) ?? client.RegisteredHuman;
    }

    /// <summary>The target's SUIT SHARE setting, also while they are offline. Players without Suit AI cannot turn it off.</summary>
    private static bool Shares(Human target)
    {
        if (target == Human.LocalHuman) return SuitAiConfig.SuitShare.Value;
        return !ShareByClient.TryGetValue(target.OwnerClientId, out var share) || share;
    }

    private static Worn Find(SuitCaller c, JObject args)
    {
        var who = ((string)args["player"])?.Trim();
        var worn = AllWorn().ToList();
        if (string.IsNullOrEmpty(who) || who.Equals("me", StringComparison.OrdinalIgnoreCase))
        {
            var me = HumanOf(c);
            if (me == null) throw new ToolError("You have no character in this game (e.g. a dedicated server's own Suit AI).");
            return worn.FirstOrDefault(w => w.Human == me) ?? throw new ToolError("You are not wearing a suit.");
        }
        if (long.TryParse(who, out var refId))
        {
            var byRef = worn.FirstOrDefault(w => w.Suit.ReferenceId == refId || w.Human.ReferenceId == refId);
            if (byRef != null) return byRef;
        }
        var byName = worn.Where(w => string.Equals(w.Player, who, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return byName[0];
        if (byName.Count > 1) throw new ToolError($"More than one player is named {who}. Use the suit reference_id from list_suits.");
        throw new ToolError($"No living player named {who} is wearing a suit. Call list_suits.");
    }

    /// <summary>Any living player character, with or without a suit.</summary>
    private static Human FindHuman(SuitCaller c, JObject args)
    {
        var who = ((string)args["player"])?.Trim();
        if (string.IsNullOrEmpty(who) || who.Equals("me", StringComparison.OrdinalIgnoreCase))
            return HumanOf(c) ?? throw new ToolError("You have no character in this game (e.g. a dedicated server's own Suit AI).");
        var alive = Human.AllHumans.Where(Alive).ToList();
        if (long.TryParse(who, out var refId))
        {
            var byRef = alive.FirstOrDefault(h => h.ReferenceId == refId || h.SuitSlot?.Get()?.ReferenceId == refId);
            if (byRef != null) return byRef;
        }
        var byName = alive.Where(h => string.Equals(h.DisplayName, who, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return byName[0];
        if (byName.Count > 1) throw new ToolError($"More than one player is named {who}. Use a reference_id from list_suits.");
        throw new ToolError($"No living player named {who}.");
    }

    /// <summary>Null when the caller may change this suit, else why not.</summary>
    private static string EditBlock(SuitCaller c, Worn w)
    {
        if (!w.Programmable) return "This is a basic suit (no chip slot). Basic suits are read only.";
        if (!CallerCanEdit(c)) return "SUIT EDIT is off in your Suit AI panel.";
        if (w.Human != HumanOf(c) && !Shares(w.Human)) return $"{w.Player} has SUIT SHARE off, so others cannot change their suit.";
        return null;
    }

    private static void RequireEdit(SuitCaller c, Worn w)
    {
        var why = EditBlock(c, w);
        if (why != null) throw new ToolError(why);
    }

    private static ProgrammableChip RequireChip(Worn w)
    {
        if (!w.Programmable) throw new ToolError("This is a basic suit. It has no chip slot.");
        return w.ChipSlot.Get<ProgrammableChip>() ?? throw new ToolError("The suit's chip slot is empty.");
    }

    // ---------- tools ----------

    public static JObject Call(SuitCaller c, string tool, JObject args)
    {
        args ??= new JObject();
        // IC prompt runs: read tools and their own two outputs only, whatever the run asks for.
        if (c.Kind == CallerKind.Prompt && !IcPrompts.SuitToolAllowed(tool))
            throw new ToolError("IC prompt runs are read-only: " + tool + " is not allowed.");
        if (c.Kind != CallerKind.Prompt && (tool == "raise_alert" || tool == "set_line_notes"))
            throw new ToolError(tool + " is only for IC prompt runs.");
        switch (tool)
        {
            case "get_alerts": return AlertBus.GetForAi(c, args);
            case "clear_alert": return AlertBus.ClearForAi(c, args);
            case "get_prompt_rules": return IcPrompts.GetRules(c);
            case "set_prompt_rules": return IcPrompts.SetRules(c, args);
            case "raise_alert": return IcPrompts.RaiseFromRun(c, args);
            case "set_line_notes": return IcPrompts.SetNotes(c, args);
            case "list_suits": return ListSuits(c);
            case "list_players": return ListPlayers(c);
            case "read_suit": return ReadSuit(c, Find(c, args));
            case "read_vitals": return Vitals(FindHuman(c, args));
            case "write_suit_logic": return WriteLogic(c, Find(c, args), args);
            case "get_suit_ic": return GetIc(Find(c, args));
            case "set_suit_ic": return SetIc(c, Find(c, args), args);
            case "read_suit_memory": return ReadMemory(Find(c, args), args);
            case "write_suit_memory": return WriteMemory(c, Find(c, args), args);
            case "control_suit_ic": return ControlIc(c, Find(c, args), args);
            case "show_ic": return ShowIc(c, args);
        }
        if (Array.IndexOf(DeviceIcApi.Tools, tool) >= 0) return DeviceIcApi.Call(c, tool, args);
        throw new ToolError("Unknown suit tool: " + tool);
    }

    // Only confirms the chip exists; the panel reads it. The source is not returned, so this reaches no more than the IC view shows.
    private static JObject ShowIc(SuitCaller c, JObject args)
    {
        Thing holder;
        if (long.TryParse((string)args["reference_id"], out var id) && id != 0)
            holder = Referencable.Find<Thing>(id) ?? throw new ToolError($"No device has reference ID {id}.");
        else
            holder = Find(c, args).Suit;
        var chip = DeviceIcApi.ChipOf(holder);
        if (holder is not ICircuitHolder && chip == null) throw new ToolError($"{holder.DisplayName} ({holder.ReferenceId}) has no chip slot.");
        return new JObject
        {
            ["shown"] = true,
            ["reference_id"] = holder.ReferenceId.ToString(),
            ["name"] = holder.DisplayName,
            ["chip_inserted"] = chip != null,
        };
    }

    private static JObject ListSuits(SuitCaller c)
    {
        var me = HumanOf(c);
        var list = new JArray();
        foreach (var w in AllWorn())
        {
            var block = EditBlock(c, w);
            list.Add(new JObject
            {
                ["player"] = w.Player,
                ["me"] = w.Human == me,
                ["online"] = Online(w.Human),
                ["suit"] = Summary(w.Suit),
                ["tier"] = w.Programmable ? "programmable" : "basic",
                ["helmet"] = w.Helmet == null ? null : Summary(w.Helmet),
                ["chip_inserted"] = w.Programmable && w.ChipSlot.Get<ProgrammableChip>() != null,
                ["can_edit"] = block == null,
                ["edit_blocked"] = block,
            });
        }
        return new JObject { ["suits"] = list, ["count"] = list.Count };
    }

    /// <summary>Every living player character, with or without a suit, e.g. offline players in a sleeper.</summary>
    private static JObject ListPlayers(SuitCaller c)
    {
        var me = HumanOf(c);
        var list = new JArray();
        foreach (var h in Human.AllHumans.Where(Alive).ToList())
        {
            var suit = h.SuitSlot?.Get();
            var inside = h.ParentSlot?.Parent;
            list.Add(new JObject
            {
                ["player"] = h.DisplayName,
                ["reference_id"] = h.ReferenceId.ToString(),
                ["me"] = h == me,
                ["online"] = Online(h),
                ["state"] = Try(() => h.State.ToString()),
                ["robot"] = Try(() => h.IsArtificial),
                ["inside"] = inside == null ? null : Summary(inside),
                ["suit"] = suit is ISuit ? Summary(suit) : null,
                ["suit_tier"] = suit is ISuit ? (ChipSlotOf(suit) != null ? "programmable" : "basic") : null,
            });
        }
        return new JObject { ["players"] = list, ["count"] = list.Count };
    }

    private static JObject Summary(Thing t) => new JObject
    {
        ["reference_id"] = t.ReferenceId.ToString(),
        ["name"] = t.DisplayName,
        ["prefab"] = t.PrefabName,
        ["prefab_hash"] = t.PrefabHash,
    };

    // Readings about the world outside the suit. Hidden on basic suits.
    private static bool IsExternal(string logicName) =>
        logicName.EndsWith("External", StringComparison.Ordinal) ||
        logicName.StartsWith("Position", StringComparison.Ordinal) ||
        logicName.StartsWith("Velocity", StringComparison.Ordinal) ||
        logicName.StartsWith("Forward", StringComparison.Ordinal) ||
        logicName == "Orientation";

    private static JObject ReadLogic(Thing t, bool programmable)
    {
        var o = new JObject();
        if (!(t is ILogicable l)) return o;
        var seen = new HashSet<ushort>();
        foreach (LogicType lt in Enum.GetValues(typeof(LogicType)))
        {
            if (!seen.Add((ushort)lt)) continue;
            var name = Enum.GetName(typeof(LogicType), lt);
            if (name == null || (!programmable && IsExternal(name))) continue;
            try { if (l.CanLogicRead(lt)) o[name] = Num(l.GetLogicValue(lt)); }
            catch { }
        }
        return o;
    }

    private static JArray ReadSlots(Thing t)
    {
        var arr = new JArray();
        if (t?.Slots == null) return arr;
        var l = t as ILogicable;
        for (int i = 0; i < t.Slots.Count; i++)
        {
            var slot = t.Slots[i];
            var occ = slot?.Get();
            var logic = new JObject();
            if (l != null && occ != null)
            {
                var seen = new HashSet<ushort>();
                foreach (LogicSlotType st in Enum.GetValues(typeof(LogicSlotType)))
                {
                    if (!seen.Add((ushort)st)) continue;
                    try { if (l.CanLogicRead(st, i)) logic[Enum.GetName(typeof(LogicSlotType), st)] = Num(l.GetLogicValue(st, i)); }
                    catch { }
                }
            }
            var entry = new JObject
            {
                ["index"] = i,
                ["slot"] = slot?.DisplayName,
                ["occupant"] = occ == null ? null : Summary(occ),
            };
            if (logic.Count > 0) entry["logic"] = logic;
            arr.Add(entry);
        }
        return arr;
    }

    private static JObject ReadSuit(SuitCaller c, Worn w)
    {
        var o = new JObject
        {
            ["player"] = w.Player,
            ["online"] = Online(w.Human),
            ["tier"] = w.Programmable ? "programmable" : "basic",
            ["suit"] = Summary(w.Suit),
            ["suit_internal"] = SuitInternals(w.Suit),
            ["suit_logic"] = ReadLogic(w.Suit, w.Programmable),
            ["suit_slots"] = ReadSlots(w.Suit),
            ["helmet_atmosphere"] = w.Helmet is AtmosphericItem ha ? Try(() => Atmos(ha.InternalAtmosphere)) : null,
            ["wearer"] = Vitals(w.Human),
            ["helmet"] = w.Helmet == null ? null : Summary(w.Helmet),
            ["helmet_logic"] = w.Helmet == null ? null : ReadLogic(w.Helmet, w.Programmable),
            ["can_edit"] = EditBlock(c, w) == null,
            ["edit_blocked"] = EditBlock(c, w),
        };
        if (!w.Programmable) o["note"] = "Basic suit: readings outside the suit (external atmosphere, position, velocity) are not available.";
        else
        {
            var chip = w.ChipSlot.Get<ProgrammableChip>();
            o["chip"] = chip == null ? null : ChipState(w.Suit, chip);
        }
        return o;
    }

    private static JObject ChipState(Thing suit, ProgrammableChip chip) => new JObject
    {
        ["line_number"] = chip.LineNumber,
        ["compilation_error"] = chip.CompilationError,
        ["error_line"] = chip.ErrorLineNumberString,
        ["error_type"] = chip.ErrorTypeString,
        ["error_code"] = chip.GetErrorCode()?.ToString(),
        ["paused_by_suit_ai"] = PausedChips.Contains(suit.ReferenceId),
    };

    private static LogicType ParseLogicType(JToken t)
    {
        var s = ((string)t)?.Trim();
        if (string.IsNullOrEmpty(s)) throw new ToolError("logic_type is required (a name such as PressureSetting).");
        if (Enum.TryParse<LogicType>(s, true, out var lt) && Enum.IsDefined(typeof(LogicType), lt)) return lt;
        throw new ToolError("Unknown logic type: " + s);
    }

    private static JObject WriteLogic(SuitCaller c, Worn w, JObject args)
    {
        RequireEdit(c, w);
        var part = ((string)args["part"] ?? "suit").Trim().ToLowerInvariant();
        Thing target = part == "suit" ? w.Suit : part == "helmet" ? w.Helmet : throw new ToolError("part must be suit or helmet.");
        if (target == null) throw new ToolError($"{w.Player} is not wearing a helmet.");
        if (!(target is ILogicable l)) throw new ToolError($"The {part} has no logic.");
        var lt = ParseLogicType(args["logic_type"]);
        var value = Finite(args["value"], "value");
        if (!l.CanLogicWrite(lt)) throw new ToolError($"{Enum.GetName(typeof(LogicType), lt)} is not writable on the {part}.");
        JToken before = l.CanLogicRead(lt) ? Num(l.GetLogicValue(lt)) : null;
        l.SetLogicValue(lt, value);
        JToken after = l.CanLogicRead(lt) ? Num(l.GetLogicValue(lt)) : null;
        return new JObject
        {
            ["player"] = w.Player,
            ["part"] = part,
            ["reference_id"] = target.ReferenceId.ToString(),
            ["logic_type"] = Enum.GetName(typeof(LogicType), lt),
            ["requested_value"] = value,
            ["previous_value"] = before,
            ["current_value"] = after,
        };
    }

    private static JObject GetIc(Worn w)
    {
        var chip = RequireChip(w);
        var o = ChipState(w.Suit, chip);
        o["player"] = w.Player;
        o["source"] = ((ICircuitHolder)w.Suit).GetSourceCode();
        return o;
    }

    private static JObject SetIc(SuitCaller c, Worn w, JObject args)
    {
        RequireEdit(c, w);
        var chip = RequireChip(w);
        if (args["source"]?.Type != JTokenType.String) throw new ToolError("source must be a string.");
        var holder = (ICircuitHolder)w.Suit;
        holder.SetSourceCode((string)args["source"]);
        chip.LineNumber = 0.0;
        chip.SendUpdate();
        var o = ChipState(w.Suit, chip);
        o["player"] = w.Player;
        o["source"] = holder.GetSourceCode();
        return o;
    }

    private static JObject ReadMemory(Worn w, JObject args)
    {
        RequireChip(w);
        var mem = (IMemoryReadable)w.Suit;
        int start = Int(args["start_address"], "start_address", 0, 511);
        int count = Int(args["count"] ?? 16, "count", 1, 512);
        if (start + count > 512) throw new ToolError("start_address + count must be at most 512.");
        var values = new JArray();
        for (int i = 0; i < count; i++) values.Add(Num(mem.ReadMemory(start + i)));
        return new JObject { ["player"] = w.Player, ["start_address"] = start, ["values"] = values };
    }

    private static JObject WriteMemory(SuitCaller c, Worn w, JObject args)
    {
        RequireEdit(c, w);
        RequireChip(w);
        var mem = (IMemoryWritable)w.Suit;
        int start = Int(args["start_address"], "start_address", 0, 511);
        if (!(args["values"] is JArray arr) || arr.Count == 0) throw new ToolError("values must be a non-empty array of numbers.");
        if (start + arr.Count > 512) throw new ToolError("start_address + values must be at most 512.");
        var nums = arr.Select((v, i) => Finite(v, $"values[{i}]")).ToList();
        for (int i = 0; i < nums.Count; i++) mem.WriteMemory(start + i, nums[i]);
        return new JObject { ["player"] = w.Player, ["start_address"] = start, ["written"] = nums.Count };
    }

    private static JObject ControlIc(SuitCaller c, Worn w, JObject args)
    {
        RequireEdit(c, w);
        var chip = RequireChip(w);
        var action = ((string)args["action"])?.Trim().ToLowerInvariant();
        if (action == "pause") PausedChips.Add(w.Suit.ReferenceId);
        else if (action == "resume") PausedChips.Remove(w.Suit.ReferenceId);
        else throw new ToolError("action must be pause or resume.");
        var o = ChipState(w.Suit, chip);
        o["player"] = w.Player;
        o["action"] = action;
        return o;
    }

    // ---------- direct readings (every suit, no logic needed) ----------

    private static JToken Try(Func<JToken> f)
    {
        try { return f(); }
        catch { return null; }
    }

    private static double R(double v, int digits = 2) => Math.Round(v, digits);

    private static JToken Atmos(Atmosphere a)
    {
        if (a == null) return null;
        var gases = new JObject();
        foreach (Chemistry.GasType g in Enum.GetValues(typeof(Chemistry.GasType)))
        {
            long bit = Convert.ToInt64(g);
            if (bit <= 0 || (bit & (bit - 1)) != 0) continue; // single gases only, not combinations
            try
            {
                float r = a.GetGasTypeRatio(g);
                if (r > 0.0001f) gases[g.ToString()] = R(r, 4);
            }
            catch { }
        }
        return new JObject
        {
            ["pressure_kpa"] = Try(() => R(a.PressureGassesAndLiquids.ToDouble())),
            ["temperature_k"] = Try(() => R(a.Temperature.ToDouble())),
            ["total_moles"] = Try(() => R(a.TotalMoles.ToDouble(), 4)),
            ["volume_l"] = Try(() => R(a.Volume.ToDouble())),
            ["gas_ratios"] = gases,
        };
    }

    private static JToken Battery(BatteryCell b) => b == null ? null : new JObject
    {
        ["name"] = b.DisplayName,
        ["reference_id"] = b.ReferenceId.ToString(),
        ["charge_ratio"] = Try(() => R(b.PowerRatio, 4)),
        ["power_stored"] = Try(() => R(b.PowerStored)),
        ["power_maximum"] = Try(() => R(b.PowerMaximum)),
    };

    private static JToken Canister(GasCanister g) => g == null ? null : new JObject
    {
        ["name"] = g.DisplayName,
        ["reference_id"] = g.ReferenceId.ToString(),
        ["atmosphere"] = Try(() => Atmos(g.InternalAtmosphere)),
    };

    private static JToken SuitInternals(Thing suitThing)
    {
        if (!(suitThing is ISuit s)) return null;
        var filters = new JArray();
        try
        {
            foreach (var slot in s.GetFilterSlots() ?? new List<Slot>())
            {
                var f = slot?.Get() as GasFilter;
                filters.Add(f == null ? (JToken)JValue.CreateNull() : new JObject
                {
                    ["name"] = f.DisplayName,
                    ["filter_type"] = f.FilterType.ToString(),
                    ["quantity"] = Try(() => R(f.Quantity, 4)),
                    ["low"] = Try(() => f.IsLow),
                });
            }
        }
        catch { }
        return new JObject
        {
            ["atmosphere"] = Try(() => Atmos(s.InternalAtmosphere)),
            ["output_pressure_setting_kpa"] = Try(() => R(s.OutputSetting)),
            ["output_temperature_setting_k"] = Try(() => R(s.OutputTemperature.ToDouble())),
            ["leak_ratio"] = Try(() => R(s.LeakRatio, 4)),
            ["suit_damage_ratio"] = Try(() => R(suitThing.DamageState.TotalRatio, 4)),
            ["battery"] = Try(() => Battery(s.Battery)),
            ["air_tank"] = Try(() => Canister(s.AirTank)),
            ["waste_tank"] = Try(() => s.HasWasteTankSlot ? Canister(s.WasteTank) : null),
            ["coolant_tank"] = Try(() => Canister(s.CoolantTank)),
            ["filters"] = filters,
            ["filters_empty"] = Try(() => s.EmptyFilter),
            ["filters_low"] = Try(() => s.LowFilter),
        };
    }

    /// <summary>The character's own state: health, damage, needs, and a robot's own battery.</summary>
    private static JObject Vitals(Human h)
    {
        var o = new JObject
        {
            ["player"] = h.DisplayName,
            ["online"] = Online(h),
            ["state"] = Try(() => h.State.ToString()),
            ["species"] = Try(() => h.SpeciesClass.ToString()),
            ["robot"] = Try(() => h.IsArtificial),
        };
        try
        {
            var d = h.DamageState;
            o["health_ratio"] = R(Math.Max(0.0, Math.Min(1.0, 1.0 - d.TotalRatio)), 4);
            o["damage"] = new JObject
            {
                ["brute"] = R(d.Brute), ["burn"] = R(d.Burn), ["oxygen"] = R(d.Oxygen), ["toxic"] = R(d.Toxic),
                ["radiation"] = R(d.Radiation), ["hydration"] = R(d.Hydration), ["starvation"] = R(d.Starvation),
                ["decay"] = R(d.Decay), ["stun"] = R(d.Stun), ["max_damage"] = R(d.MaxDamage),
            };
        }
        catch { }
        o["nutrition_ratio"] = Try(() => R(h.NutritionRatio, 4));
        o["hydration_ratio"] = Try(() => R(h.HydrationRatio, 4));
        o["oxygen_quality"] = Try(() => R(h.OxygenQuality, 4));
        o["oxygenation_ratio"] = Try(() => R(h.OxygenationRatio, 4));
        o["mood_ratio"] = Try(() => R(h.MoodRatio, 4));
        o["hygiene_ratio"] = Try(() => R(h.HygieneRatio, 4));
        o["food_quality_ratio"] = Try(() => R(h.FoodQualityRatio, 4));
        o["stress"] = Try(() => R(h.Stress, 4));
        if (h.IsArtificial) o["robot_battery"] = Try(() => Battery(h.RobotBattery));
        return o;
    }

    // ---------- helpers ----------

    internal static JToken Num(double v) =>
        double.IsNaN(v) ? "NaN" : double.IsPositiveInfinity(v) ? "Infinity" : double.IsNegativeInfinity(v) ? "-Infinity" : new JValue(v);

    internal static double Finite(JToken t, string name)
    {
        if (t == null || (t.Type != JTokenType.Float && t.Type != JTokenType.Integer)) throw new ToolError(name + " must be a number.");
        var v = (double)t;
        if (double.IsNaN(v) || double.IsInfinity(v)) throw new ToolError(name + " must be finite.");
        return v;
    }

    internal static int Int(JToken t, string name, int min, int max)
    {
        if (t == null || t.Type != JTokenType.Integer) throw new ToolError(name + " must be an integer.");
        var v = (long)t;
        if (v < min || v > max) throw new ToolError($"{name} must be between {min} and {max}.");
        return (int)v;
    }
}

// Suit AI's pause for suit chips: skip the suit's chip tick while paused.
[HarmonyPatch(typeof(SuitBase), nameof(SuitBase.Execute))]
internal static class SuitBaseExecutePatch
{
    private static bool Prefix(SuitBase __instance) => !SuitApi.PausedChips.Contains(__instance.ReferenceId);
}

[HarmonyPatch(typeof(AdvancedSuit), nameof(AdvancedSuit.Execute))]
internal static class AdvancedSuitExecutePatch
{
    private static bool Prefix(AdvancedSuit __instance) => !SuitApi.PausedChips.Contains(__instance.ReferenceId);
}
