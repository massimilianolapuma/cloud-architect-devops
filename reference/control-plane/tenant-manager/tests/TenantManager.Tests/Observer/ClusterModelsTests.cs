using System.Text.Json;
using TenantManager.Api.Observer;

namespace TenantManager.Tests.Observer;

/// <summary>
/// What the observer reads from an Argo CD Application and from the provisioning Job, parsed
/// from the shape seen on the test bed (Argo CD v3.6.4, a multi-source Application).
/// </summary>
public sealed class ClusterModelsTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    private const string App = """
        {
          "metadata": {"name": "tenant-acme", "creationTimestamp": "2026-12-07T22:10:30Z"},
          "status": {
            "sync": {"status": "Synced", "revisions": ["23b2841f", "476ea7d0"]},
            "health": {"status": "Healthy"},
            "operationState": {
              "phase": "Succeeded",
              "message": "successfully synced (all tasks run)",
              "finishedAt": "2026-12-07T22:11:07Z",
              "operation": {"sync": {"revisions": ["23b2841f", "476ea7d0"]}},
              "syncResult": {"revisions": ["23b2841f", "476ea7d0"]}
            }
          }
        }
        """;

    [Fact]
    public void Application_Parse_ReadsSyncHealthAndOperation()
    {
        var app = ApplicationState.Parse(Json(App));

        Assert.Equal(DateTimeOffset.Parse("2026-12-07T22:10:30Z"), app.CreatedAt);
        Assert.False(app.Deleting);
        Assert.Equal("Synced", app.SyncStatus);
        Assert.Equal(["23b2841f", "476ea7d0"], app.SyncRevisions);
        Assert.Equal("Healthy", app.Health);
        Assert.Equal("Succeeded", app.OperationPhase);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T22:11:07Z"), app.OperationFinishedAt);
        Assert.Equal(["23b2841f", "476ea7d0"], app.OperationRevisions);
    }

    // Shape of `kubectl get application -o json` of a tenant with the product as a source (ADR 0012).
    private const string FourSources = """
        {
          "metadata": {"name": "tenant-acme", "creationTimestamp": "2026-12-23T18:00:00Z", "resourceVersion": "4711"},
          "spec": {
            "project": "tenants",
            "destination": {"name": "in-cluster", "namespace": "tenant-acme"},
            "syncPolicy": {"syncOptions": ["RespectIgnoreDifferences=true"],
              "retry": {"limit": 10, "refresh": true, "backoff": {"duration": "10s", "factor": 2, "maxDuration": "2m"}}},
            "sources": [{"path": "charts/tenant", "helm": {"releaseName": "tenant"}}, {"repoURL": "oci://r/charts/product", "helm": {"releaseName": "product"}}, {"ref": "tenants"}, {"ref": "releases"}]
          },
          "status": {
            "sync": {"status": "OutOfSync", "revisions": ["p2", "sha256:new", "t2", "r2"]},
            "health": {"status": "Healthy"},
            "history": [
              {"id": 0, "deployedAt": "2026-12-23T18:01:00Z", "revisions": ["p1", "sha256:empty", "t1", "r1"],
               "sources": [{"helm": {"releaseName": "tenant"}}, {"helm": {"releaseName": "product"}}, {"ref": "tenants"}, {"ref": "releases"}]},
              {"id": 1, "deployedAt": "2026-12-23T18:05:00Z", "revisions": ["p1", "sha256:old", "t1", "r1"],
               "sources": [{"helm": {"releaseName": "tenant"}}, {"helm": {"releaseName": "product"}}, {"ref": "tenants"}, {"ref": "releases"}]}
            ],
            "operationState": {"phase": "Running", "message": "Sync operation blocked by sync window", "operation": {"sync": {}}}
          }
        }
        """;

    [Fact]
    public void Application_Parse_TellsTheSourcesApartByTheirName_NotByTheirPlace()
    {
        var app = ApplicationState.Parse(Json(FourSources));

        Assert.Equal("t2", app.TenantsRevision);
        Assert.Equal(("sha256:old", DateTimeOffset.Parse("2026-12-23T18:05:00Z")), (app.Product!.Chart, app.Product.DeployedAt));
        Assert.Equal(("tenant-acme", "4711", "tenants"), (app.Name, app.ResourceVersion, app.Project));
        Assert.Equal(("in-cluster", null, "tenant-acme"), (app.DestinationName, app.DestinationServer, app.DestinationNamespace));
        Assert.Equal(["RespectIgnoreDifferences=true"], app.SyncOptions);
        Assert.True(app.OperationRunning);
        Assert.True(app.BlockedByWindow);
    }

    /// <summary>The second Application of a tenant; <paramref name="compared"/>: what Argo CD compared, <paramref name="wanted"/>: what its spec says.</summary>
    private static ApplicationState OfAProduct(string sync, string compared, string wanted, string? synced = null, string conditions = "[]")
    {
        const string Rest = """{"ref": "tenants"}, {"ref": "releases"}""";
        var history = synced is null ? "" : $$""", "history": [{"deployedAt": "2026-12-26T08:30:00Z", "revisions": ["{{synced}}", "t1", "r1"], "sources": [{"helm": {"releaseName": "product"} }, {{Rest}}]}]""";
        return ApplicationState.Parse(Json($$"""
            {
              "metadata": {"name": "tenant-acme--product", "creationTimestamp": "2026-12-26T08:00:00Z"},
              "spec": {"project": "products", "sources": [{"targetRevision": "{{wanted}}", "helm": {"releaseName": "product"} }, {{Rest}}]},
              "status": {
                "reconciledAt": "2026-12-26T09:00:00Z", "conditions": {{conditions}}, "health": {"status": "Healthy"},
                "sync": {"status": "{{sync}}", "revisions": ["{{compared}}", "t2", "r2"],
                  "comparedTo": {"sources": [{"targetRevision": "{{compared}}", "helm": {"releaseName": "product"} }, {{Rest}}]} }{{history}}
              }
            }
            """));
    }

    /// <summary>An Application that renders nothing is in sync from its first comparison and never has a sync (T4): its history says nothing.</summary>
    [Fact]
    public void Application_Parse_ASyncedApplicationWithoutHistory_HasTheChartThatWasCompared()
    {
        var app = OfAProduct("Synced", "sha256:empty", "sha256:empty");

        Assert.Equal(new ProductDeployment("sha256:empty", DateTimeOffset.Parse("2026-12-26T08:00:00Z")), app.Product);
        Assert.Equal(("sha256:empty", DateTimeOffset.Parse("2026-12-26T09:00:00Z"), "t2"), (app.WantedChart, app.ReconciledAt, app.TenantsRevision));
        Assert.Null(app.Error);
    }

    [Theory]
    [InlineData("Synced", "sha256:new", "sha256:new", "sha256:new", "2026-12-26T08:30:00Z")]
    [InlineData("Synced", "sha256:new", "sha256:old", "sha256:new", "2026-12-26T08:00:00Z")] // the history is of another chart: its hour is not this one's
    [InlineData("OutOfSync", "sha256:new", "sha256:old", "sha256:old", "2026-12-26T08:30:00Z")]
    [InlineData("Unknown", "sha256:new", "sha256:old", "sha256:old", "2026-12-26T08:30:00Z")]
    [InlineData("OutOfSync", "sha256:new", null, null, null)]
    public void Application_Parse_OnlyWhatIsInSyncIsThere_OtherwiseTheLastSyncCounts(string sync, string compared, string? synced, string? chart, string? since)
    {
        var app = OfAProduct(sync, compared, "sha256:newer", synced);

        Assert.Equal(chart is null ? null : new ProductDeployment(chart, DateTimeOffset.Parse(since!)), app.Product);
        Assert.Equal("sha256:newer", app.WantedChart);
    }

    [Theory]
    [InlineData("ComparisonError", true)]
    [InlineData("InvalidSpecError", true)]
    [InlineData("OrphanedResourceWarning", false)]
    public void Application_Parse_TheTwoConditionsThatMakeTheStatusWorthless(string type, bool error)
    {
        var app = OfAProduct("Synced", "a", "a", conditions: $$"""[{"type": "{{type}}", "message": "signed with unallowed key"}]""");

        Assert.Equal(error ? $"{type}: signed with unallowed key" : null, app.Error);
    }

    [Fact]
    public void Application_Parse_AnOperationAskedForAndNotStarted_IsRunning()
    {
        var app = ApplicationState.Parse(Json("""{"metadata": {"name": "a"}, "operation": {"sync": {}}, "status": {"operationState": {"phase": "Succeeded"}}}"""));

        Assert.True(app.OperationRunning);
        Assert.False(app.BlockedByWindow);
        Assert.Null(app.Product);
        Assert.Null(app.TenantsRevision);
    }

    [Fact]
    public void Application_Parse_NewApplicationWithoutStatus()
    {
        var app = ApplicationState.Parse(Json("""{"metadata": {"creationTimestamp": "2026-12-07T22:10:30Z", "deletionTimestamp": "2026-12-07T22:12:00Z"}}"""));

        Assert.True(app.Deleting);
        Assert.Null(app.SyncStatus);
        Assert.Empty(app.SyncRevisions);
        Assert.Null(app.OperationPhase);
        Assert.Null(app.OperationFinishedAt);
    }

    [Fact]
    public void Application_Parse_SingleSourceRevision()
    {
        var app = ApplicationState.Parse(Json("""{"metadata": {"creationTimestamp": "2026-12-07T22:10:30Z"}, "status": {"sync": {"status": "OutOfSync", "revision": "abc"}}}"""));

        Assert.Equal(["abc"], app.SyncRevisions);
    }

    [Fact]
    public void Job_Parse_ReadsLabelsAndCompletion()
    {
        var job = JobState.Parse(Json("""
            {
              "metadata": {"name": "provision-acme", "uid": "u-1",
                "labels": {"tenant.cad/id": "acme", "tenant.cad/generation": "2", "tenant.cad/lifecycle": "purge", "tenant.cad/tier": "premium", "tenant.cad/move": "none"}},
              "status": {"succeeded": 1, "completionTime": "2026-12-07T22:10:57Z",
                "conditions": [{"type": "Complete", "status": "True"}]}
            }
            """));

        Assert.Equal("provision-acme", job.Name);
        Assert.Equal("2", job.Labels["tenant.cad/generation"]);
        Assert.True(job.Succeeded);
        Assert.False(job.Failed);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T22:10:57Z"), job.CompletedAt);
    }

    [Fact]
    public void Job_Parse_FailedCondition()
    {
        var job = JobState.Parse(Json("""
            {"metadata": {"name": "provision-acme", "uid": "u-2", "labels": {}},
             "status": {"failed": 4, "conditions": [{"type": "Failed", "status": "True", "reason": "BackoffLimitExceeded"}]}}
            """));

        Assert.False(job.Succeeded);
        Assert.True(job.Failed);
        Assert.Null(job.CompletedAt);
    }

    [Fact]
    public void Job_Parse_RunningJobIsNeitherSucceededNorFailed()
    {
        var job = JobState.Parse(Json("""{"metadata": {"name": "p", "uid": "u", "labels": {}}, "status": {"active": 1}}"""));

        Assert.False(job.Succeeded);
        Assert.False(job.Failed);
    }

    [Fact]
    public void Jobs_ParseList_ReadsEveryItem()
    {
        var jobs = JobState.ParseList(Json("""
            {"items": [
              {"metadata": {"name": "provision-acme-1a2b3c4d", "uid": "a", "labels": {"tenant.cad/generation": "1"}}, "status": {}},
              {"metadata": {"name": "provision-acme-5e6f7a8b", "uid": "b", "labels": {"tenant.cad/generation": "2"}}, "status": {}}
            ]}
            """));

        Assert.Equal(["provision-acme-1a2b3c4d", "provision-acme-5e6f7a8b"], jobs.Select(j => j.Name).ToArray());
    }

    [Fact]
    public void PersistentVolumes_OfANamespace_AreTheOnesClaimedThere()
    {
        var names = KubernetesClusterReader.VolumesClaimedIn(Json("""
            {"items": [
              {"metadata": {"name": "pv-1"}, "spec": {"claimRef": {"namespace": "tenant-globex", "name": "tenant-globex-1"}}},
              {"metadata": {"name": "pv-2"}, "spec": {"claimRef": {"namespace": "data", "name": "shared-1"}}},
              {"metadata": {"name": "pv-3"}, "spec": {}}
            ]}
            """), "tenant-globex");

        Assert.Equal(["pv-1"], names);
    }

    /// <summary>The provisioning Jobs decide that a tenant opens and that a purge is done. One that Argo CD did not make for the tenant is not among them.</summary>
    [Fact]
    public async Task AProvisioningJobThatSomebodyElseMade_IsNotRead()
    {
        static string Job(string name, string owner) => $$$"""{"metadata": {"name": "{{{name}}}", "namespace": "provisioning", "uid": "u", "annotations": {"argocd.argoproj.io/tracking-id": "{{{owner}}}"} } }""";
        var list = $$"""{"items": [{{Job("provision-acme-1", "tenant-acme:batch/Job:provisioning/provision-acme-1")}}, {{Job("provision-acme-2", "tenant-globex:batch/Job:provisioning/provision-acme-2")}}, {{Job("provision-acme-3", "")}}]}""";
        var api = new KubernetesApi(new HttpClient(new Fixed(list)) { BaseAddress = new Uri("https://api/") }, _ => Task.FromResult("t"));

        Assert.Equal("provision-acme-1", Assert.Single(await new KubernetesClusterReader(api, new ObserverOptions()).ProvisioningJobsAsync("acme", CancellationToken.None)).Name);
    }

    /// <summary>What has ended does not count; what nobody can tell counts, and a list that is not whole is none.</summary>
    [Theory]
    [InlineData("""{"metadata": {}, "items": []}""", 200, "")]
    [InlineData("""{"items": [{"metadata": {"name": "a"}, "status": {"phase": "Succeeded"}}, {"metadata": {"name": "b"}, "status": {"phase": "Failed"}}]}""", 200, "")]
    [InlineData("""{"items": [{"metadata": {"name": "a"}, "status": {"phase": "Running"}}, {"metadata": {"name": "b"}, "status": {"phase": "Pending"}}, {"metadata": {"name": "c"}, "status": {"phase": "Unknown"}}, {"metadata": {"name": "d"}}]}""", 200, "a b c d")]
    [InlineData("""{"metadata": {"continue": "more"}, "items": []}""", 200, null)]
    [InlineData("{}", 200, null)]
    [InlineData("[]", 200, null)]
    [InlineData("no JSON", 200, null)]
    [InlineData("""{"items": []}""", 403, null)]
    [InlineData("""{"items": []}""", 404, null)]
    [InlineData("""{"items": []}""", 500, null)]
    [InlineData("""{"items": []}""", 0, null)] // no answer at all
    public async Task TheLivingPods_OfANamespace(string body, int status, string? names)
    {
        var fixedAnswer = new Fixed(body, status);
        var api = new KubernetesApi(new HttpClient(fixedAnswer) { BaseAddress = new Uri("https://api/") }, _ => Task.FromResult("t"));

        var pods = await new KubernetesClusterReader(api, new ObserverOptions()).LivingPodsAsync("tenant-acme", CancellationToken.None);

        Assert.Equal(names, pods is null ? null : string.Join(' ', pods));
        Assert.Equal("/api/v1/namespaces/tenant-acme/pods", fixedAnswer.Asked);
    }

    /// <summary>The second Applications have a label of their own, so that whoever lists the tenants still finds one Application each.</summary>
    [Fact]
    public async Task TheApplicationsOfTheProducts_AreThoseOfTheirProject()
    {
        static string App(string project) => $$"""{"metadata": {"name": "tenant-{{project}}--product"}, "spec": {"project": "{{project}}"} }""";
        var answer = new Fixed($$"""{"items": [{{App("products")}}, {{App("default")}}]}""");
        var api = new KubernetesApi(new HttpClient(answer) { BaseAddress = new Uri("https://api/") }, _ => Task.FromResult("t"));

        var apps = await new KubernetesClusterReader(api, new ObserverOptions { ProductsProject = "products" }).ProductApplicationsAsync(CancellationToken.None);

        Assert.Equal("tenant-products--product", Assert.Single(apps).Name);
        Assert.Equal("/apis/argoproj.io/v1alpha1/namespaces/argocd/applications?labelSelector=tenant.cad%2Fproduct-of", answer.Asked);
    }

    private sealed class Fixed(string body, int status = 200) : HttpMessageHandler
    {
        public string? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked = request.RequestUri!.PathAndQuery;
            return status == 0 ? throw new HttpRequestException("no route") : Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body) });
        }
    }
}
