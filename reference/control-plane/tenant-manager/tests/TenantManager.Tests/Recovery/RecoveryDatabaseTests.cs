using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Recovery;

/// <summary>
/// What a recovery needs from the registry, on a real PostgreSQL (task services:test:db): the version of a
/// row, the checks on the held mark, and one transaction for row, event and waiting outbox entries.
/// </summary>
[Trait("Category", "Database")]
public sealed class RecoveryDatabaseTests : IDisposable
{
    private readonly ApiFactory _factory;
    private readonly NpgsqlDataSource _db;
    private readonly PostgresTenantRegistry _registry;
    private readonly PostgresRecoveryStore _store;
    private readonly string _id = $"rcv-{Guid.NewGuid():N}"[..20];

    public RecoveryDatabaseTests()
    {
        var server = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
            ?? throw new InvalidOperationException("TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
        _factory = new ApiFactory(server, graceDays: 30);
        _db = NpgsqlDataSource.Create(server);
        _registry = new PostgresTenantRegistry(_db, TimeProvider.System);
        _store = new PostgresRecoveryStore(_db, TimeProvider.System);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _db.Dispose();
    }

    private async Task<Tenant> Row() => (await _registry.GetAsync(_id, CancellationToken.None))!;

    private async Task<RegistryRow> Read() => (await _store.SnapshotAsync(CancellationToken.None)).Single(r => r.Tenant.Id == _id);

    private async Task Sql(string sql)
    {
        await using var command = _db.CreateCommand(sql);
        command.Parameters.AddWithValue("id", _id);
        await command.ExecuteNonQueryAsync();
    }

    private async Task Onboard()
    {
        var response = await _factory.ClientAs("operator").PostAsJsonAsync("/tenants", new { id = _id, displayName = "T | \"x\"", env = "prod", tier = "standard" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    private Task<HttpResponseMessage> Answer(string path, string subject) =>
        _factory.ClientAs("offboarder", subject).PostAsJsonAsync($"/tenants/{_id}/held-purge/{path}", new { generation = 1 });

    private static readonly DateTimeOffset Date = new(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);

    private async Task Hold(DateTimeOffset? notBefore = null)
    {
        var read = await Read();
        var wanted = read.Tenant with { State = TenantStates.Suspended, HeldPurge = new HeldPurge(1, Date, "INC-1: registry purge/1"), PurgeNotBefore = notBefore };
        Assert.True(await _store.WriteAsync(read, new RowChange(wanted, EventKinds.PurgeHeld, new JsonObject { ["incident"] = "INC-1", ["oldKeysOfGeneration"] = 4 }), CancellationToken.None));
    }

    [Fact]
    public async Task AHeldPurge_IsWrittenWithItsEvent_AndClosesTheWaitingEntries_InOneTransaction()
    {
        await Onboard();
        Assert.Single((await Read()).Waiting);

        await Hold(Date);

        var row = await Read();
        Assert.Equal(new HeldPurge(1, Date, "INC-1: registry purge/1"), row.Tenant.HeldPurge);
        Assert.Equal((Date, SuspensionOrigin.Purge, 0), (row.Tenant.PurgeNotBefore, row.Suspension, row.Waiting.Count));
        Assert.Equal([("INC-1", 4)], row.OldKeys);
        Assert.Equal(EventKinds.PurgeHeld, (await _registry.EventsAsync(_id, CancellationToken.None))[^1].Kind);
        Assert.Equal(row.Fingerprint, (await Read()).Fingerprint); // the same row, read twice
    }

    [Fact]
    public async Task ARowThatIsNotAsItWasRead_IsNotWritten()
    {
        await Onboard();
        var read = await Read();
        await _factory.ClientAs("operator").PostAsync($"/tenants/{_id}/suspension", null);
        var before = (await Read()).Fingerprint;

        var change = new RowChange(read.Tenant with { State = TenantStates.Deleted }, EventKinds.Deleted, []);
        Assert.False(await _store.WriteAsync(read, change, CancellationToken.None));
        Assert.False(await _store.WriteAsync(null, change, CancellationToken.None)); // "there is none", and there is

        Assert.Equal(before, (await Read()).Fingerprint);
    }

    /// <summary>A new row and one that is there: both get what the comparison found in the file.</summary>
    [Fact]
    public async Task ARowWhoseProductWaits_IsWrittenAndReadAsSuch()
    {
        var waiting = new Tenant(_id, "T", "prod", "standard", "pool-a", TenantStates.Provisioning, 1, DateTimeOffset.UtcNow) { ProductWaits = true };
        Assert.True(await _store.WriteAsync(null, new RowChange(waiting, EventKinds.Restored, []), CancellationToken.None));
        var read = await Read();
        Assert.True(read.Tenant.ProductWaits);

        Assert.True(await _store.WriteAsync(read, new RowChange(read.Tenant with { ProductWaits = false }, EventKinds.Restored, []), CancellationToken.None));
        Assert.False((await Read()).Tenant.ProductWaits);
    }

    [Fact]
    public async Task ATenantWithoutARow_IsWritten_Once()
    {
        var wanted = new Tenant(_id, "T", "prod", "standard", "pool-a", TenantStates.Suspended, 3, DateTimeOffset.UtcNow);
        var change = new RowChange(wanted, EventKinds.Suspended, []);

        Assert.True(await _store.WriteAsync(null, change, CancellationToken.None));
        Assert.False(await _store.WriteAsync(null, change, CancellationToken.None));

        Assert.Equal((3, SuspensionOrigin.Operator), ((await Read()).Tenant.Generation, (await Read()).Suspension));
    }

    [Fact]
    public async Task TheAnswersOfPeople_OnTheRealRegistry()
    {
        await Onboard();
        await Hold(Date);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.ClientAs("operator").DeleteAsync($"/tenants/{_id}/suspension")).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await Answer("confirmation", "alice")).StatusCode);
        Assert.Equal((Date > DateTimeOffset.UtcNow ? Date : (await Row()).PurgeAfter, null), ((await Row()).PurgeAfter, (await Row()).HeldPurge));
        Assert.Equal(HttpStatusCode.Accepted, (await Answer("withdrawal", "carol")).StatusCode);
        Assert.Equal("carol", (await Row()).PurgeWithdrawalBy);
        Assert.Equal(HttpStatusCode.Forbidden, (await Answer("withdrawal/approval", "carol")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Answer("withdrawal/approval", "bob")).StatusCode);
        Assert.Equal((null, null), ((await Row()).PurgeAfter, (await Row()).PurgeWithdrawalBy));
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator").DeleteAsync($"/tenants/{_id}/suspension")).StatusCode);
    }

    /// <summary>The mark goes through every write, and the table refuses to open a tenant that has it.</summary>
    [Fact]
    public async Task ATenantWithoutItsData_IsNotOpened_UntilTheRestoreIsRecorded()
    {
        await Onboard();
        var read = await Read();
        var wanted = read.Tenant with { State = TenantStates.Suspended, HeldPurge = new HeldPurge(1, Date, "INC-1"), DataGone = TenantData.Gone };
        Assert.True(await _store.WriteAsync(read, new RowChange(wanted, EventKinds.PurgeHeld, []), CancellationToken.None));
        await Answer("withdrawal", "carol");
        await Answer("withdrawal/approval", "bob");
        Assert.Equal(TenantData.Gone, (await Row()).DataGone);

        Assert.Equal(HttpStatusCode.Conflict, (await _factory.ClientAs("operator").DeleteAsync($"/tenants/{_id}/suspension")).StatusCode);
        Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Sql("UPDATE tenants SET state = 'provisioning' WHERE id = @id"))).SqlState);
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("offboarder", "alice").PostAsJsonAsync($"/tenants/{_id}/data-restoration", new { generation = 1 })).StatusCode);

        Assert.Null((await Row()).DataGone);
        // Alice recorded it: her other role does not open the tenant, and another person does.
        Assert.Equal(["alice"], (await Read()).Data.RestoredBy);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.ClientAs("operator", "alice").DeleteAsync($"/tenants/{_id}/suspension")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.ClientAs("operator", "bob").DeleteAsync($"/tenants/{_id}/suspension")).StatusCode);
        await _registry.TransitionAsync(await Row(), TenantStates.Ready, null, EventKinds.Ready, null, null, null, CancellationToken.None);
        Assert.Empty((await Read()).Data.RestoredBy);
    }

    /// <summary>One transaction for several tenants; and what the comparison reads of losses and restores.</summary>
    [Fact]
    public async Task RestoresOfSeveralTenants_AreAllRecorded_OrNone()
    {
        var other = $"rcw-{Guid.NewGuid():N}"[..20];
        foreach (var id in new[] { _id, other })
        {
            var lost = new Tenant(id, "T", "prod", "standard", "pool-a", TenantStates.Suspended, 3, DateTimeOffset.UtcNow) { DataGone = TenantData.Gone };
            Assert.True(await _store.WriteAsync(null, new RowChange(lost, EventKinds.Suspended, new JsonObject { ["incident"] = "INC-1", ["data"] = "gone" }), CancellationToken.None));
        }
        Assert.Equal((true, false), ((await Read()).Data.MarkedIn.Contains("INC-1"), (await Read()).Data.RestoredIn.Contains("INC-1")));
        var audit = new Audit("alice", "one-step");

        var refused = await _registry.RecordDataRestoresAsync([(_id, 3), (other, 2)], audit, CancellationToken.None);
        Assert.Equal([ResultKind.Accepted, ResultKind.Conflict], refused.Select(r => r.Kind).ToArray());
        Assert.Equal(TenantData.Gone, (await Row()).DataGone);

        var done = await _registry.RecordDataRestoresAsync([(other, 3), (_id, 3)], audit, CancellationToken.None);
        Assert.All(done, r => Assert.Equal(ResultKind.Accepted, r.Kind));
        Assert.Null((await Row()).DataGone);
        Assert.Null((await _registry.GetAsync(other, CancellationToken.None))!.DataGone);
        var read = await Read();
        Assert.True(read.Data.RestoredIn.Contains("INC-1"));
        Assert.NotNull(read.Data.RestoredAt);
    }

    [Fact]
    public async Task ThePurgesEvent_SaysThatTheDataIsGone_UntilARestoreIsRecorded()
    {
        await Onboard();
        await _registry.RecordEventAsync(_id, 1, EventKinds.PurgeVerified, null, null, CancellationToken.None);
        Assert.True((await Read()).DataDropped);
        await _registry.RecordEventAsync(_id, 1, EventKinds.DataRestored, null, null, CancellationToken.None);
        Assert.False((await Read()).DataDropped);
    }

    /// <summary>
    /// Instances in normal mode hold the lease together; the command gets it alone, or not at all. Both in one
    /// test, and nobody else in these tests takes it: the lock belongs to the whole database.
    /// </summary>
    [Fact]
    public async Task TheLeaseOfTheWriters_AndTheCommand_ExcludeEachOther()
    {
        await _factory.ClientAs("reader").GetAsync("/tenants"); // the schema
        await using (var one = new PostgresWriterLease(_db))
        await using (var two = new PostgresWriterLease(_db))
        {
            Assert.True(await one.HeldAsync(CancellationToken.None));
            Assert.True(await two.HeldAsync(CancellationToken.None));
            Assert.True(await one.HeldAsync(CancellationToken.None));
            Assert.Null(await _store.WithoutWritersAsync(CancellationToken.None));
        }
        await using var late = new PostgresWriterLease(_db);
        await using (var command = await _store.WithoutWritersAsync(CancellationToken.None))
        {
            Assert.NotNull(command);
            Assert.False(await late.HeldAsync(CancellationToken.None));
        }
        Assert.True(await late.HeldAsync(CancellationToken.None));
    }

    public static TheoryData<string> ChangesUnderTheObserver =>
        ["withdrawal asked for", "withdrawal asked for and approved", "withdrawal asked for and refused", "purge date", "suspension", "held", "the same values"];

    /// <summary>The row changes between the observer's read and its write: no purge starts, whatever changed and at whatever hour.</summary>
    [Theory]
    [MemberData(nameof(ChangesUnderTheObserver))]
    public async Task ARowThatChangedSinceItWasRead_StartsNoPurge(string change)
    {
        await Onboard();
        await Hold(DateTimeOffset.UtcNow.AddDays(-1));
        await Answer("confirmation", "alice");
        Assert.True(await _registry.SuspensionAppliedAsync(await Row(), [], CancellationToken.None));
        var read = await Row();
        switch (change)
        {
            case "purge date": await Sql("UPDATE tenants SET purge_after = now() + interval '9 days' WHERE id = @id"); break;
            case "suspension": await Sql("UPDATE tenants SET suspension_applied_at = NULL WHERE id = @id"); break;
            case "held":
                await Sql("UPDATE tenants SET purge_after = NULL, purge_held_generation = 1, purge_held_since = now(), purge_held_reason = 'INC-2' WHERE id = @id");
                break;
            case "the same values": await Sql("UPDATE tenants SET updated_at = updated_at WHERE id = @id"); break;
            default:
                Assert.Equal(HttpStatusCode.Accepted, (await Answer("withdrawal", "carol")).StatusCode);
                if (change != "withdrawal asked for")
                {
                    Assert.Equal(HttpStatusCode.Accepted, (await Answer(change.EndsWith("approved", StringComparison.Ordinal) ? "withdrawal/approval" : "withdrawal/refusal", "bob")).StatusCode);
                }
                break;
        }

        Assert.False(await _registry.TransitionAsync(read, TenantStates.Deleting, null, EventKinds.PurgeStarted, OutboxKinds.Purge, null, null, CancellationToken.None));
        Assert.False(await _registry.HoldAsync(read, "a window", CancellationToken.None));
        Assert.False(await _registry.SuspensionAppliedAsync(read, [], CancellationToken.None));

        Assert.Equal(TenantStates.Suspended, (await Row()).State);
        Assert.DoesNotContain(await _registry.EventsAsync(_id, CancellationToken.None), e => e.Kind == EventKinds.PurgeStarted);
    }

    /// <summary>What no code path should ask for, and the table refuses: leaving the suspension with the mark, or with a withdrawal open.</summary>
    [Fact]
    public async Task TheTable_RefusesToLoseAHeldPurge()
    {
        await Onboard();
        await Hold(Date);
        foreach (var set in new[] { "state = 'provisioning'", "state = 'deleting'", "generation = 2", "purge_after = now()", "purge_held_generation = NULL" })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => Sql($"UPDATE tenants SET {set} WHERE id = @id"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        }

        await Answer("confirmation", "alice");
        await Answer("withdrawal", "carol");
        await Assert.ThrowsAsync<PostgresException>(async () =>
            await _registry.TransitionAsync(await Row(), TenantStates.Deleting, null, EventKinds.PurgeStarted, OutboxKinds.Purge, null, null, CancellationToken.None));
        Assert.Equal(TenantStates.Suspended, (await Row()).State);
    }

    [Fact]
    public async Task TheKnownList_OfTheRealRegistry_IsReadByTheComparison()
    {
        await Onboard();
        await Hold();

        var list = KnownList.Parse(await (await _factory.ClientAs("reader").GetAsync("/known-list")).Content.ReadAsStringAsync());

        var tenant = Assert.Single(list.Tenants, t => t.Id == _id);
        Assert.Equal((Closedness.Purge, null), (tenant.Voice.Says, tenant.PurgeNotBefore));
    }

    /// <summary>A new row and one that is there get both columns of the logins (ADR 0014), and `waits` is not `settled` in the fingerprint.</summary>
    [Fact]
    public async Task TheLogins_AreWrittenAndReadAsSuch()
    {
        var wanted = new Tenant(_id, "T", "prod", "standard", "pool-a", TenantStates.Provisioning, 1, DateTimeOffset.UtcNow) { Logins = ["1.8", "owner"], LoginsLeave = ["1.7"], LoginsRequest = "0a0a0a0a" };
        Assert.True(await _store.WriteAsync(null, new RowChange(wanted, EventKinds.Restored, []), CancellationToken.None));
        var read = await Read();
        Assert.Equal((wanted.Logins, wanted.LoginsLeave, wanted.LoginsRequest), (read.Tenant.Logins, read.Tenant.LoginsLeave, read.Tenant.LoginsRequest));

        Assert.True(await _store.WriteAsync(read, new RowChange(read.Tenant with { Logins = ["1.8"], LoginsLeave = [] }, EventKinds.Restored, []), CancellationToken.None));
        var after = await Read();
        Assert.Equal(("1.8", 0), ($"{after.Tenant.Logins}", after.Tenant.LoginsLeave!.Count));
        Assert.NotEqual(after.Fingerprint, (after with { Tenant = after.Tenant with { LoginsLeave = null } }).Fingerprint);
        Assert.NotEqual(after.Fingerprint, (after with { Tenant = after.Tenant with { LoginsRequest = "0b0b0b0b" } }).Fingerprint);
    }
}
