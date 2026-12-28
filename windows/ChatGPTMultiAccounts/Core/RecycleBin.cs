using System.Text;

namespace ChatGPTMultiAccounts.Core;

/// <summary>Brings back what this app sent to the Recycle Bin. Windows keeps each deleted item in
/// <c>&lt;drive&gt;\$Recycle.Bin\&lt;user's SID&gt;</c> as <c>$R…</c>, next to a small <c>$I…</c> file that names where it
/// came from; Explorer's Restore moves <c>$R…</c> back and removes <c>$I…</c>, and so does this.</summary>
public static class RecycleBin
{
    /// <summary>Moves the folder most recently deleted from <paramref name="original"/> to
    /// <paramref name="destination"/>, which must not exist. False when the Recycle Bin has no such folder.</summary>
    public static bool Restore(string original, string destination)
    {
        if (!OperatingSystem.IsWindows()) return false;
        string? sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        string? root = Path.GetPathRoot(Path.GetFullPath(original));
        if (sid == null || string.IsNullOrEmpty(root)) return false;
        string bin = Path.Combine(root, "$Recycle.Bin", sid);
        if (!Directory.Exists(bin)) return false;
        string? best = null;
        DateTime newest = DateTime.MinValue;
        foreach (string info in Directory.EnumerateFiles(bin, "$I*"))
        {
            if (ReadInfo(info) is not var (from, deleted)) continue;
            if (!Files.Normalize(from).Equals(Files.Normalize(original), StringComparison.OrdinalIgnoreCase)) continue;
            if (!Directory.Exists(ItemOf(info)) || deleted <= newest) continue;
            best = info;
            newest = deleted;
        }
        if (best == null) return false;
        Directory.Move(ItemOf(best), destination);
        File.Delete(best);
        return true;
    }

    static string ItemOf(string info) => Path.Combine(Path.GetDirectoryName(info)!, "$R" + Path.GetFileName(info)[2..]);

    /// <summary>Where a deleted item came from and when, from its <c>$I…</c> file: a version (8 bytes), the size (8), the
    /// time (8, a FILETIME), then the path: 260 UTF-16 characters in version 1 (Windows Vista to 8), its length in
    /// characters (4) and the characters in version 2 (Windows 10 and later). Null when it isn't such a file.</summary>
    public static (string Path, DateTime Deleted)? ReadInfo(string file)
    {
        try
        {
            byte[] data = File.ReadAllBytes(file);
            if (data.Length < 28) return null;
            long version = BitConverter.ToInt64(data, 0);
            DateTime deleted = DateTime.FromFileTimeUtc(BitConverter.ToInt64(data, 16));
            string path;
            if (version == 1 && data.Length >= 24 + 520)
                path = Encoding.Unicode.GetString(data, 24, 520);
            else if (version == 2 && BitConverter.ToInt32(data, 24) is int chars && chars > 0 && 28 + 2L * chars <= data.Length)
                path = Encoding.Unicode.GetString(data, 28, 2 * chars);
            else
                return null;
            int end = path.IndexOf('\0');
            return (end >= 0 ? path[..end] : path, deleted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
