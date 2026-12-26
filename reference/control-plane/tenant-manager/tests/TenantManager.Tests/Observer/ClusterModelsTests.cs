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

    private sealed class Fixed(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
    }
}
