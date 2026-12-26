using Microsoft.Extensions.Logging;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Observer;

/// <summary>
/// A tenant whose product has an Application of its own (ADR 0012): applied means both, the product starts after the
/// platform's part, and a purge waits for the last Pod. And the first phase of a tier change, which is the same with
/// one Application.
/// </summary>
public sealed class TwoPartsTests
{
    private const string Empty = "sha256:empty";
    private const string Build = "sha256:build";
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddMinutes(-5);
    private static readonly Audit Olga = new("olga", "r");

    private readonly InMemoryTenantRegistry _registry = new() { ProductApart = true };
    private readonly FakeCluster _cluster = new();
    private readonly RecordingWriter _writer = new();
    private readonly FakeFiles _files = new();
    private readonly RecordingSyncer _syncer = new();
    private readonly ProductStatus _products = new();
    private readonly Lines _log = new();
    private readonly ObserverOptions _options = new() { Enabled = true, PlaceholderChart = Empty, ProductsProject = "products" };
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private TenantObserver? _observer;

    public TwoPartsTests()
    {
        _files.Of = () => GitCliWriter.Render(OutboxProcessor.SpecOf(Row()));
        _cluster.App = Platform();
        _cluster.ProductApp = Product();
    }

    private sealed class Clock(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    private sealed class Lines : ILogger<TenantObserver>
    {
        public List<string> All { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Add($"{logLevel}: {formatter(state, exception)} {exception?.Message}");
    }

    /// <summary>One service: what it remembers between its rounds counts too.</summary>
    private Task Round() => (_observer ??= new TenantObserver(_registry, _registry, _cluster, _files, _writer, _syncer, _products, _options, new Clock(() => _now), _log)).ObserveOnceAsync(CancellationToken.None);

    private void OneApplication()
    {
        (_registry.ProductApart, _options.ProductsProject) = (false, "");
        _cluster.App = _cluster.App! with { Product = _cluster.ProductApp!.Product, WantedChart = _cluster.ProductApp.WantedChart, ReconciledAt = _cluster.ProductApp.ReconciledAt };
        _cluster.ProductApp = null;
    }

    private static ApplicationState App(string name, string project) =>
        new(T0.AddSeconds(30), false, "Synced", ["p1", "t1"], "Healthy", "Succeeded", T0.AddSeconds(90), ["p1", "t1"], "msg")
        {
            Name = name, Project = project, ResourceVersion = "42", TenantsRevision = "t1", DestinationNamespace = "tenant-acme",
        };

    private static ApplicationState Platform() => App("tenant-acme", "tenants");

    private static ApplicationState Product() => App("tenant-acme--product", "products") with
    {
        OperationPhase = null, OperationFinishedAt = null, OperationRevisions = [], OperationMessage = null, // an empty one never has a sync
        Product = new ProductDeployment(Empty, T0), WantedChart = Empty, ReconciledAt = DateTimeOffset.UtcNow.AddHours(1),
    };

    private Tenant Seed(string state, string? phase = null, bool waits = false, string tier = Tiers.Standard, DateTimeOffset? updatedAt = null)
    {
        _registry.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, tier, "pool-a", state, 1, updatedAt ?? T0, phase) { ProductWaits = waits, Ring = tier == Tiers.Premium ? Rings.Premium : Rings.Early });
        var row = Row();
        var spec = state == TenantStates.Deleted ? null : OutboxProcessor.SpecOf(row);
        _cluster.Jobs.Clear();
        AddJob(spec?.Lifecycle ?? Lifecycle.Active, tier, spec?.Move);
        return row;
    }

    private void AddJob(Lifecycle lifecycle, string tier, string? move, bool failed = false) => _cluster.Jobs.Add(new JobState("provision-acme", "uid-1", new Dictionary<string, string>
    {
        ["tenant.cad/generation"] = "1", ["tenant.cad/lifecycle"] = LifecycleNames.Of(lifecycle), ["tenant.cad/tier"] = tier, ["tenant.cad/move"] = move ?? "none",
    }, !failed, failed, T0.AddSeconds(80)));

    private Tenant Row() => _registry.GetAsync("acme", CancellationToken.None).Result!;

    private int Count(string kind) => _registry.Events.Count(e => e.Kind == kind);

    private string Reason(string kind) => _registry.Events.Last(e => e.Kind == kind).Detail!["reason"]!.GetValue<string>();

    // ---------------------------------------------------------------- applied means both, for whoever asks

    private static readonly string[] Readers = ["ready", "copy", "retire", "last commit of a tier change", "suspension", "copy left behind", "purge"];

    private static readonly string[] NotApplied = ["missing", "of another project", "being deleted", "out of sync", "degraded", "asked for a sync", "syncing", "failed", "in error", "at another file", "at no file"];

    public static IEnumerable<object[]> EveryReader_WithOnePartNotApplied =>
        from reader in Readers from part in new[] { "platform", "product" } from how in NotApplied select new object[] { reader, part, how };

    private static ApplicationState? Break(ApplicationState app, string how) => how switch
    {
        "missing" => null,
        "of another project" => app with { Project = "default" },
        "being deleted" => app with { Deleting = true },
        "out of sync" => app with { SyncStatus = "OutOfSync" },
        "degraded" => app with { Health = "Degraded" },
        "asked for a sync" => app with { OperationRequested = true },
        "syncing" => app with { OperationPhase = "Running" },
        "failed" => app with { OperationPhase = "Failed", OperationFinishedAt = T0.AddDays(-1) },
        "in error" => app with { Error = "ComparisonError: signed with unallowed key" },
        "at another file" => app with { TenantsRevision = "x" },
        "at no file" => app with { TenantsRevision = null },
        _ => throw new ArgumentOutOfRangeException(how),
    };

    private void Prepare(string reader)
    {
        switch (reader)
        {
            case "ready":
                Seed(TenantStates.Provisioning);
                break;
            case "copy":
                Seed(TenantStates.Migrating, MovePhases.Copy, tier: Tiers.Premium);
                break;
            case "retire":
                Seed(TenantStates.Migrating, MovePhases.Retire, tier: Tiers.Premium);
                break;
            case "last commit of a tier change":
                Seed(TenantStates.Migrating, tier: Tiers.Premium);
                break;
            case "suspension":
                Seed(TenantStates.Suspended);
                break;
            case "copy left behind":
                Seed(TenantStates.Suspended);
                _registry.Seed(Row() with { State = TenantStates.Departed, HubMove = new HubMove { Stop = 1, Hub = "site-b", HubGeneration = 2, Paper = "x", Stored = true, HasDeparted = true, Taken = true, PurgeAfter = T0 } });
                break;
            default:
                Seed(TenantStates.Deleting);
                _registry.AddEvent("acme", 1, EventKinds.PurgeStarted, "tenant-manager");
                break;
        }
    }

    private bool HasGoneOn(string reader) => reader switch
    {
        "ready" or "last commit of a tier change" => Row().State == TenantStates.Ready,
        "copy" => Row().MovePhase == MovePhases.Retire,
        "retire" => Row() is { State: TenantStates.Migrating, MovePhase: null },
        "suspension" => Row().SuspensionAppliedAt is not null,
        "copy left behind" => Row().State == TenantStates.Deleting,
        _ => Count(EventKinds.PurgeVerified) == 1 && _writer.Removed.Count == 1,
    };

    [Theory]
    [MemberData(nameof(EveryReader_WithOnePartNotApplied))]
    public async Task NobodyGoesOn_WhileOneOfTheTwoPartsIsNotApplied(string reader, string part, string how)
    {
        Prepare(reader);
        if (part == "platform")
        {
            _cluster.App = Break(Platform(), how);
        }
        else
        {
            _cluster.ProductApp = Break(Product(), how);
        }

        await Round();
        Assert.False(HasGoneOn(reader));
        Assert.NotEqual(TenantStates.Failed, Row().State);

        (_cluster.App, _cluster.ProductApp) = (Platform(), Product());
        await Round();
        Assert.True(HasGoneOn(reader));
    }

    /// <summary>With one Application the same words hold for it alone: an error is never applied, and the file is compared in every state.</summary>
    [Theory]
    [MemberData(nameof(EveryReaderOfOneApplication))]
    public async Task WithOneApplication_TheSameHoldsForThatOne(string reader, string how)
    {
        Prepare(reader);
        OneApplication();
        var good = _cluster.App!;
        _cluster.App = Break(good, how);

        await Round();
        Assert.False(HasGoneOn(reader));

        _cluster.App = good;
        await Round();
        Assert.True(HasGoneOn(reader));
    }

    public static IEnumerable<object[]> EveryReaderOfOneApplication => from reader in Readers from how in NotApplied select new object[] { reader, how };

    // ---------------------------------------------------------------- an opening in two commits

    [Theory]
    [InlineData("missing")]
    [InlineData("out of sync")]
    [InlineData("in error")]
    [InlineData("sync failed just now")]
    public async Task AnOpening_LetsTheProductStart_OnceThePlatformIsApplied_WhateverTheProductLooksLike(string product)
    {
        Seed(TenantStates.Provisioning, waits: true);
        ApplicationState? Failing() => Product() with { SyncStatus = "OutOfSync", OperationPhase = "Failed", OperationFinishedAt = DateTimeOffset.UtcNow.AddSeconds(5), OperationRevisions = ["p1", "t1"] };
        _cluster.ProductApp = product == "sync failed just now" ? Failing() : Break(Product(), product);

        await Round();

        Assert.Equal((TenantStates.Provisioning, false), (Row().State, Row().ProductWaits));
        Assert.Equal(OutboxKinds.OpenProduct, Assert.Single(_registry.Outbox).Kind);
        Assert.Equal(1, Count(EventKinds.ProductOpened));
        Assert.Equal(0, Count(EventKinds.Ready));

        // From here on the product is asked for, and its failure is the tenant's.
        if (product == "sync failed just now")
        {
            _cluster.ProductApp = Failing()! with { OperationFinishedAt = DateTimeOffset.UtcNow.AddMinutes(1) };
            await Round();
            Assert.Equal(TenantStates.Failed, Row().State);
            Assert.Contains("tenant-acme--product", Reason(EventKinds.Failed));
        }
        _cluster.ProductApp = Product();
        await Round();
        Assert.Equal(TenantStates.Ready, Row().State);
        Assert.Single(_registry.Outbox);
    }

    [Theory]
    [MemberData(nameof(WaysToBeNotApplied))]
    public async Task WhileThePlatformIsNotApplied_TheProductWaits(string how)
    {
        Seed(TenantStates.Provisioning, waits: true);
        _cluster.App = Break(Platform(), how);

        await Round();

        Assert.True(Row().ProductWaits);
        Assert.Empty(_registry.Outbox);
    }

    public static IEnumerable<object[]> WaysToBeNotApplied => NotApplied.Select(h => new object[] { h });

    /// <summary>A tenant that waits always has a way out: the repaired platform lets the product go, and an order closes it.</summary>
    [Fact]
    public async Task AFailedOpening_GoesOnOnceThePlatformIsRepaired()
    {
        Seed(TenantStates.Provisioning, waits: true, updatedAt: _now.AddMinutes(-31));
        _cluster.App = Break(Platform(), "degraded");
        await Round();
        Assert.Equal((TenantStates.Failed, true), (Row().State, Row().ProductWaits));

        _cluster.App = Platform();
        await Round();
        Assert.Equal((TenantStates.Provisioning, false), (Row().State, Row().ProductWaits));
        await Round();
        Assert.Equal(TenantStates.Ready, Row().State);
    }

    /// <summary>A suspension that comes between the look and the write wins, and the product is not let go by the older look.</summary>
    [Fact]
    public async Task ASuspensionUnderTheStep_KeepsTheProductShut()
    {
        Seed(TenantStates.Provisioning, waits: true);
        _registry.BeforeNextTransition = () => _registry.SuspendAsync("acme", Olga, CancellationToken.None);

        await Round();

        Assert.Equal((TenantStates.Suspended, 0), (Row().State, Count(EventKinds.ProductOpened)));
    }

    /// <summary>
    /// The scripts of a move wait for one event of each opening and read the generation in its detail. A second round
    /// that read the same row, or a call that is repeated, writes nothing.
    /// </summary>
    [Fact]
    public async Task AnOpening_GivesOneEvent_WithItsGeneration_HoweverManyLookAtOnce()
    {
        var read = Seed(TenantStates.Provisioning, waits: true);
        _registry.BeforeNextTransition = Round; // a whole other round, between this one's look and its write

        await Round();
        Assert.False(await _registry.OpenProductAsync(read, [], CancellationToken.None));
        await Round();

        var opened = Assert.Single(_registry.Events, e => e.Kind == EventKinds.ProductOpened);
        Assert.Equal((1, 1), (opened.Generation, opened.Detail!["generation"]!.GetValue<int>()));
        Assert.Single(_registry.Outbox);
        Assert.Equal(TenantStates.Ready, Row().State);

        // The next opening has its own.
        await _registry.SuspendAsync("acme", Olga, CancellationToken.None);
        await _registry.ResumeAsync("acme", Olga, CancellationToken.None);
        await Round();
        Assert.Equal(2, Count(EventKinds.ProductOpened));
    }

    [Fact]
    public async Task WithOneApplication_AnOpeningIsOneCommit_AsBefore()
    {
        Seed(TenantStates.Suspended);
        OneApplication();
        _registry.AddEvent("acme", 1, EventKinds.Suspended, "olga");
        await _registry.ResumeAsync("acme", Olga, CancellationToken.None);
        AddJob(Lifecycle.Active, Tiers.Standard, null);

        await Round();

        Assert.Equal(TenantStates.Ready, Row().State);
        Assert.Equal(OutboxKinds.Resume, Assert.Single(_registry.Outbox).Kind);
        Assert.Equal(0, Count(EventKinds.ProductOpened));
    }

    // ---------------------------------------------------------------- the first phase of a tier change

    /// <summary>The door is shut, and the commit is in Git.</summary>
    private async Task Closing(bool apart, DateTimeOffset? updatedAt = null)
    {
        Seed(TenantStates.Ready);
        Assert.Equal(ResultKind.Accepted, (await _registry.ChangeTierAsync("acme", Tiers.Premium, "pool-a", Olga, CancellationToken.None)).Kind);
        if (updatedAt is { } at)
        {
            _registry.Seed(Row() with { UpdatedAt = at });
        }
        _registry.AddEvent("acme", 1, EventKinds.Committed, "tenant-manager", "c1");
        if (!apart)
        {
            OneApplication();
        }
    }

    /// <summary>What holds the product, in either layout.</summary>
    private ApplicationState Holder
    {
        get => _cluster.ProductApp ?? _cluster.App!;
        set
        {
            if (_cluster.ProductApp is null)
            {
                _cluster.App = value;
            }
            else
            {
                _cluster.ProductApp = value;
            }
        }
    }

    private void IsStillClosing()
    {
        Assert.Equal((TenantStates.Migrating, MovePhases.Close, Tiers.Standard, Rings.Early), (Row().State, Row().MovePhase, Row().Tier, Row().Ring));
        Assert.Equal(0, Count(EventKinds.TierChangeCalledOff));
    }

    private void IsCalledOff(string why)
    {
        Assert.Equal((TenantStates.Provisioning, null, Tiers.Standard, Rings.Early), (Row().State, Row().MovePhase, Row().Tier, Row().Ring));
        Assert.Contains(why, Reason(EventKinds.TierChangeCalledOff));
        Assert.Equal(OutboxKinds.OpenProduct, _registry.Outbox[^1].Kind);
        Assert.DoesNotContain("productWaits", GitCliWriter.Render(OutboxProcessor.SpecOf(Row())));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnceNoProductIsBehindTheDoor_TheCopyBegins_AndOnlyNowTierAndRingChange(bool apart)
    {
        await Closing(apart);

        await Round();

        Assert.Equal((TenantStates.Migrating, MovePhases.Copy, Tiers.Premium, Rings.Premium), (Row().State, Row().MovePhase, Row().Tier, Row().Ring));
        Assert.Equal([OutboxKinds.ChangeTier, OutboxKinds.ChangeTier], _registry.Outbox.Select(o => o.Kind).ToArray());
    }

    /// <summary>
    /// Argo CD may compare the new tenant file beside an old state of the releases. So the comparison has to be later than
    /// the commit, or than the file's return if it was lost, by more than Argo CD keeps what it read.
    /// </summary>
    [Theory]
    [InlineData(true, EventKinds.Committed)]
    [InlineData(false, EventKinds.Committed)]
    [InlineData(true, EventKinds.Restored)]
    [InlineData(false, EventKinds.Restored)]
    public async Task AComparisonThatIsTooEarly_DoesNotCount(bool apart, string newest)
    {
        await Closing(apart);
        if (newest == EventKinds.Restored)
        {
            await Task.Delay(20);
            _registry.AddEvent("acme", 1, EventKinds.Restored, "tenant-manager", "c2");
        }
        var written = _registry.Events[^1].At;

        Holder = Holder with { ReconciledAt = written.AddSeconds(240) };
        await Round();
        IsStillClosing();
        Holder = Holder with { ReconciledAt = null };
        await Round();
        IsStillClosing();

        Holder = Holder with { ReconciledAt = written.AddSeconds(240).AddMilliseconds(1) };
        await Round();
        Assert.Equal(MovePhases.Copy, Row().MovePhase);
    }

    /// <summary>The commits from before this phase say nothing of it.</summary>
    [Fact]
    public async Task ADoorThatIsNotShutInGit_IsNotShut()
    {
        Seed(TenantStates.Ready);
        _registry.AddEvent("acme", 1, EventKinds.Committed, "tenant-manager", "c0");
        await _registry.ChangeTierAsync("acme", Tiers.Premium, "pool-a", Olga, CancellationToken.None);

        await Round();

        IsStillClosing();
    }

    [Theory]
    [InlineData(true, "compared")]
    [InlineData(true, "wanted")]
    [InlineData(true, "run before")]
    [InlineData(false, "compared")]
    [InlineData(false, "wanted")]
    [InlineData(false, "run before")]
    public async Task AnotherChart_CallsTheTierChangeOff(bool apart, string where)
    {
        await Closing(apart);
        Holder = where switch
        {
            "compared" => Holder with { Product = new ProductDeployment(Build, T0), WantedChart = Build },
            "wanted" => Holder with { WantedChart = Build },
            _ => Holder with { SyncStatus = "OutOfSync", Product = new ProductDeployment(Build, T0) },
        };

        await Round();

        IsCalledOff(Build);
        Assert.Equal(TenantStates.Provisioning, Row().State);
        await Round();
        Assert.Equal(where == "run before" ? TenantStates.Provisioning : TenantStates.Ready, Row().State); // as after any opening
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChartsThatNobodyCanName_NeverPass(bool apart)
    {
        await Closing(apart);
        Holder = Holder with { WantedChart = null };
        await Round();
        IsStillClosing();
        Holder = Holder with { WantedChart = Empty, Product = null };
        await Round();
        IsStillClosing();

        _options.PlaceholderChart = null; // nothing is known to be empty: no phase could ever end
        await Round();
        IsCalledOff("Observer:PlaceholderChart");
    }

    /// <summary>A release that waits for this tenant shows as an error of the placeholder. It is no proof of a product, and it never passes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatIsNotAppliedAfter30Minutes_IsCalledOff_AndNotBefore(bool apart)
    {
        await Closing(apart, updatedAt: _now.AddMinutes(-29));
        Holder = Holder with { Error = "ComparisonError: a release file is there" };
        await Round();
        IsStillClosing();

        _now = _now.AddMinutes(2);
        await Round();
        IsCalledOff("a release file is there");
        Assert.Equal(0, Count(EventKinds.Failed));
    }

    [Theory]
    [InlineData("platform")]
    [InlineData("product")]
    [InlineData("job")]
    [InlineData("the one Application")]
    public async Task AFailedSync_CallsItOff_AndDoesNotFailTheTenant(string what)
    {
        await Closing(apart: what != "the one Application");
        ApplicationState Failed(ApplicationState app) => app with { SyncStatus = "OutOfSync", OperationPhase = "Failed", OperationFinishedAt = DateTimeOffset.UtcNow.AddMinutes(1), OperationRevisions = app.SyncRevisions, OperationMessage = "no such field" };
        switch (what)
        {
            case "product":
                _cluster.ProductApp = Failed(Product());
                break;
            case "job":
                _cluster.Jobs.Clear();
                AddJob(Lifecycle.Active, Tiers.Standard, null, failed: true);
                break;
            default:
                _cluster.App = Failed(_cluster.App!);
                break;
        }

        await Round();

        IsCalledOff(what == "job" ? "provision-acme" : "no such field");
        Assert.Equal(0, Count(EventKinds.Failed));
    }

    [Fact]
    public async Task AClosedWindow_DoesNotCountTowardsThe30Minutes()
    {
        await Closing(apart: true, updatedAt: _now.AddMinutes(-31));
        _cluster.ProductApp = Break(Product(), "out of sync");
        _cluster.ProductWindows = Closed("*");

        await Round();
        IsStillClosing();
        Assert.Contains("tenant-acme--product", Row().HeldReason);

        _cluster.ProductWindows = SyncWindows.None;
        _now = DateTimeOffset.UtcNow;
        await Round();
        await Round();
        IsStillClosing();
        _now = _now.AddMinutes(31);
        await Round();
        IsCalledOff("OutOfSync");
    }

    [Fact]
    public async Task ASuspensionUnderTheLook_WinsOverTheCopy()
    {
        await Closing(apart: true);
        _registry.BeforeNextTransition = () => _registry.SuspendAsync("acme", Olga, CancellationToken.None);

        await Round();

        Assert.Equal((TenantStates.Suspended, null, Tiers.Standard), (Row().State, Row().MovePhase, Row().Tier));
        Assert.DoesNotContain("move:", GitCliWriter.Render(OutboxProcessor.SpecOf(Row())));
    }

    // ---------------------------------------------------------------- closed windows

    private static SyncWindows Closed(string applications, bool manualSync = true) => SyncWindows.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
    {
        spec = new { syncWindows = new[] { new { kind = "deny", schedule = "* * * * *", duration = "1h", applications = new[] { applications }, manualSync } } },
    }));

    private void BothOutOfSync()
    {
        _cluster.App = Break(Platform(), "out of sync");
        _cluster.ProductApp = Break(Product(), "out of sync");
    }

    [Theory]
    [InlineData("suspension")]
    [InlineData("purge")]
    public async Task InAClosedWindow_AClosingStartsASyncOfEachPart(string what)
    {
        Prepare(what);
        BothOutOfSync();
        (_cluster.Windows, _cluster.ProductWindows) = (Closed("*"), Closed("*"));

        await Round();

        Assert.Equal([("tenant-acme", what), ("tenant-acme--product", what)], _syncer.Started.Select(s => (s.Application, s.Reason)).ToArray());
        Assert.Equal(2, Count(EventKinds.SyncStarted));
        Assert.Equal(1, Count(EventKinds.Held));
    }

    [Fact]
    public async Task APartThatNeedsNoSync_GetsNone_AndNeitherDoesOneAtAnotherFile()
    {
        Prepare("suspension");
        _cluster.App = Platform();
        _cluster.ProductApp = Break(Product(), "out of sync");
        (_cluster.Windows, _cluster.ProductWindows) = (Closed("*"), Closed("*"));
        await Round();
        Assert.Equal("tenant-acme--product", Assert.Single(_syncer.Started).Application);

        _cluster.ProductApp = Break(_cluster.ProductApp!, "at another file");
        await Round();
        Assert.Single(_syncer.Started);
        Assert.Null(Row().SuspensionAppliedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InAClosedWindow_AnOpeningWaits_AndNoSyncIsStarted(bool waits)
    {
        Seed(TenantStates.Provisioning, waits: waits, updatedAt: _now.AddHours(-9));
        BothOutOfSync();
        (_cluster.Windows, _cluster.ProductWindows) = (Closed("*"), Closed("*"));

        await Round();

        Assert.Empty(_syncer.Started);
        Assert.Equal((TenantStates.Provisioning, waits), (Row().State, Row().ProductWaits));
        Assert.NotNull(Row().HeldSince);
    }

    /// <summary>While the platform's part is what the tenant waits for, a window of the products holds nobody.</summary>
    [Fact]
    public async Task AWindowOfTheProducts_DoesNotHoldThePlatform()
    {
        Seed(TenantStates.Provisioning, waits: true);
        _cluster.App = Break(Platform(), "syncing");
        _cluster.ProductApp = Break(Product(), "out of sync");
        _cluster.ProductWindows = Closed("*");

        await Round();
        Assert.Null(Row().HeldSince);

        _cluster.App = Platform();
        await Round();
        await Round();
        Assert.False(Row().ProductWaits);
        Assert.Contains("project products is closed for tenant-acme--product", Row().HeldReason);
    }

    [Theory]
    [InlineData(true, "tenant-acme")]
    [InlineData(false, "tenant-acme--product")]
    public async Task AWindowOnOneProjectOnly_Holds_NamesTheApplication_AndIsReportedOnce(bool onTenants, string named)
    {
        Seed(TenantStates.Provisioning, updatedAt: _now.AddHours(-9));
        BothOutOfSync();
        (_cluster.Windows, _cluster.ProductWindows) = onTenants ? (Closed("*"), SyncWindows.None) : (SyncWindows.None, Closed("*"));

        await Round();
        await Round();

        Assert.Equal(TenantStates.Provisioning, Row().State);
        Assert.EndsWith($"for {named}", Row().HeldReason);
        Assert.Single(_log.All, l => l.Contains("windows of the projects tenants and products differ"));
    }

    /// <summary>
    /// One name in both projects: in that of the products it matches nothing, so a release runs at once. A ready tenant
    /// waits for nothing and is not held, so the report is all that tells it, and it names the tenant.
    /// </summary>
    [Fact]
    public async Task AWindowThatMissesTheProduct_IsReported_WithTheTenant_AndAgainWhenItComesBack()
    {
        Seed(TenantStates.Ready);
        (_cluster.Windows, _cluster.ProductWindows) = (Closed("tenant-acme"), Closed("tenant-acme"));
        int Reports() => _log.All.Count(l => l.Contains("windows of the projects tenants and products differ") && l.Contains("acme"));

        await Round();
        await Round();
        Assert.Equal(1, Reports());
        Assert.Null(Row().HeldSince);

        _cluster.ProductWindows = Closed("tenant-acme--product");
        await Round();
        _cluster.ProductWindows = Closed("tenant-acme");
        await Round();
        Assert.Equal(2, Reports());
    }

    // ---------------------------------------------------------------- a purge waits for the last Pod

    public static IEnumerable<object[]> BothPurges => [["offboarding", true], ["offboarding", false], ["copy", true]];

    private void APurgeIsDue(string what, DateTimeOffset due)
    {
        if (what == "copy")
        {
            Prepare("copy left behind");
            _registry.Seed(Row() with { HubMove = Row().HubMove! with { PurgeAfter = due } });
            _registry.AddEvent("acme", 1, EventKinds.OffboardingApproved, "bob");
        }
        else
        {
            Seed(TenantStates.Suspended);
            _registry.Seed(Row() with { SuspensionAppliedAt = due, PurgeAfter = due.AddDays(-1) });
            _registry.AddEvent("acme", 1, EventKinds.OffboardingApproved, "bob");
            _registry.AddEvent("acme", 1, EventKinds.SuspensionApplied, "tenant-manager");
        }
    }

    [Theory]
    [MemberData(nameof(BothPurges))]
    public async Task APurge_WaitsForTheLastPod_SaysSoOnceItIsLate_AndThenStartsByItself(string what, bool apart)
    {
        APurgeIsDue(what, _now.AddMinutes(-29));
        if (!apart)
        {
            OneApplication();
        }
        _cluster.Pods = ["web-1", "web-2"];

        await Round();
        Assert.Equal(0, Count(EventKinds.PurgeStarted));
        Assert.Equal(0, Count(EventKinds.PurgeWaitsForPods));

        _now = _now.AddMinutes(1);
        await Round();
        _observer = null; // a new process knows it from the events
        await Round();
        Assert.Equal(0, Count(EventKinds.PurgeStarted));
        Assert.Equal(["web-1", "web-2"], Assert.Single(_registry.Events, e => e.Kind == EventKinds.PurgeWaitsForPods).Detail!["pods"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
        Assert.Single(_log.All, l => l.Contains("ALERT") && l.Contains("web-1, web-2"));
        Assert.Equal(["web-1", "web-2"], _products.PodsOf("acme"));

        _cluster.Pods = [];
        await Round();
        Assert.Equal((TenantStates.Deleting, 1), (Row().State, Count(EventKinds.PurgeStarted)));
        Assert.Null(_products.PodsOf("acme"));
    }

    [Theory]
    [MemberData(nameof(BothPurges))]
    public async Task WhenThePodsCannotBeRead_NothingIsPurged_AndThatIsReportedToo(string what, bool apart)
    {
        APurgeIsDue(what, _now.AddHours(-1));
        if (!apart)
        {
            OneApplication();
        }
        _cluster.Pods = null;

        await Round();

        Assert.Empty(_registry.Outbox);
        Assert.Equal(0, Count(EventKinds.PurgeStarted));
        Assert.Contains("could not be read", Reason(EventKinds.PurgeWaitsForPods));
        Assert.Contains("could not be read", Assert.Single(_products.PodsOf("acme")!));
    }

    /// <summary>The clock begins when the purge could: at its date, or once its suspension is applied, whichever is later.</summary>
    [Theory]
    [InlineData(-29, -300, false)]
    [InlineData(-300, -29, false)]
    [InlineData(-31, -31, true)]
    public async Task TheClockOfTheReport_BeginsWhenThePurgeCouldHaveBegun(int appliedMinutes, int dateMinutes, bool late)
    {
        APurgeIsDue("offboarding", _now);
        _registry.Seed(Row() with { SuspensionAppliedAt = _now.AddMinutes(appliedMinutes), PurgeAfter = _now.AddMinutes(dateMinutes) });
        _cluster.Pods = ["web-1"];

        await Round();

        Assert.Equal(late ? 1 : 0, Count(EventKinds.PurgeWaitsForPods));
    }

    [Fact]
    public async Task ATenantWhosePurgeIsNotDue_IsNotAskedForItsPods()
    {
        APurgeIsDue("offboarding", _now);
        _registry.Seed(Row() with { PurgeAfter = _now.AddDays(3) });
        _cluster.Pods = ["web-1"];

        await Round();

        Assert.Null(_products.PodsOf("acme"));
    }

    // ---------------------------------------------------------------- the end of a tenant

    private void FileIsRemoved(DateTimeOffset at)
    {
        Prepare("purge");
        _registry.AddEvent("acme", 1, EventKinds.PurgeVerified, "tenant-manager");
        _registry.AddEvent("acme", 1, EventKinds.FileRemoved, "tenant-manager", "removed-sha");
        _now = _registry.Events[^1].At + (_now - at);
        (_cluster.App, _cluster.ProductApp) = (null, null);
    }

    [Theory]
    [InlineData("tenant-acme")]
    [InlineData("tenant-acme--product")]
    [InlineData("namespace")]
    public async Task DeletedIsRecorded_OnlyOnceBothApplicationsAndTheNamespaceAreGone_AndLateIsSaidOnce(string left)
    {
        FileIsRemoved(_now.AddMinutes(-29));
        _cluster.App = left == "tenant-acme" ? Break(Platform(), "being deleted") : null;
        _cluster.ProductApp = left == "tenant-acme--product" ? Break(Product(), "being deleted") : null;
        _cluster.NamespaceExists = left == "namespace";

        await Round();
        Assert.Equal((TenantStates.Deleting, 0), (Row().State, Count(EventKinds.DeletionLate)));
        _now = _now.AddMinutes(1);
        await Round();
        _observer = null;
        await Round();
        Assert.Equal(TenantStates.Deleting, Row().State);
        Assert.Contains(left, Assert.Single(_registry.Events, e => e.Kind == EventKinds.DeletionLate).Detail!["left"]!.ToJsonString());

        (_cluster.App, _cluster.ProductApp, _cluster.NamespaceExists) = (null, null, false);
        await Round();
        Assert.Equal(TenantStates.Deleted, Row().State);
        var verified = _registry.Events.Single(e => e.Kind == EventKinds.Deleted).Detail!["verified"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
        Assert.Equal(["Application tenant-acme absent", "Application tenant-acme--product absent", "namespace tenant-acme absent", "no PersistentVolume claimed in tenant-acme"], verified);
    }

    /// <summary>
    /// A purge that has started and is never applied, whichever part or window keeps it. Counted from its start, and the
    /// removal of the file begins a wait of its own.
    /// </summary>
    [Theory]
    [InlineData("platform", false)]
    [InlineData("product", false)]
    [InlineData("product", true)]
    public async Task APurgeThatIsNeverApplied_IsReportedOnce_AndWhatComesAfterItToo(string part, bool window)
    {
        Prepare("purge");
        var started = _registry.Events.Last(e => e.Kind == EventKinds.PurgeStarted).At;
        (_cluster.App, _cluster.ProductApp) = part == "platform" ? (Break(Platform(), "out of sync"), Product()) : (Platform(), Break(Product(), "out of sync"));
        _cluster.ProductWindows = window ? Closed("*", manualSync: false) : SyncWindows.None;

        _now = started.AddMinutes(30).AddMilliseconds(-1);
        await Round();
        Assert.Equal(0, Count(EventKinds.DeletionLate));
        _now = started.AddMinutes(30);
        await Round();
        _observer = null;
        await Round();
        var late = Assert.Single(_registry.Events, e => e.Kind == EventKinds.DeletionLate);
        Assert.Contains("OutOfSync", late.Detail!["reason"]!.GetValue<string>());
        Assert.Equal((TenantStates.Deleting, 0), (Row().State, _writer.Removed.Count));

        (_cluster.App, _cluster.ProductApp) = (Platform(), Product());
        await Round();
        Assert.Single(_writer.Removed);
        _now = DateTimeOffset.UtcNow.AddMinutes(31);
        await Round();
        await Round();
        Assert.Equal(2, Count(EventKinds.DeletionLate)); // the Applications do not go: another wait
    }

    /// <summary>An earlier purge of the same generation, held after a disaster, says nothing of this one.</summary>
    [Fact]
    public async Task APurgeThatStartsAgain_HasItsOwnClock()
    {
        Prepare("purge");
        _registry.AddEvent("acme", 1, EventKinds.DeletionLate, "tenant-manager");
        await Task.Delay(20);
        _registry.AddEvent("acme", 1, EventKinds.PurgeStarted, "tenant-manager");
        var again = _registry.Events[^1].At;
        _cluster.App = Break(Platform(), "degraded");

        _now = again.AddMinutes(30).AddMilliseconds(-1);
        await Round();
        Assert.Equal(1, Count(EventKinds.DeletionLate));
        _now = again.AddMinutes(30);
        await Round();
        Assert.Equal(2, Count(EventKinds.DeletionLate));
    }

    /// <summary>A volume waits for a person, however long.</summary>
    [Fact]
    public async Task AVolumeThatWaitsForItsExplicitPurge_IsNotLate()
    {
        FileIsRemoved(_now.AddDays(-9));
        _cluster.Volumes.Add("pvc-1");

        await Round();

        Assert.Equal((TenantStates.Deleting, 0), (Row().State, Count(EventKinds.DeletionLate)));
    }

    /// <summary>An Application of another project has the name: it is not this tenant's part, but the name is not free either.</summary>
    [Fact]
    public async Task AnApplicationOfAnotherProject_KeepsTheTenantFromBeingDeleted()
    {
        FileIsRemoved(_now);
        _cluster.ProductApp = Product() with { Project = "default" };

        await Round();

        Assert.Equal(TenantStates.Deleting, Row().State);
    }

    // ---------------------------------------------------------------- the product that is shown

    [Fact]
    public async Task TheProduct_IsReadFromItsOwnApplication()
    {
        Seed(TenantStates.Ready);
        _cluster.App = Platform() with { Product = new ProductDeployment("sha256:not-this", T0) };
        _cluster.ProductApp = Product() with { Product = new ProductDeployment(Build, T0) };

        await Round();
        Assert.Equal(new ProductView(Build, Placeholder: false, T0, Overdue: false), _products.Of("acme"));

        _cluster.ProductApp = null;
        await Round();
        Assert.Null(_products.Of("acme"));
    }
}
