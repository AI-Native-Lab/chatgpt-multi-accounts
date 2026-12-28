using System.Globalization;

namespace ChatGPTMultiAccounts.Core;

/// <summary>Tidies up what sharing chats left behind, once it is off (see <see cref="SharedChats"/>).
///
/// While sharing was on, every window's chats were one set of files in the main ChatGPT's folders. Archiving a chat in
/// one window moved the file the others listed, and turning sharing off left the accounts' chats there, and gave
/// each account its folders from before, which lack what its window added meanwhile. This, in order:
/// 1. puts a chat a window lists back where it looks for it, when another window moved it away;
/// 2. adds to a chat file a window lists the lines its window has read that the file lacks, from another copy;
/// 3. removes a second file of a chat a window lists elsewhere (left by archiving), once the listed one holds all of it;
/// 4. removes a chat file in the main ChatGPT's folder that it doesn't list and an account has, once an account's copy
///    holds all of it. Otherwise (the two went different ways, or one is compressed) it is set aside in
///    &lt;home&gt;\sharing\set-aside. A file no account has stays, and so does one an account's database lists there
///    (see <see cref="SharedChats.Repoint"/>, which runs first).
/// What is removed goes to the Recycle Bin, as one folder. A chat a window lists stays where it is, whoever started
/// it; this changes no database. Every window must be closed, the main ChatGPT's too.</summary>
public static class SharingCleanup
{
    /// <summary>A copy of ChatGPT: its CODEX_HOME, and how messages name it.</summary>
    public sealed record Window(string Id, string Label, string Home);

    public sealed class Report
    {
        public int Recovered, StillMissing, Extended, Removed, SetAside, Kept, InUse, Failed;
        public long RemovedBytes;
        /// <summary>Where what was removed is, when the Recycle Bin didn't take it.</summary>
        public string? NotTrashed;
        public readonly List<string> Notes = new();
        /// <summary>The folders files were moved out of.</summary>
        public readonly HashSet<string> Emptied = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Written once the clean-up is done, so it isn't offered again.</summary>
    public static string DoneFile(Layout layout) => Path.Combine(layout.SharingFolder, "cleaned-up");

    /// <summary>Whether sharing chats was used here and what it left wasn't tidied up yet.</summary>
    public static bool Needed(Layout layout) => Directory.Exists(layout.SharingFolder) && !File.Exists(DoneFile(layout));

    /// <summary>One window's chats: its files, what its database lists, and how far it has read each chat.</summary>
    sealed class Chats
    {
        public required Window Window { get; init; }
        /// <summary>Its chat files by <see cref="Key"/>: paths inside its CODEX_HOME.</summary>
        public Dictionary<string, List<string>> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The chat files its database lists, with their thread ids. Null when that can't be read.</summary>
        public Dictionary<string, string?>? Listed { get; set; }
        /// <summary>Where its database lists each chat, by key.</summary>
        public Dictionary<string, string> ListedByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How many bytes of each chat's file it has read: thread id → bytes.</summary>
        public Dictionary<string, long> Seen { get; set; } = new();
        /// <summary>The chat files it lists by their path in the main ChatGPT's folder, not its own.</summary>
        public HashSet<string> InMain { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Full(string relative) => Path.Combine(Window.Home, relative);

        public void Add(string relative)
        {
            if (!Files.TryGetValue(Key(relative), out var list)) Files[Key(relative)] = list = new();
            list.Add(relative);
        }

        /// <summary>Whether its database lists this file, as it is named or in the other form.</summary>
        public bool Lists(string relative) =>
            Listed != null && (Listed.ContainsKey(relative) || SharedChats.OtherForm(relative) is string other && Listed.ContainsKey(other));

        public IEnumerable<string> Copies(string key) =>
            Files.TryGetValue(key, out var list) ? list.Select(Full) : Enumerable.Empty<string>();
    }

    /// <summary>Tidies up the main ChatGPT's folder and <paramref name="accounts"/>' (see the class notes).
    /// <paramref name="trash"/> moves a folder to the Recycle Bin.</summary>
    public static Report Run(Layout layout, IReadOnlyList<Window> accounts, Action<string> trash, Action<string>? progress = null)
    {
        var report = new Report();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string removed = Path.Combine(layout.SharingFolder, $"removed-{stamp}");
        string aside = Path.Combine(layout.SharingFolder, "set-aside", $"main-{stamp}");

        progress?.Invoke("Reading which chats each window lists…");
        Chats main;
        try { main = Load(new Window("main", "the main ChatGPT", layout.MainCodexHome), null, report); }
        catch (Exception e) when (e is not MultiException)
        {
            throw new MultiException($"Couldn't read which chats the main ChatGPT lists ({e.Message}), so nothing was changed.");
        }
        if (main.Listed is not { Count: > 0 })
            throw new MultiException($"The main ChatGPT's list of chats (in {layout.MainCodexHome}) isn't there or is empty, so nothing was changed.");
        var windows = new List<Chats> { main };
        windows.AddRange(accounts.Select(a => Load(a, layout.MainCodexHome, report)));
        var others = windows.Skip(1).ToList();
        // What sharing kept aside may hold a chat too.
        var kept = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in new[] { "conflicts", "set-aside" }.Select(f => Path.Combine(layout.SharingFolder, f)).Where(Directory.Exists))
            foreach (var file in SharedChats.ChatFiles(folder).Where(f => IsChat(f.Name)))
            {
                if (!kept.TryGetValue(Key(file.Name), out var list)) kept[Key(file.Name)] = list = new();
                list.Add(file.FullName);
            }
        IEnumerable<string> Everywhere(string key) =>
            windows.SelectMany(w => w.Copies(key)).Concat(kept.GetValueOrDefault(key) ?? new List<string>());

        // 1. A chat a window lists, moved away by another window.
        progress?.Invoke("Putting back chats that were moved…");
        foreach (var chats in windows.Where(c => c.Listed != null))
            foreach (string relative in chats.Listed!.Keys.ToList())
            {
                if (Existing(chats, relative) != null) continue;
                string target = chats.Full(relative);
                var copies = Everywhere(Key(relative)).ToList();
                if (copies.Count == 0)
                {
                    report.StillMissing++;
                    report.Notes.Add($"Couldn't find {target}, which {chats.Window.Label} lists, anywhere");
                    continue;
                }
                string source = Best(copies, SharedChats.IsPlainChat(target));
                if (SharedChats.IsPlainChat(source) != SharedChats.IsPlainChat(target)) target = SharedChats.OtherForm(target)!;
                Try(report, $"put back {target}", () =>
                {
                    SharedChats.CopyFile(source, target);
                    chats.Add(Path.GetRelativePath(chats.Window.Home, target));
                    report.Recovered++;
                    report.Notes.Add($"Put back {target}, which {chats.Window.Label} lists, from {source}");
                });
            }

        // 2. A chat file that lacks lines its window has read: the file a window got back is from before sharing.
        foreach (var chats in windows.Where(c => c.Listed != null))
            foreach (var (relative, id) in chats.Listed!)
            {
                string file = chats.Full(relative);
                if (id == null || !chats.Seen.TryGetValue(id, out long seen) || !SharedChats.IsPlainChat(file) || !File.Exists(file)) continue;
                long length = new FileInfo(file).Length;
                if (seen <= length) continue;
                // The shortest copy that starts with all of this file and goes as far as the window read.
                string? source = Everywhere(Key(relative))
                    .Where(c => SharedChats.IsPlainChat(c) && !Same(c, file) && new FileInfo(c).Length >= seen)
                    .OrderBy(c => new FileInfo(c).Length)
                    .FirstOrDefault(c => SharedChats.Compare(file, c, out _) == SharedChats.Comparison.TargetHasMore);
                if (source == null)
                {
                    report.Notes.Add($"{file} has fewer lines than {chats.Window.Label} read ({length} of {seen} bytes), and no copy of it has them");
                    continue;
                }
                Try(report, $"add to {file}", () =>
                {
                    if (!SharedChats.AppendTail(source, file, length)) throw new IOException("it changed meanwhile");
                    report.Extended++;
                    report.Notes.Add($"Added to {file} the lines {chats.Window.Label} read while sharing was on, from {source}");
                });
            }

        // 3. A second file of a chat a window lists elsewhere.
        progress?.Invoke("Removing second copies…");
        foreach (var chats in windows.Where(c => c.Listed != null))
            foreach (var (key, relatives) in chats.Files.ToList())
            {
                if (!chats.ListedByKey.TryGetValue(key, out string? listed) || Existing(chats, listed) is not string keeper) continue;
                foreach (string relative in relatives.ToList())
                {
                    if (chats.Lists(relative) || !Covers(keeper, chats.Full(relative))) continue;
                    if (Remove(chats, relative, removed, report))
                        report.Notes.Add($"Removed {chats.Full(relative)}: a second copy of a chat {chats.Window.Label} lists as {keeper}");
                }
            }

        // 4. The accounts' chats in the main ChatGPT's folder.
        progress?.Invoke("Removing the accounts' chats from the main ChatGPT's folder…");
        foreach (var (key, relatives) in main.Files.ToList())
        {
            // Its own chats, and second copies of them (3).
            if (main.ListedByKey.ContainsKey(key)) continue;
            foreach (string relative in relatives.ToList())
            {
                if (main.Lists(relative)) continue;
                string file = main.Full(relative);
                // An account whose database lists this very file still uses it.
                if (others.FirstOrDefault(o => o.InMain.Contains(relative) || SharedChats.OtherForm(relative) is string other && o.InMain.Contains(other)) is Chats user)
                {
                    report.InUse++;
                    report.Notes.Add($"Left {file}: {user.Window.Label} lists it there");
                    continue;
                }
                var copies = others.SelectMany(o => o.Copies(key)).ToList();
                if (copies.Count == 0)
                {
                    report.Kept++;
                    continue;
                }
                if (copies.Any(c => Covers(c, file)))
                {
                    Remove(main, relative, removed, report);
                    continue;
                }
                string target = Path.Combine(aside, relative);
                Try(report, $"set {file} aside", () =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(file, target);
                    main.Files[key].Remove(relative);
                    report.Emptied.Add(Path.GetDirectoryName(file)!);
                    report.SetAside++;
                    report.Notes.Add($"Set {file} aside as {target}: no account's copy of that chat holds all of it");
                });
            }
        }
        // The date folders that held only what went.
        foreach (string folder in report.Emptied) RemoveIfEmpty(folder, windows.Select(w => w.Window.Home));

        if (Directory.Exists(removed))
        {
            progress?.Invoke("Moving them to the Recycle Bin…");
            try { trash(removed); }
            catch (Exception e)
            {
                report.NotTrashed = removed;
                report.Notes.Add($"Couldn't move {removed} to the Recycle Bin ({e.Message}); what was removed is there");
            }
        }
        return report;
    }

    static Chats Load(Window window, string? alsoHome, Report report)
    {
        var chats = new Chats { Window = window };
        foreach (string name in SharedChats.Folders)
        {
            string folder = Path.Combine(window.Home, name);
            // A link left by sharing holds the main ChatGPT's chats, not this window's.
            if (!Directory.Exists(folder) || Junction.IsLink(folder)) continue;
            foreach (var file in SharedChats.ChatFiles(folder).Where(f => IsChat(f.Name)))
                chats.Add(Path.GetRelativePath(window.Home, file.FullName));
        }
        List<(string? Id, string Path, bool Elsewhere)>? listed;
        try { listed = SharedChats.ReadListed(window.Home, alsoHome); }
        catch (Exception e) when (alsoHome != null)
        {
            report.Notes.Add($"Couldn't read which chats {window.Label} lists ({e.Message}); its chats are left as they are");
            listed = null;
        }
        if (listed != null)
        {
            chats.Listed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, path, elsewhere) in listed)
            {
                if (elsewhere) chats.InMain.Add(path);
                chats.Listed.TryAdd(path, id);
                chats.ListedByKey.TryAdd(Key(path), path);
            }
            chats.Seen = ReadSeen(window.Home);
        }
        return chats;
    }

    /// <summary>How far ChatGPT has read each chat's file into its history database (thread_history_N.sqlite), by
    /// thread id. Empty when that can't be read.</summary>
    static Dictionary<string, long> ReadSeen(string home)
    {
        var seen = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (SharedChats.NewestDatabase(home, "thread_history") is string database)
                foreach (var row in Sqlite.QueryCopy(database, "SELECT thread_id, next_rollout_byte_offset FROM thread_history_projection_state"))
                    if (row[0] is string id && row[1] is long bytes) seen[id] = bytes;
        }
        catch { }
        return seen;
    }

    /// <summary>Moves a chat file into <paramref name="removed"/>, which goes to the Recycle Bin at the end. False when
    /// it couldn't be moved (the activity log says why).</summary>
    static bool Remove(Chats chats, string relative, string removed, Report report)
    {
        string file = chats.Full(relative);
        string target = Path.Combine(removed, chats.Window.Id, relative);
        return Try(report, $"remove {file}", () =>
        {
            long length = new FileInfo(file).Length;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(file, target);
            chats.Files[Key(relative)].Remove(relative);
            report.Emptied.Add(Path.GetDirectoryName(file)!);
            report.Removed++;
            report.RemovedBytes += length;
        });
    }

    /// <summary>Runs one change to one file; when the file is in use or can't be written, says so and goes on.</summary>
    static bool Try(Report report, string what, Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            report.Failed++;
            report.Notes.Add($"Couldn't {what}: {e.Message}");
            return false;
        }
    }

    /// <summary>Removes <paramref name="folder"/> when it is empty, and so its parents, up to (not including) a
    /// window's sessions or archived_sessions.</summary>
    static void RemoveIfEmpty(string folder, IEnumerable<string> homes)
    {
        var tops = homes.SelectMany(h => SharedChats.Folders.Select(f => Path.Combine(h, f))).ToList();
        while (Directory.Exists(folder) && !Junction.IsLink(folder)
               && tops.Any(t => Files.IsInside(folder, t) && !Same(folder, t))
               && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            try { Directory.Delete(folder); } catch (IOException) { return; } catch (UnauthorizedAccessException) { return; }
            folder = Path.GetDirectoryName(folder)!;
        }
    }

    /// <summary>The file of a chat, the name its database lists or the other form, if it is there.</summary>
    static string? Existing(Chats chats, string relative)
    {
        string file = chats.Full(relative);
        if (File.Exists(file)) return file;
        return SharedChats.OtherForm(file) is string other && File.Exists(other) ? other : null;
    }

    /// <summary>Whether <paramref name="keeper"/> holds all of <paramref name="file"/>: the same bytes, or (plain chat
    /// files, which only ever grow) the same and more.</summary>
    static bool Covers(string keeper, string file)
    {
        if (Same(keeper, file) || SharedChats.IsPlainChat(keeper) != SharedChats.IsPlainChat(file)) return false;
        return SharedChats.Compare(file, keeper, out _) switch
        {
            SharedChats.Comparison.Same => true,
            SharedChats.Comparison.TargetHasMore => SharedChats.IsPlainChat(file),
            _ => false,
        };
    }

    /// <summary>The copy to put back: in the form asked for if there is one, the longest (most recent when compressed).</summary>
    static string Best(List<string> copies, bool plain)
    {
        var form = copies.Where(c => SharedChats.IsPlainChat(c) == plain).ToList();
        if (form.Count == 0) form = copies;
        return form.OrderByDescending(c => new FileInfo(c).Length).ThenByDescending(File.GetLastWriteTimeUtc).First();
    }

    /// <summary>A chat file's name without the compressed form's ending: the same for every copy of one chat.</summary>
    static string Key(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    static bool IsChat(string name) =>
        name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase)
        && (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase));

    static bool Same(string a, string b) => Files.Normalize(a).Equals(Files.Normalize(b), StringComparison.OrdinalIgnoreCase);
}
