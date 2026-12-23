using System.Globalization;
using static ChatGPTMultiAccounts.Core.SharedChats;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    sealed partial class Changes
    {
        static void CheckOwnFile(Data d, Chat c)
        {
            if (c.File == null || !ValidRollout(d.Window, c.File) || !File.Exists(c.File)
                || File.Exists(OtherForm(c.File)) || d.Chats.Values.Any(other => other.Id != c.Id &&
                    string.Equals(other.File, c.File, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Missing, shared or ambiguous local chat file.");
        }

        static string ActivePath(Window window, string file, long created)
        {
            string name = Path.GetFileName(file);
            DateTime date;
            if (!name.StartsWith("rollout-", StringComparison.Ordinal) || name.Length < 18
                || !DateTime.TryParseExact(name.Substring(8, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                date = DateTimeOffset.FromUnixTimeMilliseconds(created).LocalDateTime;
            return Path.Combine(window.Home, "sessions", date.ToString("yyyy", CultureInfo.InvariantCulture),
                date.ToString("MM", CultureInfo.InvariantCulture), date.ToString("dd", CultureInfo.InvariantCulture), name);
        }

        void Archive(Data d, Profile p, Chat c, Action protect, Writers writers)
        {
            if (!d.ThreadColumns.Contains("archived")) return;
            var w = d.Window;
            var before = new ArchiveState(c.Archived, c.ArchivedAt);
            var undo = p.Archives.GetValueOrDefault(c.Id);
            var desired = options.Archives ? history.Archives.GetValueOrDefault(c.Id) : undo?.Before;
            if (desired == null) return;
            if (!options.Archives && undo?.Applied != before)
            {
                p.Archives.Remove(c.Id);
                return;
            }
            if (!d.ThreadColumns.Contains("archived_at")) desired = desired with { At = null };
            bool move = !InSessions(w.Home, c.File!, desired.Archived);
            if (before == desired && !move)
            {
                if (!options.Archives) p.Archives.Remove(c.Id);
                return;
            }
            if (!writers.Take(c.Id)) return;
            CheckOwnFile(d, c);
            string file = c.File!;
            string destination = file;
            if (move)
            {
                destination = desired.Archived ? Path.Combine(w.Home, "archived_sessions", Path.GetFileName(file))
                    : ActivePath(w, file, c.Created);
                if (undo != null && undo.Before.Archived == desired.Archived)
                {
                    var original = Path.Combine(w.Home, undo.Relative);
                    if (IsPlainChat(original) != IsPlainChat(file)) original = OtherForm(original) ?? destination;
                    if (InSessions(w.Home, original, desired.Archived) && Path.GetFileName(original) == Path.GetFileName(file))
                        destination = original;
                }
            }
            if (!ValidRollout(w, destination)) throw new IOException("Invalid archive location.");
            if (destination != file && Existing(destination) != null) throw new IOException("The destination already contains a chat.");
            protect();
            if (options.Archives && before != desired)
            {
                p.Archives[c.Id] = undo == null
                    ? new(before, Path.GetRelativePath(w.Home, file), desired) : undo with { Applied = desired };
                Save();
            }
            // Keep the original readable until the transaction has committed.
            if (destination != file) CopyFile(file, destination);
            string at = d.ThreadColumns.Contains("archived_at")
                ? ", archived_at = " + (desired.At?.ToString(CultureInfo.InvariantCulture) ?? "NULL") : "";
            string path = Listed(c.Listed.StartsWith(LongPrefix, StringComparison.Ordinal), destination);
            try
            {
                Sqlite.Write(d.Database, $"BEGIN IMMEDIATE;{Live.Guard(d, c, c.Id)}UPDATE threads SET archived = {(desired.Archived ? 1 : 0)}{at}, "
                    + $"rollout_path = {Sqlite.Quote(path)} WHERE id = {Sqlite.Quote(c.Id)} AND rollout_path = {Sqlite.Quote(c.Listed)};COMMIT;");
            }
            catch
            {
                if (destination != file && CompareContent(file, destination).Result == Comparison.Same) File.Delete(destination);
                if (undo != null) p.Archives[c.Id] = undo;
                else p.Archives.Remove(c.Id);
                throw;
            }
            if (!Sqlite.ReadOnly(d.Database, $"SELECT id FROM threads WHERE id={Sqlite.Quote(c.Id)} AND rollout_path={Sqlite.Quote(path)} AND archived={(desired.Archived ? 1 : 0)}").Any())
                throw new IOException("The archive change was not committed.");
            if (!options.Archives || undo?.Before == desired) p.Archives.Remove(c.Id);
            if (desired.Archived) p.Hidden.Add(c.Id);
            report.ArchiveChanges++;
            if (destination != file && CompareContent(file, destination).Result == Comparison.Same) File.Delete(file);
        }

        string RecoveryFolder(Window w, string token)
        {
            if (!Guid.TryParseExact(token, "N", out _)) throw new InvalidDataException("Unexpected recovery key.");
            return Path.Combine(layout.SharingFolder, "backups", w.Id, "deleted", token);
        }

        void Remove(Data d, Profile p, Chat c, Action protect)
        {
            CheckOwnFile(d, c);
            protect();
            string token = Guid.NewGuid().ToString("N");
            string folder = RecoveryFolder(d.Window, token);
            Directory.CreateDirectory(folder);
            string saved = Path.Combine(folder, Path.GetFileName(c.File!));
            CopyFile(c.File!, saved);
            if (CompareContent(c.File!, saved).Result != Comparison.Same) throw new IOException("The chat changed during backup.");
            string id = Sqlite.Quote(c.Id);
            // Keep just this row in a permanent recovery database, independent of rotating database backups.
            string row = Path.Combine(folder, "thread.sqlite");
            Sqlite.Execute(row, $"ATTACH DATABASE {Sqlite.Quote(d.Copy.File)} AS src;CREATE TABLE threads AS SELECT * FROM src.threads WHERE id={id};");
            if (Sqlite.QueryCopy(row, $"SELECT id FROM threads WHERE id={id}").Count != 1)
                throw new IOException("The chat row was not backed up.");
            p.Deleted[c.Id] = token;
            p.Hidden.Add(c.Id);
            Save();
            Sqlite.Write(d.Database, $"BEGIN IMMEDIATE;{Live.Guard(d, c, c.Id)}DELETE FROM threads WHERE id={id} AND rollout_path={Sqlite.Quote(c.Listed)};COMMIT;");
            if (Sqlite.ReadOnly(d.Database, $"SELECT id FROM threads WHERE id={id}").Count != 0)
                throw new IOException("The local row was not removed.");
            report.Deleted++;
            if (CompareContent(c.File!, saved).Result == Comparison.Same) File.Delete(c.File!);
        }

        void Restore(Data d, Profile p, string id, string token, Action protect)
        {
            if (d.Chats.ContainsKey(id))
            {
                p.Deleted.Remove(id); // A later local copy must never be overwritten.
                return;
            }
            string folder = RecoveryFolder(d.Window, token);
            string row = Path.Combine(folder, "thread.sqlite");
            using var copy = Sqlite.CopyOf(row);
            string where = $"id = {Sqlite.Quote(id)}";
            if (copy.Query($"SELECT rollout_path FROM threads WHERE {where}").SingleOrDefault()?[0] is not string path)
                throw new IOException("The recovery row is missing.");
            string file = Strip(path);
            if (!ValidRollout(d.Window, file)) throw new IOException("The recovery path no longer belongs to this profile.");
            string saved = Existing(Path.Combine(folder, Path.GetFileName(file))) ?? throw new IOException("The recovery file is missing.");
            if (IsPlainChat(file) != IsPlainChat(saved)) file = OtherForm(file)!;
            var existing = Existing(file);
            if (existing != null && CompareContent(existing, saved).Result != Comparison.Same)
                throw new IOException("A newer file occupies the recovery path.");
            protect();
            string listed = Listed(path.StartsWith(LongPrefix, StringComparison.Ordinal), existing ?? file);
            var sql = InsertFrom("threads", d.ThreadColumns, Columns(copy, "threads"), where,
                field => field == "rollout_path" ? Sqlite.Quote(listed) : null);
            if (existing == null) CopyFile(saved, file);
            try
            {
                Sqlite.Write(d.Database, $"ATTACH DATABASE {Sqlite.Quote(copy.File)} AS src;BEGIN IMMEDIATE;{Live.Guard(d, null, id)}{sql}COMMIT;");
            }
            catch
            {
                if (existing == null && CompareContent(file, saved).Result == Comparison.Same) File.Delete(file);
                throw;
            }
            if (Sqlite.ReadOnly(d.Database, $"SELECT id FROM threads WHERE {where}").Count == 0)
                throw new IOException("The recovery row was not restored.");
            p.Deleted.Remove(id);
            report.Restored++;
        }
    }
}
