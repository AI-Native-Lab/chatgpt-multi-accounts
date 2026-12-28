namespace ChatGPTMultiAccounts.Core;

/// <summary>Lets every account's window, and the main ChatGPT, show and continue the same local Codex chats.
///
/// Codex keeps each local chat (a "thread") in a file of its own, <c>sessions\YYYY\MM\DD\rollout-…-&lt;id&gt;.jsonl</c>
/// in its CODEX_HOME, and archived chats under <c>archived_sessions</c>. The file names are unique, and Codex only ever
/// adds lines to a file; it compresses older chats to <c>rollout-…-&lt;id&gt;.jsonl.zst</c>. Sharing makes the main ChatGPT's two folders the one place for every chat: an account's own
/// chats are copied there, then its two folders become junctions to the main ChatGPT's. So continuing a chat in any
/// window adds to the same file, and no copy can fall behind.
///
/// A chat file already in the main ChatGPT's folder is never replaced. When an account's file is the same chat with
/// more lines (the main one is where it started), only the missing lines are added; when the two went different ways,
/// the account's file is kept in <c>&lt;home&gt;\sharing\conflicts</c>, as it is when the main ChatGPT has the same chat in
/// the other form (compressed or not), which can't be compared here. Turning sharing off gives each account its own
/// chats back: its folders from before (from the Recycle Bin), and every chat its copy of ChatGPT lists that isn't in
/// them. Every change here needs the account's copy of ChatGPT to be closed, and survives being cut
/// short: the next start finishes it.</summary>
public static class SharedChats
{
    /// <summary>The folders of a CODEX_HOME that hold chat files.</summary>
    public static readonly string[] Folders = { "sessions", "archived_sessions" };

    /// <summary>An account's own chats while they are being moved to the main ChatGPT's folder; then the Recycle Bin.</summary>
    const string BeforeSharing = "-before-sharing";
    /// <summary>A copy of every chat, made while sharing was turned off by an earlier version of this app.</summary>
    const string Unsharing = "-unsharing";
    /// <summary>The account's own chats while they are being given back to it.</summary>
    const string Restoring = "-restoring";

    public static string MainFolder(Layout layout, string name) => Path.Combine(layout.MainCodexHome, name);
    public static string AccountFolder(Layout layout, Account account, string name) => Path.Combine(layout.CodexHome(account), name);

    /// <summary>What sharing changed, for the activity log and the message after it.</summary>
    public sealed class Report
    {
        public int Copied, Extended, Conflicts, Restored, Missing, Repointed;
        public readonly List<string> Notes = new();
    }

    /// <summary>Whether the account's chat folders are links to the main ChatGPT's, with nothing left to finish.</summary>
    public static bool IsShared(Layout layout, Account account) =>
        Folders.All(name => Junction.PointsTo(AccountFolder(layout, account, name), MainFolder(layout, name)))
        && !HasLeftovers(layout, account);

    /// <summary>Whether sharing left anything in this account's folder: a link to the main ChatGPT's chats, or a change
    /// that was cut short.</summary>
    public static bool HasTraces(Layout layout, Account account) =>
        HasLeftovers(layout, account)
        || Folders.Any(name => Junction.PointsTo(AccountFolder(layout, account, name), MainFolder(layout, name)));

    static bool HasLeftovers(Layout layout, Account account) =>
        Folders.Any(name => new[] { BeforeSharing, Unsharing, Restoring }.Any(suffix => Directory.Exists(AccountFolder(layout, account, name) + suffix)));

    /// <summary>Shares one account's chats: copies them into the main ChatGPT's folders, then makes the account's
    /// folders links to those. Its own folders go to <paramref name="trash"/>. The account's copy must be closed.</summary>
    public static void Share(Layout layout, Account account, Report report, Action<string> trash)
    {
        foreach (string name in Folders)
        {
            string mine = AccountFolder(layout, account, name), main = MainFolder(layout, name);
            string before = mine + BeforeSharing, unsharing = mine + Unsharing;
            string conflicts = Path.Combine(layout.SharingFolder, "conflicts", account.Id, name);
            if (Junction.IsLink(mine) && !Junction.PointsTo(mine, main))
                throw new MultiException($"{mine} is a link to another folder, so its chats can't be shared. Move it away, or turn off sharing chats in Settings.");
            Directory.CreateDirectory(main);
            // Turning sharing off was cut short: that copy holds nothing the main ChatGPT's folder doesn't.
            if (Directory.Exists(unsharing))
            {
                if (Directory.Exists(mine) && !Junction.IsLink(mine)) Merge(unsharing, main, conflicts, report);
                Directory.Delete(unsharing, recursive: true);
            }
            // Turning sharing off was cut short while the account's own chats were being given back: they are its own.
            if (Directory.Exists(mine + Restoring))
            {
                Merge(mine + Restoring, main, conflicts, report);
                trash(mine + Restoring);
            }
            if (Directory.Exists(before)) Merge(before, main, conflicts, report);
            if (Directory.Exists(mine) && !Junction.IsLink(mine))
            {
                Merge(mine, main, conflicts, report);
                if (Directory.Exists(before)) trash(before);
                Directory.Move(mine, before);
            }
            if (!Junction.IsLink(mine)) Junction.Create(mine, main);
            if (Directory.Exists(before)) trash(before);
        }
    }

    /// <summary>Stops sharing one account's chats and gives it its own back: the folders it had before sharing (from
    /// <paramref name="restore"/>, which takes them out of the Recycle Bin), and every chat its copy of ChatGPT lists that
    /// isn't in them (one it started or continued while sharing was on), copied from the main ChatGPT's folders. When
    /// that list can't be read, it gets a copy of every chat there instead. The account's copy must be closed.</summary>
    public static void Separate(Layout layout, Account account, Report report, Func<string, string, bool> restore)
    {
        List<string>? listed = null;
        bool listRead = false;
        foreach (string name in Folders)
        {
            string mine = AccountFolder(layout, account, name), main = MainFolder(layout, name);
            string before = mine + BeforeSharing, unsharing = mine + Unsharing, restoring = mine + Restoring;
            string conflicts = Path.Combine(layout.SharingFolder, "conflicts", account.Id, name);
            bool linked = Junction.PointsTo(mine, main);
            if (!linked && !new[] { before, unsharing, restoring }.Any(Directory.Exists)) continue;
            if (Directory.Exists(mine) && !linked)
            {
                // The account has its own folder already: what is left of an earlier change is set aside, not lost.
                if (Directory.Exists(unsharing)) Directory.Delete(unsharing, recursive: true);
                foreach (string left in new[] { before, restoring }.Where(Directory.Exists))
                {
                    string aside = Path.Combine(layout.SharingFolder, "set-aside", account.Id, $"{Path.GetFileName(left)}-{DateTime.Now:yyyyMMdd-HHmmss}");
                    Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                    Directory.Move(left, aside);
                    report.Notes.Add($"Set {left} aside as {aside}: {mine} is the account's own folder");
                }
                continue;
            }

            // Its folders from before sharing: still here when sharing was cut short, else in the Recycle Bin.
            if (!Directory.Exists(restoring))
            {
                if (Directory.Exists(unsharing)) Directory.Delete(unsharing, recursive: true);
                if (Directory.Exists(before)) Directory.Move(before, restoring);
                else if (!restore(before, restoring)) Directory.CreateDirectory(restoring);
                if (ChatFiles(restoring).Any()) report.Restored++;
            }
            bool original = ChatFiles(restoring).Any();

            if (!listRead)
            {
                listRead = true;
                listed = ListedChats(layout, account, report.Notes);
            }
            if (listed != null)
            {
                foreach (string path in listed)
                {
                    if (!path.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                    string relative = path[(name.Length + 1)..];
                    // The account's own version of a chat that went another way comes first, unless its folder is back.
                    var sources = original ? new[] { main } : new[] { conflicts, main };
                    if (!Bring(relative, sources, restoring, report))
                    {
                        report.Missing++;
                        report.Notes.Add($"Couldn't find {Path.Combine(mine, relative)}, which {account.Name ?? account.Id}'s ChatGPT lists, in the main ChatGPT's folder");
                    }
                }
            }
            else if (Directory.Exists(main))
            {
                foreach (var file in ChatFiles(main).ToList())
                {
                    string relative = Path.GetRelativePath(main, file.FullName);
                    if (File.Exists(Path.Combine(restoring, relative))) continue;
                    CopyFile(file.FullName, Path.Combine(restoring, relative));
                    report.Copied++;
                }
            }

            if (linked) Junction.Remove(mine);
            Directory.Move(restoring, mine);
        }
    }

    /// <summary>Puts the chat file <paramref name="relative"/> into <paramref name="folder"/> from the first of
    /// <paramref name="sources"/> that has it, as it is named or in the other form (compressed or not). True when the
    /// folder has it now.</summary>
    static bool Bring(string relative, string[] sources, string folder, Report report)
    {
        string target = Path.Combine(folder, relative);
        if (File.Exists(target)) return true;
        foreach (string source in sources.Where(s => File.Exists(Path.Combine(s, relative))))
        {
            CopyFile(Path.Combine(source, relative), target);
            report.Copied++;
            return true;
        }
        if (OtherForm(target) is not string other) return false;
        if (File.Exists(other)) return true;
        string otherRelative = Path.GetRelativePath(folder, other);
        foreach (string source in sources.Where(s => File.Exists(Path.Combine(s, otherRelative))))
        {
            CopyFile(Path.Combine(source, otherRelative), other);
            report.Copied++;
            return true;
        }
        return false;
    }

    /// <summary>The chat files the account's copy of ChatGPT lists in its database, as paths inside its CODEX_HOME:
    /// sessions\… or archived_sessions\…. Paths that went through the link to the main ChatGPT's folders count as the
    /// account's. Null when there is no such list or it can't be read.</summary>
    public static List<string>? ListedChats(Layout layout, Account account, List<string> notes)
    {
        try { return ReadListed(layout.CodexHome(account), layout.MainCodexHome)?.Select(t => t.Path).ToList(); }
        catch (Exception e)
        {
            notes.Add($"Couldn't read the chats {layout.CodexHome(account)} lists ({e.Message}); the account gets a copy of every chat instead");
            return null;
        }
    }

    /// <summary>Every chat a copy of ChatGPT lists in its database (the table threads of state_N.sqlite, the newest N):
    /// its id, and its file as a path inside <paramref name="home"/> (sessions\… or archived_sessions\…). A path inside
    /// <paramref name="alsoHome"/> counts as the same path inside <paramref name="home"/>, marked
    /// <c>Elsewhere</c>. Null when there is no database; throws when it can't be read.</summary>
    internal static List<(string? Id, string Path, bool Elsewhere)>? ReadListed(string home, string? alsoHome)
    {
        if (NewestDatabase(home, "state") is not string database) return null;
        var listed = new List<(string?, string, bool)>();
        foreach (var row in Sqlite.QueryCopy(database, "SELECT id, rollout_path FROM threads"))
        {
            if (row[1] is not string path) continue;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            bool elsewhere = !Files.IsInside(path, home) && alsoHome != null && Files.IsInside(path, alsoHome);
            string? relative = Files.IsInside(path, home) ? Path.GetRelativePath(home, path)
                : elsewhere ? Path.GetRelativePath(alsoHome!, path) : null;
            if (relative != null && Folders.Any(f => relative.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                listed.Add((row[0] as string, relative, elsewhere));
        }
        return listed;
    }

    /// <summary>Points the chats an account's database lists in the main ChatGPT's folders at the account's own copies,
    /// so the account stops using the main ChatGPT's folder. Those are the chats it started or continued while sharing
    /// was on: ChatGPT keeps the path the link led to. A chat without a copy of its own gets one first, and a copy that
    /// lacks lines the main ChatGPT's file has gets them; one whose two files went different ways (or only one of them
    /// is compressed) stays as it is. The database (state_N.sqlite) is backed up in &lt;home&gt;\sharing\backups first.
    /// The account's copy of ChatGPT must be closed.</summary>
    public static void Repoint(Layout layout, Account account, Report report)
    {
        string home = layout.CodexHome(account), main = layout.MainCodexHome;
        if (NewestDatabase(home, "state") is not string database) return;
        var changes = new List<(string Id, string From, string To)>();
        foreach (var row in Sqlite.QueryCopy(database, "SELECT id, rollout_path FROM threads"))
        {
            if (row[0] is not string id || row[1] is not string listed) continue;
            bool prefixed = listed.StartsWith(@"\\?\", StringComparison.Ordinal);
            string path = prefixed ? listed[4..] : listed;
            if (!Files.IsInside(path, main)) continue;
            string relative = Path.GetRelativePath(main, path);
            if (!Folders.Any(f => relative.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
            string? mainFile = Existing(path), own = Existing(Path.Combine(home, relative));
            if (own == null && mainFile != null)
            {
                own = Path.Combine(home, Path.GetRelativePath(main, mainFile));
                CopyFile(mainFile, own);
                report.Copied++;
            }
            else if (own != null && mainFile != null)
            {
                long ownLength = 0;
                var comparison = IsPlainChat(own) == IsPlainChat(mainFile) ? Compare(mainFile, own, out ownLength) : Comparison.Different;
                if (comparison == Comparison.SourceHasMore && IsPlainChat(own) && AppendTail(mainFile, own, ownLength))
                    report.Extended++;
                else if (comparison is not (Comparison.Same or Comparison.TargetHasMore))
                {
                    report.Notes.Add($"Left {account.Name ?? account.Id}'s chat {path} where it is: its own copy {own} is a different version");
                    continue;
                }
            }
            if (own == null)
            {
                report.Missing++;
                report.Notes.Add($"Couldn't find {path}, which {account.Name ?? account.Id}'s ChatGPT lists, in its folder or the main ChatGPT's");
                continue;
            }
            changes.Add((id, listed, prefixed ? @"\\?\" + own : own));
        }
        if (changes.Count == 0) return;

        string backups = Path.Combine(layout.SharingFolder, "backups", account.Id);
        Directory.CreateDirectory(backups);
        string backup = Path.Combine(backups, $"{Path.GetFileNameWithoutExtension(database)}-{DateTime.Now:yyyyMMdd-HHmmss}.sqlite");
        foreach (string part in new[] { "", "-wal", "-shm" }.Where(p => File.Exists(database + p)))
            File.Copy(database + part, backup + part, overwrite: true);
        Sqlite.Write(database, "BEGIN IMMEDIATE;"
            + string.Concat(changes.Select(c => $"UPDATE threads SET rollout_path = {Sqlite.Quote(c.To)} WHERE id = {Sqlite.Quote(c.Id)} AND rollout_path = {Sqlite.Quote(c.From)};"))
            + "COMMIT;");
        report.Repointed += changes.Count;
        foreach (var c in changes) report.Notes.Add($"Pointed {account.Name ?? account.Id}'s chat {c.From} at its own copy {c.To}");
        report.Notes.Add($"Backed up {database} as {backup} before");
    }

    /// <summary>A chat file as it is named or in the other form (compressed or not), if it is there.</summary>
    static string? Existing(string path) =>
        File.Exists(path) ? path : OtherForm(path) is string other && File.Exists(other) ? other : null;

    /// <summary>The newest of ChatGPT's databases <paramref name="name"/>_N.sqlite in a CODEX_HOME, or null.</summary>
    internal static string? NewestDatabase(string home, string name) =>
        !Directory.Exists(home) ? null : Directory.EnumerateFiles(home, name + "_*.sqlite")
            .Select(f => (File: f, Number: int.TryParse(Path.GetFileNameWithoutExtension(f)[(name.Length + 1)..], out int n) ? n : -1))
            .Where(d => d.Number >= 0).OrderByDescending(d => d.Number).Select(d => d.File).FirstOrDefault();

    /// <summary>Removes the account's links to the main ChatGPT's chats, so its folder can go to the Recycle Bin
    /// without them. The chats stay in the main ChatGPT's folder.</summary>
    public static void Unlink(Layout layout, Account account)
    {
        foreach (string name in Folders)
        {
            string mine = AccountFolder(layout, account, name);
            if (Junction.IsLink(mine)) Junction.Remove(mine);
        }
    }

    /// <summary>Puts every file of <paramref name="source"/> into <paramref name="main"/> at the same place, keeping
    /// what is there: see the class notes.</summary>
    static void Merge(string source, string main, string conflicts, Report report)
    {
        foreach (var file in ChatFiles(source).ToList())
        {
            string relative = Path.GetRelativePath(source, file.FullName);
            string target = Path.Combine(main, relative);
            var comparison = Compare(file.FullName, target, out long targetLength);
            // The same chat in the other form: two files for one chat would be worse than keeping this one aside.
            if (comparison == Comparison.Missing && OtherForm(target) is string other && File.Exists(other))
            {
                KeepAside(file.FullName, Path.Combine(conflicts, relative), other, report);
                continue;
            }
            switch (comparison)
            {
                case Comparison.Missing:
                    CopyFile(file.FullName, target);
                    report.Copied++;
                    break;
                case Comparison.Same:
                case Comparison.TargetHasMore:
                    break;
                // Only a plain chat file grows by lines; a compressed one is rewritten whole.
                case Comparison.SourceHasMore when IsPlainChat(target) && AppendTail(file.FullName, target, targetLength):
                    report.Extended++;
                    break;
                default:
                    KeepAside(file.FullName, Path.Combine(conflicts, relative), target, report);
                    break;
            }
        }
    }

    /// <summary>Copies an account's chat file to the conflicts folder, unless the same file is there already.</summary>
    static void KeepAside(string file, string kept, string mainFile, Report report)
    {
        if (!File.Exists(kept) || Compare(file, kept, out _) != Comparison.Same)
        {
            if (File.Exists(kept)) File.Delete(kept);
            CopyFile(file, kept);
        }
        report.Conflicts++;
        report.Notes.Add($"Kept {file} as {kept}: the main ChatGPT's {mainFile} is a different version of that chat");
    }

    const string Compressed = ".zst";

    internal static bool IsPlainChat(string path) => path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name a chat file has in the other form: compressed for a plain one, plain for a compressed one.</summary>
    internal static string? OtherForm(string path) =>
        IsPlainChat(path) ? path + Compressed
        : path.EndsWith(".jsonl" + Compressed, StringComparison.OrdinalIgnoreCase) ? path[..^Compressed.Length]
        : null;

    internal enum Comparison { Missing, Same, TargetHasMore, SourceHasMore, Different }

    /// <summary>How <paramref name="source"/> relates to <paramref name="target"/>, byte by byte.</summary>
    internal static Comparison Compare(string source, string target, out long targetLength)
    {
        targetLength = 0;
        if (!File.Exists(target)) return Comparison.Missing;
        using var a = Read(source);
        using var b = Read(target);
        targetLength = b.Length;
        long shared = Math.Min(a.Length, b.Length);
        var bufferA = new byte[1 << 16];
        var bufferB = new byte[1 << 16];
        for (long done = 0; done < shared;)
        {
            int want = (int)Math.Min(bufferA.Length, shared - done);
            a.ReadExactly(bufferA, 0, want);
            b.ReadExactly(bufferB, 0, want);
            if (!bufferA.AsSpan(0, want).SequenceEqual(bufferB.AsSpan(0, want))) return Comparison.Different;
            done += want;
        }
        return a.Length == b.Length ? Comparison.Same : a.Length < b.Length ? Comparison.TargetHasMore : Comparison.SourceHasMore;
    }

    /// <summary>Adds the lines <paramref name="source"/> has after <paramref name="target"/>'s end, as Codex itself
    /// would have. False (nothing written) when the target changed since it was compared.</summary>
    internal static bool AppendTail(string source, string target, long targetLength)
    {
        using (var input = Read(source))
        using (var output = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            if (output.Length != targetLength) return false;
            input.Seek(targetLength, SeekOrigin.Begin);
            output.Seek(0, SeekOrigin.End);
            input.CopyTo(output);
            output.Flush(true);
        }
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
        return true;
    }

    /// <summary>Copies a file through a temporary name (so no half-written chat ever shows), keeps its dates and
    /// checks the copy. Reads files Codex may be writing to.</summary>
    internal static void CopyFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Environment.ProcessId}.cma-tmp");
        try
        {
            using (var input = Read(source))
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            if (Compare(source, temporary, out _) is not (Comparison.Same or Comparison.SourceHasMore))
                throw new IOException($"The copy of {source} doesn't match it.");
            File.Move(temporary, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(source));
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    static FileStream Read(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    /// <summary>Every file in a folder, hidden ones too, without following links inside it.</summary>
    internal static IEnumerable<FileInfo> ChatFiles(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint,
        }).Where(f => !f.Name.EndsWith(".cma-tmp", StringComparison.OrdinalIgnoreCase));
}
