using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Motherboards;
using Assets.Scripts.Objects.Pipes;
using Objects.Pipes;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// One #! line in a chip's code: #!I (#!info), #!A (#!alarm) or #!P (#!prompt), on its own line.
/// Keys at the end of the line: cd=&lt;s&gt; (cooldown), notify=all|near|owner|&lt;player&gt;, sev=info|alarm (prompt
/// results), keep (prompt: resume the line's last AI session). A prompt line may start with a model ("haiku: ...")
/// or name a saved prompt ("@name").
/// </summary>
internal sealed class IcTag
{
    public char Kind;           // I, A or P
    public int Line;
    public string Raw;          // the line as written, trimmed
    public string Hash = "";    // of Raw: an edited line is a new alert, not a repeat of the old one
    public string Body = "";    // the text after the tag, keys removed
    public double Cooldown = 300;
    public bool CooldownSet;
    public string Notify;       // null = the host's default
    public string Sev;          // prompt results: info or alarm
    public bool Keep;
    public string Model;        // prompt: model alias named on the line
    public string PromptName;   // prompt: @name
    internal long NextHit;      // Stopwatch ticks; the hook samples a line at most once a second

    private static readonly Regex Head = new Regex(@"^\s*#!(info|alarm|prompt|I|A|P)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CdKey = new Regex(@"^cd=(\d+(\.\d+)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NotifyKey = new Regex(@"^notify=(\S{1,40})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SevKey = new Regex(@"^sev=(info|alarm)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ModelHead = new Regex(@"^([A-Za-z][\w.\-]{1,30}):\s", RegexOptions.CultureInvariant);
    public static readonly string[] PromptModels = { "haiku", "sonnet", "opus", "fable" };

    /// <summary>A #! tag on a line of its own, or null.</summary>
    public static IcTag Parse(string line, int index)
    {
        if (string.IsNullOrEmpty(line) || line.IndexOf("#!", StringComparison.Ordinal) < 0) return null;
        var m = Head.Match(line);
        if (!m.Success) return null;
        var word = m.Groups[1].Value.ToLowerInvariant();
        var t = new IcTag
        {
            Kind = word.StartsWith("i") ? 'I' : word.StartsWith("a") ? 'A' : 'P',
            Line = index,
            Raw = line.Trim(),
        };
        var tokens = line.Substring(m.Length).Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        // Keys come last on the line.
        while (tokens.Count > 0)
        {
            var last = tokens[tokens.Count - 1];
            Match k;
            if ((k = CdKey.Match(last)).Success && double.TryParse(k.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cd))
            {
                t.Cooldown = Math.Min(cd, 7 * 86400);
                t.CooldownSet = true;
            }
            else if ((k = NotifyKey.Match(last)).Success) t.Notify = k.Groups[1].Value.ToLowerInvariant() is var n && (n == "all" || n == "near" || n == "owner") ? n : k.Groups[1].Value;
            else if ((k = SevKey.Match(last)).Success) t.Sev = k.Groups[1].Value.ToLowerInvariant();
            else if (t.Kind == 'P' && last.Equals("keep", StringComparison.OrdinalIgnoreCase)) t.Keep = true;
            else break;
            tokens.RemoveAt(tokens.Count - 1);
        }
        var body = string.Join(" ", tokens);
        if (t.Kind == 'P')
        {
            var mm = ModelHead.Match(body + " ");
            // Only a model name counts ("Note: ..." is part of the prompt): the aliases, or a full claude-/gemini- name.
            if (mm.Success && IsModelWord(mm.Groups[1].Value))
            {
                t.Model = mm.Groups[1].Value.ToLowerInvariant();
                body = body.Substring(Math.Min(body.Length, mm.Length)).Trim();
            }
            if (body.StartsWith("@") && body.Length > 1 && body.IndexOf(' ') < 0) t.PromptName = body.Substring(1);
        }
        t.Body = body;
        t.Hash = HashOf(t.Raw);
        return t;
    }

    /// <summary>FNV-1a, the same on every run.</summary>
    public static string HashOf(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in s ?? "") { h ^= c; h = unchecked(h * 1099511628211UL); }
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static bool IsModelWord(string w)
    {
        w = w.ToLowerInvariant();
        return PromptModels.Contains(w) || w.StartsWith("claude-") || w.StartsWith("gemini");
    }

    /// <summary>A #! tag after an instruction on the same line: the game runs the instruction, so the tag is never seen.</summary>
    public static bool IsTrailing(string line)
    {
        if (string.IsNullOrEmpty(line)) return false;
        int hash = line.IndexOf('#');
        if (hash < 0 || hash + 1 >= line.Length || line[hash + 1] != '!') return false;
        return line.Substring(0, hash).Trim().Length > 0;
    }
}

/// <summary>
/// IC comment alerts. A comment-only line becomes a no-op step that the chip steps onto (checked in the game's
/// ProgrammableChip, game 0.2.6437). A prefix on that no-op step looks the line up in the chip's set of #! lines,
/// built when the code is set, and queues a hit with a copy of the registers. The work is done on the main thread
/// after the tick (<see cref="Pump"/>). Chips without #! lines pay one dictionary lookup per no-op step.
/// Chips run only on the authoritative game, so detection is host only.
/// Nothing here may throw into the chip's step: every hook body is wrapped.
/// </summary>
internal static class IcAlerts
{
    private sealed class RefEq : IEqualityComparer<ProgrammableChip>
    {
        public bool Equals(ProgrammableChip a, ProgrammableChip b) => ReferenceEquals(a, b);
        public int GetHashCode(ProgrammableChip c) => RuntimeHelpers.GetHashCode(c);
    }

    private sealed class Hit
    {
        public ProgrammableChip Chip;
        public IcTag Tag;
        public double[] Regs;
    }

    private static readonly ConcurrentDictionary<ProgrammableChip, IcTag[]> Tagged = new ConcurrentDictionary<ProgrammableChip, IcTag[]>(new RefEq());
    private static readonly ConcurrentQueue<Hit> Hits = new ConcurrentQueue<Hit>();
    private static int _tagged, _queued;
    private const int MaxQueued = 500;

    public static AccessTools.FieldRef<ProgrammableChip, double[]> Registers;

    /// <summary>True once both hooks are in place. Off = no IC alerts, chips run as without the mod.</summary>
    public static bool Hooked { get; private set; }

    /// <summary>After patching: checks that both hooks applied, else turns IC alerts off.</summary>
    public static void Init()
    {
        try
        {
            Registers = AccessTools.FieldRefAccess<ProgrammableChip, double[]>("_Registers");
            var noop = NoopPatch.Target();
            var set = AccessTools.Method(typeof(ProgrammableChip), nameof(ProgrammableChip.SetSourceCode), new[] { typeof(string) });
            bool a = noop != null && Harmony.GetPatchInfo(noop)?.Prefixes.Any(p => p.owner == SuitAiMod.ModId) == true;
            bool b = set != null && Harmony.GetPatchInfo(set)?.Postfixes.Any(p => p.owner == SuitAiMod.ModId) == true;
            Hooked = a && b;
        }
        catch (Exception e) { Log.Error("IC alert hook check failed", e); Hooked = false; }
        if (Hooked) Log.Info("IC comment alerts on (#!I, #!A, #!P lines).");
        else { Log.Warn("IC comment alerts are OFF: the game's chip code changed and the hook did not apply. Chips run as normal."); Tagged.Clear(); _tagged = 0; }
    }

    // ---------- hooks (any thread) ----------

    internal static void OnSourceSet(ProgrammableChip chip, string source)
    {
        try
        {
            if (chip == null) return;
            IcTag[] tags = null;
            if (!string.IsNullOrEmpty(source) && source.IndexOf("#!", StringComparison.Ordinal) >= 0)
            {
                var lines = source.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    var t = IcTag.Parse(lines[i].TrimEnd('\r'), i);
                    if (t == null) continue;
                    tags ??= new IcTag[lines.Length];
                    tags[i] = t;
                }
            }
            if (tags != null) Tagged[chip] = tags;
            else Tagged.TryRemove(chip, out _);
            _tagged = Tagged.Count;
        }
        catch (Exception e) { Log.Warn("IC alert parse failed: " + e.Message); }
    }

    internal static void OnNoop(ProgrammableChip chip, int index)
    {
        if (_tagged == 0 || chip == null) return;
        try
        {
            if (!Tagged.TryGetValue(chip, out var tags) || (uint)index >= (uint)tags.Length) return;
            var t = tags[index];
            if (t == null) return;
            long now = Stopwatch.GetTimestamp();
            long next = Interlocked.Read(ref t.NextHit);
            if (now < next) return;
            Interlocked.Exchange(ref t.NextHit, now + Stopwatch.Frequency);
            if (Interlocked.Increment(ref _queued) > MaxQueued) { Interlocked.Decrement(ref _queued); return; }
            var regs = Registers?.Invoke(chip);
            Hits.Enqueue(new Hit { Chip = chip, Tag = t, Regs = regs != null ? (double[])regs.Clone() : new double[18] });
        }
        catch { /* never into the chip's step */ }
    }

    // ---------- main thread ----------

    private static float _nextCheck;

    /// <summary>Main thread, every frame.</summary>
    public static void Pump()
    {
        int budget = 50;
        while (budget-- > 0 && Hits.TryDequeue(out var h))
        {
            Interlocked.Decrement(ref _queued);
            if (SuitAiNet.IsClient) continue;
            try { Handle(h); }
            catch (Exception e) { Log.Error("IC alert failed", e); }
        }
        if (SuitAiNet.IsClient || !Hooked) return;
        float now = Time.realtimeSinceStartup;
        if (now < _nextCheck) return;
        _nextCheck = now + 2f;
        try { CheckStopped(); }
        catch (Exception e) { Log.Error("Stopped-chip check failed", e); }
        if (Tagged.Count > 0)
            foreach (var c in Tagged.Keys.ToList()) if (!c) { Tagged.TryRemove(c, out _); Stopped.Remove(c); } // destroyed chips
        _tagged = Tagged.Count;
    }

    public static Thing HolderOf(ProgrammableChip chip)
    {
        try { return chip ? chip.ParentSlot?.Parent as Thing : null; }
        catch { return null; }
    }

    public static string NameOf(Thing t)
    {
        try { return t != null ? t.DisplayName : "chip"; }
        catch { return "chip"; }
    }

    private static void Handle(Hit h)
    {
        if (!h.Chip) return;
        var holder = HolderOf(h.Chip);
        var t = h.Tag;
        var values = new JObject();
        var filled = Fill(t.Body, h.Regs, holder, values);
        var lineText = Fill(t.Raw, h.Regs, holder, null);
        var name = NameOf(holder);
        long refId = holder != null ? holder.ReferenceId : 0;
        string notify = t.Notify ?? (string.Equals(SuitAiConfig.AlertNotify?.Value, "All", StringComparison.OrdinalIgnoreCase) ? "all" : null);

        if (t.Kind == 'P')
        {
            IcPrompts.Reached(new IcPrompts.Trigger
            {
                Holder = holder,
                Chip = h.Chip,
                Tag = t,
                Text = filled,
                LineText = lineText,
                Values = values,
                Regs = h.Regs,
                Notify = notify,
            });
            return;
        }

        bool alarm = t.Kind == 'A';
        var text = filled.Length > 0 ? filled : $"{name}: line {t.Line} reached";
        AlertBus.Raise(new AlertBus.Request
        {
            Severity = alarm ? "alarm" : "info",
            Type = alarm ? AlertType.Alarm : AlertType.Info,
            Text = text,
            Detail = $"{name} ({refId}), line {t.Line}: {text}",
            Source = "ic",
            Holder = holder,
            Line = t.Line,
            LineText = lineText,
            Values = values.Count > 0 ? values : null,
            Notify = notify,
            CooldownKey = "ic:" + refId.ToString(CultureInfo.InvariantCulture) + ":" + t.Line.ToString(CultureInfo.InvariantCulture) + ":" + t.Hash,
            CooldownSeconds = t.Cooldown,
        });
    }

    private static readonly Regex Placeholder = new Regex(@"\{(r\d{1,2}|sp|ra|db\.[A-Za-z]{1,40})\}", RegexOptions.CultureInvariant);

    /// <summary>Fills {r0}..{r15}, {sp}, {ra} and {db.LogicType} (the chip holder's own logic value) with live values.</summary>
    public static string Fill(string text, double[] regs, Thing holder, JObject used)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('{') < 0) return text ?? "";
        return Placeholder.Replace(text, m =>
        {
            var key = m.Groups[1].Value;
            double? v = null;
            if (key == "sp") v = regs != null && regs.Length > 16 ? regs[16] : (double?)null;
            else if (key == "ra") v = regs != null && regs.Length > 17 ? regs[17] : (double?)null;
            else if (key[0] == 'r' && int.TryParse(key.Substring(1), out var n) && n >= 0 && n <= 15) v = regs != null && n < regs.Length ? regs[n] : (double?)null;
            else if (key.StartsWith("db.") && holder is ILogicable l && Enum.TryParse<LogicType>(key.Substring(3), true, out var lt))
            {
                try { if (l.CanLogicRead(lt)) v = l.GetLogicValue(lt); } catch { }
            }
            if (v == null) return m.Value;
            if (used != null && used.Count < 24) used[key] = Math.Round(v.Value, 6);
            return Format(v.Value);
        });
    }

    public static string Format(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return v.ToString(CultureInfo.InvariantCulture);
        return Math.Abs(v) >= 1e7 ? v.ToString("0.###E+0", CultureInfo.InvariantCulture) : v.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // ---------- stopped-chip check (5.7) ----------

    private static readonly Dictionary<ProgrammableChip, string> Stopped = new Dictionary<ProgrammableChip, string>(new RefEq());

    private static void CheckStopped()
    {
        ResolveStopped();
        if (!(SuitAiConfig.StoppedChipCheck?.Value ?? true) || Tagged.Count == 0) return;
        foreach (var kv in Tagged.ToList())
        {
            var chip = kv.Key;
            if (!chip) continue;
            var holder = HolderOf(chip);
            if (holder == null || AlertBus.Gateways(holder).Count == 0) continue;
            var why = Problem(chip, holder);
            Stopped.TryGetValue(chip, out var was);
            if (why == was) continue;
            if (why == null) { Stopped.Remove(chip); continue; }
            Stopped[chip] = why;
            var name = NameOf(holder);
            AlertBus.Raise(new AlertBus.Request
            {
                Severity = "alarm",
                Type = AlertType.Stopped,
                Text = $"{name} stopped: {why}",
                Detail = $"{name} ({holder.ReferenceId}) has #! alert lines and stopped: {why}. Its alerts will not fire until it runs again.",
                Source = "stopped",
                Holder = holder,
                CooldownKey = "stopped:" + holder.ReferenceId.ToString(CultureInfo.InvariantCulture) + ":" + why,
                CooldownSeconds = 300,
            });
        }
    }

    // A stopped-chip alert ends when its chip runs again, or the housing is off, empty or gone. This runs with the
    // check turned off too, so an alert raised before that can still end.
    private static void ResolveStopped()
    {
        if (!AlertBus.InWorld()) return; // leaving: devices are being removed
        foreach (var a in AlertBus.All.Where(a => a.Type == AlertType.Stopped && a.Chip != 0 && a.Resolved == null).ToList())
        {
            Thing holder = null;
            try { holder = Referencable.Find<Thing>(a.Chip); } catch { }
            var chip = holder ? DeviceIcApi.ChipOf(holder) : null;
            if (chip && Problem(chip, holder) != null) continue;
            AlertBus.Resolve(a);
        }
    }

    // The game's error text carries colour tags.
    private static readonly Regex Tags = new Regex(@"<[^<>]{1,64}>", RegexOptions.CultureInvariant);

    // It also starts with "Error", which the alert says already.
    private static readonly Regex ErrorWord = new Regex(@"^Error[:\s]+(?=\S)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Why a chip is not running, or null. Turning its housing Off by hand is not a fault, whatever its code does.
    private static string Problem(ProgrammableChip chip, Thing holder)
    {
        try
        {
            if (holder is ILogicable sw && sw.CanLogicRead(LogicType.On) && !(sw.GetLogicValue(LogicType.On) > 0)) return null;
        }
        catch { }
        string code = null;
        try { code = ErrorWord.Replace(Tags.Replace(chip.GetErrorCode() ?? "", "").Trim(), ""); } catch { }
        if (chip.CompilationError) return "compile error" + (string.IsNullOrEmpty(code) ? "" : " (" + code + ")");
        if (!string.IsNullOrEmpty(code)) return "error (" + code + ")";
        if (holder is ILogicable l)
        {
            try
            {
                bool powered = !l.CanLogicRead(LogicType.Power) || l.GetLogicValue(LogicType.Power) > 0;
                if (!powered) return "no power";
            }
            catch { }
        }
        return null;
    }

    /// <summary>Host: the chips with #! lines, for the PROMPTS list and the IC view.</summary>
    public static int TaggedChips => Tagged.Count;
}

[HarmonyPatch]
internal static class NoopPatch
{
    public static MethodBase Target()
    {
        var t = AccessTools.Inner(typeof(ProgrammableChip), "_NOOP_Operation");
        return t == null ? null : AccessTools.Method(t, "Execute", new[] { typeof(int) });
    }

    private static MethodBase TargetMethod() => Target() ?? throw new Exception("ProgrammableChip._NOOP_Operation.Execute not found");

    // ____Chip: the operation's protected _Chip field (declared on the base _Operation).
    private static void Prefix(int index, ProgrammableChip ____Chip) => IcAlerts.OnNoop(____Chip, index);
}

[HarmonyPatch(typeof(ProgrammableChip), nameof(ProgrammableChip.SetSourceCode), new[] { typeof(string) })]
internal static class SetSourcePatch
{
    private static void Postfix(ProgrammableChip __instance, string sourceCode) => IcAlerts.OnSourceSet(__instance, sourceCode);
}
