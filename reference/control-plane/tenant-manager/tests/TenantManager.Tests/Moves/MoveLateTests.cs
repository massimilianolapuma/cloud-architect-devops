using Microsoft.Extensions.Logging;
using TenantManager.Api.Domain;
using TenantManager.Api.Endpoints;
using TenantManager.Api.Moves;
using TenantManager.Api.Observer;
using TenantManager.Tests.Observer;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Moves;

/// <summary>
/// A move that somebody forgot keeps files, a key pair and maybe a stopped tenant at a hub. It is reported once, by both
/// hubs, and nothing else happens. The time counts from the signature of <c>arrival</c>: the first record of a move, the
/// same file in both stores, never written anew. No row and no event is asked, so neither a restart nor an older registry sets it back.
/// </summary>
public sealed class MoveLateTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
    private readonly InMemoryRecordStore _store = new();
    private readonly ProductStatus _seen = new();
    private readonly Lines _log = new();
    private InMemoryTenantRegistry _registry = new();
    private string _hub = Records.B;
    private DateTimeOffset _now = Start;

    private sealed class Clock(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    private sealed class Lines : ILogger<TenantObserver>
    {
        public List<string> All { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Add($"{logLevel}: {formatter(state, exception)} {exception}");
    }

    /// <summary>A service that has just started: it remembers nothing.</summary>
    private TenantObserver NewService(bool guarded = false)
    {
        var hub = new HubInMemory(_hub, _registry, _store);
        hub.Cluster.OldCopyIsGone = false;
        var guard = guarded ? new MoveGuard(_registry, null, _store, new MoveBook(HubInMemory.OptionsOf(_hub), new WordSeal(HubInMemory.KeyOf(_hub)))) : null;
        return new TenantObserver(_registry, _registry, new FakeCluster(), new FakeFiles(), new RecordingWriter(), new RecordingSyncer(), _seen, new ObserverOptions(), new Clock(() => _now), _log, null, hub.Moves, guard);
    }

    private void Signed(MoveRecord record, DateTimeOffset at) => _store.Files[record.Name] = WordSeal.Sign(record.Render(), HubInMemory.KeyOf(record.Signer), at);

    private static HubMove Move(int generation = 2) => new()
    {
        Stop = 1, Hub = Records.A, HubGeneration = 1, Build = Records.Build, Paper = Records.Arrival(generation).Render(), Stored = true, ArrivalGeneration = generation, ArrivalKey = Records.Key, EncryptedColumns = "",
    };

    private void Seed(string state, HubMove? move, int generation = 2) => _registry.Seed(new Tenant("acme", "Acme", "prod", "standard", "pool-a", state, generation, _now) { HubMove = move });

    private Tenant Row => _registry.GetAsync("acme", default).Result!;

    private List<TenantManager.Api.Registry.TenantEvent> Late => _registry.Events.Where(e => e.Kind == EventKinds.MoveLate).ToList();

    private int Alerts => _log.All.Count(l => l.StartsWith("Error") && l.Contains("ALERT") && l.Contains("acme"));

    private MoveView View => MoveView.From(Row, _seen)!;

    [Fact]
    public async Task AMoveOfMoreThanADay_IsReportedOnce_AndGoesOn()
    {
        Signed(Records.Arrival(), Start);
        Seed(TenantStates.Arriving, Move());
        var before = Row;
        var service = NewService();

        _now = Start.AddHours(24).AddSeconds(-1);
        await service.ObserveOnceAsync(default);
        Assert.Equal((Start, false), (View.UnderWaySince, View.Late));
        Assert.Equal((0, 0), (Late.Count, Alerts));

        _now = Start.AddHours(24);
        await service.ObserveOnceAsync(default);
        await service.ObserveOnceAsync(default);
        await NewService().ObserveOnceAsync(default); // after a restart

        Assert.Equal((1, 1), (Late.Count, Alerts));
        Assert.Equal((2, "acme/2/arrival", Start), (Late[0].Detail!["generation"]!.GetValue<int>(), Late[0].Detail!["countedFrom"]!.GetValue<string>(), DateTimeOffset.Parse(Late[0].Detail!["since"]!.GetValue<string>())));
        Assert.Equal((Start, true), (View.UnderWaySince, View.Late));
        Assert.Equal(before, Row); // nothing is called off, closed or written
        Assert.Empty(_registry.Outbox);
    }

    /// <summary>The registry comes back without events, and with a row that was written a moment ago: the time is where it was.</summary>
    [Fact]
    public async Task ARegistryThatWasBroughtBack_DoesNotSetTheTimeBack()
    {
        Signed(Records.Arrival(), Start);
        _now = Start.AddHours(23);
        _registry = new InMemoryTenantRegistry();
        Seed(TenantStates.Arriving, Move());

        _now = Start.AddHours(25);
        await NewService().ObserveOnceAsync(default);

        Assert.Single(Late);
        Assert.Equal(Start, View.UnderWaySince);
    }

    public static TheoryData<string, bool> WhatIsUnderWay => new()
    {
        { "departing", true }, { "departed, no answer", true }, { "departed and taken", false }, { "rehearsing at the source", true }, { "called off", false },
        { "arriving", true }, { "accepted, its files still here", true }, { "accepted", false }, { "refused, not seen gone", true }, { "refused, its removal goes on", true }, { "refused", false }, { "deleted", false },
    };

    [Theory]
    [MemberData(nameof(WhatIsUnderWay))]
    public async Task EachHub_ReportsAMove_WhileSomethingOfItIsThere(string what, bool reported)
    {
        Signed(Records.Arrival(), Start);
        var source = Move() with { Hub = Records.B, HubGeneration = 2, Paper = Records.Departure().Render(), HasDeparted = true };
        var ended = Move() with { Paper = Records.Refused().Render(), ArrivalGone = true };
        var (hub, state, generation, move) = what switch
        {
            "departing" => (Records.A, TenantStates.Departing, 1, Move() with { Hub = null, HubGeneration = null, Paper = null, Stored = false }),
            "departed, no answer" => (Records.A, TenantStates.Departed, 1, source),
            "departed and taken" => (Records.A, TenantStates.Departed, 1, source with { Taken = true }),
            "rehearsing at the source" => (Records.A, TenantStates.Ready, 1, new HubMove { Rehearsal = 1, Rehearsing = true, ArrivalGeneration = 2, ArrivalKey = Records.Key, EncryptedColumns = "" }),
            "called off" => (Records.A, TenantStates.Ready, 1, new HubMove { Stop = 1 }),
            "arriving" => (Records.B, TenantStates.Arriving, 2, Move()),
            "accepted, its files still here" => (Records.B, TenantStates.Suspended, 2, new HubMove { Build = Records.Build, Copied = Records.Hash, CopiedStop = 1, Left = 1, Accepting = true }),
            "accepted" => (Records.B, TenantStates.Ready, 2, new HubMove { Build = Records.Build, Copied = Records.Hash, CopiedStop = 1, Left = 1 }),
            "refused, not seen gone" => (Records.B, TenantStates.Refused, 2, ended with { ArrivalGone = false, Build = null }),
            "refused, its removal goes on" => (Records.B, TenantStates.Refused, 2, ended with { ArrivalGone = false, OldCopy = true }),
            "refused" => (Records.B, TenantStates.Refused, 2, ended),
            _ => (Records.B, TenantStates.Deleted, 2, new HubMove { Copied = Records.Hash, Left = 1 }),
        };
        _hub = hub;
        _now = Start.AddHours(30);
        Seed(state, move, generation);

        await NewService().ObserveOnceAsync(default);

        Assert.Equal((reported ? 2 : null, reported ? 1 : 0), (TenantRules.MoveUnderWay(Row), Late.Count));
        Assert.Equal((reported ? Start : null, reported), (View.UnderWaySince, View.Late));
        if (reported)
        {
            Assert.Equal(generation, Late[0].Generation);
        }
    }

    /// <summary>The tenant goes back later, under another generation: that is another move, with a clock and a report of its own.</summary>
    [Fact]
    public async Task AnotherMoveOfTheSameTenant_IsReportedForItself()
    {
        _hub = Records.A;
        Signed(Records.Arrival(2), Start);
        Signed(Records.Arrival(3), Start.AddDays(5));
        _now = Start.AddDays(2);
        Seed(TenantStates.Departing, Move() with { ArrivalGeneration = 2, Paper = null }, 1);
        var service = NewService();
        await service.ObserveOnceAsync(default);

        _now = Start.AddDays(5).AddHours(1);
        Seed(TenantStates.Departing, Move() with { ArrivalGeneration = 3, Paper = null }, 1);
        await service.ObserveOnceAsync(default);
        Assert.Single(Late);
        Assert.False(View.Late);

        _now = Start.AddDays(7);
        await service.ObserveOnceAsync(default);
        Assert.Equal([2, 3], Late.Select(e => e.Detail!["generation"]!.GetValue<int>()));
    }

    /// <summary>Until the key pair is made nothing is signed. Such a preparation has only the registry's own event, and the report says so.</summary>
    [Fact]
    public async Task APreparationThatNobodyFinished_CountsFromItsEvent()
    {
        Seed(TenantStates.Arriving, Move() with { Paper = null, Stored = false });
        _registry.AddEvent("acme", 2, EventKinds.ArrivalPrepared, "omar");
        var prepared = _registry.Events[^1].At;
        _now = prepared.AddHours(25);

        await NewService().ObserveOnceAsync(default);

        Assert.Equal((prepared, true), (View.UnderWaySince, View.Late));
        Assert.Contains("registry", Assert.Single(Late).Detail!["countedFrom"]!.GetValue<string>());
    }

    /// <summary>For a tenant in doubt the round changes nothing, and that is an alert already.</summary>
    [Fact]
    public async Task ATenantInDoubt_GetsNoSecondReport()
    {
        Signed(Records.Arrival(), Start);
        Signed(Records.Copied(), Start);
        Signed(Records.Departure(), Start);
        _hub = Records.A;
        _now = Start.AddDays(3);
        Seed(TenantStates.Departing, Move() with { Paper = null, Hub = null, HubGeneration = null, Stored = false }, 1);

        await NewService(guarded: true).ObserveOnceAsync(default);

        Assert.Empty(Late);
        Assert.Equal(1, Alerts);
    }
}
