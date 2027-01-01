using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static ChatGPTMultiAccounts.Core.SharedChats;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    sealed partial class Changes
    {
        // An explicitly resolved, unanswered interruption. Bind the decision to one
        // recipient, the exact local file and a verified prefix of the advancing source.
        sealed record Resolution(string Turn, string LocalHash, string IncomingHash, long IncomingBytes);

        // Compare editions as originally observed. A recipient repaired earlier in this
        // pass still has its old state snapshot and must not become the next donor.
        public long Finished(Data owner, Chat chat, string file)
        {
            if (!chat.Paginated || !editions.TryGetValue((chat.Id, SessionKey(file)), out var list)) return -1;
            return list.FirstOrDefault(e => e.Owner == owner && e.File == file)?.End.Finished ?? -1;
        }

        // Two windows can answer the same prompt independently after a shared
        // turn. Require an exact common prefix and a strictly longer answered
        // branch. Never break ties using timestamps, file sizes or tool output.
        static bool LongerRetry(string localDb, string incomingDb, string match, Cursor before, Cursor after,
            Stream local, Stream incoming)
        {
            if (after.Finished <= before.Finished || after.Turns <= before.Turns ||
                !Sqlite.ReadOnly(localDb, "PRAGMA table_info(thread_items)").Any(r => r[1] as string == "item_json"))
                return false;
            var sql = $"SELECT turn_id,status,rollout_end_byte_offset FROM thread_turns WHERE {match} ORDER BY rollout_ordinal";
            var left = Sqlite.ReadOnly(localDb, sql);
            var right = Sqlite.ReadOnly(incomingDb, sql);
            if (left.Count != before.Turns || right.Count != after.Turns ||
                left.Count(r => r[1] as string == "completed") >= right.Count(r => r[1] as string == "completed")) return false;
            int split = 0;
            while (split < left.Count && left[split].SequenceEqual(right[split])) split++;
            if (split == 0 || split == left.Count || left[split - 1][2] is not long offset ||
                offset <= 0 || offset >= Math.Min(before.Bytes, after.Bytes) ||
                left[split] is not [string oldId, "completed", long] ||
                right[split] is not [string newId, "completed", long] || oldId == newId) return false;

            string? Prompt(string db, string turn)
            {
                var rows = Sqlite.ReadOnly(db, $"SELECT item_json FROM thread_items WHERE {match} " +
                    $"AND turn_id={Sqlite.Quote(turn)} AND item_type='userMessage' ORDER BY rollout_ordinal LIMIT 1");
                if (rows is not [[string json]]) return null;
                using var item = JsonDocument.Parse(json);
                return item.RootElement.TryGetProperty("content", out var value) && value.ValueKind == JsonValueKind.Array &&
                    value.GetArrayLength() > 0 ? value.GetRawText() : null;
            }
            return Prompt(localDb, oldId) is string prompt && prompt == Prompt(incomingDb, newId) &&
                HashPrefix(local, offset) == HashPrefix(incoming, offset);
        }

        static string HashPrefix(Stream input, long length)
        {
            input.Position = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            while (length > 0)
            {
                int count = (int)Math.Min(buffer.Length, length);
                input.ReadExactly(buffer.AsSpan(0, count));
                hash.AppendData(buffer, 0, count);
                length -= count;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        // A subprocess may finish after a failed turn, even after another account
        // has already resumed it. Accept *only* its trailing command receipts.
        static bool LateCommands(Stream local, Stream incoming, string id, string turn, long offset, long count)
        {
            if (offset <= 0 || offset >= local.Length || count <= 0 || local.Length - offset > 4 * 1024 * 1024 ||
                HashPrefix(local, offset) != HashPrefix(incoming, offset)) return false;
            local.Position = offset - 1;
            if (local.ReadByte() != '\n') return false;
            using var reader = new StreamReader(local, new UTF8Encoding(false, true), false, 65536, true);
            while (reader.ReadLine() is string line)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.GetProperty("type").ValueEquals("event_msg")) return false;
                var p = root.GetProperty("payload");
                if (!p.GetProperty("type").ValueEquals("item_completed") || !p.GetProperty("thread_id").ValueEquals(id) ||
                    TurnId(p) != turn || !p.GetProperty("item").GetProperty("type").ValueEquals("CommandExecution")) return false;
                count--;
            }
            return count == 0;
        }

        // Called with the destination writer lock held. Unlike a normal append, the
        // divergent suffix must be replaced together with its physical session index.
        public bool RepairTail(Data source, Chat chat, string path, Data target, Chat own, long? checkpoint,
            Func<Window, bool>? eligible, Action ensureBackup)
        {
            string key = SessionKey(path);
            if (!Guid.TryParseExact(key, "D", out _) || !Guid.TryParseExact(chat.Id, "D", out _) ||
                own.File is not string file || !IsPlainChat(path) || !IsPlainChat(file) || SessionKey(file) != key ||
                own.Archived || chat.Archived || !catalogs.TryGetValue(source.Window.Id, out var from) ||
                !catalogs.TryGetValue(target.Window.Id, out var to) ||
                !from.Entries.TryGetValue(key, out var after) || !to.Entries.TryGetValue(key, out var before) ||
                after.Turns <= before.Turns ||
                after.Bytes != (checkpoint ?? Size(path)) || before.Bytes != Size(file) ||
                CompleteLength(file, before.Bytes) != before.Bytes || CompleteLength(path, after.Bytes) != after.Bytes) return false;

            string match = $"thread_id={Sqlite.Quote(key)}";
            if (!Sqlite.ReadOnly(to.File, "PRAGMA table_info(thread_turns)").Any(r => r[1] as string == "rollout_end_byte_offset"))
                return false;
            var last = Sqlite.ReadOnly(to.File, $"SELECT turn_id,status,rollout_end_byte_offset,rollout_end_ordinal " +
                $"FROM thread_turns WHERE {match} ORDER BY rollout_ordinal DESC LIMIT 1");
            if (last is not [[string turn, string status, long end, long ordinal]] || string.IsNullOrEmpty(turn)) return false;
            string approval = Path.Combine(StateFolder(layout), "approved", $"{target.Window.Id}-{key}.json");
            bool interrupted = status == "interrupted";
            bool retry = status == "completed" && after.Finished > before.Finished;
            if (!retry && (!after.Extends(before) || after.Bytes <= before.Bytes)) return false;
            Resolution? approved = null;
            try
            {
                using var local = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var incoming = OpenContent(path);
                if (retry)
                {
                    if (end != before.Bytes || ordinal + 1 != before.Ordinal) return false;
                    var branch = from.Snapshot ??= Sqlite.CopyOf(from.File, online: true);
                    CheckHistorySchema(branch, to);
                    if (!LongerRetry(to.File, branch.File, match, before, after, local, incoming)) return false;
                }
                else if (interrupted)
                {
                    if (end != before.Bytes || ordinal + 1 != before.Ordinal || !File.Exists(approval) ||
                        new FileInfo(approval).LinkTarget != null ||
                        JsonSerializer.Deserialize<Resolution>(File.ReadAllText(approval)) is not { } choice ||
                        choice.Turn != turn || choice.IncomingBytes <= end || choice.IncomingBytes > after.Bytes ||
                        HashPrefix(local, before.Bytes) != choice.LocalHash) return false;
                    approved = choice;
                }
                else if (status != "failed" ||
                    !LateCommands(local, incoming, chat.Id, turn, end, before.Ordinal - ordinal - 1)) return false;
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or DecoderFallbackException)
            {
                return false;
            }

            var snapshot = from.Snapshot ??= Sqlite.CopyOf(from.File, online: true);
            CheckHistorySchema(snapshot, to);
            string sameTurn = $"turn_id={Sqlite.Quote(turn)}";
            string omitTurn = interrupted ? $" AND NOT ({sameTurn} AND status='interrupted')" : "";
            string exception = interrupted ? $"{sameTurn} AND item_type='userMessage'" :
                $"{sameTurn} AND item_type='commandExecution' AND rollout_ordinal>{ordinal}";
            string Preserved(string table, string fields, string filter = "") =>
                $"NOT EXISTS(SELECT {fields} FROM dst.{table} WHERE {match}{filter} EXCEPT " +
                $"SELECT {fields} FROM incoming.{table} WHERE {match})";
            string guard = $"EXISTS(SELECT 1 FROM dst.{Projection} WHERE {match} AND {At(before)}) " +
                $"AND EXISTS(SELECT 1 FROM incoming.{Projection} WHERE {match} AND {At(after)}) " +
                $"AND {Preserved("thread_realtime_items", "item_id")}";
            if (retry)
                guard += $" AND EXISTS(SELECT 1 FROM dst.thread_turns WHERE {match} AND {sameTurn} " +
                    $"AND status='completed' AND rollout_end_byte_offset={end} AND rollout_end_ordinal={ordinal}) " +
                    $"AND (SELECT count(*) FROM dst.thread_turns WHERE {match})={before.Turns} " +
                    $"AND (SELECT count(*) FROM dst.thread_items WHERE {match})={before.Items}";
            else
                guard += $" AND EXISTS(SELECT 1 FROM incoming.thread_turns WHERE {match} AND status='completed' AND rollout_end_byte_offset>{end}) " +
                    (interrupted ? "" : $"AND EXISTS(SELECT 1 FROM incoming.thread_turns WHERE {match} AND {sameTurn} " +
                        $"AND status='failed' AND rollout_end_byte_offset={end} AND rollout_end_ordinal={ordinal}) ") +
                    $"AND {Preserved("thread_turns", "turn_id", omitTurn)} " +
                    $"AND {Preserved("thread_items", "turn_id,item_id,item_type", " AND NOT (" + exception + ")")}";
            string sql = $"ATTACH DATABASE {Sqlite.Quote(source.Copy.File)} AS src;" +
                $"ATTACH DATABASE {Sqlite.Quote(snapshot.File)} AS incoming;ATTACH DATABASE {Sqlite.Quote(to.File)} AS dst;" +
                "BEGIN IMMEDIATE;" + Live.Guard(target, own, chat.Id) +
                $"CREATE TEMP TABLE verified(ok INTEGER NOT NULL CHECK(ok=1));INSERT INTO verified VALUES({guard});" +
                string.Concat(HistoryTables.Reverse().Select(t => $"DELETE FROM dst.{t} WHERE {match};")) +
                string.Concat(HistoryTables.Select(t => $"INSERT INTO dst.{t} SELECT * FROM incoming.{t} WHERE {match};")) +
                UpdateFrom(target.ThreadColumns, source.ThreadColumns, chat.Id) + "COMMIT;";

            string nonce = Guid.NewGuid().ToString("N");
            string staging = file + "." + nonce + ".new";
            string rollback = file + "." + nonce + ".old";
            string backupName = nonce + ".jsonl";
            try
            {
                WriteContent(path, staging, after.Bytes);
                if (Size(file) != before.Bytes || eligible?.Invoke(target.Window) == false) return false;
                if (approved != null)
                {
                    using var incoming = File.OpenRead(staging);
                    if (HashPrefix(incoming, approved.IncomingBytes) != approved.IncomingHash) return false;
                }
                if (!interrupted)
                {
                    ensureBackup();
                    Backup(layout, target, to.File);
                    string folder = Path.Combine(layout.SharingFolder, "backups", target.Window.Id, retry ? "branches" : "resumed");
                    Directory.CreateDirectory(folder);
                    if (retry)
                    {
                        // Retrying a failed transaction should not save the same
                        // potentially very large branch on every background pass.
                        using var old = File.OpenRead(file);
                        string hash = HashPrefix(old, before.Bytes);
                        backupName = $"{key}-{hash}.jsonl";
                        string saved = Path.Combine(folder, backupName);
                        if (!File.Exists(saved)) File.Copy(file, saved);
                        using var proof = File.OpenRead(saved);
                        if (proof.Length != before.Bytes || HashPrefix(proof, proof.Length) != hash)
                            throw new IOException("The saved conversation failed verification.");
                    }
                    else File.Copy(file, Path.Combine(folder, backupName));
                }
                // Rename the original in place for rollback. Never leave a duplicate
                // of a manually discarded interruption after a successful transaction.
                File.Replace(staging, file, rollback);
                try { Sqlite.Write(target.Database, sql); }
                catch
                {
                    File.Replace(rollback, file, null);
                    throw;
                }
                to.Entries[key] = after;
                target.Changed = true;
                target.Received.Add(chat.Id);
                report.Histories++;
                report.Notes.Add(retry
                    ? $"Adopted a longer retry in {target.Window.Label} ({before.Turns} to {after.Turns} turns). Saved branches/{backupName}."
                    : $"Reconciled a local conversation and its turn index in {target.Window.Label}.");
                File.Delete(rollback);
                if (interrupted) File.Delete(approval);
                return true;
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
    }
}
