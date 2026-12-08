using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Assets.Scripts.UI;
using HarmonyLib;

namespace SuitAI;

// Writes the game's own Stationpedia (built at runtime from the prefabs) to text files so Claude
// can Grep and Read them. One file per page plus index.md. Rewritten only when the content changes.
public static class StationpediaDump
{
    public static string Dir => Path.Combine(SuitAiConfig.DataDir, "stationpedia");

    // True when path is inside the dump folder. Claude may only read there.
    public static bool Contains(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            var dir = Path.GetFullPath(Dir).TrimEnd('\\', '/');
            return full.Equals(dir, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(dir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private const string StampFile = ".stamp";
    private static bool _writtenThisRun;
    private static readonly object WriteLock = new object();

    // Fields shown in the page header or not useful as text.
    private static readonly HashSet<string> SkipFields = new HashSet<string>
    {
        "Key", "Title", "Description", "Text", "SortPriority", "ImportantPage", "PrefabName", "PrefabHash",
        "PrefabHashString", "DisplayFilter", "CustomSpriteToUse", "PageCustomCategories",
    };

    private static readonly Dictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["LogicInsert"] = "Logic types",
        ["LogicSlotInsert"] = "Slot logic types",
        ["ModeInsert"] = "Modes",
        ["ConnectionInsert"] = "Connections",
        ["SlotInserts"] = "Slots",
        ["HowToBuild"] = "How to build",
        ["BuildStates"] = "Build states",
        ["StructVersionInsert"] = "Structure versions",
        ["LogicBindings"] = "Bindings",
        ["LogicInstructions"] = "Instructions",
        ["ConstructedThings"] = "Constructs",
        ["ProducedThingsInserts"] = "Produces",
        ["ConstructedByKits"] = "Constructed by kits",
        ["ResourcesUsed"] = "Resources used",
        ["UsedIn"] = "Used in",
        ["CombustionInserts"] = "Combustion",
        ["LifeRequirements"] = "Life requirements",
        ["FoundInOre"] = "Found in ore",
        ["FoundInGas"] = "Found in gas",
        ["FoundInFermentation"] = "Found in fermentation",
        ["StationSuitInfo"] = "Suit",
        ["DrillHeadProperties"] = "Drill head",
    };

    private static readonly Regex Tags = new Regex("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new Regex("[ \t]+", RegexOptions.Compiled);
    private static readonly Regex BlankLines = new Regex("\n{3,}", RegexOptions.Compiled);

    // Called from the Regenerate patch (game start, language change) and before Claude starts,
    // in case the pages were built before the patch was applied.
    public static void Write(bool force)
    {
        if (_writtenThisRun && !force) return;
        try
        {
            Directory.CreateDirectory(Dir); // --add-dir needs it to exist before the dump finishes
            var pages = Stationpedia.StationpediaPages;
            if (pages == null || pages.Count == 0) return;

            var gasNames = new Dictionary<Assets.Scripts.Atmospherics.Chemistry.GasType, string>();
            foreach (var page in pages)
                if (page != null && !string.IsNullOrEmpty(page.Key) && page.GasType != Assets.Scripts.Atmospherics.Chemistry.GasType.Undefined && !gasNames.ContainsKey(page.GasType))
                    gasNames[page.GasType] = Clean(page.Title) + " (" + FileName(page.Key) + ")";

            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var index = new StringBuilder("# Stationpedia index\nTitle | page file | prefab hash\n\n");
            foreach (var page in pages.ToList())
            {
                if (page == null || string.IsNullOrEmpty(page.Key) || page.Key.EndsWith("Template")) continue;
                var title = Clean(page.Title);
                string body;
                try { body = Render(page, title, gasNames); }
                catch (Exception e) { Log.Warn($"Stationpedia page {page.Key}: {e.Message}"); continue; }
                if (body == null) continue;
                var name = FileName(page.Key);
                if (files.ContainsKey(name)) continue;
                files[name] = body;
                index.Append(title).Append(" | ").Append(name);
                if (page.PrefabHash != 0) index.Append(" | ").Append(page.PrefabHash);
                index.Append('\n');
            }
            if (files.Count == 0) return;
            files["index.md"] = index.ToString();
            _writtenThisRun = true;

            // Building the text needs the main thread; writing the files does not.
            Task.Run(() => Save(files));
        }
        catch (Exception e)
        {
            Log.Error("Stationpedia dump failed", e);
        }
    }

    private static void Save(Dictionary<string, string> files)
    {
        lock (WriteLock)
        {
            try
            {
                var stamp = Hash(files);
                var dir = Dir;
                var stampPath = Path.Combine(dir, StampFile);
                if (File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp) return;

                Directory.CreateDirectory(dir);
                foreach (var old in Directory.GetFiles(dir))
                    if (!files.ContainsKey(Path.GetFileName(old))) File.Delete(old);
                foreach (var kv in files)
                    File.WriteAllText(Path.Combine(dir, kv.Key), kv.Value);
                File.WriteAllText(stampPath, stamp);
                Log.Info($"Stationpedia written: {files.Count - 1} pages to {dir}");
            }
            catch (Exception e)
            {
                Log.Error("Stationpedia write failed", e);
            }
        }
    }

    private static string Render(StationpediaPage page, string title, IDictionary<Assets.Scripts.Atmospherics.Chemistry.GasType, string> gasNames)
    {
        var description = Clean(page.Description);
        var sb = new StringBuilder();
        var sections = new StringBuilder();
        var props = new StringBuilder();

        foreach (var f in typeof(StationpediaPage).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (SkipFields.Contains(f.Name) || IsUnityObject(f.FieldType)) continue;
            var value = f.GetValue(page);
            if (value == null) continue;

            if (value is IList list)
            {
                var lines = new List<string>();
                foreach (var item in list)
                {
                    var line = Flatten(item);
                    if (!string.IsNullOrEmpty(line)) lines.Add("- " + line);
                }
                if (lines.Count == 0) continue;
                sections.Append("\n## ").Append(Label(f.Name)).Append('\n');
                foreach (var l in lines) sections.Append(l).Append('\n');
            }
            else if (value is string s)
            {
                s = Clean(s);
                if (s.Length > 0) props.Append("- ").Append(Label(f.Name)).Append(": ").Append(s.Replace("\n", " ")).Append('\n');
            }
            else if (value is bool b)
            {
                if (b) props.Append("- ").Append(Label(f.Name)).Append(": yes\n");
            }
            else if (value is int i)
            {
                if (i != 0) props.Append("- ").Append(Label(f.Name)).Append(": ").Append(i).Append('\n');
            }
            else if (value is Enum en)
            {
                var n = en.ToString();
                if (n != "Undefined" && n != "None" && n != "0") props.Append("- ").Append(Label(f.Name)).Append(": ").Append(n).Append('\n');
            }
            else if (!f.FieldType.IsPrimitive)
            {
                var line = Flatten(value);
                if (!string.IsNullOrEmpty(line)) sections.Append("\n## ").Append(Label(f.Name)).Append('\n').Append(line).Append('\n');
            }
        }

        if (title.Length == 0 && description.Length == 0 && props.Length == 0 && sections.Length == 0) return null;

        sb.Append("# ").Append(title.Length > 0 ? title : page.Key).Append('\n');
        sb.Append("Page: ").Append(page.Key).Append('\n');
        if (!string.IsNullOrEmpty(page.PrefabName)) sb.Append("Prefab: ").Append(page.PrefabName).Append('\n');
        if (page.PrefabHash != 0) sb.Append("Prefab hash: ").Append(page.PrefabHash).Append('\n');
        if (description.Length > 0) sb.Append("\n## Description\n").Append(description).Append('\n');
        if (props.Length > 0) sb.Append("\n## Properties\n").Append(props);
        sb.Append(sections);
        if (page.GasType != Assets.Scripts.Atmospherics.Chemistry.GasType.Undefined)
        {
            try { sb.Append(GasPhase.Section(page.GasType, gasNames)); }
            catch (Exception e) { Log.Warn($"Gas phase data for {page.Key}: {e.Message}"); }
        }
        return sb.ToString();
    }

    // One line from an insert object: its non-empty text and number fields, joined.
    private static string Flatten(object item)
    {
        if (item == null) return null;
        if (item is string str) return Clean(str);
        var parts = new List<string>();
        foreach (var f in item.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (IsUnityObject(f.FieldType)) continue;
            var v = f.GetValue(item);
            if (v == null) continue;
            string text;
            if (v is string s) text = Clean(s).Replace("\n", " ");
            else if (v is int i) { if (i == 0) continue; text = i.ToString(); }
            else if (v is float fl) { if (fl == 0) continue; text = fl.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture); }
            else if (v is bool b) { if (!b) continue; text = "yes"; }
            else if (v is Enum en) text = en.ToString();
            else continue;
            if (text.Length == 0) continue;
            if (f.Name == "PageLink") text = "(page " + FileName(text) + ")";
            else if (f.Name.EndsWith("Hash")) text = "hash " + text;
            parts.Add(text);
        }
        return string.Join(" | ", parts);
    }

    private static bool IsUnityObject(Type t) => typeof(UnityEngine.Object).IsAssignableFrom(t);

    private static string Label(string field)
    {
        if (Labels.TryGetValue(field, out var l)) return l;
        var name = field.EndsWith("Text") && field.Length > 4 ? field.Substring(0, field.Length - 4) : field;
        var sb = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1])) sb.Append(' ').Append(char.ToLowerInvariant(c));
            else sb.Append(i == 0 ? c : char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("<sup>o</sup>", "°").Replace("<br>", "\n").Replace("\r", "");
        s = Tags.Replace(s, "");
        s = Spaces.Replace(s, " ");
        s = BlankLines.Replace(s, "\n\n");
        return s.Trim();
    }

    private static string FileName(string key)
    {
        var bad = Path.GetInvalidFileNameChars();
        var chars = key.Select(c => bad.Contains(c) ? '_' : c).ToArray();
        return new string(chars) + ".md";
    }

    private static string Hash(Dictionary<string, string> files)
    {
        using var sha = SHA1.Create();
        var sb = new StringBuilder();
        foreach (var kv in files.OrderBy(k => k.Key, StringComparer.Ordinal))
            sb.Append(kv.Key).Append('\0').Append(kv.Value).Append('\0');
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "");
    }
}

[HarmonyPatch(typeof(Stationpedia), nameof(Stationpedia.Regenerate))]
internal static class StationpediaRegeneratePatch
{
    private static void Postfix() => StationpediaDump.Write(force: true);
}
