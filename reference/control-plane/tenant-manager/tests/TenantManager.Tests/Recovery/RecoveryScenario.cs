using System.Text.Json.Nodes;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.GitOps;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Recovery;

/// <summary>Two people who sign, in the keyring of the class.</summary>
public sealed class SignersFixture : IDisposable
{
    public SignersFixture()
    {
        Rita = Keys.GenerateKey("rita <rita@cad.local>");
        Sara = Keys.GenerateKey("sara <sara@cad.local>");
    }

    public SigningKeyFixture Keys { get; } = new();

    public string Rita { get; }

    public string Sara { get; }

    public void Dispose() => Keys.Dispose();
}

/// <summary>
/// A platform after a disaster, for one test: a registry, a real tenants repository, a cluster, a last
/// known list, an incident file, and two people who sign.
/// </summary>
internal sealed class RecoveryScenario : IDisposable
{
    private readonly SignersFixture _people;
    private readonly Dictionary<string, JsonObject> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _known = new(StringComparer.Ordinal);
    private readonly JsonArray _orders = [];
    private int _lists;

    public RecoveryScenario(SignersFixture people)
    {
        _people = people;
        Repo = new GitTestRepo(people.Keys);
        // The repository is never empty: another tenant, untouched, on every copy.
        Tenant("initech", "ready/1", file: "active/1", list: "ready/1", cluster: "active/1");
    }

    public InMemoryTenantRegistry Registry { get; } = new();

    public GitTestRepo Repo { get; }

    /// <summary>The cluster pool-a, where every tenant is, is declared lost.</summary>
    public bool StampLost { get; set; }

    public string Incident { get; set; } = "INC-1";

    public DateTimeOffset ListMadeAt { get; set; } = new(2026, 12, 24, 3, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<string, JsonObject> _onPoolB = new(StringComparer.Ordinal);

    /// <summary>The tenant's namespace on another cluster, which is alive.</summary>
    public void OnPoolB(string id, string lifecycle, int generation)
    {
        var before = _namespaces.Where(n => n.Key == id || n.Key == "database of " + id).ToList();
        Cluster(id, lifecycle, generation);
        foreach (var key in new[] { id, "database of " + id })
        {
            _onPoolB[key] = _namespaces[key];
            _namespaces.Remove(key);
        }
        foreach (var (key, was) in before)
        {
            _namespaces[key] = was;
        }
    }

    /// <summary>The cluster has nothing of the tenant any more.</summary>
    public void Vanish(string id)
    {
        _namespaces.Remove(id);
        _namespaces.Remove("database of " + id);
    }

    /// <summary>Only something without a generation is left of it.</summary>
    public void Leftover(string id) => _namespaces["left of " + id] = new JsonObject
    {
        ["kind"] = "DatabaseRole",
        ["metadata"] = new JsonObject { ["name"] = $"tenant-{id}", ["namespace"] = "data", ["labels"] = new JsonObject { ["tenant.cad/id"] = id } },
    };

    /// <summary>The login of a release on the shared server, as the tenant chart declares it.</summary>
    public void Login(string id, string release, bool ending = false)
    {
        var name = $"tenant-{id}--r-{release.Replace('.', '-')}";
        _namespaces[$"login of {id} {release}"] = Role(id, name, name + "-db", ending);
    }

    /// <summary>The owner's role, with the Secret of its password.</summary>
    public void OwnerRole(string id, string secret) => _namespaces["owner of " + id] = Role(id, $"tenant-{id}", secret);

    private static JsonObject Role(string id, string name, string secret, bool ending = false)
    {
        var metadata = new JsonObject { ["name"] = name, ["namespace"] = "data", ["labels"] = new JsonObject { ["tenant.cad/id"] = id } };
        if (ending)
        {
            metadata["deletionTimestamp"] = "2026-12-24T00:00:00Z";
        }
        return new JsonObject { ["kind"] = "DatabaseRole", ["metadata"] = metadata, ["spec"] = new JsonObject { ["passwordSecret"] = new JsonObject { ["name"] = secret } } };
    }

    /// <summary>Who says that this hub has taken part in no move; null: its record store is read.</summary>
    public string? NoMovesBy { get; set; } = "Bruno";

    /// <summary>The two who say that a record store that came back older has everything again.</summary>
    public IReadOnlyList<string> StoreBy { get; set; } = [];

    public string? RecordStoreOfTheList { get; set; }

    /// <summary>Reads the record store; null when none is configured.</summary>
    public Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<TenantManager.Api.Moves.MovesRead>>? Records { get; set; }

    public RestoredTo Restored { get; set; } = new("2026-12-24T02:55:00Z", "2026-12-24T02:55:00Z");

    public bool ListMissing { get; set; }

    /// <summary>The names of the keys in OpenBao; null: they were not read.</summary>
    public IReadOnlyList<string>? TransitKeys { get; set; }

    public Func<string, Task>? Step { get; set; }

    /// <summary>The product of a tenant has an Application of its own.</summary>
    public bool ProductApart { get; set; } = true;

    public void Dispose() => Repo.Dispose();

    public static Tenant Row(string id, string state, int generation) =>
        new(id, $"Tenant {id}", TenantEnvironments.Prod, Tiers.Standard, "pool-a", state, generation, DateTimeOffset.UtcNow.AddHours(-1));

    /// <summary>Puts a tenant in each copy, as <c>state/generation</c>; null: that copy does not know it.</summary>
    public void Tenant(string id, string? row = null, string? file = null, int offboard = 0, string? list = null, string? cluster = null, DateTimeOffset? purgeAfter = null)
    {
        static (string, int) Split(string s) => (s.Split('/')[0], int.Parse(s.Split('/')[1]));
        if (row is not null)
        {
            var (state, g) = Split(row);
            Registry.Seed(Row(id, state, g) with { PurgeAfter = purgeAfter });
            if (state is TenantStates.Suspended)
            {
                Registry.AddEvent(id, g, purgeAfter is null ? EventKinds.Suspended : EventKinds.OffboardingApproved, "somebody");
            }
        }
        if (offboard > 0)
        {
            Push(id, File(id, "purge", offboard));
            Repo.Remove(id, $"tenant({id}): offboard", _people.Keys.Fingerprint);
        }
        if (file is not null)
        {
            var (lifecycle, g) = Split(file);
            Push(id, File(id, lifecycle, g));
        }
        if (list is not null)
        {
            var (state, g) = Split(list);
            _known[id] = new JsonObject
            {
                ["id"] = id, ["displayName"] = $"Tenant {id}", ["env"] = "prod", ["tier"] = "standard", ["class"] = "customer",
                ["cluster"] = "pool-a", ["ring"] = "standard", ["state"] = state, ["generation"] = g,
                ["purge"] = "none", ["purgeNotBefore"] = null, ["data"] = "unmarked",
            };
        }
        if (cluster is not null)
        {
            var (lifecycle, g) = Split(cluster);
            Cluster(id, lifecycle, g);
        }
    }

    /// <summary>The list as the service writes it now, in place of what the test put together.</summary>
    public async Task MakeKnownList()
    {
        _known.Clear();
        foreach (var t in KnownList.Write(await Registry.SnapshotAsync(CancellationToken.None), DateTimeOffset.UtcNow)["tenants"]!.AsArray())
        {
            _known[t!["id"]!.GetValue<string>()] = t.DeepClone().AsObject();
        }
    }

    public void Known(string id, string field, JsonNode value) => _known[id][field] = value;

    /// <summary>The namespace, and the database that a tenant on a cluster has unless a test says otherwise.</summary>
    public void Cluster(string id, string lifecycle, int generation)
    {
        if (!_namespaces.ContainsKey(id))
        {
            Database(id, "present");
        }
        _namespaces[id] = Namespace(id, lifecycle, generation);
    }

    private static JsonObject Namespace(string id, string lifecycle, int generation) => new()
    {
        ["kind"] = "Namespace",
        ["metadata"] = new JsonObject
        {
            ["name"] = $"tenant-{id}", ["uid"] = $"uid-{id}",
            ["labels"] = new JsonObject
            {
                ["tenant.cad/id"] = id, ["tenant.cad/lifecycle"] = lifecycle, ["tenant.cad/generation"] = $"{generation}",
                ["tenant.cad/env"] = "prod", ["tenant.cad/tier"] = "standard",
            },
        },
    };

    /// <summary>The tenant's Database object on the shared cluster, applied as declared; null takes it away.</summary>
    public void Database(string id, string? ensure, bool applied = true)
    {
        _namespaces.Remove("database of " + id);
        if (ensure is not null)
        {
            _namespaces["database of " + id] = new JsonObject
            {
                ["kind"] = "Database",
                ["metadata"] = new JsonObject { ["name"] = $"tenant-{id}", ["namespace"] = "data", ["generation"] = 3, ["labels"] = new JsonObject { ["tenant.cad/id"] = id } },
                ["spec"] = new JsonObject { ["ensure"] = ensure },
                ["status"] = new JsonObject { ["applied"] = applied, ["observedGeneration"] = 3 },
            };
        }
    }

    public void Order(string id, int generation, string order, string? from = null, string by = "Bruno")
    {
        var entry = new JsonObject { ["tenant"] = id, ["generation"] = generation, ["order"] = order, ["by"] = by, ["at"] = "2026-12-24T10:00:00Z" };
        if (from is not null)
        {
            entry["from"] = from;
        }
        _orders.Add((JsonNode)entry);
    }

    public static string File(string id, string lifecycle, int generation, string tier = "standard", string? move = null, string cluster = "pool-a") => GitCliWriter.Render(new TenantSpec(
        id, "prod", generation, tier, "customer", cluster, "standard", Enum.Parse<Lifecycle>(lifecycle, ignoreCase: true), move));

    public void Push(string id, string content) => Repo.PushFromOtherClone($"tenants/{id}.yaml", content, _people.Keys.Fingerprint);

    public void PushUnsigned(string id, string content) => Repo.PushFromOtherClone($"tenants/{id}.yaml", content, null);

    public RecoveryInputs Inputs(bool acceptEmpty = false)
    {
        string Write(string name, JsonNode content)
        {
            var path = Path.Combine(Repo.Root, name);
            System.IO.File.WriteAllText(path, content.ToJsonString());
            return path;
        }
        JsonObject ListOf(Dictionary<string, JsonObject> objects) => new() { ["kind"] = "List", ["asked"] = new JsonArray(ClusterSnapshot.Asked.Select(k => (JsonNode?)k).ToArray()), ["items"] = new JsonArray(objects.Values.Select(n => (JsonNode?)n.DeepClone()).ToArray()) };
        var cluster = Write("cluster.json", ListOf(_namespaces));
        return new RecoveryInputs(
            Write("incident.json", new JsonObject { ["incident"] = Incident, ["orders"] = _orders.DeepClone() }),
            ListMissing ? null : Write("known.json", new JsonObject
            {
                ["madeAt"] = ListMadeAt.ToString("O"), ["recordStore"] = RecordStoreOfTheList, ["tenants"] = new JsonArray(_known.Values.Select(n => (JsonNode?)n.DeepClone()).ToArray()),
            }),
            new Dictionary<string, string?> { ["pool-a"] = StampLost ? null : cluster, ["pool-b"] = Write("pool-b.json", ListOf(_onPoolB)) },
            acceptEmpty, Restored, NoMovesBy) { StoreBy = StoreBy, TransitKeysFile = TransitKeys is null ? null : Write("transit.json", new JsonObject { ["kind"] = "TransitKeyNames", ["keys"] = new JsonArray(TransitKeys.Select(k => (JsonNode?)k).ToArray()) }) };
    }

    private RecoveryRun Run() => new(Registry, Repo.Options("recovery"), new RecoveryOptions
    {
        Enabled = true, Contact = "x", Signers = [new() { Name = "Rita", Fingerprint = _people.Rita }, new() { Name = "Sara", Fingerprint = _people.Sara }],
    }, TimeProvider.System, Records) { StepForTests = Step, ProductApart = ProductApart };

    public Task<Comparison> Compare() => Run().CompareAsync(Inputs(), CancellationToken.None);

    /// <summary>The comparison, and its list with two signatures.</summary>
    public async Task<(Comparison Comparison, string List, string[] Signatures)> CompareAndSign()
    {
        var comparison = await Compare();
        var list = Path.Combine(Repo.Root, $"list-{++_lists}.txt");
        await System.IO.File.WriteAllTextAsync(list, comparison.Text);
        return (comparison, list, [_people.Keys.Sign(list, _people.Rita), _people.Keys.Sign(list, _people.Sara)]);
    }

    public Task<Applied> Apply(string list, params string[] signatures) => Apply(Inputs(), list, signatures);

    public Task<Applied> Apply(RecoveryInputs inputs, string list, params string[] signatures) => Run().ApplyAsync(list, signatures, inputs, CancellationToken.None);

    /// <summary>Steps 11 and 12 without an incident.</summary>
    public async Task<Comparison> Recover()
    {
        var (comparison, list, signatures) = await CompareAndSign();
        await Apply(list, signatures);
        return comparison;
    }

    public Tenant? RowOf(string id) => Registry.GetAsync(id, CancellationToken.None).Result;

    public string? FileOf(string id) => Repo.FileAtHead($"tenants/{id}.yaml");

    /// <summary>Row and file together: <c>state/generation[ held/generation] | lifecycle/generation</c>.</summary>
    public string Now(string id)
    {
        var row = RowOf(id);
        var file = FileOf(id) is { } text ? TenantFile.Parse($"tenants/{id}.yaml", text).Voice : null;
        return $"{(row is null ? "none" : $"{row.State}/{row.Generation}{(row.HeldPurge is { } h ? $" held/{h.Generation}" : "")}")} | {(file is null ? "none" : $"{Judgement.Text(file.Says)}/{file.Generation}")}";
    }

    public static string Verdicts(Comparison c) =>
        string.Join("; ", c.Entries.Select(e => $"{e.Id} {e.Verdict.Kind}/{e.Verdict.Generation} keys[{string.Join(",", e.OldKeys)}]{(e.Undecided is null ? "" : " undecided")}"));

    /// <summary>The dates of the waiting purges, as the list prints them.</summary>
    public static string[] Dates(Comparison c) => c.Text.Split('\n').Where(l => l.StartsWith("  date", StringComparison.Ordinal)).ToArray();
}
