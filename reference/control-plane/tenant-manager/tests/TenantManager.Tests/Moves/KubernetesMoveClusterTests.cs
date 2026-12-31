using TenantManager.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Observer;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Moves;

/// <summary>
/// The Jobs of a move out of the answers of the API. `Cluster/jobs.json` has the Jobs that the tenant chart renders
/// from the example files (metadata and arguments, rendered again on 2026-12-27, with OpenBao over TLS); uid, tracking id, status and Pods are put on here
/// in the form of the API. **Nothing was recorded from a cluster.**
/// </summary>
public sealed class KubernetesMoveClusterTests
{
    private static readonly JsonObject Rendered = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Moves", "Cluster", "jobs.json")))!.AsObject();
    private static readonly string Source = "sha256:" + new string('b', 64);

    private readonly JsonArray _jobs = [];
    private readonly JsonArray _pods = [];
    private readonly Files _files = new();
    private readonly Api _api;
    private readonly KubernetesMoveCluster _cluster;
    private JsonObject? _app = App();
    private JsonObject? _product;
    private readonly ObserverOptions _options = new() { Enabled = true };

    public KubernetesMoveClusterTests()
    {
        _api = new Api(this);
        var api = new KubernetesApi(new HttpClient(_api) { BaseAddress = new Uri("https://api/") }, _ => Task.FromResult("t"));
        _cluster = new KubernetesMoveCluster(api, new KubernetesClusterReader(api, _options), _files, _options);
    }

    private sealed class Api(KubernetesMoveClusterTests world) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string? Continue { get; set; }

        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.PathAndQuery;
            Asked.Add(path);
            JsonNode? List(JsonArray items) => new JsonObject { ["metadata"] = new JsonObject { ["continue"] = Continue }, ["items"] = items.DeepClone() };
            var body = path.EndsWith("/applications/tenant-acme--product") ? world._product?.DeepClone() : path.Contains("/applications/") ? world._app?.DeepClone() : path.Contains("/jobs") ? List(world._jobs) : List(world._pods);
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : Status) { Content = new StringContent(body?.ToJsonString() ?? "{}") });
        }
    }

    private sealed class Files : ITenantRepository
    {
        public string? Text { get; set; }

        public Task<RepositoryHead> ReadHeadAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> FileAtAsync(string commit, string tenantId, CancellationToken ct) => Task.FromResult(commit == "t1" && tenantId == "acme" ? Text : null);
    }

    private static JsonObject App(string sync = "Synced", string health = "Healthy", string project = "tenants", string chart = "", string phase = "Succeeded", string name = "tenant-acme") => JsonNode.Parse($$$"""
        {"metadata": {"name": "{{{name}}}", "creationTimestamp": "2026-12-25T08:00:00Z"},
         "spec": {"project": "{{{project}}}", "sources": [{"path": "charts/tenant"}, {"helm": {"releaseName": "product"}}, {"ref": "tenants"}]},
         "status": {"sync": {"status": "{{{sync}}}", "revisions": ["p1", "x", "t1"]}, "health": {"status": "{{{health}}}"}, "operationState": {"phase": "{{{phase}}}"},
          "history": [{"deployedAt": "2026-12-25T08:00:00Z", "revisions": ["p1", "{{{(chart.Length > 0 ? chart : Records.Build)}}}", "t1"],
                       "sources": [{"path": "charts/tenant"}, {"helm": {"releaseName": "product"}}, {"ref": "tenants"}]}]}}
        """)!.AsObject();

    /// <summary>A Job that the chart renders for that example file, as Argo CD made it, and its Pod.</summary>
    private JsonObject Add(string state, string run, string? message, bool succeeded = true, string application = "tenant-acme")
    {
        var job = Rendered[state]!.AsArray().Single(j => j!["metadata"]!["name"]!.GetValue<string>().StartsWith(run, StringComparison.Ordinal))!.DeepClone().AsObject();
        var name = job["metadata"]!["name"]!.GetValue<string>();
        var uid = $"uid-{_jobs.Count}";
        job["metadata"]!["uid"] = uid;
        job["metadata"]!["annotations"] = new JsonObject { ["argocd.argoproj.io/tracking-id"] = $"{application}:batch/Job:provisioning/{name}" };
        job["status"] = new JsonObject { ["conditions"] = new JsonArray(new JsonObject { ["type"] = succeeded ? "Complete" : "Failed", ["status"] = "True" }) };
        _jobs.Add(job);
        AddPod(name, uid, message, succeeded ? 0 : 1);
        return job;
    }

    private JsonObject AddPod(string job, string uid, string? message, int code, string at = "2026-12-25T09:00:00Z")
    {
        var end = new JsonObject { ["exitCode"] = code, ["finishedAt"] = at };
        if (message is not null)
        {
            end["message"] = message;
        }
        var pod = new JsonObject
        {
            ["metadata"] = new JsonObject { ["name"] = $"{job}-x{_pods.Count}", ["ownerReferences"] = new JsonArray(new JsonObject { ["apiVersion"] = "batch/v1", ["kind"] = "Job", ["name"] = job, ["uid"] = uid, ["controller"] = true }) },
            ["status"] = new JsonObject { ["containerStatuses"] = new JsonArray(new JsonObject { ["name"] = "move", ["state"] = new JsonObject { ["terminated"] = end } }) },
        };
        _pods.Add(pod);
        return pod;
    }

    private Task<IReadOnlyList<MoveJob>> Read() => _cluster.JobsAsync("acme", CancellationToken.None);

    // ---- every run, as the chart names it

    public static TheoryData<string, string, string, int, int?, string> Runs => new()
    {
        { "prepared", "move-", MoveJobModes.Pair, 5, null, """{"publicKey":"TUlJQ0lqQU4="}""" },
        { "departing", "move-", MoveJobModes.Out, 3, 123456789, """{"line":"move-result/1 x"}""" },
        { "copied", "move-acme--in", MoveJobModes.In, 5, 123456789, """{"source":"sha256:b","lists":"sha256:c","fieldsOpen":true,"erasures":"sha256:e"}""" },
        { "copied", "move-acme--erasures", MoveJobModes.Erasures, 5, 123456789, """{"source":"sha256:b","erasures":"sha256:e","erasuresAdded":true}""" },
        { "rehearsal-source", "move-", MoveJobModes.Rehearsal, 3, 123450000, """{"line":"move-result/1 x"}""" },
        { "rehearsal-target", "move-", MoveJobModes.RehearsalIn, 5, 123450000, """{"source":"sha256:b","lists":"sha256:c","fieldsOpen":true}""" },
        { "accepting", "provision-", MoveJobModes.Accepted, 5, null, "" },
        { "refused", "provision-", MoveJobModes.EndMove, 5, null, "" },
    };

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task EveryRun_IsReadAsTheChartMakesIt(string state, string run, string mode, int generation, int? number, string message)
    {
        Add(state, run, message, application: mode == MoveJobModes.Rehearsal ? "tenant-acme--rehearsal" : "tenant-acme");

        var job = Assert.Single(await Read());

        Assert.Equal(("acme", generation, mode, number, true, true), (job.Tenant, job.Generation, job.Mode, job.Number, job.Succeeded, job.Counts));
        Assert.Equal(message.Length == 0 ? null : JsonSerializer.Deserialize<MoveJobResult>(message, JsonSerializerOptions.Web), job.Result);
        Assert.All(_api.Asked, path => Assert.EndsWith("labelSelector=tenant.cad%2Fid%3Dacme", path));
        Assert.All(_api.Asked, path => Assert.Contains("/namespaces/provisioning/", path));
    }

    [Fact]
    public async Task OtherJobsOfTheTenant_AreOfNoMove()
    {
        Add("departing", "provision-", null);
        Add("departed-purge", "end-sessions", null);
        Add("departed-purge", "provision-", null); // the ordinary purge, which deletes the key too

        Assert.Empty(await Read());
    }

    // ---- a Job that somebody else made

    public static TheoryData<string> Strangers => ["no annotations", "no tracking id", "a tenant whose id begins the same", "the Application of a rehearsal", "the name of another Job", "another namespace", "another kind", "the id of another tenant", "no uid", "being deleted", "a run that nobody knows", "a stop and a rehearsal", "no stop"];

    [Theory]
    [MemberData(nameof(Strangers))]
    public async Task AJobWithTheRightLabels_ThatArgoCdDidNotMakeForThisTenant_IsNotThere(string how)
    {
        var job = Add("departing", "move-", """{"line":"x"}""");
        var metadata = job["metadata"]!.AsObject();
        var name = metadata["name"]!.GetValue<string>();
        void Track(string id) => metadata["annotations"]!["argocd.argoproj.io/tracking-id"] = id;
        switch (how)
        {
            case "no annotations": metadata.Remove("annotations"); break;
            case "no tracking id": metadata["annotations"] = new JsonObject { ["x"] = "y" }; break;
            case "a tenant whose id begins the same": Track($"tenant-acme-move:batch/Job:provisioning/{name}"); break;
            case "the Application of a rehearsal": Track($"tenant-acme--rehearsal:batch/Job:provisioning/{name}"); break;
            case "the name of another Job": Track("tenant-acme:batch/Job:provisioning/move-acme--out-1"); break;
            case "another namespace": Track($"tenant-acme:batch/Job:tenant-acme/{name}"); break;
            case "another kind": Track($"tenant-acme:/Pod:provisioning/{name}"); break;
            case "the id of another tenant": metadata["labels"]!["tenant.cad/id"] = "globex"; break;
            case "no uid": metadata.Remove("uid"); break;
            case "being deleted": metadata["deletionTimestamp"] = "2026-12-25T09:00:00Z"; break;
            case "a run that nobody knows": metadata["labels"]!["tenant.cad/mode"] = "outside"; break;
            case "a stop and a rehearsal": metadata["labels"]!["tenant.cad/rehearsal"] = "1"; break;
            case "no stop": metadata["labels"]!.AsObject().Remove("tenant.cad/stop"); break;
        }

        Assert.Empty(await Read());
    }

    [Fact]
    public async Task ARehearsalInTheApplicationOfTheTenant_IsNotThere()
    {
        Add("rehearsal-source", "move-", """{"line":"x"}""");
        Assert.Empty(await Read());
    }

    // ---- a result that is none

    public static TheoryData<string> NoResults => ["no Pod", "a Pod of another Job", "a Pod of the Job before, of the same name", "a Pod that only names the Job", "two Pods succeeded", "still running", "no message", "empty", "cut", "two lines", "not JSON", "a list", "an unknown field", "a field twice", "a number for a text"];

    [Theory]
    [MemberData(nameof(NoResults))]
    public async Task AResultThatIsMissingOrCut_IsNoResult(string how)
    {
        var good = $$$"""{"line":"{{{Records.Line("data", 123456789, 3)}}}"}""";
        var job = Add("departing", "move-", good);
        var name = job["metadata"]!["name"]!.GetValue<string>();
        Assert.NotNull((await Read()).Single().Result);
        var pod = _pods[0]!.AsObject();
        var owner = pod["metadata"]!["ownerReferences"]![0]!.AsObject();
        var state = pod["status"]!["containerStatuses"]![0]!["state"]!.AsObject();
        void Says(string? text) => state["terminated"]!["message"] = text;
        switch (how)
        {
            case "no Pod": _pods.Clear(); break;
            case "a Pod of another Job": (owner["name"], owner["uid"]) = ("move-acme--out-1", "uid-9"); break;
            case "a Pod of the Job before, of the same name": owner["uid"] = "uid-9"; break;
            case "a Pod that only names the Job": owner.Remove("controller"); break;
            case "two Pods succeeded": AddPod(name, "uid-0", good, 0); break;
            case "still running": state.Clear(); state["running"] = new JsonObject(); break;
            case "no message": state["terminated"]!.AsObject().Remove("message"); break;
            case "empty": Says(""); break;
            case "cut": Says(good[..^3]); break;
            case "two lines": Says("a warning\n" + good); break;
            case "not JSON": Says("done"); break;
            case "a list": Says($"[{good}]"); break;
            case "an unknown field": Says(good.Replace("{", "{\"more\":1,")); break;
            case "a field twice": Says(good.Replace("{", "{\"line\":\"x\",")); break;
            case "a number for a text": Says("""{"line":1}"""); break;
        }

        var read = Assert.Single(await Read());

        Assert.Null(read.Result);
        // And the rules take none for an answer.
        var departing = new Tenant("acme", "A", "prod", "standard", "in-cluster", TenantStates.Departing, 3, DateTimeOffset.UtcNow)
        {
            HubMove = new HubMove { Stop = 123456789, ArrivalGeneration = 5, ArrivalKey = Records.Key, EncryptedColumns = "" },
        };
        Assert.Equal(ResultKind.Conflict, TenantRules.CopiedOf(departing, MadeIn.Stop(123456789), Records.Arrival(5), [read], Records.A).Refused!.Kind);
        _pods.Clear();
        AddPod(name, "uid-0", good, 0);
        Assert.Null(TenantRules.CopiedOf(departing, MadeIn.Stop(123456789), Records.Arrival(5), await Read(), Records.A).Refused);
        Assert.NotNull(TenantRules.CopiedOf(departing with { HubMove = departing.HubMove! with { Stop = 123456790 } }, MadeIn.Stop(123456790), Records.Arrival(5), await Read(), Records.A).Refused);
        Assert.NotNull(TenantRules.CopiedOf(departing with { Generation = 4 }, MadeIn.Stop(123456789), Records.Arrival(5), await Read(), Records.A).Refused);
    }

    [Fact]
    public async Task AJobThatDidNotSucceed_HasNoResult_OnlyItsReason_OfTheLastTry()
    {
        var job = Add("departing", "move-", """{"line":"x"}""", succeeded: false);
        Assert.Null((await Read()).Single().Result); // a result beside a failure does not count
        var name = job["metadata"]!["name"]!.GetValue<string>();
        AddPod(name, "uid-0", """{"refused":"2 sessions left"}""", 1, "2026-12-25T09:10:00Z");
        AddPod(name, "uid-0", """{"refused":"3 sessions left","line":"x"}""", 1, "2026-12-25T09:05:00Z");

        var read = (await Read()).Single();
        Assert.Equal((false, false, new MoveJobResult(Refused: "2 sessions left")), (read.Succeeded, read.Counts, read.Result));

        // Still trying: no condition yet, and the reason of the try before is shown.
        job["status"]!.AsObject().Remove("conditions");
        Assert.Equal((false, "2 sessions left"), ((await Read()).Single().Succeeded, (await Read()).Single().Result!.Refused));
        // Both conditions: nobody can tell.
        job["status"]!["conditions"] = new JsonArray(new JsonObject { ["type"] = "Complete", ["status"] = "True" }, new JsonObject { ["type"] = "Failed", ["status"] = "True" });
        Assert.False((await Read()).Single().Succeeded);
    }

    [Theory]
    [InlineData("generation", "05")]
    [InlineData("generation", "+5")]
    [InlineData("generation", null)]
    [InlineData("stop", "0123456789")]
    [InlineData("stop", "x")]
    public async Task ANumberThatCannotBeRead_IsNone(string label, string? value)
    {
        var labels = Add("departing", "move-", """{"line":"x"}""")["metadata"]!["labels"]!.AsObject();
        labels.Remove("tenant.cad/" + label);
        if (value is not null)
        {
            labels["tenant.cad/" + label] = value;
        }
        var read = (await Read()).Single();
        Assert.Null(label == "stop" ? read.Number : read.Generation);
    }

    [Fact]
    public async Task AnAnswerThatIsNoList_StopsTheStep()
    {
        Add("departing", "move-", """{"line":"x"}""");
        _api.Continue = "more";
        await Assert.ThrowsAsync<InvalidOperationException>(Read);
        _api.Continue = null;
        _api.Status = HttpStatusCode.Forbidden;
        await Assert.ThrowsAsync<InvalidOperationException>(Read);
    }

    // ---- the build

    [Fact]
    public async Task TheBuild_IsThatOfTheLastSync_OfTheTenantsOwnApplication()
    {
        Task<string?> Build() => _cluster.BuildAsync("acme", CancellationToken.None);
        Assert.Equal(Records.Build, await Build());
        foreach (var other in new[] { null, App(project: "default"), App(chart: "1.6.1") })
        {
            _app = other;
            Assert.Null(await Build());
        }
    }

    /// <summary>The product's own Application. One that only renders nothing any more, or took over living objects, is in sync and has no history.</summary>
    private static JsonObject ProductApp(string sync = "Synced", string? chart = null, string project = "products", bool history = false)
    {
        var app = App(sync, project: project, name: "tenant-acme--product");
        app["status"]!["sync"]!["revisions"]![1] = chart ?? Records.Build;
        app["status"]!["sync"]!["comparedTo"] = new JsonObject { ["sources"] = app["spec"]!["sources"]!.DeepClone() };
        if (!history)
        {
            app["status"]!.AsObject().Remove("history");
        }
        return app;
    }

    [Fact]
    public async Task WhereTheProductIsApart_TheBuildIsThatOfItsOwnApplication_AlsoWithoutHistory()
    {
        Task<string?> Build() => _cluster.BuildAsync("acme", CancellationToken.None);
        _options.ProductsProject = "products";
        Assert.Null(await Build()); // the platform's Application holds no product here, whatever it says

        _product = ProductApp();
        Assert.Equal(Records.Build, await Build());
        _product = ProductApp("OutOfSync", chart: "sha256:" + new string('9', 64), history: true);
        Assert.Equal(Records.Build, await Build()); // that of the last sync
        foreach (var other in new[] { ProductApp(project: "tenants"), ProductApp(chart: "1.6.1"), ProductApp("OutOfSync") })
        {
            _product = other;
            Assert.Null(await Build());
        }
    }

    [Fact]
    public async Task WhereTheProductIsApart_NothingOfAMoveIsGone_BeforeBothPartsAreApplied()
    {
        _options.ProductsProject = "products";
        var row = Return();
        RemovalJob();
        Task<bool?> OldCopy() => _cluster.OldCopyIsGoneAsync(row, CancellationToken.None);
        Assert.Null(await OldCopy()); // no second Application
        foreach (var product in new[] { ProductApp("OutOfSync"), ProductApp(project: "tenants") })
        {
            _product = product;
            Assert.NotEqual(true, await OldCopy());
        }
        _product = ProductApp();
        _product["status"]!["conditions"] = new JsonArray(new JsonObject { ["type"] = "ComparisonError", ["message"] = "unsigned" });
        Assert.False(await OldCopy());
        _product = ProductApp();
        Assert.True(await OldCopy());

        row = Return(prepared: false);
        Add("refused", "provision-", null);
        Assert.True(await _cluster.ArrivalIsGoneAsync(row, CancellationToken.None));
        _product = ProductApp("OutOfSync");
        Assert.False(await _cluster.ArrivalIsGoneAsync(row, CancellationToken.None));
    }

    // ---- what is gone

    private Tenant Return(bool prepared = true)
    {
        var row = new Tenant("acme", "A", "prod", "standard", "in-cluster", prepared ? TenantStates.Arriving : TenantStates.Refused, 5, DateTimeOffset.UtcNow)
        {
            HubMove = new HubMove { Hub = Records.B, HubGeneration = 4, Build = prepared ? Records.Build : null, OldCopy = prepared, EncryptedColumns = "", Before = new DepartedBefore(1, Records.B, 4, "x", 7, ClosedMarks.None, null) },
        };
        _files.Text = GitCliWriter.Render(OutboxProcessor.SpecOf(row));
        return row;
    }

    private void RemovalJob(int generation = 5, bool keepsTheKey = true, bool succeeded = true)
    {
        var job = Add(keepsTheKey ? "prepared-old-copy" : "departed-purge", "provision-", null, succeeded);
        job["metadata"]!["labels"]!["tenant.cad/generation"] = $"{generation}";
    }

    [Fact]
    public async Task TheOldCopy_IsGone_WhenItsJobSucceeded_AndArgoCdIsAtThisVeryFile()
    {
        var row = Return();
        Task<bool?> Gone() => _cluster.OldCopyIsGoneAsync(row, CancellationToken.None);
        Assert.False(await Gone()); // no Job yet
        RemovalJob(generation: 3);
        RemovalJob(succeeded: false);
        RemovalJob(keepsTheKey: false); // an ordinary purge
        Assert.False(await Gone());
        RemovalJob();
        Assert.True(await Gone());

        foreach (var app in new[] { App(sync: "OutOfSync"), App(health: "Progressing"), App(phase: "Running") })
        {
            _app = app;
            Assert.False(await Gone());
        }
        foreach (var app in new[] { null, App(project: "default") })
        {
            _app = app;
            Assert.Null(await Gone());
        }
        _app = App();
        _files.Text = _files.Text!.Replace("oldCopy: true\n", "");
        Assert.False(await Gone()); // Argo CD compared another file
    }

    [Fact]
    public async Task ARefusedArrival_IsGone_WithItsPair_AndWithItsDatabaseIfItHadOne()
    {
        var row = Return(prepared: false);
        Task<bool?> Gone() => _cluster.ArrivalIsGoneAsync(row, CancellationToken.None);
        Assert.False(await Gone());
        Add("refused", "provision-", null);
        Assert.True(await Gone()); // it was only prepared

        // It had a database: that goes first, and until then nobody says that the arrival is gone.
        row = row with { HubMove = row.HubMove! with { Build = Records.Build, OldCopy = true, CopiedStop = 9 } };
        _files.Text = GitCliWriter.Render(OutboxProcessor.SpecOf(row));
        Assert.EndsWith($"move: \"refused\"\noldCopy: true\nstop: 7\narrivalChart: \"{Records.Build}\"\n", _files.Text);
        Assert.False(await Gone());
        Assert.False(await _cluster.OldCopyIsGoneAsync(row, CancellationToken.None));
        RemovalJob();
        Assert.True(await _cluster.OldCopyIsGoneAsync(row, CancellationToken.None));
        Assert.False(await Gone());
    }

    /// <summary>The service as it starts in a pod: the observer brings the reader, and the moves have it.</summary>
    [Fact]
    public void WithTheObserver_TheServiceReadsTheCluster()
    {
        var started = new List<Type>();
        using var app = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (var (name, value) in new (string, string)[]
            {
                ("Auth:SigningKey", new TestTokens().KeyBase64), ("Auth:Issuer", TestTokens.Issuer), ("Auth:Audience", TestTokens.Audience), ("Placement:StandardCluster", "pool-a"),
                ("ConnectionStrings:Registry", "Host=192.0.2.1;Timeout=1"), ("GitOps:Remote", "unused"), ("GitOps:WorkDir", "unused"), ("GitOps:SigningKey", new string('A', 40)), ("Observer:Enabled", "true"), ("Observer:ProductsProject", "products"),
                ("Moves:Hub", Records.A), ("Moves:OnboardsFirst", Records.A), ("Moves:SigningKey", HubInMemory.KeyOf(Records.A)), ("Moves:EmergencyKey", HubInMemory.EmergencyKey), ("Moves:GnupgHome", "unused"),
                ("Moves:StoreRemote", "unused"), ("Moves:StoreWorkDir", "unused"), ("Moves:Peers:0:Name", Records.B), ("Moves:Peers:0:Fingerprint", HubInMemory.KeyOf(Records.B)),
            })
            {
                b.UseSetting(name, value);
            }
            b.ConfigureTestServices(services =>
            {
                started = services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Assembly == typeof(Program).Assembly).Select(d => d.ImplementationType!).ToList();
                services.RemoveAll<IHostedService>(); // nothing starts: only how the parts are put together
                services.AddSingleton(new KubernetesApi(new HttpClient(), _ => Task.FromResult("t")));
            });
        });

        Assert.IsType<KubernetesMoveCluster>(app.Services.GetRequiredService<IMoveCluster>());
        Assert.NotNull(app.Services.GetRequiredService<TenantObserver>());
        // Before anything that writes, the service looks whether its rows fit the setting.
        Assert.Equal(typeof(ProductLayoutCheck), started[0]);
        Assert.Contains(typeof(OutboxWorker), started);
        Assert.Equal(new ProductLayout(Apart: true), app.Services.GetRequiredService<ProductLayout>());
    }

    /// <summary>
    /// With the logins of the releases (ADR 0014) too: the Job that removes them stands last, so Synced, Healthy and Succeeded say nothing of it.
    /// Of a return, prepared or given up, and of a refused arrival with a database of its own. Afterwards the file names no login any more.
    /// </summary>
    [Theory]
    [InlineData("prepared")]
    [InlineData("given up")]
    [InlineData("refused")]
    public async Task ACopyWithLogins_IsGone_OnlyWhenItsJobSucceeded(string what)
    {
        var row = Return(prepared: what == "prepared") with { Logins = ["1.8"] };
        var before = row.HubMove!.Before! with { Logins = ["1.5"], LoginsLeave = ["1.4"] };
        row = row with { HubMove = row.HubMove with { OldCopy = true, Before = before, Build = what == "given up" ? null : Records.Build } };
        _files.Text = GitCliWriter.Render(OutboxProcessor.SpecOf(row));
        Assert.Contains(what == "refused" ? "logins: [\"1.8\"]\n" : "logins: [\"1.5\"]\nloginsLeave: [\"1.4\"]\n", _files.Text);

        Assert.False(await _cluster.OldCopyIsGoneAsync(row, CancellationToken.None));
        RemovalJob(succeeded: false);
        Assert.False(await _cluster.OldCopyIsGoneAsync(row, CancellationToken.None));
        RemovalJob();
        Assert.True(await _cluster.OldCopyIsGoneAsync(row, CancellationToken.None));

        var gone = TenantRules.Apply(row, TenantRules.OldCopySeenGone(row, true), DateTimeOffset.UtcNow);
        Assert.DoesNotContain("logins", GitCliWriter.Render(OutboxProcessor.SpecOf(gone)));
    }
}
