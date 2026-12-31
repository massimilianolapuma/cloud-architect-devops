using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Observer;

namespace TenantManager.Tests.Observer;

/// <summary>
/// The one write of the service on the cluster: the request that starts a sync (PG-D11). What the
/// admission policy of the chart allows is this request and no other, so its shape is fixed here.
/// </summary>
public sealed class KubernetesSyncStarterTests
{
    private readonly Handler _handler = new();

    private sealed class Handler : HttpMessageHandler
    {
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        public List<(HttpMethod Method, string Path, string? Type, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Content?.Headers.ContentType?.MediaType,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Answer) { Content = new StringContent("{}") };
        }
    }

    private static LimitedSync Suspension()
    {
        var tenant = new Tenant("acme", "Acme", TenantEnvironments.Prod, Tiers.Premium, "pool-a", TenantStates.Suspended, 1, DateTimeOffset.UtcNow);
        var app = ApplicationState.Parse(JsonDocument.Parse("""
            {
              "metadata": {"name": "tenant-acme", "resourceVersion": "4711"},
              "spec": {
                "sources": [{"path": "charts/tenant"}, {"ref": "tenants"}],
                "syncPolicy": {"syncOptions": ["RespectIgnoreDifferences=true"], "retry": {"limit": 10, "refresh": true, "backoff": {"duration": "10s"}}}
              },
              "status": {"sync": {"status": "OutOfSync", "revisions": ["p2", "t2"]}, "operationState": {"phase": "Succeeded"}}
            }
            """).RootElement);
        return LimitedSync.For(tenant, app, GitCliWriter.Render(OutboxProcessor.SpecOf(tenant)))!;
    }

    private KubernetesSyncStarter Starter() =>
        new(new KubernetesApi(new HttpClient(_handler) { BaseAddress = new Uri("https://api.invalid/") }, _ => Task.FromResult("token")),
            new ObserverOptions { ArgoNamespace = "argocd" });

    [Fact]
    public async Task Start_PatchesTheOperationOnly_WithTheComparedRevisions_OnTheApplicationAsRead()
    {
        Assert.True(await Starter().StartAsync(Suspension(), CancellationToken.None));

        var (method, path, type, body) = Assert.Single(_handler.Requests);
        Assert.Equal((HttpMethod.Patch, "/apis/argoproj.io/v1alpha1/namespaces/argocd/applications/tenant-acme", "application/merge-patch+json"), (method, path, type));
        var patch = JsonNode.Parse(body)!.AsObject();
        Assert.Equal(["metadata", "operation"], patch.Select(p => p.Key).ToArray());
        Assert.Equal("""{"resourceVersion":"4711"}""", patch["metadata"]!.ToJsonString());
        var operation = patch["operation"]!.AsObject();
        Assert.Equal("""{"username":"tenant-manager"}""", operation["initiatedBy"]!.ToJsonString());
        Assert.Equal("""{"prune":true,"revisions":["p2","t2"],"syncOptions":["RespectIgnoreDifferences=true"]}""", operation["sync"]!.ToJsonString());
        // Without `refresh`: a retry must not take a newer commit, which could be a resume.
        Assert.Equal("""{"limit":10,"backoff":{"duration":"10s"}}""", operation["retry"]!.ToJsonString());
    }

    [Fact]
    public async Task Start_WhenTheApplicationChangedInBetween_StartsNothing()
    {
        _handler.Answer = HttpStatusCode.Conflict;

        Assert.False(await Starter().StartAsync(Suspension(), CancellationToken.None));
    }

    [Fact]
    public async Task Start_Refused_IsAnError()
    {
        _handler.Answer = HttpStatusCode.Forbidden;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Starter().StartAsync(Suspension(), CancellationToken.None));
    }
}
