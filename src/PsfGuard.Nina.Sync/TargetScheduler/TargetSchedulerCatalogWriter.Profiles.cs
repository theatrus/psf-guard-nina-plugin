using System.Data.SQLite;

namespace PsfGuard.Nina.Sync.TargetScheduler;

public sealed record ProfileProject(long Id, string Guid, string Name, string ProfileId);

public sealed partial class TargetSchedulerCatalogWriter
{
    public Task<IReadOnlyList<ProfileProject>> ListProjectsToMoveAsync(CancellationToken token) =>
        RunSerializedAsync<IReadOnlyList<ProfileProject>>(() =>
        {
            using var session = OpenReadWrite(token);
            using var query = session.Connection.CreateCommand();
            query.CommandText = """
                SELECT Id, guid, name, profileId FROM project
                WHERE profileId <> @destination COLLATE NOCASE AND length(trim(guid)) > 0
                ORDER BY name COLLATE NOCASE, profileId, Id
                """;
            query.Parameters.AddWithValue("@destination", RequireRunningProfile());
            using var reader = query.ExecuteReader();
            var projects = new List<ProfileProject>();
            while (reader.Read())
            {
                projects.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
            return projects;
        }, token);

    private string RequireRunningProfile() => runningProfile
        ?? throw new InvalidOperationException("Select a destination N.I.N.A. profile first.");

    public Task MoveProjectHereAsync(ProfileProject project, CancellationToken token) =>
        RunSerializedAsync(() =>
        {
            var destination = RequireRunningProfile();
            using var session = OpenReadWrite(token);
            var db = session.Connection;
            using var tx = db.BeginTransaction();
            using var update = db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE project SET profileId=@destination WHERE Id=@id AND guid=@guid AND profileId=@source
                AND profileId <> @destination COLLATE NOCASE AND (SELECT count(*) FROM project WHERE guid=@guid COLLATE NOCASE)=1
                """;
            update.Parameters.AddWithValue("@destination", destination);
            update.Parameters.AddWithValue("@id", project.Id);
            update.Parameters.AddWithValue("@guid", project.Guid);
            update.Parameters.AddWithValue("@source", project.ProfileId);
            if (update.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("The project changed or its ID is ambiguous. Refresh the project list.");
            }

            var plans = new List<(long Id, long? Template)>();
            using (var query = db.CreateCommand())
            {
                query.Transaction = tx;
                query.CommandText = """
                    SELECT e.Id, e.exposureTemplateId FROM exposureplan e JOIN target t ON t.Id=e.targetId
                    WHERE t.projectId=@id
                    """;
                query.Parameters.AddWithValue("@id", project.Id);
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    plans.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1)));
                }
            }
            var copies = new ProfileTemplates();
            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                object template = plan.Template is long id
                    ? copies.InProfile(db, tx, id, destination) : DBNull.Value;
                Execute(db, tx, "UPDATE exposureplan SET profileId=@profile, exposureTemplateId=@template WHERE Id=@id",
                    ("@profile", destination), ("@template", template), ("@id", plan.Id));
            }
            if (ReadColumnNames(db, tx, "acquiredimage").Contains(ProfileColumn, StringComparer.OrdinalIgnoreCase))
            {
                using var conflicts = db.CreateCommand();
                conflicts.Transaction = tx;
                conflicts.CommandText = """
                    SELECT 1 FROM acquiredimage a JOIN target t ON t.Id=a.targetId
                    WHERE (a.projectId=@id OR t.projectId=@id)
                    AND a.projectId>0 AND t.projectId>0 AND a.projectId<>t.projectId LIMIT 1
                    """;
                conflicts.Parameters.AddWithValue("@id", project.Id);
                if (conflicts.ExecuteScalar() is not null)
                {
                    throw new InvalidDataException("An acquired image names a different project than its target. Check its ownership before moving this project.");
                }
                Execute(db, tx, "UPDATE acquiredimage SET profileId=@profile WHERE projectId=@id OR targetId IN (SELECT Id FROM target WHERE projectId=@id)",
                    ("@profile", destination), ("@id", project.Id));
            }
            if (HasColumn(db, tx, "flathistory", "profileId"))
            {
                Execute(db, tx, "UPDATE flathistory SET profileId=@profile WHERE targetId IN (SELECT Id FROM target WHERE projectId=@id)",
                    ("@profile", destination), ("@id", project.Id));
            }
            // Keep this deliberate local choice when PSF Guard sends an older explicit profile.
            Execute(db, tx, """
                CREATE TABLE IF NOT EXISTS psf_guard_project_placement (
                    projectId INTEGER PRIMARY KEY, projectGuid TEXT NOT NULL, profileId TEXT NOT NULL)
                """);
            Execute(db, tx, """
                INSERT OR REPLACE INTO psf_guard_project_placement(projectId,projectGuid,profileId)
                VALUES(@id,@guid,@profile)
                """, ("@id", project.Id), ("@guid", project.Guid), ("@profile", destination));
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return true;
        }, token);

    private static Dictionary<long, string> ReadPlacedProjects(SQLiteConnection db, SQLiteTransaction tx)
    {
        var projects = new Dictionary<long, string>();
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='psf_guard_project_placement'";
        if (query.ExecuteScalar() is null)
        {
            return projects;
        }
        query.CommandText = """
            SELECT p.Id,p.profileId FROM project p JOIN psf_guard_project_placement m
            ON m.projectId=p.Id AND m.projectGuid=p.guid AND m.profileId=p.profileId COLLATE NOCASE
            """;
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            projects.Add(reader.GetInt64(0), reader.GetString(1));
        }
        return projects;
    }

    // Use the complete template, including scheduling constraints, when making a
    // profile-local copy. An identical destination template can be shared.
    private sealed class ProfileTemplates
    {
        private readonly Dictionary<(long, string), long> copies = [];
        private IReadOnlyCollection<string>? columns;
        private Dictionary<string, int>? guidCounts;

        public long InProfile(SQLiteConnection db, SQLiteTransaction tx, long templateId, string profile, MutableApplyResult? result = null)
        {
            if (copies.TryGetValue((templateId, profile), out var placed))
            {
                return placed;
            }
            columns ??= ReadColumnNames(db, tx, "exposuretemplate");
            var row = ReadRowById(db, tx, "exposuretemplate", templateId, columns);
            placed = templateId;
            if (!string.Equals(row[ProfileColumn] as string, profile, StringComparison.OrdinalIgnoreCase))
            {
                row.Remove("Id");
                row[ProfileColumn] = profile;
                guidCounts ??= ReadTemplateGuidCounts(db, tx);
                var identical = FindIdenticalTemplate(db, tx, row, columns, guidCounts);
                if (identical is { } match)
                {
                    placed = match.Id;
                }
                else
                {
                    row["guid"] = Guid.NewGuid().ToString("D");
                    placed = InsertRow(db, tx, "exposuretemplate", row);
                    if (result is not null)
                    {
                        result.Inserted++;
                    }
                }
            }
            copies.Add((templateId, profile), placed);
            return placed;
        }
    }
}
