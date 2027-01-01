using System.Text.Json;
using System.Text.Json.Nodes;
using static ChatGPTMultiAccounts.Core.SharedChats;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    const string SidebarOrder = "unified-sidebar-project-order-v1";
    const string LocalPrefix = "codex:project:";
    const string Preferences = "flat-project-sidebar-preferences-v1";
    const string Expanded = "sidebar-expanded-thread-lists-v1";
    sealed record Project(string Id, string Key, string Name, long Position, string? Metadata);
    sealed record Setting(string Scope, string Key, string Value);
    sealed class ProjectView
    {
        public List<Project> Projects = new();
        public Dictionary<string, string> Keys = new();
        public List<Setting> Settings = new();
        public string File = "";
        public string? Mapping;
        public List<string> Order => Projects.Select(p => p.Key).Distinct().ToList();
        public string? Key(string label) => label.StartsWith(LocalPrefix, StringComparison.Ordinal)
            ? Keys.GetValueOrDefault(label[LocalPrefix.Length..]) : null;
    }

    static ProjectView ReadProjects(Data d)
    {
        var view = new ProjectView();
        if (!d.HasProjects || !d.ProjectColumns.Contains("position") || !d.ProjectColumns.Contains("name")) return view;
        string meta = d.ProjectColumns.Contains("metadata") ? "metadata" : "NULL";
        foreach (var r in d.Copy.Query($"SELECT id,name,position,{meta} FROM projects ORDER BY position,id"))
        {
            if (r[0] is not string id || r[1] is not string name || !d.ProjectKeys.TryGetValue(id, out var roots)) continue;
            string key = Fingerprint(roots)!;
            view.Projects.Add(new(id, key, name, Convert.ToInt64(r[2]), r[3] as string));
            view.Keys[id] = key;
        }
        view.File = Path.Combine(d.Window.Home, ".codex-global-state.sqlite");
        if (!File.Exists(view.File) || new FileInfo(view.File).LinkTarget != null) return view;
        foreach (var r in Sqlite.ReadOnly(view.File, $"SELECT scope,key,value FROM settings WHERE key IN ('{SidebarOrder}','{Preferences}'," +
            $"'{Expanded}','app-server-project-id-by-legacy-project-id-by-host','local-projects') ORDER BY scope,key"))
        {
            if (r is not [string scope, string k, string value]) continue;
            if (scope.StartsWith("electron-owner-atoms:", StringComparison.Ordinal)) view.Settings.Add(new(scope, k, value));
            if (scope != "global" || JsonNode.Parse(value) is not JsonObject items) continue;
            if (k == "app-server-project-id-by-legacy-project-id-by-host")
            {
                view.Mapping = value;
                foreach (var host in items.Where(x => x.Key.StartsWith("local:", StringComparison.Ordinal)))
                    if (host.Value is JsonObject ids)
                        foreach (var item in ids)
                            if (view.Keys.TryGetValue(item.Value?.ToString() ?? "", out string? key)) view.Keys[item.Key] = key;
            }
            if (k == "local-projects")
                foreach (var project in items)
                    if (project.Value?["rootPaths"] is JsonArray roots)
                    {
                        string? key = Fingerprint(ProjectKey(roots.Select(r => r!.ToString())));
                        if (key != null && view.Keys.ContainsValue(key)) view.Keys[project.Key] = key;
                    }
        }
        return view;
    }

    sealed partial class Changes
    {
        readonly Dictionary<string, (long Updated, long Recent, Chat Latest, Chat Active)> activity = new();
        readonly Dictionary<string, ProjectView> views = new();

        List<string> ActivityFields(Data d, Chat c)
        {
            var fields = new List<string>();
            if (!Full || c.Archived || c.Segment || !activity.TryGetValue(c.Id, out var a)) return fields;
            // While a turn is running, these can be hundreds of MB apart. Never
            // reread the entire matching prefix just to decide sidebar order.
            bool Same(Chat other) => other.File != null && File.Exists(other.File) &&
                (!IsPlainChat(other.File) || !IsPlainChat(c.File!) || Size(other.File) == Size(c.File!)) &&
                CompareContent(other.File, c.File!).Result == Comparison.Same;
            void Set(string column, long value)
            {
                if (d.ThreadColumns.Contains(column)) fields.Add($"{column}={value / 1000}");
                if (d.ThreadColumns.Contains(column + "_ms")) fields.Add($"{column}_ms={value}");
            }
            bool? latestMatches = c.Updated < a.Updated ? Same(a.Latest) : null;
            if (latestMatches == true) Set("updated_at", a.Updated);
            if (c.Recent < a.Recent)
            {
                bool matches = a.Latest == a.Active ? latestMatches ?? Same(a.Active) : Same(a.Active);
                if (matches) Set("recency_at", a.Recent);
            }
            return fields;
        }

        static bool Reordered(List<string> old, List<string> current) =>
            !old.Intersect(current).SequenceEqual(current.Intersect(old));

        // Replace only common slots. Unknown/cloud entries and projects absent from
        // the profile doing the reordering keep their original relative positions.
        static List<string> MergeOrder(List<string> all, List<string> changed)
        {
            var queue = new Queue<string>(changed.Where(all.Contains));
            return all.Select(k => changed.Contains(k) ? queue.Dequeue() : k).Concat(changed.Except(all)).ToList();
        }

        void ObserveOrder(List<Data> data)
        {
            List<string>? edit = null;
            foreach (var d in data.OrderByDescending(d => d.Window.Id == "main"))
            {
                try
                {
                    var p = For(d.Window);
                    var v = views[d.Window.Id] = ReadProjects(d);
                    if (Reordered(p.Order, v.Order)) edit ??= v.Order;
                    p.Order = v.Order;
                    foreach (var row in v.Settings.Where(r => r.Key == SidebarOrder))
                    {
                        string scope = Fingerprint(row.Scope)!;
                        var order = JsonSerializer.Deserialize<List<string>>(row.Value)!.Select(v.Key).OfType<string>().Distinct().ToList();
                        if (p.SidebarOrders.TryGetValue(scope, out var old) && Reordered(old, order)) edit ??= order;
                        p.SidebarOrders[scope] = order;
                    }
                }
                catch (Exception e) { report.Notes.Add($"Couldn't read project order in {d.Window.Label}: {e.Message}"); }
            }
            ObservePreferences();
            var all = views.Values.SelectMany(v => v.Order).Distinct().ToList();
            history.ProjectOrder = history.ProjectOrder.Intersect(all).Concat(all.Except(history.ProjectOrder)).ToList();
            if (edit != null) history.ProjectOrder = MergeOrder(history.ProjectOrder, edit);
        }

        void AlignProjects(Data original, Data d, Func<Window, bool>? eligible)
        {
            if (!views.TryGetValue(d.Window.Id, out var before)) return;
            var v = d == original ? before : ReadProjects(d);
            if (v.Projects.Count == 0 || Reordered(before.Order, v.Order)) return;
            var order = history.ProjectOrder.Intersect(v.Order).ToList();
            if (order.Count != v.Order.Count) return;
            var statements = new List<string>();
            var guards = new List<string>();
            var kept = new List<Project>();
            var redirects = new Dictionary<string, string>();
            bool keys = Columns(d.Copy, "project_idempotency_keys").Contains("project_id");
            foreach (var key in order)
            {
                var group = v.Projects.Where(p => p.Key == key).OrderByDescending(p => p.Metadata is not (null or "{}")).ToList();
                var primary = group[0];
                foreach (var project in group)
                {
                    string id = Sqlite.Quote(project.Id);
                    string guard = $"id={id} AND position={project.Position} AND name={Sqlite.Quote(project.Name)}";
                    if (d.ProjectColumns.Contains("metadata")) guard += $" AND metadata IS {Sqlite.Quote(project.Metadata)}";
                    guards.Add($"INSERT INTO guard VALUES(EXISTS(SELECT 1 FROM projects WHERE {guard}));");
                    // Only fold an unused, metadata-free copy of the exact same named project.
                    if (project != primary && project.Name == primary.Name && project.Metadata == "{}" &&
                        d.ThreadColumns.Contains("project_id") && !d.Chats.Values.Any(c => c.ProjectId == project.Id))
                    {
                        guards.Add($"INSERT INTO guard VALUES(NOT EXISTS(SELECT 1 FROM threads WHERE project_id={id}));");
                        if (keys) statements.Add($"UPDATE project_idempotency_keys SET project_id={Sqlite.Quote(primary.Id)} WHERE project_id={id};");
                        redirects[project.Id] = primary.Id;
                        statements.Add($"DELETE FROM project_roots WHERE project_id={id};DELETE FROM projects WHERE id={id};");
                        continue;
                    }
                    if (project.Position != kept.Count) statements.Add($"UPDATE projects SET position={kept.Count} WHERE id={id};");
                    kept.Add(project);
                }
            }
            if (statements.Count > 0)
            {
                if (eligible?.Invoke(d.Window) == false) return;
                Backup(layout, d);
                string attach = "";
                if (redirects.Count > 0 && v.Mapping != null && JsonNode.Parse(v.Mapping) is JsonObject map)
                {
                    foreach (var host in map.Where(x => x.Key.StartsWith("local:", StringComparison.Ordinal)))
                        if (host.Value is JsonObject ids)
                            foreach (var item in ids.ToArray())
                                if (redirects.TryGetValue(item.Value?.ToString() ?? "", out string? replacement)) ids[item.Key] = replacement;
                    Backup(layout, d, v.File);
                    attach = $"ATTACH DATABASE {Sqlite.Quote(v.File)} AS prefs;";
                    statements.Add($"UPDATE prefs.settings SET value={Sqlite.Quote(map.ToJsonString())} WHERE scope='global' " +
                        $"AND key='app-server-project-id-by-legacy-project-id-by-host' AND value={Sqlite.Quote(v.Mapping)};INSERT INTO guard VALUES(changes());");
                }
                Sqlite.Write(d.Database, $"ATTACH DATABASE {Sqlite.Quote(d.Copy.File)} AS prior;{attach}BEGIN IMMEDIATE;" +
                    "CREATE TEMP TABLE guard(ok INTEGER CHECK(ok=1));" +
                    "INSERT INTO guard VALUES(NOT EXISTS(SELECT * FROM main.project_roots EXCEPT SELECT * FROM prior.project_roots) " +
                    "AND NOT EXISTS(SELECT * FROM prior.project_roots EXCEPT SELECT * FROM main.project_roots));" +
                    string.Concat(guards) + string.Concat(statements) + "COMMIT;DETACH DATABASE prior;");
                report.Layouts++;
            }
            var profile = For(d.Window);
            profile.Order = order;
            AlignSidebar(d, v, profile, order, eligible);
        }

        static readonly string[] SortFields = ["chatSortMode", "projectSortMode", "mode"];
        static Dictionary<string, string> Fields(ProjectView view, Setting row)
        {
            var result = new Dictionary<string, string>();
            if (JsonNode.Parse(row.Value) is not JsonObject obj) return result;
            foreach (var (key, node) in obj)
            {
                if (row.Key == Preferences && SortFields.Contains(key) && node is JsonValue v && v.TryGetValue<string>(out var value))
                    result[key] = value;
                if (row.Key == Expanded && key.StartsWith("project:", StringComparison.Ordinal) &&
                    view.Keys.TryGetValue(key[8..], out string? id) && node?["extraRows"] is JsonValue n && n.TryGetValue<int>(out int count))
                    result[id] = count.ToString();
            }
            return result;
        }

        void ObservePreferences()
        {
            var edits = new Dictionary<string, string>();
            foreach (var (id, view) in views)
            foreach (var row in view.Settings.Where(r => r.Key is Preferences or Expanded))
            {
                try
                {
                    var previous = history.Profiles[id].SidebarValues;
                    string scope = Fingerprint(row.Scope + row.Key)!;
                    var values = Fields(view, row);
                    if (previous.TryGetValue(scope, out var old))
                    {
                        foreach (var (k, v) in values)
                            if (old.GetValueOrDefault(k) != v) edits.TryAdd(k, v);
                        if (row.Key == Expanded)
                            foreach (string k in old.Keys.Except(values.Keys)) edits.TryAdd(k, "0");
                    }
                    previous[scope] = values;
                    foreach (var (k, v) in values) history.SidebarValues.TryAdd(k, v);
                }
                catch (JsonException) { }
            }
            foreach (var (k,v) in edits) history.SidebarValues[k] = v;
        }

        void AlignSidebar(Data d, ProjectView v, Profile profile, List<string> order, Func<Window, bool>? eligible)
        {
            var statements = new List<string>();
            var saved = new List<Action>();
            var missing = v.Settings.Where(r => r.Key == Preferences && !v.Settings.Any(x => x.Key == Expanded && x.Scope == r.Scope))
                .Select(r => new Setting(r.Scope, Expanded, "{}")).ToList();
            foreach (var row in v.Settings.Concat(missing))
            {
                string next;
                if (row.Key == SidebarOrder)
                {
                    var ids = JsonSerializer.Deserialize<List<string>>(row.Value)!;
                    var sorted = ids.Where(id => v.Key(id) != null).DistinctBy(v.Key).OrderBy(id => order.IndexOf(v.Key(id)!)).ToList();
                    var queue = new Queue<string>(sorted);
                    var aligned = ids.Select(id => v.Key(id) == null ? id : queue.Count > 0 ? queue.Dequeue() : null).OfType<string>().ToList();
                    if (aligned.SequenceEqual(ids)) continue;
                    next = JsonSerializer.Serialize(aligned);
                    saved.Add(() => profile.SidebarOrders[Fingerprint(row.Scope)!] = sorted.Select(v.Key).OfType<string>().Distinct().ToList());
                }
                else
                {
                    if (JsonNode.Parse(row.Value) is not JsonObject obj) continue;
                    string old = obj.ToJsonString();
                    if (row.Key == Preferences)
                    {
                        foreach (string k in SortFields)
                            if (history.SidebarValues.TryGetValue(k, out string? field)) obj[k] = field;
                    }
                    else if (row.Key == Expanded)
                    {
                        foreach (var (k, value) in history.SidebarValues)
                        {
                            if (!order.Contains(k) || !int.TryParse(value, out int count) || count < 0) continue;
                            string? id = v.Keys.LastOrDefault(x => x.Value == k).Key;
                            if (id == null) continue;
                            string slot = obj.Select(x => x.Key).FirstOrDefault(x => x.StartsWith("project:", StringComparison.Ordinal)
                                && v.Keys.GetValueOrDefault(x[8..]) == k) ?? "project:" + id;
                            if (count == 0) obj.Remove(slot);
                            else
                            {
                                obj[slot] ??= new JsonObject();
                                obj[slot]!["extraRows"] = count;
                            }
                        }
                    }
                    next = obj.ToJsonString();
                    if (old == next) continue;
                    saved.Add(() => profile.SidebarValues[Fingerprint(row.Scope + row.Key)!] = Fields(v, row with { Value = next }));
                }
                if (missing.Contains(row))
                    statements.Add($"INSERT INTO settings(scope,key,value) VALUES({Sqlite.Quote(row.Scope)},'{Expanded}',{Sqlite.Quote(next)});");
                else statements.Add($"UPDATE settings SET value={Sqlite.Quote(next)} WHERE scope={Sqlite.Quote(row.Scope)} " +
                    $"AND key={Sqlite.Quote(row.Key)} AND value={Sqlite.Quote(row.Value)};INSERT INTO guard VALUES(changes());");
            }
            if (statements.Count == 0 || eligible?.Invoke(d.Window) == false) return;
            Backup(layout, d, v.File);
            Sqlite.Write(v.File, "BEGIN IMMEDIATE;CREATE TEMP TABLE guard(ok INTEGER CHECK(ok=1));" + string.Concat(statements) + "COMMIT;");
            foreach (var update in saved) update();
            report.Layouts++;
        }
    }
}
