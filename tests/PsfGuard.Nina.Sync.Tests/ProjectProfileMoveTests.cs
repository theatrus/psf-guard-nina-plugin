using System.Data.SQLite;
using PsfGuard.Nina.Sync.TargetScheduler;

namespace PsfGuard.Nina.Sync.Tests;

public sealed class ProjectProfileMoveTests
{
    private readonly Guid destination = Guid.NewGuid();
    private const string Waiting = TargetSchedulerCatalogWriter.PlacedByPluginProfile;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewlyActivatedProjectUsesAnExistingExplicitTemplatesSettingsInTheActiveProfile(bool merge)
    {
        using var remote = new TestDatabase();
        using var local = new TestDatabase();
        remote.Seed(0);
        using (var source = remote.Open())
        {
            source.Execute($"UPDATE project SET profileId='{Waiting}'; UPDATE exposureplan SET profileId='{Waiting}';");
        }

        var reader = new TargetSchedulerCatalogReader(remote.Path, "5.9");
        var writer = new TargetSchedulerCatalogWriter(local.Path, destination);
        // A 0.4.0.23 installation can already have the project and plan in B
        // while its plan still uses A's original template.
        local.Seed(0);
        using (var existing = local.Open())
        {
            existing.Execute($"UPDATE project SET profileId='{destination}'; UPDATE exposureplan SET profileId='{destination}';");
        }
        for (int pull = 0; pull < 2; pull++)
        {
            if (merge)
            {
                await writer.ApplyMergeAsync(await reader.BuildFullMergeBundleAsync(false, default), default);
            }
            else
            {
                await writer.ApplyPlanningAsync(await reader.BuildPlanningBundleAsync(default), default);
            }
        }

        using var db = local.Open();
        Assert.Equal(destination.ToString(), Scalar(db, """
            SELECT p.profileId FROM project p JOIN target t ON t.projectId=p.Id
            JOIN exposureplan e ON e.targetId=t.Id AND e.profileId=p.profileId
            JOIN exposuretemplate et ON et.Id=e.exposureTemplateId AND et.profileId=e.profileId AND et.gain=100
            """));
        Assert.Equal("profile", Scalar(db, "SELECT profileId FROM exposuretemplate WHERE guid='template-guid'"));
        Assert.Equal("2", Scalar(db, "SELECT count(*) FROM exposuretemplate"));
    }

    [Fact]
    public async Task MoveKeepsHistoryAndSharedTemplatesAndSurvivesExplicitRemoteProfiles()
    {
        using var remote = new TestDatabase();
        using var local = new TestDatabase();
        remote.Seed(0);
        local.Seed(0);
        using (var db = local.Open())
        {
            db.Execute("""
                INSERT INTO project (Id,profileId,name,guid) VALUES (11,'profile','Stay','other');
                INSERT INTO target (Id,name,active,projectId,guid) VALUES (12,'Stay',1,11,'other-target');
                INSERT INTO exposureplan (Id,profileId,exposure,targetId,exposureTemplateId,guid)
                VALUES (14,'profile',60,12,3,'other-plan');
                CREATE TABLE flathistory (Id INTEGER PRIMARY KEY,targetId INTEGER, profileId TEXT NOT NULL);
                INSERT INTO flathistory VALUES (1,2,'profile'), (2,12,'profile');
                """);
        }

        var writer = new TargetSchedulerCatalogWriter(local.Path, destination);
        var selected = (await writer.ListProjectsToMoveAsync(default)).Single(p => p.Name == "M 31");
        await writer.MoveProjectHereAsync(selected, default);
        using var result = local.Open();
        Assert.Equal("4/3", Scalar(result, "SELECT acquired||'/'||accepted FROM exposureplan WHERE Id=4"));
        Assert.Equal(destination.ToString(), Scalar(result, "SELECT profileId FROM acquiredimage WHERE Id=5 AND gradingStatus=0"));
        Assert.Equal("010203", Scalar(result, "SELECT hex(imagedata) FROM imagedata WHERE acquiredimageid=5"));
        Assert.Equal(destination.ToString(), Scalar(result, "SELECT profileId FROM flathistory WHERE Id=1"));
        Assert.Equal("profile", Scalar(result, "SELECT profileId FROM flathistory WHERE Id=2"));

        // A new target and image arrive after the move, with the old explicit profile.
        using (var source = remote.Open())
        {
            source.Execute("""
                INSERT INTO target (Id,name,active,projectId,guid) VALUES (22,'New',1,1,'new-target');
                INSERT INTO exposureplan (Id,profileId,exposure,targetId,exposureTemplateId,guid)
                VALUES (24,'profile',90,22,3,'new-plan');
                INSERT INTO acquiredimage (Id,projectId,targetId,exposureId,profileId,filtername,gradingStatus,metadata,guid)
                VALUES (25,1,22,24,'profile','L',1,'{}','new-image');
                """);
        }
        var reader = new TargetSchedulerCatalogReader(remote.Path, "5.9");
        var writerAfterRestart = new TargetSchedulerCatalogWriter(local.Path, Guid.NewGuid());
        await writerAfterRestart.ApplyPlanningAsync(await reader.BuildPlanningBundleAsync(default), default);
        await writerAfterRestart.ApplyMergeAsync(await reader.BuildFullMergeBundleAsync(false, default), default);
        Assert.Equal("2", Scalar(result, """
            SELECT count(*) FROM project p JOIN target t ON t.projectId=p.Id JOIN exposureplan e ON e.targetId=t.Id
            JOIN exposuretemplate et ON et.Id=e.exposureTemplateId JOIN acquiredimage a ON a.targetId=t.Id
            WHERE p.Id=1 AND e.profileId=p.profileId AND et.profileId=p.profileId AND a.profileId=p.profileId
            """));
        Assert.Equal(destination.ToString(), Scalar(result, "SELECT profileId FROM project WHERE Id=1"));
        Assert.Equal("3", Scalar(result, "SELECT exposureTemplateId FROM exposureplan WHERE Id=14"));
        Assert.Equal("2", Scalar(result, "SELECT count(*) FROM exposuretemplate"));
        Assert.DoesNotContain(await writer.ListProjectsToMoveAsync(default), p => p.Id == selected.Id);
    }

    [Fact]
    public async Task StaleSelectionAndBrokenTemplateCannotPartiallyMoveAProject()
    {
        using var local = new TestDatabase();
        local.Seed(0);
        var writer = new TargetSchedulerCatalogWriter(local.Path, destination);
        var selected = Assert.Single(await writer.ListProjectsToMoveAsync(default));
        using var db = local.Open();
        db.Execute("UPDATE project SET profileId='other'");
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.MoveProjectHereAsync(selected, default));
        db.Execute("UPDATE project SET profileId='profile'; UPDATE exposureplan SET exposureTemplateId=98");
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.MoveProjectHereAsync(selected, default));
        Assert.Equal("profile", Scalar(db, "SELECT profileId FROM project WHERE Id=1"));
        Assert.Equal("profile", Scalar(db, "SELECT profileId FROM acquiredimage WHERE Id=5"));
    }

    [Fact]
    public async Task MoveRollsBackWhenAnImageAndItsTargetNameDifferentProjects()
    {
        using var local = new TestDatabase();
        local.Seed(0);
        using var db = local.Open();
        db.Execute("""
            INSERT INTO project(Id,profileId,name,guid) VALUES (21,'profile','Other','other');
            UPDATE acquiredimage SET projectId=21;
            """);
        var writer = new TargetSchedulerCatalogWriter(local.Path, destination);
        var selected = (await writer.ListProjectsToMoveAsync(default)).Single(p => p.Id == 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.MoveProjectHereAsync(selected, default));
        Assert.Equal("profile", Scalar(db, "SELECT profileId FROM project WHERE Id=1"));
        Assert.Equal("3", Scalar(db, "SELECT exposureTemplateId FROM exposureplan WHERE Id=4"));
        Assert.Equal("1", Scalar(db, "SELECT count(*) FROM exposuretemplate"));
    }

    private static string? Scalar(SQLiteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }
}
