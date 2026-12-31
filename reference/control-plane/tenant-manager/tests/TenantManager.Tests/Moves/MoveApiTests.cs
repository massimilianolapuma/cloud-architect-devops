using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;
using TenantManager.Tests.GitOps;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Moves;

/// <summary>Keys of three hubs, of the two people with the emergency key, and of nobody.</summary>
public sealed class HubKeys : IDisposable
{
    private readonly SigningKeyFixture _keys = new();

    public HubKeys()
    {
        C = _keys.GenerateKey("site-c <c@cad.local>");
        Emergency = _keys.GenerateKey("emergency <emergency@cad.local>");
        Stranger = _keys.GenerateKey("stranger <stranger@cad.local>");
    }

    public string Home => _keys.GnupgHome;

    public string A => _keys.Fingerprint;

    public string B => _keys.OtherFingerprint;

    public string C { get; }

    public string Emergency { get; }

    public string Stranger { get; }

    public string Of(string hub) => hub == Records.A ? A : hub == Records.B ? B : C;

    /// <summary>What a person could do with a key: the text and a signature that is good.</summary>
    public string Sign(MoveRecord record, string? key = null) => new GnupgSeal(key ?? Of(record.Signer), Home).SignAsync(record.Render(), CancellationToken.None).Result;

    public void Dispose() => _keys.Dispose();
}

/// <summary>
/// N4: the moves over HTTP. Two real services with real signatures; the registry and the store are in memory and
/// the cluster is a stand-in. P6 and P7 of the proof: nobody needs the script, so every request goes straight to an
/// API, and beside each refusal the right request passes.
/// </summary>
public sealed class MoveApiTests : IClassFixture<HubKeys>, IDisposable
{
    private readonly HubKeys _keys;
    private readonly Site _a;
    private readonly Site _b;
    private readonly string _root = Directory.CreateTempSubdirectory("tmmoves").FullName;

    public MoveApiTests(HubKeys keys)
    {
        _keys = keys;
        _a = new Site(keys, Records.A);
        _b = new Site(keys, Records.B);
    }

    public void Dispose()
    {
        _a.Dispose();
        _b.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    // ---- the tools of the tests

    /// <summary>One hub: the whole service, its registry, its store and what its cluster says.</summary>
    internal sealed class Site(HubKeys keys, string name, string? gitStore = null, bool cluster = true, bool configured = true, bool unknownHead = false, TimeProvider? clock = null, bool logins = true) : WebApplicationFactory<Program>
    {
        private readonly TestTokens _tokens = new();

        public string Name => name;

        public InMemoryTenantRegistry Registry { get; } = new();

        public InMemoryRecordStore Store { get; } = new();

        public StandInCluster Cluster { get; } = new();

        public Tenant? Row(string id = "acme") => Registry.GetAsync(id, CancellationToken.None).Result;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Auth:SigningKey", _tokens.KeyBase64);
            builder.UseSetting("Auth:Issuer", TestTokens.Issuer);
            builder.UseSetting("Auth:Audience", TestTokens.Audience);
            builder.UseSetting("Placement:StandardCluster", "pool-" + name[^1]);
            builder.UseSetting("Observer:ProductsProject", "products");
            builder.UseSetting("Logins:Enabled", logins ? "true" : "false");
            if (configured)
            {
                builder.UseSetting("Moves:Hub", name);
                builder.UseSetting("Moves:OnboardsFirst", Records.A);
                builder.UseSetting("Moves:SigningKey", keys.Of(name));
                builder.UseSetting("Moves:EmergencyKey", keys.Emergency);
                builder.UseSetting("Moves:GnupgHome", keys.Home);
                builder.UseSetting("Moves:StoreRemote", gitStore ?? "unused");
                builder.UseSetting("Moves:StoreWorkDir", (gitStore ?? "unused") + "-clone");
                var peer = name == Records.A ? Records.B : Records.A;
                builder.UseSetting("Moves:Peers:0:Name", peer);
                builder.UseSetting("Moves:Peers:0:Fingerprint", keys.Of(peer));
            }
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITenantRegistry>();
                services.AddSingleton<ITenantRegistry>(Registry);
                services.AddSingleton(clock ?? new HubInMemory.FirstDay());
                if (gitStore is null)
                {
                    services.RemoveAll<IRecordStore>();
                    services.AddSingleton<IRecordStore>(Store);
                }
                if (cluster)
                {
                    services.AddSingleton<IMoveCluster>(Cluster);
                }
                if (unknownHead)
                {
                    services.AddSingleton<IRepositoryHeads>(Registry);
                    services.AddSingleton<ITenantRepository>(new SomeHead(() => Head));
                }
            });
        }

        /// <summary>Settings as after a new start of the service.</summary>
        public void Settle(Action<MoveOptions> change, bool valid = true)
        {
            var options = Services.GetRequiredService<MoveOptions>();
            change(options);
            if (valid)
            {
                options.Validate();
            }
        }

        /// <summary>Three hubs at once. The settings refuse it; the rules for it stay as a net under them.</summary>
        public Site WithThreeHubs()
        {
            Settle(o => o.Peers = [.. new[] { Records.A, Records.B, Records.C }.Where(h => h != name).Select(h => new MovePeer { Name = h, Fingerprint = keys.Of(h) })], valid: false);
            return this;
        }

        public HttpClient As(string role = "operator", string who = "omar")
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.For(role, who));
            return client;
        }

        public Task<HttpResponseMessage> Post(string path, object? body = null, string role = "operator", string who = "omar") => As(role, who).PostAsJsonAsync(path, body ?? new { });

        public async Task<JsonElement> Tenant(string id = "acme") => await ContractTests.Json(await As("reader").GetAsync($"/tenants/{id}"));

        /// <summary>What the observer writes once the cluster is as the file says.</summary>
        public void Becomes(string state, string kind) => Assert.True(Registry.TransitionAsync(Row()!, state, null, kind, null, null, null, CancellationToken.None).Result);

        /// <summary>What the tenants repository answers, where the site has one; null: nothing.</summary>
        public RepositoryHead? Head { get; set; } = new(new string('f', 40), true, new Dictionary<string, string>());

        private sealed class SomeHead(Func<RepositoryHead?> head) : ITenantRepository
        {
            public Task<RepositoryHead> ReadHeadAsync(CancellationToken ct) => head() is { } there ? Task.FromResult(there) : throw new IOException("no answer");

            public Task<string?> FileAtAsync(string commit, string tenantId, CancellationToken ct) => Task.FromResult<string?>(null);
        }
    }

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> Says(HttpStatusCode code, Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(code == response.StatusCode, $"{(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("detail").GetString()!;
    }

    private static Task<string> Refused(Task<HttpResponseMessage> call) => Says(HttpStatusCode.Conflict, call);

    /// <summary>A refusal at a hub where the tenant is closed: the row is as it was, and its file lets no Pod and no login be.</summary>
    private static async Task<string> RefusedAndClosed(Site site, Task<HttpResponseMessage> call)
    {
        var (before, files) = (site.Row(), site.Store.Files.Count);
        var why = await Refused(call);
        Assert.Equal(before, site.Row());
        Assert.Equal(files, site.Store.Files.Count);
        var file = OutboxProcessor.SpecOf(site.Row()!);
        Assert.True(TenantRules.IsFileWord(file.Move) || file.Lifecycle == Lifecycle.Suspended);
        return why;
    }

    private static Tenant Ready(int generation = 1) => new("acme", "Acme test", "prod", "standard", "pool-a", TenantStates.Ready, generation, DateTimeOffset.UtcNow);

    private static object Plan(string from, int generation, string? build = null) =>
        new { from, sourceGeneration = generation, build = build ?? Records.Build, displayName = "Acme test", env = "prod", tier = "standard", @class = "customer", ring = "standard", encryptedColumns = Columns };

    private static readonly string[] Columns = ["public.orders.card"];

    /// <summary>A stop or a rehearsal, for the `arrival` of that generation.</summary>
    private static Task<HttpResponseMessage> Begin(Site at, int generation = 2, string what = "stop") => at.Post($"/tenants/acme/move/{what}", new { generation, encryptedColumns = Columns });

    private static Task<HttpResponseMessage> Bring(Site to, string? record) => to.Post("/move-records", new { record });

    private static async Task<string> Record(Site from, int generation, string last)
    {
        var response = await from.As("reader").GetAsync($"/move-records/acme/{generation}/{last}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task Carry(Site from, Site to, int generation, string last) => await Ok(Bring(to, await Record(from, generation, last)));

    /// <summary>Steps 1 and 2: the target prepares, and the source has the `arrival`.</summary>
    private static async Task<int> Prepare(Site from, Site to)
    {
        var generation = (await Ok(to.Post("/tenants/acme/move/arrival", Plan(from.Name, from.Row()!.Generation)))).GetProperty("generation").GetInt32();
        to.Cluster.MadeThePair(to.Row()!);
        await Ok(to.Post("/tenants/acme/move/arrival/record"));
        await Carry(to, from, generation, "arrival");
        return generation;
    }

    /// <summary>Steps 5 to 7: stop, files, and what the target's Job says of them.</summary>
    private static async Task StopAndCopy(Site from, Site to, int generation, string data = "data")
    {
        await Ok(Begin(from, generation));
        from.Cluster.RanAtTheSource(from.Row()!, data);
        var stop = from.Row()!.HubMove!.Stop;
        await Ok(from.Post("/tenants/acme/move/copied", new { to = to.Name, generation, stop }));
        await Carry(from, to, generation, $"copied-{stop}");
        to.Cluster.Loaded(to.Row()!, data);
    }

    private static async Task Depart(Site from, Site to, int generation)
    {
        await Ok(from.Post("/tenants/acme/move/departure", new { to = to.Name, generation }));
        await Carry(from, to, generation, "departure");
    }

    private static async Task<int> Move(Site from, Site to)
    {
        var generation = await Prepare(from, to);
        await StopAndCopy(from, to, generation);
        await Depart(from, to, generation);
        await Ok(to.Post("/tenants/acme/move/acceptance"));
        Assert.Equal(TenantStates.Provisioning, to.Row()!.State);
        await Carry(to, from, generation, "taken");
        to.Becomes(TenantStates.Ready, EventKinds.Ready);
        return generation;
    }

    /// <summary>Two offboarders agree to one arrival back, which removes the copy that is here.</summary>
    private static async Task AgreeToReturn(Site at, Site from)
    {
        var body = new { from = from.Name, sourceGeneration = from.Row()!.Generation };
        var asked = await Ok(at.Post("/tenants/acme/move/arrival/agreement", body, "offboarder", "rita"));
        Assert.Contains("lost also if the return is refused later", asked.GetProperty("note").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await at.Post("/tenants/acme/move/arrival/agreement", body, "offboarder", "rita")).StatusCode);
        await Ok(at.Post("/tenants/acme/move/arrival/agreement", body, "offboarder", "ada"));
    }

    /// <summary>The ordinary purge, once its date has come.</summary>
    private static void PurgeTheCopy(Site at)
    {
        at.Becomes(TenantStates.Deleting, EventKinds.PurgeStarted);
        at.Becomes(TenantStates.Deleted, EventKinds.Deleted);
    }

    // ---- the whole way

    [Fact]
    public async Task ATenantGoes_Returns_Goes_AndReturnsAgain()
    {
        _a.Registry.Seed(Ready());
        Assert.Equal(2, await Move(_a, _b));
        Assert.Contains("only a refusal", await Refused(_a.As().DeleteAsync("/tenants/acme/suspension")));

        foreach (var (from, to, generation) in new[] { (_b, _a, 3), (_a, _b, 4), (_b, _a, 5) })
        {
            Assert.Contains("two different offboarders", await Refused(to.Post("/tenants/acme/move/arrival", Plan(from.Name, from.Row()!.Generation))));
            await AgreeToReturn(to, from);
            Assert.Equal(generation, await Move(from, to));
            Assert.Equal((TenantStates.Departed, TenantStates.Ready), (from.Row()!.State, to.Row()!.State));
        }

        // Both stores have every record of every move, the same bytes, and no hub wrote in the other's.
        Assert.Equal(_a.Store.Files, _b.Store.Files);
        Assert.Equal(16, _a.Store.Files.Count);
        var ended = Assert.Single(_a.Registry.Events, e => e.Kind == EventKinds.ReturnAgreed && e.Generation == 1);
        Assert.Equal(("ada", "rita", Records.B), (ended.Subject, (string?)ended.Detail!["askedBy"], (string?)ended.Detail["from"]));
    }

    [Fact]
    public async Task TheSameWay_OnTwoGitStores_WithTheirHook()
    {
        var (one, two) = (Path.Combine(_root, "a.git"), Path.Combine(_root, "b.git"));
        ProviderMigration.InitStore(one, Records.A);
        ProviderMigration.InitStore(two, Records.B);
        using var a = new Site(_keys, Records.A, one);
        using var b = new Site(_keys, Records.B, two);
        a.Registry.Seed(Ready());

        await Move(a, b);

        using var read = new GitRecordStore(Records.B, two, Path.Combine(_root, "read"));
        Assert.Equal(["acme/2/arrival", "acme/2/copied-1", "acme/2/departure", "acme/2/taken"], await read.ListAsync(CancellationToken.None));
        Assert.Equal(TenantStates.Departed, a.Row()!.State);
    }

    // ---- P6, at the target

    [Fact]
    public async Task P6_TheTarget_TakesOnlyTheRightDeparture()
    {
        _a.Registry.Seed(Ready());
        var generation = await Prepare(_a, _b);
        await StopAndCopy(_a, _b, generation);
        Assert.Contains("no `departure`", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/acceptance")));

        await Ok(_a.Post("/tenants/acme/move/departure", new { to = Records.B, generation }));
        var file = await Record(_a, generation, "departure");
        var right = MoveRecord.Parse(file[..file.IndexOf("-----BEGIN", StringComparison.Ordinal)]);

        await RefusedAndClosed(_b, Bring(_b, file.Replace("closed: no", "closed: suspended"))); // one word changed
        Assert.Contains("counts with the key of site-a only", await RefusedAndClosed(_b, Bring(_b, _keys.Sign(right, _keys.B))));
        await RefusedAndClosed(_b, Bring(_b, _keys.Sign(right, _keys.Stranger)));
        Assert.Contains("counts with the key", await RefusedAndClosed(_b, Bring(_b, _keys.Sign(right, _keys.Emergency)))); // it is for one kind only
        await RefusedAndClosed(_b, Bring(_b, _keys.Sign(right with { Generation = 3 })));
        await RefusedAndClosed(_b, Bring(_b, _keys.Sign(right with { Target = Records.C }))); // of another hub
        await RefusedAndClosed(_b, Bring(_b, _keys.Sign(right with { Source = Records.C }, _keys.C)));
        Assert.Contains("not found", await Says(HttpStatusCode.NotFound, Bring(_b, _keys.Sign(right with { Tenant = "globex" }))));

        await Ok(Bring(_b, file));
        Assert.Equal(TenantStates.Arriving, _b.Row()!.State); // it is stored, and nobody has accepted it
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
        Assert.Equal(TenantStates.Provisioning, _b.Row()!.State);
    }

    public static TheoryData<string, string> WrongAtTheTarget => new()
    {
        { "another build", "ran build" },
        { "one value changed", "not those of the departure" },
        { "a field under the old key", "every encrypted field" },
        { "no Job", "no Job of mode `in`" },
        { "a Job that names other files", "loaded the files of the last `copied`" },
        { "no copied", "no `copied` of a stop" },
        { "a copied of a rehearsal", "no `copied` of a stop" },
    };

    [Theory]
    [MemberData(nameof(WrongAtTheTarget))]
    public async Task P6_TheTarget_AcceptsOnlyWhatItHas_ThenTheRightOnePasses(string wrong, string why)
    {
        _a.Registry.Seed(Ready());
        if (wrong == "another build")
        {
            _a.Cluster.Build = Records.OtherBuild;
        }
        var generation = await Prepare(_a, _b);
        await Ok(Begin(_a));
        _a.Cluster.RanAtTheSource(_a.Row()!, "data");
        await Ok(_a.Post("/tenants/acme/move/copied", new { to = Records.B, generation, stop = 1 }));
        if (wrong == "a copied of a rehearsal")
        {
            await Ok(Bring(_b, _keys.Sign(Records.CopiedInRehearsal())));
            _b.Cluster.Loaded(_b.Row()!, "data", source: Records.CopiedInRehearsal().Result);
        }
        else if (wrong != "no copied")
        {
            await Carry(_a, _b, generation, "copied-1");
        }
        switch (wrong)
        {
            case "one value changed": _b.Cluster.Loaded(_b.Row()!, "dataX"); break;
            case "a field under the old key": _b.Cluster.Loaded(_b.Row()!, "data", open: false); break;
            case "a Job that names other files": _b.Cluster.Loaded(_b.Row()!, "data", source: Records.Hash); break;
            case "another build": _b.Cluster.Loaded(_b.Row()!, "data"); break;
        }
        await Depart(_a, _b, generation);

        Assert.Contains(why, await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/acceptance")));

        if (wrong == "another build")
        {
            // The arrival names the wrong one: it ends, and another is prepared.
            await Ok(_b.Post("/tenants/acme/move/refusal"));
            await Carry(_b, _a, generation, "refused");
            await Ok(_a.Post("/tenants/acme/move/return"));
            Assert.Equal(TenantStates.Suspended, _a.Row()!.State);
            Assert.Equal(3, (await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1, Records.OtherBuild)))).GetProperty("generation").GetInt32());
            return;
        }
        if (wrong is "no copied" or "a copied of a rehearsal")
        {
            await Carry(_a, _b, generation, "copied-1");
        }
        _b.Cluster.Jobs.Clear();
        _b.Cluster.Loaded(_b.Row()!, "data");
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
        Assert.Equal(TenantStates.Provisioning, _b.Row()!.State);
    }

    // ---- P6, at the source

    public static TheoryData<string, string> WrongAtTheSource => new()
    {
        { "a Pod or a session left", "no Job of mode `out` has succeeded" },
        { "the lists of an earlier stop", "for stop 2" },
        { "the lists of a rehearsal", "no Job of mode `out`" },
        { "being offboarded", "not from suspended" },
        { "an open request", "rita asked to offboard" },
        { "no arrival", "no `arrival`" },
        { "a higher generation than the arrival", "no `arrival`" },
        { "no build", "which build" },
        { "no copied", "no `copied` of stop" },
    };

    [Theory]
    [MemberData(nameof(WrongAtTheSource))]
    public async Task P6_TheSource_SignsOnlyWhatIsClosed_ThenTheRightOnePasses(string wrong, string why)
    {
        _a.Registry.Seed(Ready());
        var generation = 2;
        if (wrong == "no arrival")
        {
            Assert.Contains(why, await Refused(Begin(_a)));
        }
        generation = await Prepare(_a, _b);
        if (wrong == "the lists of a rehearsal")
        {
            await Ok(Begin(_a, generation, "rehearsal"));
            _a.Cluster.RanAtTheSource(_a.Row()!, "data", rehearsal: true);
            await Ok(_a.Post("/tenants/acme/move/copied", new { to = Records.B, generation, rehearsal = 1 }));
            Assert.Equal(TenantStates.Ready, _a.Row()!.State);
        }
        await Ok(Begin(_a));
        if (wrong is not ("a Pod or a session left" or "the lists of a rehearsal"))
        {
            _a.Cluster.RanAtTheSource(_a.Row()!, "data");
        }
        if (wrong == "a Pod or a session left")
        {
            _a.Cluster.RanAtTheSource(_a.Row()!, "data", closed: false);
        }
        Task<HttpResponseMessage> Copied(int stop) => _a.Post("/tenants/acme/move/copied", new { to = Records.B, generation, stop });
        Task<HttpResponseMessage> Departure(int g) => _a.Post("/tenants/acme/move/departure", new { to = Records.B, generation = g });
        var asked = generation;
        switch (wrong)
        {
            case "a Pod or a session left" or "the lists of a rehearsal":
                Assert.Contains(why, await RefusedAndClosed(_a, Copied(1)));
                break;
            case "the lists of an earlier stop":
                await Ok(Copied(1));
                await Ok(_a.As().DeleteAsync("/tenants/acme/move/stop"));
                _a.Becomes(TenantStates.Ready, EventKinds.Ready);
                await Ok(Begin(_a));
                Assert.Contains("not in stop 1", await RefusedAndClosed(_a, Copied(1)));
                break;
            case "being offboarded":
                await Ok(_a.As("offboarder", "rita").DeleteAsync("/tenants/acme"));
                await Ok(_a.Post("/tenants/acme/offboarding/approval", role: "offboarder", who: "ada"));
                break;
            case "an open request":
                await Ok(Copied(1));
                await Ok(_a.As("offboarder", "rita").DeleteAsync("/tenants/acme"));
                break;
            case "a higher generation than the arrival":
                asked = 3;
                break;
            case "no build":
                await Ok(Copied(1));
                _a.Cluster.Build = null;
                break;
        }

        if (wrong != "no arrival")
        {
            Assert.Contains(why, await RefusedAndClosed(_a, Departure(asked)));
        }

        switch (wrong)
        {
            case "being offboarded":
                return; // it ends here: this tenant does not move
            case "an open request":
                await Ok(_a.As("offboarder", "ada").DeleteAsync("/tenants/acme/offboarding"));
                break;
            case "no build":
                _a.Cluster.Build = Records.Build;
                break;
            case "a Pod or a session left" or "the lists of a rehearsal" or "the lists of an earlier stop":
                _a.Cluster.RanAtTheSource(_a.Row()!, "data");
                break;
        }
        await Ok(Copied(_a.Row()!.HubMove!.Stop));
        await Ok(Departure(generation));
        Assert.Equal(TenantStates.Departed, _a.Row()!.State);
    }

    [Fact]
    public async Task P6_AfterTheListOfIds_OnlyTheTargetOnboards_AndNoIdOfTheList()
    {
        _a.Registry.Seed(Ready());
        static object New(string id) => new { id, displayName = "New", env = "prod", tier = "standard" };
        await Ok(_a.Post("/tenants", New("globex")));
        Assert.Contains("no list of its ids", await Refused(_b.Post("/tenants", New("initech"))));

        await Ok(_a.Post("/id-lists", new { to = Records.B }));
        Assert.Contains("onboarded at site-b", await Refused(_a.Post("/tenants", New("initech"))));
        Assert.Contains("no list of its ids", await Refused(_b.Post("/tenants", New("initech")))); // it was not brought yet
        var list = await (await _a.As("reader").GetAsync("/id-lists/1")).Content.ReadAsStringAsync();
        await Refused(_b.Post("/id-lists/received", new { record = list.Replace("id: acme\n", "").Replace("ids: 2", "ids: 1") }));
        await Ok(_b.Post("/id-lists/received", new { record = list }));
        await Ok(_b.Post("/id-lists/received", new { record = list }));
        await Ok(_a.Post("/id-lists", new { to = Records.B })); // the same again

        Assert.Contains("on the list of site-a", await Refused(_b.Post("/tenants", New("acme"))));
        Assert.Contains("on the list of site-a", await Refused(_b.Post("/tenants", New("globex"))));
        await Ok(_b.Post("/tenants", New("initech")));

        // The waves are called off: the right goes back, with the target's list.
        await Ok(_b.Post("/id-lists", new { to = Records.A }));
        await Ok(_a.Post("/id-lists/received", new { record = await (await _b.As("reader").GetAsync("/id-lists/2")).Content.ReadAsStringAsync() }));
        Assert.Contains("on the list of site-b", await Refused(_a.Post("/tenants", New("initech"))));
        await Refused(_b.Post("/tenants", New("umbrella")));
        await Ok(_a.Post("/tenants", New("umbrella")));
    }

    // ---- P7

    [Fact]
    public async Task P7_CalledBackAfterTheDeparture_ThenItMovesForGood()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2);
        await Ok(_b.Post("/tenants/acme/suspension")); // ordered at the target, while arriving
        await Depart(_a, _b, 2);
        var old = await Record(_a, 2, "departure");

        Assert.Contains("no `refused`", await RefusedAndClosed(_a, _a.Post("/tenants/acme/move/return")));
        Assert.Contains("only a refusal", await RefusedAndClosed(_a, _a.As().DeleteAsync("/tenants/acme/suspension")));
        await RefusedAndClosed(_a, _a.As().DeleteAsync("/tenants/acme/move/stop"));
        await RefusedAndClosed(_a, Bring(_a, _keys.Sign(Records.Refused(target: Records.C)))); // of another hub
        await RefusedAndClosed(_a, Bring(_a, _keys.Sign(Records.Refused(generation: 3))));
        await RefusedAndClosed(_a, Bring(_a, _keys.Sign(Records.Refused(), _keys.A))); // the source does not refuse for the target

        _b.Cluster.ArrivalIsGone = false;
        Assert.Contains("not gone", await Refused(_b.Post("/tenants/acme/move/refusal")));
        Assert.False(_b.Store.Files.ContainsKey("acme/2/refused"));
        Assert.Contains("not arriving but refused", await Refused(_b.Post("/tenants/acme/move/acceptance")));
        _b.Cluster.ArrivalIsGone = null;
        Assert.Contains("not known", await Refused(_b.Post("/tenants/acme/move/refusal")));
        _b.Cluster.ArrivalIsGone = true;
        await Ok(_b.Post("/tenants/acme/move/refusal"));
        await Carry(_b, _a, 2, "refused");
        await Ok(_a.Post("/tenants/acme/move/return"));

        var back = await _a.Tenant();
        Assert.Equal(("suspended", "suspended"), (back.GetProperty("state").GetString(), back.GetProperty("move").GetProperty("closed").GetString())); // the order came back
        await Ok(_a.As().DeleteAsync("/tenants/acme/suspension"));
        _a.Becomes(TenantStates.Ready, EventKinds.Ready);

        await RefusedAndClosed(_b, Bring(_b, old)); // the old departure shown again
        Assert.Equal(3, await Prepare(_a, _b));
        await RefusedAndClosed(_b, Bring(_b, old));
        await StopAndCopy(_a, _b, 3, "newer data");
        await Depart(_a, _b, 3);
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
        Assert.Equal((TenantStates.Provisioning, 3), (_b.Row()!.State, _b.Row()!.Generation));
    }

    [Fact]
    public async Task ATargetThatIsLost_IsRefusedByTwoPeople_AndItsArrivalEndsWhenItComesBack()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2);
        await Depart(_a, _b, 2);
        var refusal = _keys.Sign(Records.Emergency(), _keys.Emergency);

        await RefusedAndClosed(_a, Bring(_a, _keys.Sign(Records.Emergency(), _keys.B)));
        await RefusedAndClosed(_a, Bring(_a, _keys.Sign(Records.Emergency(generation: 3), _keys.Emergency)));
        _b.Store.Files["acme/2/refused"] = refusal; // by hand, into the store of the hub that is shut out
        await Ok(Bring(_a, refusal));
        await Ok(_a.Post("/tenants/acme/move/return"));
        await Ok(_a.As().DeleteAsync("/tenants/acme/suspension"));

        Assert.Contains("signed by two people", await Refused(_b.Post("/tenants/acme/move/acceptance"))); // connected again
        Assert.Equal((TenantStates.Refused, false), (_b.Row()!.State, _b.Store.Files.ContainsKey("acme/2/taken")));
        _b.Cluster.ArrivalIsGone = false; // its copy is still there
        Assert.Contains("not gone", await Refused(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1))));
        _b.Cluster.ArrivalIsGone = true;
        await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
    }

    /// <summary>The refusal lands between the look of the target and its own write: the store decides, and nobody opens.</summary>
    [Fact]
    public async Task ARefusalThatComesInBetween_EndsAnAcceptedArrival()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2);
        await Depart(_a, _b, 2);
        _b.Store.BeforeNextWrite = () => _b.Store.Files["acme/2/refused"] = _keys.Sign(Records.Emergency(), _keys.Emergency);

        Assert.Contains("the arrival has ended", await Refused(_b.Post("/tenants/acme/move/acceptance")));

        Assert.Equal(TenantStates.Refused, _b.Row()!.State);
        Assert.False(_b.Store.Files.ContainsKey("acme/2/taken"));
    }

    // ---- kills, and stores that do not answer

    /// <summary>At each record the store takes no write, then takes one and loses the answer. The same call goes on, and nothing was opened meanwhile.</summary>
    [Fact]
    public async Task AFailedWrite_LeavesTheTenantClosed_AndTheSameCallGoesOn()
    {
        _a.Registry.Seed(Ready());
        await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
        _b.Cluster.MadeThePair(_b.Row()!);
        await Twice(_b, () => _b.Post("/tenants/acme/move/arrival/record"), "prepared");
        await TwiceReceived(_a, await Record(_b, 2, "arrival"));
        await Ok(Begin(_a));
        _a.Cluster.RanAtTheSource(_a.Row()!, "data");
        await Twice(_a, () => _a.Post("/tenants/acme/move/copied", new { to = Records.B, generation = 2, stop = 1 }), "departing");
        await TwiceReceived(_b, await Record(_a, 2, "copied-1"));
        _b.Cluster.Loaded(_b.Row()!, "data");
        await Twice(_a, () => _a.Post("/tenants/acme/move/departure", new { to = Records.B, generation = 2 }), "departing"); // the file says `departed` only once the record is stored
        await TwiceReceived(_b, await Record(_a, 2, "departure"));
        await Twice(_b, () => _b.Post("/tenants/acme/move/acceptance"), "arriving");
        await TwiceReceived(_a, await Record(_b, 2, "taken"));
        Assert.Equal((TenantStates.Provisioning, true), (_b.Row()!.State, _a.Row()!.HubMove!.Taken));

        static async Task Twice(Site site, Func<Task<HttpResponseMessage>> call, string word)
        {
            var files = site.Store.Files.Count;
            site.Store.FailWrites = true;
            await Says(HttpStatusCode.ServiceUnavailable, call());
            Assert.Equal((files, word), (site.Store.Files.Count, TenantRules.FileWord(site.Row()!)));
            (site.Store.FailWrites, site.Store.LoseTheAnswer) = (false, true);
            await Says(HttpStatusCode.ServiceUnavailable, call());
            Assert.Equal((files + 1, word), (site.Store.Files.Count, TenantRules.FileWord(site.Row()!)));
            site.Store.LoseTheAnswer = false;
            await Ok(call());
            Assert.Equal(files + 1, site.Store.Files.Count);
        }

        // Stored first, then acted on: without the write the row is as it was.
        static async Task TwiceReceived(Site site, string file)
        {
            var before = site.Row();
            site.Store.FailWrites = true;
            await Says(HttpStatusCode.ServiceUnavailable, Bring(site, file));
            Assert.Equal(before, site.Row());
            site.Store.FailWrites = false;
            await Ok(Bring(site, file));
            await Ok(Bring(site, file));
        }
    }

    [Fact]
    public async Task WhatCannotBeRead_IsNeverTakenForNotThere()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2);
        await Depart(_a, _b, 2);
        var row = _b.Row();

        _b.Store.FailReads = true;
        await Says(HttpStatusCode.ServiceUnavailable, _b.Post("/tenants/acme/move/acceptance"));
        await Says(HttpStatusCode.ServiceUnavailable, _b.Post("/tenants", new { id = "initech", displayName = "New", env = "prod", tier = "standard" }));
        _b.Store.FailReads = false;
        _b.Store.Files["acme/2/refused"] = _keys.Sign(Records.Refused(), _keys.Stranger); // it is there, and cannot be believed
        Assert.Contains("cannot be believed", await Says(HttpStatusCode.Conflict, _b.Post("/tenants/acme/move/acceptance")));
        _b.Store.Files["acme/2/refused"] = _keys.Sign(Records.Refused(generation: 3)); // good, and under another name
        Assert.Contains("another record", await Says(HttpStatusCode.Conflict, _b.Post("/tenants/acme/move/acceptance")));
        _b.Registry.Seed(Ready() with { Id = "globex" });
        await Ok(_b.As().PutAsJsonAsync("/tenants/globex/ring", new { ring = "early" })); // one tenant in doubt stops nobody else
        _b.Store.Files.Remove("acme/2/refused");
        _b.Cluster.Down = true;
        await Says(HttpStatusCode.ServiceUnavailable, _b.Post("/tenants/acme/move/acceptance"));
        Assert.Equal(row, _b.Row());
        _b.Cluster.Down = false;
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
    }

    /// <summary>The whole of a return that ends with a refusal: departed as before, at both hubs' stores, and the next return needs no agreement.</summary>
    [Fact]
    public async Task AReturnThatIsRefused_LeavesTheTenantWhereItWas()
    {
        _a.Registry.Seed(Ready());
        await Move(_a, _b);
        await Ok(_a.As("offboarder", "rita").DeleteAsync("/tenants/acme"));
        await Ok(_a.Post("/tenants/acme/offboarding/approval", role: "offboarder", who: "ada"));
        var purge = _a.Row()!.HubMove!.PurgeAfter;
        await AgreeToReturn(_a, _b);
        await Ok(_a.Post("/tenants/acme/move/arrival", Plan(Records.B, 2)));
        _a.Cluster.OldCopyIsGone = false;
        _a.Cluster.MadeThePair(_a.Row()!);
        Assert.Contains("not gone", await RefusedAndClosed(_a, _a.Post("/tenants/acme/move/arrival/record")));
        _a.Cluster.OldCopyIsGone = null;
        await RefusedAndClosed(_a, _a.Post("/tenants/acme/move/arrival/record"));
        _a.Cluster.OldCopyIsGone = true;
        await Ok(_a.Post("/tenants/acme/move/arrival/record"));
        await Carry(_a, _b, 3, "arrival");
        await StopAndCopy(_b, _a, 3);

        await Ok(_a.Post("/tenants/acme/move/refusal"));

        Assert.Equal((TenantStates.Departed, 1, purge, true), (_a.Row()!.State, _a.Row()!.Generation, _a.Row()!.HubMove!.PurgeAfter, _a.Row()!.HubMove!.CopyGone));
        await Carry(_a, _b, 3, "refused"); // the tenant never left B: this only closes the arrival there
        Assert.Equal(TenantStates.Departing, _b.Row()!.State);
        await Ok(_b.As().DeleteAsync("/tenants/acme/move/stop"));
        _b.Becomes(TenantStates.Ready, EventKinds.Ready);
        await Ok(_a.Post("/tenants/acme/move/arrival", Plan(Records.B, 3)));
        Assert.Equal(4, _a.Row()!.Generation);
    }

    /// <summary>After the acceptance the provisioning Job may refuse. The reason is shown, and the service does nothing by itself.</summary>
    [Fact]
    public async Task AnAcceptanceThatItsJobRefuses_IsShown_AndNothingIsTriedAgain()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2);
        await Depart(_a, _b, 2);
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
        var before = _b.Row();
        _b.Cluster.Jobs.Add(new MoveJob("provision-acme-1", "acme", 2, MoveJobModes.Accepted, null, false, new(Refused: "the database has the mark of another load")));

        var jobs = await ContractTests.Json(await _b.As("reader").GetAsync("/tenants/acme/move/jobs"));

        var last = jobs.EnumerateArray().Single(j => j.GetProperty("mode").GetString() == "accepted");
        Assert.Equal((false, "the database has the mark of another load"), (last.GetProperty("succeeded").GetBoolean(), last.GetProperty("refused").GetString()));
        Assert.Equal(before, _b.Row());
    }

    // ---- two hubs at a time

    /// <summary>The next pair begins when every arrival with the first hub is answered and the right to onboard is back, and the list of its first pair tells every id.</summary>
    [Fact]
    public async Task AnotherHub_ComesOnlyWhenTheFirstPairIsClosed()
    {
        static object New(string id) => new { id, displayName = "New", env = "prod", tier = "standard" };
        void Now(Site at, string peer, string former) => at.Settle(o =>
        {
            o.Peers = [new MovePeer { Name = peer, Fingerprint = _keys.Of(peer) }];
            o.Former = [new FormerPeer { Name = former, Fingerprint = _keys.Of(former), ClosedBy = ["rita", "omar"] }];
            o.OnboardsFirst = at.Name; // the first of the new pair
        });
        _a.Registry.Seed(Ready());
        await Ok(_a.Post("/tenants", New("globex")));
        await Ok(_a.Post("/id-lists", new { to = Records.B }));
        await Ok(_b.Post("/id-lists/received", new { record = await (await _a.As("reader").GetAsync("/id-lists/1")).Content.ReadAsStringAsync() }));
        await Move(_a, _b);
        await Ok(_b.Post("/tenants", New("initech")));
        Assert.Equal(3, await PrepareAgain(_b, _a));

        // B turns to C, while A has an arrival of it that nobody answered.
        using var c = new Site(_keys, Records.C);
        c.Settle(o => (o.Peers, o.OnboardsFirst) = ([new MovePeer { Name = Records.B, Fingerprint = _keys.B }], Records.B));
        Now(_b, Records.C, Records.A);
        await Ok(Bring(_b, _keys.Sign(Records.Arrival(4, Records.B, Records.C))));
        Assert.Contains("acme/3 with site-a has no answer", await Refused(Begin(_b, 4)));
        Assert.Contains("everything with site-a is closed", await Refused(Bring(_b, _keys.Sign(Records.Arrival(5, Records.B, Records.A)))));
        await Refused(_b.Post("/id-lists", new { to = Records.C }));
        await Ok(_a.Post("/tenants/acme/move/refusal"));
        await Carry(_a, _b, 3, "refused"); // an answer is still taken from the former hub
        await Ok(_b.Post("/id-lists", new { to = Records.C }));

        // C gets the union: the ids of B, and those that A had.
        var list = await (await _b.As("reader").GetAsync("/id-lists/2")).Content.ReadAsStringAsync();
        foreach (var id in new[] { "acme", "globex", "initech" })
        {
            Assert.Contains($"id: {id}\n", list);
        }
        await Ok(c.Post("/id-lists/received", new { record = list }));
        Assert.Contains("on the list of site-b", await Refused(c.Post("/tenants", New("globex"))));
        await Ok(c.Post("/tenants", New("umbrella")));
        await Refused(_b.Post("/tenants", New("hooli")));
        await Ok(Begin(_b, 4));
    }

    private static async Task<int> PrepareAgain(Site from, Site to)
    {
        await AgreeToReturn(to, from);
        return await Prepare(from, to);
    }

    // ---- an order that is not in force

    [Fact]
    public async Task AnOrderAtTheSource_AfterTheTenantLeft_IsWrittenDown_AndNowhereLooksApplied()
    {
        _a.Registry.Seed(Ready());
        await Move(_a, _b);

        Assert.Contains("not in force: the tenant is at site-b", await Refused(_a.Post("/tenants/acme/suspension")));
        await Refused(_a.Post("/tenants/acme/suspension"));

        var shown = await _a.Tenant();
        Assert.Equal("departed", shown.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("suspension").ValueKind);
        Assert.Equal(("no", "suspended", Records.B), (shown.GetProperty("move").GetProperty("closed").GetString(), shown.GetProperty("move").GetProperty("notInForce").GetString(), shown.GetProperty("move").GetProperty("hub").GetString()));
        var events = await ContractTests.Json(await _a.As("reader").GetAsync("/tenants/acme/events"));
        Assert.DoesNotContain(events.EnumerateArray(), e => e.GetProperty("kind").GetString() == EventKinds.Suspended);
        Assert.Contains(events.EnumerateArray(), e => e.GetProperty("kind").GetString() == EventKinds.SuspensionNotInForce);
        await Ok(_b.Post("/tenants/acme/suspension")); // where the tenant is
        Assert.Equal(TenantStates.Suspended, _b.Row()!.State);

        // What is left here is a copy, and an offboarding is of that.
        var asked = await Ok(_a.As("offboarder", "rita").DeleteAsync("/tenants/acme"));
        Assert.Contains("about the copy that is left here, not about the tenant", asked.GetProperty("note").GetString());
        var approved = await Ok(_a.Post("/tenants/acme/offboarding/approval", role: "offboarder", who: "ada"));
        Assert.Contains("about the copy", approved.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, approved.GetProperty("purgeAfter").ValueKind);
        Assert.True(approved.GetProperty("move").GetProperty("copyPurgeAfter").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddDays(29)); // the ordinary grace period
        await Refused(_a.Post("/tenants/acme/move/arrival", Plan(Records.B, 2)));
        await AgreeToReturn(_a, _b); // and an arrival back does not wait for it, if two people agree
        await Ok(_a.Post("/tenants/acme/move/arrival", Plan(Records.B, 2)));
    }

    [Fact]
    public async Task ALateOrder_IsAnAlert_WhenTakenComesWithALowerMark()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2);
        await Depart(_a, _b, 2);
        Assert.Contains("not in force", await Refused(_a.Post("/tenants/acme/suspension")));
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
        await Carry(_b, _a, 2, "taken");

        Assert.Single(_a.Registry.Events, e => e.Kind == EventKinds.TakenWithLowerMark);
    }

    // ---- what the target would not know

    [Fact]
    public async Task ATenantWhoseRestoreOnePersonRecorded_MovesOnlyAfterAnotherResumedIt()
    {
        _a.Registry.Seed(Ready() with { State = TenantStates.Suspended, DataGone = TenantData.Gone });
        _a.Registry.AddEvent("acme", 1, EventKinds.Suspended, "omar");
        Assert.Contains("is gone", await Refused(Begin(_a)));
        await Ok(_a.Post("/tenants/acme/data-restoration", new { generation = 1 }, "offboarder", "rita"));

        Assert.Contains("rita recorded a restore", await Refused(Begin(_a)));
        await Refused(_a.As(who: "rita").DeleteAsync("/tenants/acme/suspension"));
        await Ok(_a.As(who: "omar").DeleteAsync("/tenants/acme/suspension"));
        _a.Becomes(TenantStates.Ready, EventKinds.Ready);
        await Prepare(_a, _b);
        await Ok(Begin(_a));
    }

    [Fact]
    public async Task ARegistryThatMayBeOlderThanTheRepository_SignsAndOpensNothing()
    {
        using var old = new Site(_keys, Records.A, unknownHead: true);
        old.Registry.Seed(Ready());

        foreach (var path in new[] { "stop", "acceptance", "refusal", "return", "rehearsal" })
        {
            await Says(HttpStatusCode.ServiceUnavailable, Begin(old, what: path));
        }
        await Says(HttpStatusCode.ServiceUnavailable, old.Post("/id-lists", new { to = Records.B }));
        await Says(HttpStatusCode.ServiceUnavailable, Bring(old, _keys.Sign(Records.Arrival())));
        Assert.Equal((TenantStates.Ready, 0), (old.Row()!.State, old.Store.Files.Count));
    }

    // ---- the pair and the preparation

    [Fact]
    public async Task APreparation_KeepsItsGenerationAndItsPair_AndIsGivenUpOnlyWhenBothAreGone()
    {
        var first = await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
        Assert.Equal(2, first.GetProperty("generation").GetInt32());
        Assert.Contains("no key pair yet", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/arrival/record")));
        Assert.Equal(2, (await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)))).GetProperty("generation").GetInt32()); // killed, and called again
        Assert.Contains("arriving here", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/arrival", Plan(Records.A, 5))));
        Assert.Contains("not a hub that site-b knows", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/arrival", Plan("site-z", 1))));

        _b.Cluster.MadeThePair(_b.Row()!);
        Assert.Contains("not the one that OpenBao holds", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/arrival/record", new { publicKey = Records.NewKey(4096) })));

        _b.Cluster.ArrivalIsGone = false; // the pair is there still
        await Refused(_b.Post("/tenants/acme/move/refusal"));
        Assert.Equal("refused", TenantRules.FileWord(_b.Row()!));
        await Refused(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
        _b.Cluster.ArrivalIsGone = true;
        Assert.Equal(3, (await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)))).GetProperty("generation").GetInt32());
        Assert.Equal(["acme/2/refused"], _b.Store.Files.Keys);
    }

    [Fact]
    public async Task Copied_ReplacedByALaterStop_AndNeverByALowerOne()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        await StopAndCopy(_a, _b, 2, "first");
        _a.Cluster.RanAtTheSource(_a.Row()!, "made again");
        Assert.Contains("different results", await RefusedAndClosed(_a, _a.Post("/tenants/acme/move/copied", new { to = Records.B, generation = 2, stop = 1 })));
        _a.Cluster.Jobs.RemoveAt(0);
        Assert.Contains("need a new stop", await RefusedAndClosed(_a, _a.Post("/tenants/acme/move/copied", new { to = Records.B, generation = 2, stop = 1 })));
        await Ok(_a.As().DeleteAsync("/tenants/acme/move/stop"));
        _a.Becomes(TenantStates.Ready, EventKinds.Ready);
        await Ok(Begin(_a));
        _a.Cluster.RanAtTheSource(_a.Row()!, "second");
        await Ok(_a.Post("/tenants/acme/move/copied", new { to = Records.B, generation = 2, stop = 2 }));
        await Depart(_a, _b, 2);

        Assert.Contains("names other files than the `copied` of stop 1", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/acceptance")));
        await Carry(_a, _b, 2, "copied-2");
        Assert.Contains("not later", await RefusedAndClosed(_b, Bring(_b, await Record(_a, 2, "copied-1"))));
        Assert.Contains("loaded the files of the last", await RefusedAndClosed(_b, _b.Post("/tenants/acme/move/acceptance"))); // the Job still speaks of the first
        _b.Cluster.Loaded(_b.Row()!, "second");
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
    }

    [Fact]
    public async Task Copied_ThatSomebodyElseSigned_NamesNothing()
    {
        _a.Registry.Seed(Ready());
        await Prepare(_a, _b);
        foreach (var key in new[] { _keys.B, _keys.C, _keys.Emergency, _keys.Stranger })
        {
            await RefusedAndClosed(_b, Bring(_b, _keys.Sign(Records.Copied(), key)));
        }
        await RefusedAndClosed(_b, Bring(_b, _keys.Sign(Records.Copied(generation: 3))));
        await RefusedAndClosed(_b, Bring(_b, _keys.Sign(Records.Copied(target: Records.C))));
        await Refused(Bring(_a, _keys.Sign(Records.Copied()))); // the source says it itself
        Assert.Null(OutboxProcessor.SpecOf(_b.Row()!).OfHubs!.Copied);
        await Ok(Bring(_b, _keys.Sign(Records.Copied())));
        Assert.Equal(Records.Copied().Result, "sha256:" + OutboxProcessor.SpecOf(_b.Row()!).OfHubs!.Copied!.Result);
        Assert.Equal(TenantStates.Arriving, _b.Row()!.State);
    }

    /// <summary>A registry that is brought back has forgotten its last stops. Their numbers do not come again, so their lists never count again.</summary>
    [Fact]
    public async Task ANumberOfAStop_DoesNotComeAgain_AfterARestoreOfTheRegistry()
    {
        using var real = new Site(_keys, Records.A, clock: TimeProvider.System);
        real.Registry.Seed(Ready());
        await Ok(Bring(real, _keys.Sign(Records.Arrival())));
        await Ok(Begin(real));
        var first = real.Row()!.HubMove!.Stop;
        await Ok(real.As().DeleteAsync("/tenants/acme/move/stop"));

        real.Registry.Seed(Ready()); // from before that stop
        await Task.Delay(1100);
        await Ok(Begin(real));

        Assert.True(real.Row()!.HubMove!.Stop > first, $"{real.Row()!.HubMove!.Stop} after {first}");
        Assert.True(first > 30_000_000);
        Assert.Equal(first, MoveRecord.Parse(Records.Copied(first).Render()).MadeIn!.Number); // a record can hold it
    }

    /// <summary>
    /// A number in a store is of one move, and the next one is above it, whoever gives it. The target that knew the id
    /// gave a high one and refused; the next target asks the source for the highest, and finds a free one.
    /// </summary>
    [Fact]
    public async Task TheNextTarget_GivesANumberAboveEveryOneThatTheSourceHasSeen()
    {
        using var c = new Site(_keys, Records.C).WithThreeHubs();
        _a.WithThreeHubs();
        _b.WithThreeHubs();
        _a.Registry.Seed(Ready());
        _b.Registry.Seed(Ready(2) with { State = TenantStates.Deleted });
        Assert.Equal(3, await Prepare(_a, _b));
        await StopAndCopy(_a, _b, 3);
        await Depart(_a, _b, 3);
        await Ok(_b.Post("/tenants/acme/move/refusal"));
        await Carry(_b, _a, 3, "refused");
        await Ok(_a.Post("/tenants/acme/move/return"));
        await Ok(_a.As().DeleteAsync("/tenants/acme/suspension"));
        _a.Becomes(TenantStates.Ready, EventKinds.Ready);

        // C knows nothing of B, and prepares above the 1 that somebody told it.
        await Ok(c.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
        c.Cluster.MadeThePair(c.Row()!);
        await Ok(c.Post("/tenants/acme/move/arrival/record"));
        var why = await Refused(Bring(_a, await Record(c, 2, "arrival")));
        Assert.Contains("not above 3, the highest that this hub has used or seen", why);
        Assert.DoesNotContain("acme/2/arrival", _a.Store.Files.Keys);

        // The arrival of a move that has ended is not used twice: its departure could never be stored.
        foreach (var what in new[] { "stop", "rehearsal" })
        {
            Assert.Contains("is used: acme/3/departure", await Refused(Begin(_a, 3, what)));
        }
        Assert.Equal(TenantStates.Ready, _a.Row()!.State); // and nobody was stopped for it

        var highest = (await ContractTests.Json(await _a.As("reader").GetAsync("/tenants/acme/move/highest-generation"))).GetProperty("highestGeneration").GetInt32();
        Assert.Equal(3, highest);
        await Ok(c.Post("/tenants/acme/move/refusal"));
        await Ok(c.Post("/tenants/acme/move/arrival", Plan(Records.A, highest)));
        c.Cluster.MadeThePair(c.Row()!);
        await Ok(c.Post("/tenants/acme/move/arrival/record"));
        await Carry(c, _a, 4, "arrival");
        await Carry(c, _a, 4, "arrival"); // brought again
        await StopAndCopy(_a, c, 4);
        await Depart(_a, c, 4);
        await Ok(c.Post("/tenants/acme/move/acceptance"));
        Assert.Contains("look at it again", await Refused(_b.Post("/tenants/acme/move/arrival", Plan(Records.C, 900_000)))); // a slip does not use every number
    }

    /// <summary>A target signs a number that is far ahead: it is not stored, so it does not stand in the way of the next one. The bound itself passes.</summary>
    [Fact]
    public async Task ANumberThatIsFarAhead_IsNotStored()
    {
        _a.Registry.Seed(Ready());
        var bound = 1 + TenantRules.MaxStep + 1;
        foreach (var far in new[] { bound + 1, HubMove.MaxGeneration })
        {
            Assert.Contains($"generation {far} is more than {TenantRules.MaxStep + 1} above 1", await Refused(Bring(_a, _keys.Sign(Records.Arrival(far)))));
        }
        Assert.Empty(_a.Store.Files);
        await Ok(Bring(_a, _keys.Sign(Records.Arrival(bound))));
        Assert.Equal([$"acme/{bound}/arrival"], _a.Store.Files.Keys);

        // The number of a stop is the source's too, but it counts for one arrival only: the next arrival starts again.
        var generation = (await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)))).GetProperty("generation").GetInt32();
        _b.Cluster.MadeThePair(_b.Row()!);
        await Ok(_b.Post("/tenants/acme/move/arrival/record"));
        await Ok(Bring(_b, _keys.Sign(Records.Copied(999_999_999, generation: generation))));
        await Refused(Bring(_b, _keys.Sign(Records.Copied(1, generation: generation))));
        await Ok(_b.Post("/tenants/acme/move/refusal"));
        await Ok(_b.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
        _b.Cluster.MadeThePair(_b.Row()!);
        await Ok(_b.Post("/tenants/acme/move/arrival/record"));
        await Ok(Bring(_b, _keys.Sign(Records.Copied(1, generation: generation + 1))));

        // Two people refuse in the place of a hub: only an arrival that this hub knows.
        Assert.Contains("knows no arrival", await Refused(Bring(_b, _keys.Sign(Records.Emergency(900_000), _keys.Emergency))));
        Assert.DoesNotContain("acme/900000/refused", _b.Store.Files.Keys);
        await Ok(Bring(_b, _keys.Sign(Records.Emergency(generation + 1), _keys.Emergency)));
    }

    /// <summary>The hub's own records are the witness: a registry that lost the row, or has an older one, does not onboard an id that left.</summary>
    [Fact]
    public async Task AnIdThatLeft_IsNotOnboarded_WhateverTheRegistrySays()
    {
        _a.Registry.Seed(Ready());
        await Move(_a, _b);
        object body = new { id = "acme", displayName = "New", env = "prod", tier = "standard" };
        PurgeTheCopy(_a);
        Assert.Contains("departed", await Refused(_a.Post("/tenants", body)));
        _a.Registry.Seed(Ready() with { State = TenantStates.Deleted, HubMove = null });
        Assert.Contains("acme/2/departure is in this hub's store", await Says(HttpStatusCode.ServiceUnavailable, _a.Post("/tenants", body))); // and nothing else is written either
        _a.Registry.Forget("acme");
        Assert.Contains("acme/2/departure is in this hub's store", await Says(HttpStatusCode.ServiceUnavailable, _a.Post("/tenants", body))); // and nothing else is written either
        await Says(HttpStatusCode.ServiceUnavailable, _a.Post("/tenants", new { id = "globex", displayName = "New", env = "prod", tier = "standard" }));
    }

    /// <summary>
    /// Registry and Git came back together, from before the departure: their heads agree, and the row says that the tenant works here.
    /// The record store is outside of both. Nothing of this tenant is written but an order to close, and every other tenant goes on. What is said
    /// about every id waits: the registry may have lost some, and the other hub would onboard them.
    /// </summary>
    [Fact]
    public async Task ARegistryFromBeforeTheDeparture_WritesNothingOfThatTenant()
    {
        _a.Registry.Seed(Ready());
        await Move(_a, _b);
        var now = _a.Row()!;
        _a.Registry.Seed(Ready());
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => _a.As().DeleteAsync("/tenants/acme/suspension"), () => _a.As("offboarder", "rita").DeleteAsync("/tenants/acme"),
            () => _a.As().PutAsJsonAsync("/tenants/acme/ring", new { ring = "early" }), () => Begin(_a),
        })
        {
            Assert.Contains("this registry is older than the record store", await Says(HttpStatusCode.Conflict, call()));
        }
        _a.Registry.Seed(Ready() with { Id = "globex" });
        await Ok(_a.As().PutAsJsonAsync("/tenants/globex/ring", new { ring = "early" }));
        foreach (var call in new Func<Task<HttpResponseMessage>>[] { () => _a.Post("/id-lists", new { to = Records.B }), () => _a.Post("/tenants", new { id = "newco", displayName = "New", env = "prod", tier = "standard" }) })
        {
            Assert.Contains("this registry is older than the record store", await Says(HttpStatusCode.ServiceUnavailable, call()));
        }
        Assert.Equal(TenantStates.Ready, _a.Row()!.State);
        Assert.Equal(HttpStatusCode.OK, (await _a.As("reader").GetAsync("/tenants/acme")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _a.Post("/tenants/acme/suspension", role: "reader")).StatusCode); // who may not ask learns nothing

        // The same guard is in the question that writer, reconciler and observer ask of the head.
        var guard = _a.Services.GetRequiredService<MoveGuard>();
        var heads = new GuardedHeads(_a.Registry, guard);
        _a.Registry.Recorded = null;
        Assert.Contains("older than the record store", await heads.WhyNotAsync(null, "acme", CancellationToken.None));
        Assert.Null(await heads.WhyNotAsync(null, "globex", CancellationToken.None));
        Assert.Contains("older than the record store", await guard.WhyNotEveryIdAsync(CancellationToken.None)); // no last known list is made of it
        _a.Registry.Seed(now);
        Assert.Null(await heads.WhyNotAsync(null, "acme", CancellationToken.None));

        // An order that only closes passes, whatever is wrong with store or registry, and the answer says what has to be done.
        _a.Registry.Seed(Ready());
        var closed = await Ok(_a.Post("/tenants/acme/suspension"));
        Assert.Contains("Of this tenant only what closes it is written", closed.GetProperty("note").GetString());
        Assert.Equal(TenantStates.Suspended, _a.Row()!.State);
        Assert.Equal(OutboxKinds.Suspend, _a.Registry.Outbox[^1].Kind);
        await Says(HttpStatusCode.Conflict, _a.As(who: "rita").DeleteAsync("/tenants/acme/suspension")); // it opens nobody

        using var fresh = new Site(_keys, Records.A);
        fresh.Store.FailReads = true;
        fresh.Registry.Seed(Ready());
        Assert.Contains("does not answer", await Says(HttpStatusCode.ServiceUnavailable, fresh.As().PutAsJsonAsync("/tenants/acme/ring", new { ring = "early" })));
        Assert.Contains("does not answer", (await Ok(fresh.Post("/tenants/acme/suspension"))).GetProperty("note").GetString());

        // Once read, the store may be away: what it said still counts.
        fresh.Store.FailReads = false;
        fresh.Registry.Seed(Ready());
        await Ok(fresh.As().PutAsJsonAsync("/tenants/acme/ring", new { ring = "early" }));
        fresh.Store.FailReads = true;
        Assert.False((await Ok(fresh.Post("/tenants/acme/suspension"))).TryGetProperty("note", out _));
    }

    /// <summary>
    /// An order to close is never refused because it cannot take effect yet: row, event and outbox entry are written, and the answer says that it is not in
    /// force, why, and how a person closes meanwhile. Also when nothing is in doubt.
    /// </summary>
    [Theory]
    [InlineData("a head that the registry does not know", null)]
    [InlineData("the same, without a file of the tenant", "has no file of this tenant to close")]
    [InlineData("the commit of somebody else", "is not signed by the service key")]
    [InlineData("the commit of somebody else, and the store is away", "is not signed by the service key")]
    [InlineData("Git is away", "cannot be read")]
    public async Task AnOrderToClose_IsAlwaysWrittenDown_AndTheAnswerSaysWhatIsInTheWay(string what, string? why)
    {
        using var site = new Site(_keys, Records.A, unknownHead: true);
        site.Head = what.StartsWith("Git", StringComparison.Ordinal) ? null
            : new RepositoryHead(new string('f', 40), !what.StartsWith("the commit", StringComparison.Ordinal), what.StartsWith("the same", StringComparison.Ordinal) ? new Dictionary<string, string>() : new Dictionary<string, string> { ["tenants/acme.yaml"] = "x" });
        site.Registry.Seed(Ready());
        site.Registry.AddEvent("acme", 1, EventKinds.Committed, "tenant-manager", commitSha: "sha");
        site.Store.FailReads = what.EndsWith("away", StringComparison.Ordinal) && why!.Contains("signed");

        var answer = await Ok(site.Post("/tenants/acme/suspension"));

        Assert.Equal(TenantStates.Suspended, site.Row()!.State);
        Assert.Equal(OutboxKinds.Suspend, site.Registry.Outbox[^1].Kind);
        Assert.Contains(site.Registry.Events, e => e.Kind == EventKinds.Suspended);
        if (why is null)
        {
            Assert.False(answer.TryGetProperty("note", out _));
            return;
        }
        var note = answer.GetProperty("note").GetString();
        Assert.Contains(why, note);
        Assert.Contains("NOT IN FORCE YET; it goes out by itself", note);
        Assert.Contains("close by hand, two people", note);
    }

    /// <summary>The calls that name the tenant in their body, or that make a new row for an id: they are refused for a tenant in doubt too.</summary>
    [Fact]
    public async Task ATenantInDoubt_IsLeftAlone_AlsoByTheCallsThatNameItInTheirBody()
    {
        _a.Registry.Seed(Ready() with { State = TenantStates.Deleted, HubMove = new HubMove { HasDeparted = true, Doubt = "acme/*/departure left" } });
        _a.Registry.Seed(Ready() with { Id = "globex", State = TenantStates.Suspended, DataGone = TenantData.Gone });
        Assert.Contains("acme is in doubt", await Refused(_a.Post("/tenants", new { id = "acme", displayName = "New", env = "prod", tier = "standard" })));
        Assert.Contains("acme is in doubt", await Refused(Bring(_a, _keys.Sign(Records.Arrival()))));
        Assert.Empty(_a.Store.Files);
        object Both(params string[] ids) => new { tenants = ids.Select(id => new { id, generation = 1 }) };
        Assert.Contains("nothing was recorded. acme is in doubt", await Refused(_a.Post("/data-restorations", Both("globex", "acme"), role: "offboarder", who: "rita")));
        await Ok(_a.Post("/data-restorations", Both("globex"), role: "offboarder", who: "rita"));
    }

    /// <summary>The records know the id and no row does: an order to close it is written down for the id, and the answer says so. An id that nobody knows, in a whole hub, is not found.</summary>
    [Fact]
    public async Task AnOrderToCloseAnIdWithoutARow_IsWrittenDown_WhileItIsInDoubt()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _a.Post("/tenants/acme/suspension")).StatusCode);
        Assert.Empty(await _a.Registry.ClosedIdsAsync(CancellationToken.None));
        _a.Store.Files["acme/2/departure"] = _keys.Sign(Records.Departure());

        var note = (await Ok(_a.Post("/tenants/acme/suspension"))).GetProperty("note").GetString();

        Assert.Contains("written down for the id", note);
        Assert.Contains("NOT IN FORCE YET", note);
        Assert.Equal(["acme"], await _a.Registry.ClosedIdsAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.NotFound, (await _a.Post("/tenants/globex/suspension")).StatusCode);
    }

    /// <summary>The list of ids goes to the other hub, which onboards every id that is not on it. It has those that only the records know, and it waits while a row is missing.</summary>
    [Fact]
    public async Task TheListOfIds_HasEveryIdOfTheRecords_AndWaitsForAMissingRow()
    {
        _a.Registry.Seed(Ready());
        await Move(_a, _b);
        var row = _a.Row()!;
        _a.Registry.Forget("acme");
        var departure = _a.Store.Files["acme/2/departure"];
        foreach (var broken in new[] { departure, "not a record" }) // also when nobody can say from the records where it is
        {
            _a.Store.Files["acme/2/departure"] = broken;
            Assert.Contains("this registry is older than the record store", await Says(HttpStatusCode.ServiceUnavailable, _a.Post("/id-lists", new { to = Records.B })));
        }
        _a.Store.Files["acme/2/departure"] = departure;
        // Nobody asks the guard here: the list itself names the id.
        var list = await _a.Services.GetRequiredService<MoveService>().CloseOnboardingAsync(Records.B, new Audit("omar", "t"), CancellationToken.None);
        Assert.Contains("acme", list.List.Ids);
        _a.Registry.Seed(row);
    }

    /// <summary>Without the settings nobody asks a store. A registry that knows of a move, or of a store, says that there should be one.</summary>
    [Fact]
    public async Task AHubThatForgotItsStore_WritesNothing()
    {
        using var plain = new Site(_keys, Records.A, configured: false);
        plain.Registry.Seed(Ready());
        await Ok(plain.Post("/tenants/acme/suspension")); // never in a move: not concerned
        plain.Registry.Seed(Ready() with { HubMove = new HubMove { Stop = 1 } });
        Assert.Contains("no record store is configured", await Says(HttpStatusCode.ServiceUnavailable, plain.As().PutAsJsonAsync("/tenants/acme/ring", new { ring = "early" })));
        Assert.Contains("no record store is configured", (await Ok(plain.Post("/tenants/acme/suspension"))).GetProperty("note").GetString());
    }

    // ---- who may, and a service without moves

    [Fact]
    public async Task Roles()
    {
        _a.Registry.Seed(Ready());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _a.CreateClient().PostAsJsonAsync("/tenants/acme/move/stop", new { })).StatusCode);
        foreach (var role in new[] { "reader", "offboarder" })
        {
            foreach (var path in new[] { "/tenants/acme/move/stop", "/tenants/acme/move/departure", "/tenants/acme/move/copied", "/tenants/acme/move/acceptance", "/tenants/acme/move/refusal", "/tenants/acme/move/return", "/tenants/acme/move/rehearsal", "/tenants/acme/move/arrival", "/tenants/acme/move/arrival/record", "/move-records", "/id-lists", "/id-lists/received" })
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await _a.Post(path, role: role)).StatusCode);
            }
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await _a.Post("/tenants/acme/move/arrival/agreement", new { from = Records.B, sourceGeneration = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _a.As().DeleteAsync("/tenants/acme/offboarding")).StatusCode);
        Assert.Equal(TenantStates.Ready, _a.Row()!.State);
    }

    [Fact]
    public async Task ABodyThatLeavesSomethingOut_Is400()
    {
        _a.Registry.Seed(Ready());
        foreach (var (path, body) in new (string, object)[]
        {
            ("stop", new { generation = 2 }), ("stop", new { encryptedColumns = Columns }), ("stop", new { generation = 2, encryptedColumns = new[] { "orders" } }), ("stop", new { generation = 2, encryptedColumns = new[] { "a.b.c,d.e.f" } }),
            ("departure", new { to = Records.B }), ("departure", new { generation = 2 }), ("copied", new { to = Records.B, generation = 2 }), ("copied", new { to = Records.B, generation = 2, stop = 1, rehearsal = 1 }),
            ("copied", new { to = Records.B, generation = 2, stop = 0 }), ("arrival", new { from = Records.B, sourceGeneration = 1, build = Records.Build, displayName = "x", env = "prod", tier = "standard", ring = "standard", encryptedColumns = Columns }),
            ("arrival", new { from = Records.B, build = Records.Build, displayName = "x", env = "prod", tier = "standard", @class = "customer", ring = "standard", encryptedColumns = Columns }), ("arrival", new { from = Records.B, sourceGeneration = 1, build = Records.Build, displayName = "x", env = "prod", tier = "standard", @class = "customer", ring = "standard" }), ("departure", new { to = Records.B, generation = 2, force = true }),
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await _a.Post($"/tenants/acme/move/{path}", body)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Bring(_a, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _a.Post("/tenants/acme/move/arrival/agreement", new { from = Records.B }, "offboarder")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _a.As("reader").GetAsync("/move-records/acme/2/copied")).StatusCode);
    }

    [Fact]
    public async Task WithoutMoves_TheCallsAreNotThere_AndOnboardingIsAsBefore()
    {
        using var plain = new Site(_keys, Records.A, configured: false);
        await Says(HttpStatusCode.NotFound, Begin(plain));
        await Ok(plain.Post("/tenants", new { id = "acme", displayName = "Acme", env = "prod", tier = "standard" }));
        Assert.False((await plain.Tenant()).TryGetProperty("move", out _));
    }

    [Fact]
    public async Task WithoutAReaderOfTheCluster_NothingThatNeedsAJobGoesOn()
    {
        using var blind = new Site(_keys, Records.B, cluster: false);
        await Ok(blind.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));
        Assert.Contains("no reader for the Jobs", await Says(HttpStatusCode.ServiceUnavailable, blind.Post("/tenants/acme/move/arrival/record")));
    }

    // ---- the logins of the releases (ADR 0014, S3)

    private static object PlanWith(string from, int generation, params string[] logins) =>
        new { from, sourceGeneration = generation, build = Records.Build, displayName = "Acme test", env = "prod", tier = "standard", @class = "customer", ring = "standard", encryptedColumns = Columns, logins };

    private static string LoginsIn(Site at) => string.Join('|', GitCliWriter.Render(OutboxProcessor.SpecOf(at.Row()!)).Split('\n').Where(l => l.StartsWith("move:") || (l.StartsWith("logins") && !l.StartsWith("loginsRequest")) || l == "oldCopy: true"));

    /// <summary>The list of the source is in the row from the call on, and in the file from `arriving` on: the logins are made closed, so the stop is no longer.</summary>
    [Fact]
    public async Task AnArrivalWithAList_HasItInTheFile_FromArrivingOn()
    {
        _a.Registry.Seed(Ready() with { Logins = ["1.8", "1.7"] });
        await Says(HttpStatusCode.BadRequest, _b.Post("/tenants/acme/move/arrival", PlanWith(Records.A, 1, "1.8", "v7")));

        await Ok(_b.Post("/tenants/acme/move/arrival", PlanWith(Records.A, 1, "1.7", "1.8")));
        Assert.Equal("1.8, 1.7", $"{_b.Row()!.Logins}");
        Assert.Matches("^[0-9a-f]{8}$", _b.Row()!.LoginsRequest);
        Assert.Equal("move: \"prepared\"", LoginsIn(_b));
        await Ok(_b.Post("/tenants/acme/move/arrival", PlanWith(Records.A, 1, "1.8", "1.7"))); // the same preparation
        await Refused(_b.Post("/tenants/acme/move/arrival", PlanWith(Records.A, 1, "1.8")));

        _b.Cluster.MadeThePair(_b.Row()!);
        await Ok(_b.Post("/tenants/acme/move/arrival/record"));
        Assert.Equal("move: \"arriving\"|logins: [\"1.8\", \"1.7\"]", LoginsIn(_b));
        await Carry(_b, _a, 2, "arrival");
        await StopAndCopy(_a, _b, 2);
        Assert.Equal("move: \"departing\"|logins: [\"1.8\", \"1.7\"]", LoginsIn(_a));
        await Refused(_a.As().PutAsJsonAsync("/tenants/acme/logins", new { logins = new[] { "1.9", "1.8", "1.7" } }));
        await Depart(_a, _b, 2);
        await Ok(_b.Post("/tenants/acme/move/acceptance"));
        Assert.Equal("logins: [\"1.8\", \"1.7\"]", LoginsIn(_b));
        Assert.Null(_b.Row()!.LoginsLeave); // the opening is seen applied with the Job of this list: nothing waits besides
    }

    /// <summary>`Logins:Enabled` off at a hub: no arrival brings a list there, one without a list is as before, and a tenant that has one can still leave.</summary>
    [Fact]
    public async Task AHubWithoutLogins_TakesNoArrivalWithAList_AndLetsATenantWithOneGo()
    {
        using var off = new Site(_keys, Records.B, logins: false);
        Assert.Contains("Logins:Enabled", await Refused(off.Post("/tenants/acme/move/arrival", PlanWith(Records.A, 1, "1.8", "owner"))));
        Assert.Null(off.Row());
        await Ok(off.Post("/tenants/acme/move/arrival", Plan(Records.A, 1)));

        using var source = new Site(_keys, Records.A, logins: false);
        source.Registry.Seed(Ready() with { Logins = ["1.8"] });
        await Move(source, _b);
        Assert.Equal("move: \"departed\"|logins: [\"1.8\"]", LoginsIn(source));
    }

    /// <summary>A return over a copy that is still here: it goes with the logins of its own life, and only then the new list has a file.</summary>
    [Fact]
    public async Task AReturn_NamesTheLoginsOfTheOldCopy_UntilThatIsGone_AlsoWhenItIsRefused()
    {
        _a.Registry.Seed(Ready() with { Logins = ["1.6", "1.5"] });
        await Move(_a, _b);
        await AgreeToReturn(_a, _b);
        _a.Cluster.OldCopyIsGone = false;

        await Ok(_a.Post("/tenants/acme/move/arrival", PlanWith(Records.B, 2, "1.8", "1.7")));
        Assert.Equal("move: \"prepared\"|logins: [\"1.6\", \"1.5\"]|oldCopy: true", LoginsIn(_a));

        await Refused(_a.Post("/tenants/acme/move/refusal")); // it is refused, and waits until the copy is seen gone
        Assert.Equal("move: \"refused\"|logins: [\"1.6\", \"1.5\"]|oldCopy: true", LoginsIn(_a));
        _a.Cluster.OldCopyIsGone = true;
        await Ok(_a.Post("/tenants/acme/move/refusal"));
        Assert.Equal((TenantStates.Departed, null), (_a.Row()!.State, _a.Row()!.Logins));
    }
}
