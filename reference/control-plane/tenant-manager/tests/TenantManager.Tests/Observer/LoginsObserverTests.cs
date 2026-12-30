using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Observer;

/// <summary>
/// A list of logins that waits (ADR 0014): file 2 is written only once file 1 is seen applied with the Job of this very list,
/// the list is settled only once file 2 is, and the tenant is ready throughout. The product has an Application of its own.
/// </summary>
public sealed class LoginsObserverTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddMinutes(-5);
    private static readonly LoginList Now18 = ["1.8", "1.7"], Before17 = ["1.7", "1.6"];
    private const string First = "0a0a0a0a";

    private readonly InMemoryTenantRegistry _registry = new() { ProductApart = true };
    private readonly FakeCluster _cluster = new();
    private readonly FakeFiles _files = new();
    private readonly ProductStatus _products = new();
    private readonly LoginsRequests _requests;
    private int _made;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public LoginsObserverTests()
    {
        _requests = new LoginsRequests(() => $"0000000{++_made}");
        _files.Of = () => GitCliWriter.Render(OutboxProcessor.SpecOf(Row));
        _cluster.App = App("tenant-acme", "tenants");
        // It runs a build, and a release of it hangs: the platform's part does not ask.
        _cluster.ProductApp = App("tenant-acme--product", "products") with { SyncStatus = "OutOfSync", Health = "Degraded", Product = new ProductDeployment("sha256:build", T0), WantedChart = "sha256:build" };
        _registry.Seed(new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Standard, "pool-a", TenantStates.Ready, 1, T0) { Logins = Now18, LoginsLeave = ["1.6"], LoginsRequest = First });
    }

    private sealed class Clock(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    private static ApplicationState App(string name, string project) => new(T0, false, "Synced", ["p1", "t1"], "Healthy", "Succeeded", T0.AddSeconds(90), ["p1", "t1"], "msg") { Name = name, Project = project, TenantsRevision = "t1" };

    private Task Round() => new TenantObserver(_registry, _registry, _cluster, _files, new RecordingWriter(), new RecordingSyncer(), _products,
        new ObserverOptions { Enabled = true, ProductsProject = "products", PlaceholderChart = "sha256:empty", FailedAfterMinutes = 30 }, new Clock(() => _now), NullLogger<TenantObserver>.Instance, requests: _requests).ObserveOnceAsync(default);

    private Tenant Row => _registry.GetAsync("acme", default).Result!;

    private void HasJob(LoginList? logins, bool failed = false, string? request = First)
    {
        var labels = new Dictionary<string, string> { ["tenant.cad/generation"] = "1", ["tenant.cad/lifecycle"] = "active", ["tenant.cad/tier"] = "standard", ["tenant.cad/move"] = "none" };
        if (logins is not null)
        {
            labels["tenant.cad/logins"] = logins.Digest;
        }
        if (logins is not null && request is not null)
        {
            labels["tenant.cad/logins-request"] = request;
        }
        _cluster.Jobs.Add(new JobState($"provision-{logins?.Digest}", "uid", labels, !failed, failed, failed ? null : T0.AddSeconds(80)));
    }

    private int Count(string kind) => _registry.Events.Count(e => e.Kind == kind);

    /// <summary>S7: the two files, each seen applied, and nothing in between.</summary>
    [Fact]
    public async Task AList_IsSettled_AfterBothFiles_AndTheTenantIsReadyThroughout()
    {
        HasJob(Now18);

        await Round();
        Assert.Equal((TenantStates.Ready, 0), (Row.State, Row.LoginsLeave!.Count));
        Assert.Equal(OutboxKinds.ChangeLogins, Assert.Single(_registry.Outbox).Kind);
        Assert.Equal((1, 0), (Count(EventKinds.ChangeLogins), Count(EventKinds.LoginsSettled)));

        // Argo CD still has the first file: the second is not applied, although the Job is the same one.
        var first = GitCliWriter.Render(OutboxProcessor.SpecOf(Row with { LoginsLeave = ["1.6"] }));
        _files.At["t1"] = first;
        await Round();
        Assert.NotNull(Row.LoginsLeave);
        Assert.False(TenantRules.ChangeLogins(Row, ["1.9", "1.8", "1.7"], operator_: false, onPlaceholder: false, _requests.New()).Writes);

        _files.At.Clear();
        await Round();
        Assert.Equal((TenantStates.Ready, null), (Row.State, Row.LoginsLeave));
        Assert.Single(_registry.Outbox);
        Assert.Equal((1, 1, 0, 0), (Count(EventKinds.ChangeLogins), Count(EventKinds.LoginsSettled), Count(EventKinds.LoginsLate), Count(EventKinds.Ready)));
        await Round(); // nothing waits any more
        Assert.Equal(2, _registry.Events.Count);
    }

    /// <summary>R14: the Job of the last list is over, and says nothing of this one.</summary>
    [Fact]
    public async Task OnlyTheJobOfThisList_Counts()
    {
        HasJob(Before17);
        HasJob(null);
        await Round();
        Assert.Single(Row.LoginsLeave!);

        _cluster.Jobs.Clear();
        HasJob(Before17, failed: true);
        HasJob(null, failed: true);
        await Round();
        Assert.Equal((1, 0), (Row.LoginsLeave!.Count, Count(EventKinds.LoginsLate)));

        HasJob(Now18);
        await Round();
        Assert.Empty(Row.LoginsLeave!);
    }

    /// <summary>The Job of an earlier request for the very same lists is over, and says nothing of this one.</summary>
    [Fact]
    public async Task OnlyTheJobOfThisRequest_Counts()
    {
        HasJob(Now18, request: "ffffffff");
        HasJob(Now18, request: null);
        await Round();
        Assert.Single(Row.LoginsLeave!);
        HasJob(Now18);
        await Round();
        Assert.Empty(Row.LoginsLeave!);
    }

    private Task Asked(LoginList list) => _registry.MoveAsync("acme", new Audit("olga", "r"), (t, _) => TenantRules.ChangeLogins(t, list, operator_: true, onPlaceholder: false, _requests.New()), default);

    /// <summary>
    /// A list is settled, the next one fails after its Job gave or took a CONNECT, and an operator goes back. The completed Job of the list before is
    /// still there, as when nothing has pruned it. With one login more it would vouch for one that leaves (1.9 has CONNECT); with one less nothing leaves, and even the
    /// file would be the old one (1.7 has none). The second file of a request waits for no other Job.
    /// </summary>
    [Theory]
    [InlineData("1.9", "1.8", "1.7")]
    [InlineData("1.8")]
    public async Task BackToTheListBefore_ItsOldJobDoesNotVouch(params string[] between)
    {
        _registry.Seed(Row with { LoginsLeave = null });
        HasJob(Now18);
        var settled = _files.Of();
        await Asked([.. between]);
        HasJob([.. between], failed: true, request: Row.LoginsRequest);
        await Round();
        await Asked(Now18);
        var asks = _registry.Outbox.Count;
        LoginList leaves = between.Length > 1 ? ["1.9"] : [];
        Assert.Equal((Now18, leaves, "00000002"), (Row.Logins, Row.LoginsLeave, Row.LoginsRequest));
        Assert.NotEqual(settled, _files.Of()); // or Argo CD would make no Job

        await Round();
        Assert.Equal((leaves, asks), (Row.LoginsLeave, _registry.Outbox.Count));

        // The sync of the file removes both, and makes the Job of this request. The second file has the same.
        _cluster.Jobs.Clear();
        HasJob(Now18, request: "00000002");
        await Round();
        if (leaves.Count > 0)
        {
            Assert.Equal((0, asks + 1), (Row.LoginsLeave!.Count, _registry.Outbox.Count));
            await Round();
        }
        Assert.Equal((null, "00000002"), (Row.LoginsLeave, Row.LoginsRequest));
    }

    /// <summary>
    /// A list without a value, from before the field or out of an older copy: nobody can tell which Job is its own. It gets one and waits, settled or not,
    /// and once is enough.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AListWithoutAValue_GetsOne_AndWaits(bool wasSettled)
    {
        _registry.Seed(Row with { LoginsRequest = null, LoginsLeave = wasSettled ? null : [] });
        HasJob(Now18, request: null);

        await Round();
        Assert.Equal((TenantStates.Ready, Now18, 0, "00000001"), (Row.State, Row.Logins!, Row.LoginsLeave!.Count, Row.LoginsRequest));
        Assert.Equal(OutboxKinds.ChangeLogins, Assert.Single(_registry.Outbox).Kind);
        Assert.Equal((1, 0), (Count(EventKinds.ChangeLogins), Count(EventKinds.LoginsSettled)));

        await Round();
        Assert.Equal(("00000001", 1), (Row.LoginsRequest, _registry.Outbox.Count));
        HasJob(Now18, request: "00000001");
        await Round();
        Assert.Equal((null, "00000001", 1), (Row.LoginsLeave, Row.LoginsRequest, _registry.Outbox.Count));
    }

    /// <summary>
    /// The list changed while the tenant was closed, and it is resumed before the closing was seen applied: the Job of before may still be there. It
    /// does not make the tenant ready.
    /// </summary>
    [Fact]
    public async Task ATenantResumedBeforeItsSuspensionWasApplied_WaitsForTheJobOfItsList()
    {
        _cluster.ProductApp = _cluster.ProductApp! with { SyncStatus = "Synced", Health = "Healthy" };
        _registry.Seed(Row with { LoginsLeave = null });
        HasJob(Now18);
        await _registry.SuspendAsync("acme", new Audit("olga", "r"), default);
        await Asked(Before17);
        await Asked(Now18);
        await _registry.ResumeAsync("acme", new Audit("olga", "r"), default);
        Assert.Equal((TenantStates.Provisioning, null), (Row.State, Row.SuspensionAppliedAt));

        await Round();
        await Round();
        Assert.Equal((TenantStates.Provisioning, true), (Row.State, Row.ProductWaits)); // not even the first of the two files of an opening counts
        HasJob(Now18, request: Row.LoginsRequest);
        await Round(); // the platform's part
        await Round(); // the product
        Assert.Equal(TenantStates.Ready, Row.State);
    }

    /// <summary>And the other way round: a tenant without a list is not made ready by the Job of a list.</summary>
    [Fact]
    public async Task ATenantWithoutAList_AsksForAJobWithoutTheLabel()
    {
        _cluster.ProductApp = _cluster.ProductApp! with { SyncStatus = "Synced", Health = "Healthy" };
        _registry.Seed(Row with { State = TenantStates.Provisioning, Logins = null, LoginsLeave = null, LoginsRequest = null });
        HasJob(Now18);
        await Round();
        Assert.Equal(TenantStates.Provisioning, Row.State);
        HasJob(null);
        await Round();
        Assert.Equal(TenantStates.Ready, Row.State);
    }

    /// <summary>S9: said once, with the two ways out. The tenant stays ready, and a list that an operator corrects goes on.</summary>
    [Fact]
    public async Task ARefusedList_IsReportedOnce_AndChangesNothing()
    {
        HasJob(Now18, failed: true);

        await Round();
        await Round();

        Assert.Equal((TenantStates.Ready, 1), (Row.State, Row.LoginsLeave!.Count));
        var late = Assert.Single(_registry.Events);
        Assert.Equal(EventKinds.LoginsLate, late.Kind);
        Assert.Contains($"Job provision-{Now18.Digest} of generation 1 failed", late.Detail!["reason"]!.GetValue<string>());
        Assert.Contains("an operator asks for the right one", late.Detail["wayOut"]!.GetValue<string>());
        Assert.Contains("name the login again, wait until that is settled, then ask again without it", late.Detail["wayOut"]!.GetValue<string>());
        Assert.Contains("failed", _products.LoginsLateOf("acme"));

        LoginList corrected = ["1.8", "1.7", "1.6"];
        await _registry.MoveAsync("acme", new Audit("olga", "r"), (t, _) => TenantRules.ChangeLogins(t, corrected, operator_: true, onPlaceholder: false, _requests.New()), default);
        HasJob(corrected, request: Row.LoginsRequest);
        await Round();
        Assert.Equal((corrected, null), (Row.Logins, Row.LoginsLeave));
        Assert.Null(_products.LoginsLateOf("acme"));
    }

    [Theory]
    [InlineData(false, "OutOfSync")]
    [InlineData(true, "a sync window of project tenants is closed for tenant-acme")]
    public async Task AListThatWaitsTooLong_IsReportedOnce_WithWhatItWaitsFor(bool window, string why)
    {
        _cluster.App = _cluster.App! with { SyncStatus = "OutOfSync" };
        _cluster.Windows = window ? SyncWindows.Parse(JsonSerializer.SerializeToElement(new { spec = new { syncWindows = new[] { new { kind = "deny", schedule = "* * * * *", duration = "1h", applications = new[] { "*" } } } } })) : SyncWindows.None;
        _now = T0.AddMinutes(29);
        await Round();
        Assert.Empty(_registry.Events);

        _now = T0.AddMinutes(31);
        await Round();
        await Round();
        Assert.Contains(why, Assert.Single(_registry.Events).Detail!["reason"]!.GetValue<string>());
        Assert.Equal((TenantStates.Ready, null), (Row.State, Row.HeldSince));
    }

    /// <summary>A suspension that comes between the look and the write wins, and takes both fields along.</summary>
    [Fact]
    public async Task ASuspensionUnderTheStep_KeepsBothFields()
    {
        HasJob(Now18);
        _registry.BeforeNextTransition = () => _registry.SuspendAsync("acme", new Audit("olga", "r"), default);

        await Round();

        Assert.Equal((TenantStates.Suspended, Now18, "1.6"), (Row.State, Row.Logins!, $"{Row.LoginsLeave}"));
    }

    /// <summary>What the release writer asks before it writes the next build.</summary>
    [Fact]
    public async Task TheProduct_IsApplied_OnlyAtRestAndAtTheChartThatIsWanted()
    {
        var good = _cluster.ProductApp! with { SyncStatus = "Synced", Health = "Healthy" };
        foreach (var (app, applied) in new[]
        {
            (good, true), (good with { OperationPhase = null }, true), (good with { WantedChart = "sha256:next" }, false), (good with { WantedChart = null }, false), (good with { SyncStatus = "OutOfSync" }, false), (good with { Health = "Progressing" }, false),
            (good with { OperationRequested = true }, false), (good with { OperationPhase = "Running" }, false), (good with { OperationPhase = "Failed" }, false), (good with { Error = "ComparisonError: x" }, false), (good with { Deleting = true }, false),
        })
        {
            _cluster.ProductApp = app;
            await Round();
            Assert.True(applied == _products.Of("acme")!.Applied, $"{app}");
        }
    }

    /// <summary>
    /// At a purge nothing comes after the Job, so a sync that succeeded says nothing of it: the Job itself is asked for, the one of this list. The
    /// same for the copy that a departed tenant left. Before that no file is removed, and with it no login.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APurgeWithAList_IsVerifiedOnlyByItsOwnJob(bool ofACopyLeftBehind)
    {
        _cluster.ProductApp = _cluster.ProductApp! with { SyncStatus = "Synced", Health = "Healthy" };
        _registry.Seed(Row with { State = TenantStates.Deleting, HubMove = ofACopyLeftBehind ? new HubMove { Stop = 1, HasDeparted = true } : null });
        _registry.AddEvent("acme", 1, EventKinds.PurgeStarted, "tenant-manager");
        var move = ofACopyLeftBehind ? "departed" : "none";
        void PurgeJob(LoginList? logins, bool done, bool failed = false, string request = First)
        {
            HasJob(logins, failed, request);
            var job = _cluster.Jobs[^1];
            _cluster.Jobs[^1] = job with { Succeeded = done, CompletedAt = done ? job.CompletedAt : null, Labels = new Dictionary<string, string>(job.Labels) { ["tenant.cad/lifecycle"] = "purge", ["tenant.cad/move"] = move } };
        }

        await Round(); // synced, healthy, succeeded, and no Job
        PurgeJob(Before17, done: true);
        PurgeJob(null, done: true);
        PurgeJob(Now18, done: true, request: "ffffffff");
        PurgeJob(Now18, done: false);
        await Round();
        _cluster.Jobs.RemoveAt(3);
        PurgeJob(Now18, done: false, failed: true);
        await Round();
        Assert.Equal(0, Count(EventKinds.PurgeVerified));

        _cluster.Jobs.RemoveAt(3);
        PurgeJob(Now18, done: true);
        await Round();
        Assert.Equal(1, Count(EventKinds.PurgeVerified));
    }

    /// <summary>Only a ready tenant settles its list. Closed, arriving or refused it keeps both fields, whatever its Job says.</summary>
    [Theory]
    [InlineData(TenantStates.Suspended)]
    [InlineData(TenantStates.Arriving)]
    [InlineData(TenantStates.Refused)]
    [InlineData(TenantStates.Departed)]
    public async Task InAnyOtherState_NothingIsSettled(string state)
    {
        _registry.Seed(Row with { State = state, HubMove = state == TenantStates.Suspended ? null : new HubMove { Stop = 1, Hub = "site-b", HubGeneration = 2, Build = "sha256:" + new string('a', 64), Paper = "x", Stored = true } });
        HasJob(Now18);
        await Round();
        Assert.Equal("1.6", $"{Row.LoginsLeave}");
        Assert.Contains("loginsLeave: [\"1.6\"]\n", _files.Of());
        Assert.Empty(_registry.Outbox);
    }
}
