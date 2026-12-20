using System.Text.Json;

namespace ChatGPTMultiAccounts.Core;

public static partial class ChatSync
{
    sealed record Section(string Id, string Name, string? Appearance);
    sealed record Placement(string? Project, string? Section, long? Position, long? EnteredAt)
    {
        public string Hash => Fingerprint(JsonSerializer.Serialize(new { Project, Section, Position, EnteredAt }))!;
    }

    // A project is identified by its roots and a section by its local name. Never assume
    // that IDs from two profiles refer to the same folder or section.
    static Placement? Locate(Data d, Chat c)
    {
        string? project = c.ProjectId == null ? null : d.ProjectKeys.GetValueOrDefault(c.ProjectId);
        string? section = c.SectionId == null ? null : d.Sections.GetValueOrDefault(c.SectionId)?.Name;
        if ((c.ProjectId != null && project == null) || (c.SectionId != null && section == null)) return null;
        return new(project, section, c.Position, c.EnteredAt);
    }

    sealed partial class Changes
    {
        readonly Dictionary<string, (Placement Place, Section? Section)> placements = new();

        void ChoosePlacement(string id, List<Observation> copies)
        {
            var known = copies.Where(o => o.Place != null).ToList();
            var choice = known.FirstOrDefault(o => o.Previous?.Place != null && o.Previous.Place != o.Current.Place);
            if (choice == null && history.Placements.TryGetValue(id, out var saved))
                choice = known.FirstOrDefault(o => o.Current.Place == saved);
            choice ??= known.OrderByDescending(o => o.Place!.EnteredAt)
                .ThenByDescending(o => o.Place!.Section != null).ThenByDescending(o => o.Place!.Project != null).FirstOrDefault();
            if (choice?.Place == null) return;
            placements[id] = (choice.Place, choice.Section);
            history.Placements[id] = choice.Place.Hash;
        }

        void PlaceChat(Data d, Chat c, List<string> fields, List<string> statements)
        {
            if (!placements.TryGetValue(c.Id, out var desired) || Locate(d, c) is not { } current || current == desired.Place) return;
            var target = desired.Place;
            if (target.Project != current.Project && d.HasProjects && d.ThreadColumns.Contains("project_id"))
            {
                string? local = d.ProjectKeys.FirstOrDefault(p => p.Value == target.Project).Key;
                if (target.Project == null || local != null) fields.Add($"project_id = {Sqlite.Quote(local)}");
                else report.Notes.Add($"Skipped a project assignment in {d.Window.Label} because the project is missing.");
            }
            if (!d.HasSections) return;
            if (target.Section != current.Section)
            {
                string? id = null;
                if (desired.Section is { } section)
                {
                    var existing = d.Sections.Values.Where(s => s.Name == section.Name).ToList();
                    if (existing.Count > 1)
                    {
                        report.Notes.Add($"Skipped an ambiguous chat section in {d.Window.Label}.");
                        return;
                    }
                    id = existing.SingleOrDefault()?.Id;
                    if (id == null)
                    {
                        id = d.Sections.ContainsKey(section.Id) ? Guid.NewGuid().ToString() : section.Id;
                        string columns = d.HasAppearance ? ", appearance" : "";
                        string appearance = d.HasAppearance ? ", " + Sqlite.Quote(section.Appearance) : "";
                        statements.Add($"INSERT INTO thread_sections (id, name{columns}) VALUES "
                            + $"({Sqlite.Quote(id)}, {Sqlite.Quote(section.Name)}{appearance});");
                        d.Sections[id] = section with { Id = id };
                    }
                }
                fields.Add($"thread_section_id = {Sqlite.Quote(id)}");
            }
            if (target.Position != current.Position && d.ThreadColumns.Contains("section_position"))
                fields.Add($"section_position = {target.Position?.ToString() ?? "NULL"}");
            if (target.EnteredAt != current.EnteredAt && d.ThreadColumns.Contains("section_entered_at_ms"))
                fields.Add($"section_entered_at_ms = {target.EnteredAt?.ToString() ?? "NULL"}");
        }
    }
}
