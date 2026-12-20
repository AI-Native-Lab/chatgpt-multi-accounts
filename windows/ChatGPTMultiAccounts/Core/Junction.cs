using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ChatGPTMultiAccounts.Core;

/// <summary>Directory junctions: a folder that shows another folder's contents. Any Windows user can make one (a
/// symbolic link needs Developer Mode or an administrator), and removing a junction never touches the folder it
/// points to. On other systems, where only the tests run, a symbolic link stands in.</summary>
public static class Junction
{
    /// <summary>Whether <paramref name="path"/> is a link (a junction or a symbolic link), even one whose target is
    /// gone.</summary>
    public static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget != null; }
        catch { return false; }
    }

    /// <summary>The folder a link points to, as a full path; null when <paramref name="path"/> isn't a link.</summary>
    public static string? Target(string path)
    {
        try
        {
            if (new DirectoryInfo(path).LinkTarget is not string target) return null;
            // A junction keeps its target as an NT path (\??\C:\…).
            foreach (string prefix in new[] { @"\??\", @"\\?\" })
                if (target.StartsWith(prefix, StringComparison.Ordinal)) target = target[prefix.Length..];
            return Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, target));
        }
        catch { return null; }
    }

    /// <summary>Whether <paramref name="link"/> is a link to <paramref name="folder"/>.</summary>
    public static bool PointsTo(string link, string folder) =>
        Target(link) is string target && Files.Normalize(target).Equals(Files.Normalize(folder), StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes <paramref name="link"/>, which must not exist yet, a junction to <paramref name="target"/>.</summary>
    public static void Create(string link, string target)
    {
        if (Files.Exists(link) || IsLink(link)) throw new IOException($"{link} already exists.");
        target = Path.GetFullPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        Directory.CreateDirectory(link);
        try { SetMountPoint(link, target.TrimEnd('\\')); }
        catch
        {
            try { Directory.Delete(link); } catch { }
            throw;
        }
    }

    /// <summary>Removes the link itself. The folder it points to, and everything in it, stays as it is.</summary>
    public static void Remove(string link)
    {
        if (!IsLink(link)) throw new IOException($"{link} isn't a link.");
        // RemoveDirectory removes a junction whatever its target holds; on other systems a symbolic link is a file.
        if (OperatingSystem.IsWindows()) Directory.Delete(link, recursive: false);
        else File.Delete(link);
    }

    const uint MountPointTag = 0xA0000003, SetReparsePoint = 0x000900A4, GenericWrite = 0x40000000;
    const uint ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;

    /// <summary>Writes a mount-point reparse point (what <c>mklink /J</c> makes) on the empty folder
    /// <paramref name="link"/>.</summary>
    static void SetMountPoint(string link, string target)
    {
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] print = Encoding.Unicode.GetBytes(target);
        // REPARSE_DATA_BUFFER: tag, data length, reserved, then the two names' offsets and lengths, then both names,
        // each followed by a null character.
        int names = substitute.Length + 2 + print.Length + 2;
        var data = new byte[16 + names];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), MountPointTag);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), checked((ushort)(8 + names)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), checked((ushort)substitute.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), checked((ushort)(substitute.Length + 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)print.Length));
        substitute.CopyTo(data, 16);
        print.CopyTo(data, 16 + substitute.Length + 2);

        using var handle = CreateFileW(link, GenericWrite, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"Couldn't open {link}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        if (!DeviceIoControl(handle, SetReparsePoint, data, data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException($"Couldn't link {link} to {target}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize,
                                       out int returned, IntPtr overlapped);
}
