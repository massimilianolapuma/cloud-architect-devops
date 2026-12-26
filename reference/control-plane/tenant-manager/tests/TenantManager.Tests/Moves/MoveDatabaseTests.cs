using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TenantManager.Api.Domain;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Moves;

/// <summary>
/// K1: the registry of a move on a real PostgreSQL (task services:test:db). What a registry in memory cannot show:
/// that the row comes back as it was written, that the table refuses a row that contradicts itself whoever writes
/// it, and that of two requests at once one wins. Each hub has a schema of its own in the one database.
/// </summary>
[Trait("Category", "Database")]
public sealed class MoveDatabaseTests : IAsyncLifetime
{
    private static readonly Audit Omar = new("omar", "k1");
    private Hub _a = null!;
    private Hub _b = null!;

    public async Task InitializeAsync()
    {
        _a = await Hub.CreateAsync(Records.A);
        _b = await Hub.CreateAsync(Records.B);
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    private static CancellationToken None => CancellationToken.None;

    private sealed class Hub : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _schema;

        private Hub(string name, NpgsqlDataSource admin, string schema, NpgsqlDataSource data)
        {
            (Name, _admin, _schema, Data) = (name, admin, schema, data);
            Registry = new PostgresTenantRegistry(data, TimeProvider.System);
            var options = new MoveOptions
            {
                Hub = name, OnboardsFirst = Records.A, SigningKey = HubInMemory.KeyOf(name), EmergencyKey = HubInMemory.EmergencyKey,
                Peers = [new MovePeer { Name = name == Records.A ? Records.B : Records.A, Fingerprint = HubInMemory.KeyOf(name == Records.A ? Records.B : Records.A) }],
            };
            Moves = new MoveService(Registry, Store, new MoveBook(options, new WordSeal(options.SigningKey)), options, new HubInMemory.FirstDay(), NullLogger<MoveService>.Instance, Cluster);
        }

        public string Name { get; }

        public NpgsqlDataSource Data { get; }

        public PostgresTenantRegistry Registry { get; }

        public InMemoryRecordStore Store { get; } = new();

        public StandInCluster Cluster { get; } = new();

        public MoveService Moves { get; }

        public static async Task<Hub> CreateAsync(string name)
        {
            var connection = Environment.GetEnvironmentVariable("TENANT_MANAGER_TEST_DB")
                ?? throw new InvalidOperationException("TENANT_MANAGER_TEST_DB is not set: run these tests with task services:test:db");
            var schema = $"move_{Guid.NewGuid():N}";
            var admin = NpgsqlDataSource.Create(connection);
            await using (var create = admin.CreateCommand($"CREATE SCHEMA {schema}"))
            {
                await create.ExecuteNonQueryAsync();
            }
            var data = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString);
            await RegistrySchema.ApplyAsync(data, new RegistryMigrationOptions(), None);
            await RegistrySchema.ApplyAsync(data, new RegistryMigrationOptions(), None); // a second start
            return new Hub(name, admin, schema, data);
        }

        public async Task<Tenant> RowAsync(string id = "acme") => (await Registry.GetAsync(id, None))!;

        public async Task ReadyAsync(string id = "acme")
        {
            if (await Registry.GetAsync(id, None) is null)
            {
                Ok(await Registry.OnboardAsync(new NewTenant(id, "Test", "prod", "standard", "pool-a", "customer", "standard"), Omar, None));
            }
            Assert.True(await Registry.TransitionAsync(await RowAsync(id), TenantStates.Ready, null, EventKinds.Ready, null, null, null, None));
        }

        public async Task<int> SqlAsync(string sql)
        {
            await using var command = Data.CreateCommand(sql);
            return await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Data.DisposeAsync();
            await using (var drop = _admin.CreateCommand($"DROP SCHEMA {_schema} CASCADE"))
            {
                await drop.ExecuteNonQueryAsync();
            }
            await _admin.DisposeAsync();
        }
    }

    private static Tenant Ok(RegistryResult result)
    {
        Assert.True(result.Kind == ResultKind.Accepted, result.Reason);
        return result.Tenant!;
    }

    private static ArrivalPlan Plan(int generation = 1) => new("acme", "Test", "prod", "standard", "customer", "standard", "pool-b", Records.A, generation, Records.Build, "public.orders.card");

    private static async Task CarryAsync(Hub from, Hub to, int generation, string last) => Ok(await to.Moves.ReceiveAsync((await from.Moves.FileAsync("acme", generation, last, None))!, Omar, None));

    /// <summary>Until the target could accept: the departure is in its store, and its Job has made the lists.</summary>
    private async Task UntilTheAcceptanceAsync()
    {
        await _a.ReadyAsync();
        Ok(await _b.Moves.ArriveAsync(Plan(), Omar, None));
        _b.Cluster.MadeThePair(await _b.RowAsync());
        Ok(await _b.Moves.SayArrivalAsync("acme", null, Omar, None));
        await CarryAsync(_b, _a, 2, "arrival");
        Ok(await _a.Moves.StartRehearsalAsync("acme", 2, "public.orders.card", Omar, None));
        Ok(await _a.Moves.StopAsync("acme", 2, "public.orders.card", Omar, None));
        _a.Cluster.RanAtTheSource(await _a.RowAsync(), "data");
        Ok(await _a.Moves.SayCopiedAsync("acme", Records.B, 2, MadeIn.Stop(1), None));
        await CarryAsync(_a, _b, 2, "copied-1");
        _b.Cluster.Loaded(await _b.RowAsync(), "data");
        Ok(await _a.Moves.DepartAsync("acme", Records.B, 2, Omar, None));
        await CarryAsync(_a, _b, 2, "departure");
    }

    [Fact]
    public async Task TheWholeWay_EveryRowComesBackAsItWasWritten()
    {
        await UntilTheAcceptanceAsync();
        var departed = await _a.RowAsync();
        Assert.Equal((TenantStates.Departed, 1, 2, Records.B, true, true), (departed.State, departed.HubMove!.Stop, departed.HubMove.HubGeneration!.Value, departed.HubMove.Hub, departed.HubMove.Stored, departed.HubMove.HasDeparted));
        Assert.Equal(RecordKinds.Departure, MoveRecord.Parse(departed.HubMove.Paper!).Kind);
        var arriving = await _b.RowAsync();
        Assert.Equal((1, 1, Records.Build), (arriving.HubMove!.CopiedStop!.Value, arriving.HubMove.Left!.Value, arriving.HubMove.Build));

        Ok(await _b.Moves.AcceptAsync("acme", Omar, None));
        await CarryAsync(_b, _a, 2, "taken");

        Assert.Equal((TenantStates.Provisioning, 2), ((await _b.RowAsync()).State, (await _b.RowAsync()).Generation));
        // The move is over; what the file of this generation goes on saying stays, and the acceptance waits for its Job.
        Assert.Equal(new HubMove { Build = Records.Build, Copied = arriving.HubMove.Copied, CopiedStop = 1, Left = 1, Accepting = true }, (await _b.RowAsync()).HubMove);
        Assert.True((await _a.RowAsync()).HubMove!.Taken);
    }

    /// <summary>An order that is only written down is written down: a refusal in the answer, and a row in the table.</summary>
    [Fact]
    public async Task AnOrderThatIsNotInForce_IsInTheTable()
    {
        await UntilTheAcceptanceAsync();

        Assert.Equal(ResultKind.NotInForce, (await _a.Registry.SuspendAsync("acme", Omar, None)).Kind);

        Assert.Equal(ClosedMarks.Suspended, (await _a.RowAsync()).HubMove!.Mark);
        Assert.Contains(await _a.Registry.EventsAsync("acme", None), e => e.Kind == EventKinds.SuspensionNotInForce);
    }

    [Fact]
    public async Task AcceptanceAndRefusal_AtOnce_LeaveOneWinner()
    {
        await UntilTheAcceptanceAsync();
        using var start = new Barrier(2);
        async Task<RegistryResult> At(Func<Task<RegistryResult>> call)
        {
            start.SignalAndWait();
            return await call();
        }

        var results = await Task.WhenAll(Task.Run(() => At(() => _b.Moves.AcceptAsync("acme", Omar, None))), Task.Run(() => At(() => _b.Moves.RefuseAsync("acme", Omar, None))));

        Assert.Single(results, r => r.Kind == ResultKind.Accepted);
        Assert.Single(_b.Store.Files.Keys, k => k is "acme/2/taken" or "acme/2/refused");
        Assert.Contains((await _b.RowAsync()).State, new[] { TenantStates.Provisioning, TenantStates.Refused });
    }

    [Fact]
    public async Task TwoArrivals_ForANewId_MakeOneRow()
    {
        using var start = new Barrier(2);
        var results = await Task.WhenAll(Enumerable.Range(1, 2).Select(n => Task.Run(async () =>
        {
            start.SignalAndWait();
            return await _b.Moves.ArriveAsync(Plan(n), Omar, None);
        })));

        Assert.Single(results, r => r.Kind == ResultKind.Accepted);
        Assert.Single(await _b.Registry.EventsAsync("acme", None), e => e.Kind == EventKinds.ArrivalPrepared);
    }

    /// <summary>The table's own checks, for a writer that does not ask the rules.</summary>
    [Fact]
    public async Task TheTable_RefusesARowThatContradictsItself()
    {
        await UntilTheAcceptanceAsync();
        foreach (var sql in new[]
        {
            "UPDATE tenants SET hub_move = NULL", "UPDATE tenants SET state = 'ready'", "UPDATE tenants SET state = 'refused'", "UPDATE tenants SET state = 'arriving'",
            "UPDATE tenants SET hub_move = hub_move - 'Paper'", "UPDATE tenants SET hub_move = jsonb_set(hub_move, '{HasDeparted}', 'false')", "UPDATE tenants SET hub_move = jsonb_set(hub_move, '{HubGeneration}', '0')",
        })
        {
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => _a.SqlAsync(sql))).SqlState);
        }
        foreach (var sql in new[]
        {
            "UPDATE tenants SET hub_move = jsonb_set(hub_move, '{Accepted}', 'true')", "UPDATE tenants SET hub_move = hub_move - 'Accepted'", "UPDATE tenants SET hub_move = jsonb_set(hub_move, '{Build}', 'null')",
            "UPDATE tenants SET state = 'provisioning'", "UPDATE tenants SET state = 'refused'", "UPDATE tenants SET state = 'elsewhere'",
        })
        {
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => _b.SqlAsync(sql))).SqlState);
        }
        Assert.Equal(1, await _a.SqlAsync("UPDATE tenants SET updated_at = now()")); // these rows are good as they are
        Assert.Equal(1, await _b.SqlAsync("UPDATE tenants SET updated_at = now()"));
    }

    [Fact]
    public async Task ADepartedId_IsNotOnboarded_AlsoOnceItsCopyIsDeleted()
    {
        await UntilTheAcceptanceAsync();
        Ok(await _b.Moves.AcceptAsync("acme", Omar, None));
        await CarryAsync(_b, _a, 2, "taken");
        Assert.True(await _a.Registry.TransitionAsync(await _a.RowAsync(), TenantStates.Deleting, null, EventKinds.PurgeStarted, OutboxKinds.Purge, null, null, None));
        Assert.True(await _a.Registry.TransitionAsync(await _a.RowAsync(), TenantStates.Deleted, null, EventKinds.Deleted, null, null, null, None));

        var refused = await _a.Registry.OnboardAsync(new NewTenant("acme", "Test", "prod", "standard", "pool-a", "customer", "standard"), Omar, None);

        Assert.Equal(ResultKind.Conflict, refused.Kind);
        Assert.Contains("has departed", refused.Reason);
        Assert.Equal(3, Ok(await _a.Moves.ArriveAsync(Plan(2) with { From = Records.B }, Omar, None)).Generation);
    }

    /// <summary>Every id that was onboarded is on the list, however the two overlap.</summary>
    [Fact]
    public async Task OnboardingsBesideTheListOfIds_AreOnIt_OrRefused()
    {
        var ids = Enumerable.Range(10, 40).Select(n => $"tenant-{n}").ToList();
        var onboardings = ids.Select(id => Task.Run(async () => (Id: id, Result: await _a.Registry.OnboardAsync(new NewTenant(id, "Test", "prod", "standard", "pool-a", "customer", "standard"), Omar, None)))).ToList();
        await Task.WhenAny(onboardings);

        var list = (await _a.Moves.CloseOnboardingAsync(Records.B, Omar, None)).List;

        var accepted = (await Task.WhenAll(onboardings)).Where(o => o.Result.Kind == ResultKind.Accepted).Select(o => o.Id).Order(StringComparer.Ordinal);
        Assert.Equal(accepted, list.Ids);
        Assert.Equal(list.Render(), (await _a.Moves.CloseOnboardingAsync(Records.B, Omar, None)).List.Render());
        await _a.SqlAsync("DELETE FROM onboarding_closing");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _a.Registry.OnboardAsync(new NewTenant("umbrella", "Test", "prod", "standard", "pool-a", "customer", "standard"), Omar, None));
    }

    /// <summary>The head of the record store in the registry: only from the one that was read, so a slower instance does not take it back.</summary>
    [Fact]
    public async Task TheHeadOfTheRecordStore_GoesForward()
    {
        await _a.ReadyAsync();
        var heads = new PostgresRecordStoreHeads(_a.Data);
        Assert.Null(await heads.LastAsync(None));
        await heads.SawAsync(null, "one", None);
        await heads.SawAsync("one", "two", None);
        await heads.SawAsync("one", "slow", None);
        Assert.Equal("two", await heads.LastAsync(None));
        await heads.AcceptAsync(null, None);
        Assert.Null(await heads.LastAsync(None));
    }

    /// <summary>The signed files in the registry: the first one stays. And what a deleted life leaves behind for the next one of the same id.</summary>
    [Fact]
    public async Task Papers_AreKept_AndAnIdThatLivedHere_StaysThisHubs()
    {
        await _a.ReadyAsync();
        var papers = new PostgresMovePapers(_a.Data);
        await papers.KeepAsync("acme/2/taken", "one", None);
        await papers.KeepAsync("acme/2/taken", "two", None);
        Assert.Equal([new KeyValuePair<string, string>("acme/2/taken", "one")], await papers.AllAsync(None));

        Assert.Equal(1, await _a.SqlAsync($"UPDATE tenants SET state = 'deleted', hub_move = '{System.Text.Json.JsonSerializer.Serialize(new HubMove { Copied = Records.Hash, CopiedStop = 1, Left = 1 })}'"));
        var again = Ok(await _a.Registry.OnboardAsync(new NewTenant("acme", "Test", "prod", "standard", "pool-a", "customer", "standard"), Omar, None));
        Assert.Equal((2, new HubMove { LivedHere = true }), (again.Generation, again.HubMove));
        Assert.Null(Ok(await _a.Registry.OnboardAsync(new NewTenant("globex", "Test", "prod", "standard", "pool-a", "customer", "standard"), Omar, None)).HubMove);
    }

    /// <summary>An order to close an id without a row: the event stands alone, twice too, and makes no tenant and no work for the writer.</summary>
    [Fact]
    public async Task AnOrderForAnIdWithoutARow_IsWrittenDown()
    {
        await _a.Registry.CloseIdAsync("acme", Omar, None);
        await _a.Registry.CloseIdAsync("acme", new Audit("carla", "k2"), None);

        Assert.Null(await _a.Registry.GetAsync("acme", None));
        await using var read = _a.Data.CreateCommand("SELECT string_agg(concat_ws(' ', tenant_id, generation, kind, subject, request_id, outcome), ', ' ORDER BY request_id) || '; ' || (SELECT count(*) FROM outbox) FROM tenant_events");
        Assert.Equal("acme 0 id-closed omar k1 accepted, acme 0 id-closed carla k2 accepted; 0", await read.ExecuteScalarAsync());
    }

    /// <summary>What the comparison reads of them: each id once, and no id that has only other events.</summary>
    [Fact]
    public async Task TheClosedIds_AreReadOnce_AndNoOthers()
    {
        var store = new PostgresRecoveryStore(_a.Data, TimeProvider.System);
        await _a.ReadyAsync("globex");
        Assert.Empty(await store.ClosedIdsAsync(None));

        await _a.Registry.CloseIdAsync("acme", Omar, None);
        await _a.Registry.CloseIdAsync("acme", Omar, None);
        await _a.Registry.CloseIdAsync("initech", Omar, None);
        Assert.Equal(["acme", "initech"], (await store.ClosedIdsAsync(None)).Order(StringComparer.Ordinal));
    }
}
