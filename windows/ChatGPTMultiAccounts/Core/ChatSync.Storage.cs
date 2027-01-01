using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> nextCompression =
        new(StringComparer.OrdinalIgnoreCase);

    // NTFS compresses new files under a compressed directory, but files in use
    // during the initial conversion can be left behind. Finish at most one per
    // profile per pass, after normal sync, with the native thread lock held.
    static void CompressIdleSession(Data target)
    {
        var window = target.Window;
        try
        {
            long now = Environment.TickCount64;
            if (nextCompression.TryGetValue(window.Home, out long next) && now < next) return;
            nextCompression[window.Home] = now + 60_000;
            if (!Live.Supported(window)) return;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (string folder in SharedChats.Folders)
            {
                var root = new DirectoryInfo(Path.Combine(window.Home, folder));
                if (!root.Exists || root.LinkTarget != null || !root.Attributes.HasFlag(FileAttributes.Compressed)) continue;
                foreach (var file in root.EnumerateFiles("rollout-*.jsonl", options))
                {
                    if (file.Attributes.HasFlag(FileAttributes.Compressed) || file.Length < 16384) continue;
                    string key = SessionKey(file.FullName);
                    if (!Guid.TryParseExact(key, "D", out _)) continue;
                    // A continuation can have a different logical writer ID. Old
                    // segments and local subthreads may have no current index row.
                    string id = target.Chats.Values.FirstOrDefault(c =>
                        string.Equals(c.File, file.FullName, StringComparison.OrdinalIgnoreCase))?.Id ?? key;
                    if (CompressIfIdle(window, id, file.FullName)) return;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("kernel32.dll")]
    static extern bool DeviceIoControl(SafeFileHandle file, uint code, ref ushort mode, int size,
        IntPtr output, int capacity, out int returned, IntPtr overlapped);

    internal static bool CompressIfIdle(Window window, string id, string path)
    {
        try
        {
            var file = new FileInfo(path);
            const FileAttributes skip = FileAttributes.Compressed | FileAttributes.Encrypted |
                FileAttributes.ReadOnly | FileAttributes.ReparsePoint | FileAttributes.SparseFile;
            if (!file.Exists || (file.Attributes & skip) != 0 || file.Length < 16384 ||
                !file.Name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) || !SharedChats.IsPlainChat(path) ||
                file.Directory?.Attributes.HasFlag(FileAttributes.Compressed) != true || !ValidRollout(window, path))
                return false;
            using var guard = Live.Acquire(window, id);
            if (guard == null) return false;
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            ushort mode = 1; // COMPRESSION_FORMAT_DEFAULT
            return DeviceIoControl(handle, 0x9C040, ref mode, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
