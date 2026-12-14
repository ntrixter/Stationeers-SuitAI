using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SuitAI;

/// <summary>
/// Whether a path is a link (symlink, junction or other name surrogate) that could lead outside a folder.
/// A ReparsePoint attribute alone is not enough: Windows Data Deduplication, OneDrive placeholders and
/// compressed (WOF) files are reparse points too, but they are ordinary files with their data stored elsewhere.
/// Data Deduplication marks most files over 32 KB on a deduplicated volume, e.g. the Stationpedia's index.md
/// on a Windows Server host, which made reads of it fail.
/// </summary>
internal static class PathLinks
{
    private const uint NameSurrogateBit = 0x20000000; // IsReparseTagNameSurrogate: symlinks, junctions, etc.

    /// <summary>True when the path exists and is a link, or when that cannot be determined.</summary>
    public static bool IsLink(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return false;
        try
        {
            var tag = ReparseTag(path);
            return tag == null || (tag.Value & NameSurrogateBit) != 0;
        }
        catch { return true; } // not Windows, or the tag could not be read: treat it as a link
    }

    /// <summary>True when any part of full below root (full included) is a link.</summary>
    public static bool CrossesLink(string root, string full)
    {
        try
        {
            var r = root.TrimEnd('\\', '/');
            var dir = full;
            while (dir != null && dir.Length > r.Length)
            {
                if (IsLink(dir)) return true;
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { return true; }
        return false;
    }

    // FindFirstFile reports the reparse tag in dwReserved0 when FILE_ATTRIBUTE_REPARSE_POINT is set.
    private static uint? ReparseTag(string path)
    {
        var h = FindFirstFileW(path.TrimEnd('\\', '/'), out var data);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
        FindClose(h);
        if ((data.dwFileAttributes & (uint)FileAttributes.ReparsePoint) == 0) return null;
        return data.dwReserved0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr hFindFile);
}
