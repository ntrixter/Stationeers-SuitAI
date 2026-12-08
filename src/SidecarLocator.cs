using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Finds the StationMCP sidecar without any setup by the player. The StationMCP mod ships it as
/// Sidecar\StationMCP.Server-win-x64.zip (self-contained, no .NET needed). It cannot run from inside a mod
/// folder (LaunchPad would load its DLLs as plugins), so it is unpacked once to
/// %LOCALAPPDATA%\SuitAI\StationMCP\&lt;version&gt;\StationMCP.Server.exe.
/// Looks in the mods listed in modconfig.xml first, then the Steam Workshop folder, then the local mods folder.
/// </summary>
internal static class SidecarLocator
{
    private const string ZipName = "StationMCP.Server-win-x64.zip";
    private const string ExeName = "StationMCP.Server.exe";

    /// <summary>Full path to the unpacked sidecar, or null with <paramref name="why"/> set.</summary>
    public static string Find(out string why)
    {
        why = null;
        string zip;
        try { zip = Candidates().Select(d => Path.Combine(d, "Sidecar", ZipName)).FirstOrDefault(File.Exists); }
        catch (Exception e) { why = "Could not look for the StationMCP mod: " + e.Message; return null; }
        if (zip == null)
        {
            why = "The StationMCP mod (with its Sidecar folder) was not found.";
            return null;
        }

        var modDir = Path.GetDirectoryName(Path.GetDirectoryName(zip));
        var version = ReadVersion(modDir) ?? new FileInfo(zip).LastWriteTimeUtc.ToString("yyyyMMddHHmmss");
        var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuitAI", "StationMCP", Safe(version));
        var exe = Path.Combine(target, ExeName);
        if (File.Exists(exe)) return exe;

        try
        {
            var temp = target + ".tmp";
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            Directory.CreateDirectory(temp);
            var root = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue; // folder entry
                    var dest = Path.GetFullPath(Path.Combine(temp, entry.FullName));
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // stays inside the folder
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using var src = entry.Open();
                    using var dst = File.Create(dest);
                    src.CopyTo(dst);
                }
            }
            if (!File.Exists(Path.Combine(temp, ExeName))) { why = $"{ZipName} has no {ExeName}."; return null; }
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(temp, target);
            Log.Info($"Unpacked the StationMCP sidecar {version} from {zip} to {target}.");
            return exe;
        }
        catch (Exception e)
        {
            why = $"Could not unpack the StationMCP sidecar to {target}: {e.Message}";
            return null;
        }
    }

    private static IEnumerable<string> Candidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Stationeers");
        var gameDir = Directory.GetParent(Application.dataPath)?.FullName;

        // Enabled mods, as LaunchPad lists them (a dedicated server keeps modconfig.xml next to its exe).
        foreach (var config in new[] { Path.Combine(docs, "modconfig.xml"), gameDir == null ? null : Path.Combine(gameDir, "modconfig.xml") })
        {
            if (config == null || !File.Exists(config)) continue;
            foreach (Match m in Regex.Matches(File.ReadAllText(config), "<Path\\s+Value=\"([^\"]+)\""))
            {
                var dir = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
                if (seen.Add(dir)) yield return dir;
            }
        }

        // Steam Workshop: <library>\steamapps\workshop\content\544550\<id>, beside steamapps\common\<game>.
        var steamapps = gameDir == null ? null : Directory.GetParent(gameDir)?.Parent?.FullName;
        var workshop = steamapps == null ? null : Path.Combine(steamapps, "workshop", "content", "544550");
        if (workshop != null && Directory.Exists(workshop))
            foreach (var dir in Directory.GetDirectories(workshop))
                if (seen.Add(dir)) yield return dir;

        var local = Path.Combine(docs, "mods");
        if (Directory.Exists(local))
            foreach (var dir in Directory.GetDirectories(local))
                if (seen.Add(dir)) yield return dir;
    }

    private static string ReadVersion(string modDir)
    {
        try
        {
            var about = Path.Combine(modDir, "About", "About.xml");
            if (!File.Exists(about)) return null;
            var m = Regex.Match(File.ReadAllText(about), "<Version>\\s*([^<\\s]+)\\s*</Version>");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    private static string Safe(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }
}
