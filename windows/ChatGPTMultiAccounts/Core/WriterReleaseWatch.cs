namespace ChatGPTMultiAccounts.Core;

// Codex can release the byte-range lock without removing or changing the file.
// Probe only blocked paths. A wake-up merely schedules the normal serial sync,
// which still has to acquire the writer lock and validate both histories.
internal sealed class WriterReleaseWatch(Action wake) : IDisposable
{
    readonly object gate = new();
    readonly HashSet<string> waiting = new(StringComparer.OrdinalIgnoreCase);
    System.Threading.Timer? timer;
    bool disposed;

    public void Update(IReadOnlyCollection<string> paths)
    {
        lock (gate)
        {
            if (disposed) return;
            waiting.Clear();
            waiting.UnionWith(paths);
            if (waiting.Count == 0) timer?.Change(Timeout.Infinite, Timeout.Infinite);
            else
            {
                timer ??= new System.Threading.Timer(_ => Probe());
                timer.Change(0, Timeout.Infinite);
            }
        }
    }

    void Probe()
    {
        bool released;
        lock (gate)
        {
            if (disposed || waiting.Count == 0) return;
            released = waiting.RemoveWhere(Released) > 0;
            if (waiting.Count > 0) timer!.Change(500, Timeout.Infinite);
        }
        if (released) wake();
    }

    // On Windows a foreign exclusive lock blocks ReadFile at byte zero, even
    // on a zero-length file. A successful EOF read is enough to wake the queue.
    // Avoid grabbing a competing lock or throwing an exception on every busy poll.
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool ReadFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, out byte value,
        int length, out int read, IntPtr overlapped);

    internal static bool Released(string path)
    {
        try
        {
            if (Junction.IsLink(Path.GetDirectoryName(path)!) || new FileInfo(path).LinkTarget != null) return false;
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadFile(file, out _, 1, out _, IntPtr.Zero);
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            waiting.Clear();
            timer?.Dispose();
        }
    }
}
