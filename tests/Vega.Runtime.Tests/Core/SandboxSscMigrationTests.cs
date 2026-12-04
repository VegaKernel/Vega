using NUnit.Framework;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class SandboxSscMigrationTests
{
    private string root = null!;
    private string sharedPath = null!;
    private DateTimeOffset now;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "vega-ssc-migration", Guid.NewGuid().ToString("N"));
        sharedPath = Path.Combine(root, "sandboxes", "ssc.json");
        now = DateTimeOffset.UtcNow;
    }

    [Test]
    public void ConcurrentCheckpointsPublishOneWinnerPerAccountAndSurviveReopen()
    {
        var store = new SandboxSscStore(sharedPath);
        var attempts = Enumerable.Range(0, 64).AsParallel().WithDegreeOfParallelism(8)
            .Select(i => store.SaveCheckpoint((i % 16).ToString(), WorldId.Primary,
                SandboxSscMode.Inherit, $"payload-{i}", 0, now)).ToArray();
        Assert.That(attempts.Count(r => r.IsSuccess), Is.EqualTo(16));
        Assert.That(attempts.Count(r => r.Status == SandboxSscWriteStatus.Conflict), Is.EqualTo(48));
        var reopened = new SandboxSscStore(sharedPath);
        foreach (var result in attempts.Where(r => r.IsSuccess))
        {
            var entry = result.State!;
            var persisted = reopened.Read(entry.AccountId, WorldId.Primary, SandboxSscMode.Inherit);
            Assert.That(persisted, Is.EqualTo(entry));
        }
    }

    [Test]
    public async Task OfflineDatabaseMigrationPreservesWorldsAndRevisionsAndKeepsSourceOnFailure()
    {
        string input = Path.Combine(root, "data", "sandboxes", "ssc.json");
        var file = new SandboxSscStore(input);
        var database = Vega.Persistence.VegaDatabaseFactory.Create(Vega.Persistence.VegaDatabaseOptions.Default, root);
        await database.InitializeAsync();
        var primary = file.Save("A", WorldId.Primary, SandboxSscMode.Inherit, "character", 0, now).State!;
        var arena = file.Save("A", new("Arena"), SandboxSscMode.Isolated, "private", 0, now).State!;
        file.Save("A", new("expired-world"), SandboxSscMode.Isolated, "old", 0, now);
        file.DeleteWorldState(new("expired-world"));
        Assert.Throws<InvalidDataException>(() => Vega.Runtime.RuntimeSscStorage.Open(SandboxOptions.Default, database, input));

        var lease = file.PrepareTransfer("A", WorldId.Primary, new("Arena"), SandboxSscMode.Inherit, SandboxSscMode.Isolated,
            now, TimeSpan.FromHours(1));
        Assert.That(lease.Accepted, Is.True);
        Assert.That(Vega.Runtime.OfflineMigrationCommands.TryRun(["--vega-migrate-ssc-to-database"], root), Is.EqualTo(2));
        Assert.That(File.Exists(input), Is.True);
        Assert.That(database.SandboxCharacters.Read("A", WorldId.Primary, SandboxSscMode.Inherit), Is.Null);
        file.DeleteWorldState(new("Arena")); // invalidates the lease with its destination
        arena = file.Save("A", new("Arena"), SandboxSscMode.Isolated, arena.Payload, 0, now).State!;
        file.Save("A", new("expired-world"), SandboxSscMode.Isolated, "old", 0, now);
        file.DeleteWorldState(new("expired-world"));
        Assert.That(Vega.Runtime.OfflineMigrationCommands.TryRun(["--vega-migrate-ssc-to-database"], root), Is.Zero);
        Assert.That(File.Exists(input), Is.False);
        Assert.That(SandboxSscStore.HasDatabaseMigrationBackup(input), Is.True);
        Assert.Throws<InvalidDataException>(() => Vega.Runtime.RuntimeSscStorage.Open(SandboxOptions.Default with { UseDatabaseForSsc = false }, database, input));
        var result = Vega.Runtime.RuntimeSscStorage.Open(SandboxOptions.Default, database, input);
        Assert.That(result.Read("a", WorldId.Primary, SandboxSscMode.Inherit), Is.EqualTo(primary));
        Assert.That(result.Read("a", new("arena"), SandboxSscMode.Isolated), Is.EqualTo(arena));
        Assert.That(result.Save("A", new("Arena"), SandboxSscMode.Isolated, "next", arena.Revision, now).State!.Revision,
            Is.EqualTo(arena.Revision + 1), "other characters no longer advance this character revision");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [TearDown]
    public void TearDown()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Test]
    public void ImportPreservesExistingWorldsAndAllocatesNewRevision()
    {
        var shared = new SandboxSscStore(sharedPath);
        var existing = shared.Save("2", WorldId.Primary, SandboxSscMode.Inherit, "same", 0, now).State!;
        var arena = new WorldId("arena");
        var isolated = shared.Save("1", arena, SandboxSscMode.Isolated, "isolated", 0, now).State!;
        byte[] oldShared = File.ReadAllBytes(sharedPath);

        var result = shared.ImportPrimary(new Dictionary<string, string> { ["1"] = "first", ["2"] = "same" }, now);
        var reopened = new SandboxSscStore(sharedPath);
        var restored = reopened.Read("1", arena, SandboxSscMode.Inherit)!;
        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Is.EqualTo(1));
            Assert.That(result.AlreadyPresent, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(result.SharedBackup!), Is.EqualTo(oldShared));
            Assert.That(restored.Payload, Is.EqualTo("first"));
            Assert.That(restored.Revision, Is.GreaterThan(isolated.Revision));
            Assert.That(restored.UpdatedAt, Is.EqualTo(now));
            Assert.That(reopened.Read("2", WorldId.Primary, SandboxSscMode.Inherit), Is.EqualTo(existing));
            Assert.That(reopened.Read("1", arena, SandboxSscMode.Isolated), Is.EqualTo(isolated));
        });
    }

    [Test]
    public void ConflictingCharacterRejectsWholeImportWithoutChangingFiles()
    {
        var shared = new SandboxSscStore(sharedPath);
        shared.Save("2", WorldId.Primary, SandboxSscMode.Inherit, "different", 0, now);
        byte[] oldShared = File.ReadAllBytes(sharedPath);

        Assert.Throws<InvalidDataException>(() => shared.ImportPrimary(new Dictionary<string, string> { ["1"] = "new", ["2"] = "old" }, now));
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(sharedPath), Is.EqualTo(oldShared));
            Assert.That(shared.Read("1", WorldId.Primary, SandboxSscMode.Inherit), Is.Null);
        });
    }

    [Test]
    public void ActiveTransferBlocksImportAndExpiredTransferDoesNot()
    {
        var shared = new SandboxSscStore(sharedPath);
        Assert.That(shared.PrepareTransfer("1", WorldId.Primary, new WorldId("arena"), SandboxSscMode.Inherit,
            SandboxSscMode.Isolated, now, TimeSpan.FromSeconds(30)).Accepted, Is.True);
        byte[] original = File.ReadAllBytes(sharedPath);
        Assert.Throws<InvalidDataException>(() => shared.ImportPrimary(new Dictionary<string, string> { ["1"] = "first" }, now));
        Assert.That(File.ReadAllBytes(sharedPath), Is.EqualTo(original));
        Assert.That(shared.ImportPrimary(new Dictionary<string, string> { ["1"] = "first" }, now.AddMinutes(1)).Imported, Is.EqualTo(1));
    }

    [Test]
    public void SnapshotReadDoesNotCreateOrRewriteStore()
    {
        var shared = new SandboxSscStore(sharedPath);
        Assert.That(shared.Read("1", WorldId.Primary, SandboxSscMode.Inherit), Is.Null);
        Assert.That(File.Exists(sharedPath), Is.False);
        shared.Save("1", WorldId.Primary, SandboxSscMode.Inherit, "first", 0, now);
        var marker = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(sharedPath, marker);
        Assert.That(shared.Read("1", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("first"));
        Assert.That(File.GetLastWriteTimeUtc(sharedPath), Is.EqualTo(marker));
    }

    [Test]
    public void UnchangedPeriodicCheckpointRetainsRevisionWithoutRewriteButStillChecksConcurrency()
    {
        var shared = new SandboxSscStore(sharedPath);
        var original = shared.Save("1", WorldId.Primary, SandboxSscMode.Inherit, "first", 0, now).State!;
        var marker = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(sharedPath, marker);
        var checkpoint = shared.SaveCheckpoint("1", WorldId.Primary, SandboxSscMode.Inherit, "first", original.Revision, now.AddSeconds(5));
        Assert.That(checkpoint.State, Is.EqualTo(original));
        Assert.That(File.GetLastWriteTimeUtc(sharedPath), Is.EqualTo(marker));
        var changed = new SandboxSscStore(sharedPath).SaveCheckpoint("1", WorldId.Primary, SandboxSscMode.Inherit, "second", original.Revision, now.AddSeconds(10));
        Assert.That(changed.State?.Revision, Is.GreaterThan(original.Revision));
        Assert.That(shared.SaveCheckpoint("1", WorldId.Primary, SandboxSscMode.Inherit, "first", original.Revision, now.AddSeconds(15)).Status,
            Is.EqualTo(SandboxSscWriteStatus.Conflict));
        Assert.That(shared.Read("1", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("second"));
    }
}
