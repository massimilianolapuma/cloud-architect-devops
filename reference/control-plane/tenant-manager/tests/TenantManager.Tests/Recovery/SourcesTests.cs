using System.Text;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Recovery;
using TenantManager.Tests.GitOps;

namespace TenantManager.Tests.Recovery;

/// <summary>What the comparison reads. A source that cannot be read stops it: it never counts as silent.</summary>
public sealed class SourcesTests
{
    private static string Namespace(string id, string lifecycle = "active", string generation = "1", string? name = null, string extra = "") =>
        $$$"""{"kind":"Namespace","metadata":{"name":"{{{name ?? "tenant-" + id}}}","uid":"u-{{{id}}}"{{{extra}}},"labels":{"tenant.cad/id":"{{{id}}}","tenant.cad/lifecycle":"{{{lifecycle}}}","tenant.cad/generation":"{{{generation}}}","tenant.cad/env":"prod","tenant.cad/tier":"standard"} } }""";

    private static ClusterSnapshot Cluster(params string[] items) =>
        ClusterSnapshot.Parse("in-cluster", $$"""{"kind":"List","asked":[{{AskedJson}}],"items":[{{string.Join(",", items)}}]}""");

    private static string AskedJson => string.Join(",", ClusterSnapshot.Asked.Select(k => $"\"{k}\""));

    /// <summary>A kind that nobody asked for reads as absence: a tenant would look purged, or its data gone.</summary>
    [Fact]
    public void AFileThatDoesNotSayWhatWasAskedFor_IsRefused()
    {
        Assert.Contains("read-cluster.sh", Assert.Throws<RecoveryRefusedException>(() => ClusterSnapshot.Parse("c", """{"kind":"List","items":[]}""")).Message);
        foreach (var missing in ClusterSnapshot.Asked)
        {
            var asked = string.Join(",", ClusterSnapshot.Asked.Where(k => k != missing).Select(k => $"\"{k}\""));
            var refused = Assert.Throws<RecoveryRefusedException>(() => ClusterSnapshot.Parse("c", $$"""{"kind":"List","asked":[{{asked}}],"items":[]}"""));
            Assert.Contains(missing, refused.Message);
        }
    }

    [Fact]
    public void TheListCountsWhatTheFileHas_ByKind()
    {
        var counts = Cluster(Namespace("acme"), Namespace("globex"), Database("present", "null")).Counts;
        Assert.Contains("2 namespaces", counts);
        Assert.Contains("1 databases", counts);
        Assert.Contains("0 persistentvolumes", counts);
    }

    [Fact]
    public void TheCluster_SpeaksThroughTheLabelsOfTheNamespace()
    {
        var acme = Cluster(Namespace("acme", "suspended", "3")).Tenants["acme"];

        Assert.Equal(new ClusterVoice(3, Closedness.Suspended), acme.Voice);
        Assert.Equal(("prod", "standard"), (acme.Env, acme.Tier));
    }

    [Theory]
    [InlineData("active", "one", null)]
    [InlineData("active", "0", null)]
    [InlineData("deleted", "1", null)]
    [InlineData("active", "1", "tenant-globex")] // the label says another tenant than the name
    public void ANamespaceWhoseLabelsCannotBeTrue_IsThere_AndSaysNothing(string lifecycle, string generation, string? name) =>
        Assert.Equal(new ClusterVoice(null, null), Cluster(Namespace("acme", lifecycle, generation, name)).Tenants["acme"].Voice);

    [Theory]
    [InlineData("""{"kind":"Database","metadata":{"name":"x","namespace":"data","labels":{"tenant.cad/id":"acme"}}}""")]
    [InlineData("""{"kind":"PersistentVolume","metadata":{"name":"pv"},"spec":{"claimRef":{"namespace":"tenant-acme"}}}""")]
    [InlineData("""{"kind":"Namespace","metadata":{"name":"tenant-acme"}}""")]
    public void AnythingLeftOfATenant_Counts(string item) => Assert.Equal(new ClusterVoice(null, null), Cluster(item).Tenants["acme"].Voice);

    [Fact]
    public void ANamespaceThatIsBeingDeleted_IsNotAnActiveTenant() =>
        Assert.Equal(new ClusterVoice(1, Closedness.Suspended),
            Cluster(Namespace("acme", extra: ""","deletionTimestamp":"2026-12-24T00:00:00Z" """)).Tenants["acme"].Voice);

    [Fact]
    public void TheDigestOfACluster_FollowsWhatTheComparisonUses_AndNothingElse()
    {
        var one = Cluster(Namespace("acme"), Namespace("globex")).Digest;

        Assert.Equal(one, Cluster(Namespace("globex"), Namespace("acme", extra: ""","resourceVersion":"77" """)).Digest);
        Assert.NotEqual(one, Cluster(Namespace("acme", "suspended"), Namespace("globex")).Digest);
        Assert.NotEqual(one, Cluster(Namespace("acme"), Namespace("globex", extra: ""","deletionTimestamp":"2026-12-24T00:00:00Z" """)).Digest);
        Assert.NotEqual(one, Cluster(Namespace("acme")).Digest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"kind":"Status","message":"Unauthorized"}""")]
    [InlineData("""{"kind":"List"}""")]
    [InlineData("""{"kind":"List","items":[{"metadata":{"name":"tenant-acme"}}]}""")] // an object of no kind
    [InlineData("""{"kind":"List","metadata":{"continue":"abc"},"items":[]}""")] // the first page only: the rest would look absent
    public void AnAnswerThatIsNotAList_IsRefused(string json) => Assert.Throws<RecoveryRefusedException>(() => ClusterSnapshot.Parse("c", json));

    private static string Order(string order, int generation = 1, string at = "2026-12-24T10:00:00Z", string by = "Rita", string more = "") =>
        $$"""{"tenant":"acme","generation":{{generation}},"order":"{{order}}","by":"{{by}}","at":"{{at}}"{{more}}}""";

    private static IncidentFile Incident(params string[] orders) =>
        IncidentFile.Parse($$"""{"incident":"INC-7","step":11,"orders":[{{string.Join(",", orders)}}]}""");

    [Fact]
    public void AClosingByName_IsAVoice_AndALaterMilderOneTakesNothingBack()
    {
        var incident = Incident(Order("purge"), Order("suspend", at: "2026-12-24T11:00:00Z"));

        Assert.Equal([Closedness.Purge, Closedness.Suspended], incident.Closings("acme", new HashSet<int> { 1 }).Select(v => v.Says).ToArray());
        Assert.Null(incident.OpeningOf("acme"));
    }

    [Fact]
    public void TheLastNameCounts()
    {
        Assert.Equal(new Opening(1, "Rita"), Incident(Order("suspend"), Order("open")).OpeningOf("acme"));
        Assert.Null(Incident(Order("open"), Order("suspend")).OpeningOf("acme"));
        Assert.Null(Incident(Order("open", 2), Order("suspend", 1)).OpeningOf("acme")); // whichever generation the closing names
        Assert.Null(Incident(Order("open")).OpeningOf("globex"));
    }

    [Fact]
    public void TheIncidentFile_IsRefused_WhenAnOrderIsNotClear()
    {
        foreach (var bad in new[]
        {
            Order("resume"), Order("open", 0), Order("open", by: " "), Order("open", by: "Rita\\nSUSPENDED"), Order("open", at: "soon"),
            Order("open", at: "2026-12-24T10:00:00"), Order("open", more: ""","note":"x" """), Order("settings"), Order("settings", more: ""","from":"memory" """),
            Order("open", more: ""","from":"registry" """), Order("open", more: ""","subject":"u-17" """), Order("open").Replace("acme", "Acme!"), Order("open").Replace("acme", "acme\\n"), Order("open", at: "2026-12-24T10:00:00Z\\n"), """{"order":"open"}""",
        })
        {
            Assert.Throws<RecoveryRefusedException>(() => Incident(bad));
        }
        // The order of the entries and their hours disagree: which name is the last?
        Assert.Throws<RecoveryRefusedException>(() => Incident(Order("suspend"), Order("open", at: "2026-12-24T09:00:00Z")));
        Assert.Throws<RecoveryRefusedException>(() => IncidentFile.Parse("""{"incident":"INC-7"}"""));
        Assert.Throws<RecoveryRefusedException>(() => IncidentFile.Parse("""{"orders":[]}"""));
    }

    private const string Known = """
        {"id":"acme","displayName":"Acme","env":"prod","tier":"standard","class":"customer","cluster":"pool-a","ring":"early","state":"suspended",
         "generation":2,"suspension":"applied","purge":"none","purgeNotBefore":null,"data":"unmarked"}
        """;

    [Fact]
    public void TheLastKnownList_HasTenantGenerationStateAndSettings()
    {
        var acme = Assert.Single(KnownList.Parse($$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known}}]}""").Tenants);

        Assert.Equal(new Voice("last known list", 2, Closedness.Suspended), acme.Voice);
        Assert.Null(acme.PurgeNotBefore);
        Assert.Equal(new TenantSettings("prod", "standard", "customer", "pool-a", "early"), acme.Settings);
        Assert.Equal("Acme", acme.DisplayName);
    }

    private static KnownTenant Listed(string state, string purge) =>
        Assert.Single(KnownList.Parse($$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known.Replace("\"suspended\"", $"\"{state}\"").Replace("\"purge\":\"none\",\"purgeNotBefore\":null", purge)}}]}""").Tenants);

    [Theory]
    [InlineData("ready", Closedness.Active)]
    [InlineData("migrating", Closedness.Active)]
    [InlineData("suspended", Closedness.Suspended)]
    [InlineData("deleting", Closedness.Purge)]
    [InlineData("deleted", Closedness.Deleted)]
    public void EachStateOfTheList_HasItsVoice(string state, Closedness says) => Assert.Equal(says, Listed(state, "\"purge\":\"none\"").Voice.Says);

    /// <summary>A purge that waits is never read as an ordinary suspension, whichever field says it, and against any that denies it.</summary>
    [Theory]
    [InlineData("suspended", "\"purgeNotBefore\":\"2027-01-01T00:00:00Z\"", true)] // only the date
    [InlineData("suspended", "\"purge\":\"waits\"", false)] // the marker without a date
    [InlineData("suspended", "\"purge\":\"waits\",\"purgeNotBefore\":null", false)]
    [InlineData("suspended", "\"purge\":\"none\",\"purgeNotBefore\":\"2027-01-01T00:00:00Z\"", true)] // it contradicts itself
    [InlineData("ready", "\"purge\":\"waits\"", false)]
    public void APurgeThatWaits_IsAPurge(string state, string purge, bool dated)
    {
        var tenant = Listed(state, purge);

        Assert.Equal(Closedness.Purge, tenant.Voice.Says);
        Assert.Equal(dated ? new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero) : null, tenant.PurgeNotBefore);
    }

    [Fact]
    public void ADeletedTenantWithAPurgeThatWaits_StaysDeleted() => Assert.Equal(Closedness.Deleted, Listed("deleted", "\"purge\":\"waits\"").Voice.Says);

    private static string Database(string ensure, string status, string id = "acme") =>
        $$"""{"kind":"Database","metadata":{"name":"tenant-{{id}}","namespace":"data","generation":2,"labels":{"tenant.cad/id":"{{id}}"} },"spec":{"ensure":"{{ensure}}"},"status":{{status}} }""";

    [Theory]
    [InlineData("absent", """{"applied":true,"observedGeneration":2}""", TenantData.Gone)]
    [InlineData("present", """{"applied":true,"observedGeneration":2}""", ClusterTenant.DataThere)]
    [InlineData("present", """{"applied":true,"observedGeneration":1}""", null)] // it speaks of the declaration before this one
    [InlineData("present", """{"applied":true}""", null)]
    [InlineData("present", """{"applied":false,"observedGeneration":2}""", null)]
    [InlineData("absent", """{"applied":false,"observedGeneration":2}""", null)]
    [InlineData("present", "null", null)]
    public void TheDatabaseObject_TellsWhetherTheDataIsThere_OrNothing(string ensure, string status, string? data)
    {
        foreach (var items in new[] { new[] { Namespace("acme"), Database(ensure, status) }, new[] { Database(ensure, status), Namespace("acme") } })
        {
            var acme = Cluster(items).Tenants["acme"];
            Assert.Equal(data, acme.Database);
            Assert.Equal(1, acme.Voice.Generation); // and the namespace still speaks
        }
    }

    [Fact]
    public void TheDigestOfACluster_FollowsTheDatabaseToo() => Assert.NotEqual(
        Cluster(Namespace("acme"), Database("present", """{"applied":true,"observedGeneration":2}""")).Digest,
        Cluster(Namespace("acme"), Database("absent", """{"applied":true,"observedGeneration":2}""")).Digest);

    [Theory]
    [InlineData("gone", TenantData.Gone)]
    [InlineData("unknown", TenantData.Unknown)]
    [InlineData("unmarked", null)]
    public void TheList_SaysOfEveryTenantWhetherItsDataIsGone(string said, string? data)
    {
        var tenant = Assert.Single(KnownList.Parse($$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known.Replace("unmarked", said).Replace("\"suspended\"", "\"ready\"")}}]}""").Tenants);

        Assert.Equal(data, tenant.DataGone);
        Assert.Equal(data is null ? Closedness.Active : Closedness.Suspended, tenant.Voice.Says); // without its data nobody is open
    }

    [Theory]
    [InlineData("\"data\":null")]
    [InlineData("\"data\":\"maybe\"")]
    [InlineData("\"dat\":\"unmarked\"")]
    public void AnEntryThatDoesNotSayIt_IsRefused(string data) => Assert.Throws<RecoveryRefusedException>(() =>
        KnownList.Parse($$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known.Replace("\"data\":\"unmarked\"", data)}}]}"""));

    [Theory]
    [InlineData("\"held\":null")] // the marker is missing: not "none"
    [InlineData("\"purge\":null")]
    [InlineData("\"purge\":\"maybe\"")]
    [InlineData("\"purge\":false")]
    [InlineData("\"purge\":\"none\",\"purgeNotBefore\":\"soon\"")]
    [InlineData("\"purge\":\"none\",\"purgeNotBefore\":5")]
    public void AnEntryThatDoesNotSayWhetherAPurgeWaits_IsRefused(string purge) => Assert.Throws<RecoveryRefusedException>(() => Listed("suspended", purge));

    [Fact]
    public void AListThatIsNotOne_IsRefused()
    {
        foreach (var bad in new[]
        {
            "[]", """{"tenants":[]}""", """{"madeAt":"2026-12-24T03:00:00Z"}""",
            $$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known}},{{Known}}]}""",
            $$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known.Replace("\"suspended\"", "\"asleep\"")}}]}""",
            $$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known.Replace("\"generation\":2", "\"generation\":0")}}]}""",
            $$"""{"madeAt":"2026-12-24T03:00:00Z","tenants":[{{Known.Replace("\"id\":\"acme\"", "\"id\":\"acme\\n\"")}}]}""",
            $$"""{"madeAt":"2026-12-24T03:00:00Z\n","tenants":[{{Known}}]}""",
        })
        {
            Assert.Throws<RecoveryRefusedException>(() => KnownList.Parse(bad));
        }
    }

    [Fact]
    public void ATenantFile_IsReadAsItIsWritten_AlsoFromBeforeTheEnvironmentWasInIt()
    {
        var spec = new TenantSpec("acme", "prod", 2, "premium", "customer", "pool-a", "premium", Lifecycle.Purge, "standard-to-premium");
        var file = TenantFile.Parse("tenants/acme.yaml", GitCliWriter.Render(spec));

        Assert.Equal(new Voice("tenant file", 2, Closedness.Purge), file.Voice);
        Assert.Equal(new TenantSettings("prod", "premium", "customer", "pool-a", "premium", "copy"), file.Settings);
        Assert.Null(TenantFile.Parse("tenants/acme.yaml", "id: \"acme\"\ngeneration: 1\ntier: \"standard\"\nlifecycle: \"active\"\n").Settings.Env);
    }

    [Theory]
    [InlineData("tenants/acme.yaml", "id: \"acme\"\ngeneration: 1\n")]
    [InlineData("tenants/acme.yaml", "id: \"acme\"\nlifecycle: \"active\"\n")]
    [InlineData("tenants/acme.yaml", "id: \"globex\"\ngeneration: 1\nlifecycle: \"active\"\n")]
    [InlineData("tenants/acme.yaml", "id: \"acme\"\ngeneration: 1\nlifecycle: \"active\"\nlifecycle: \"purge\"\n")]
    [InlineData("tenants/acme.yaml", "id: \"acme\"\ngeneration: 1\nlifecycle: active\n")]
    [InlineData("tenants/acme.yaml", "id: \"acme\"\ngeneration: 1\nlifecycle: \"gone\"\n")]
    [InlineData("tenants/acme.yaml\n", "id: \"acme\"\ngeneration: 1\nlifecycle: \"active\"\n")]
    [InlineData("tenants/acme.yaml", "id: \"acme\"\ngeneration: 1\nlifecycle: \"active\"\nhold: \"true\"\n")] // a field that this version does not know
    [InlineData("tenants/Acme.yaml", "id: \"Acme\"\ngeneration: 1\nlifecycle: \"active\"\n")]
    public void AFileThatIsNotATenants_IsRefused(string path, string text) =>
        Assert.Throws<RecoveryRefusedException>(() => TenantFile.Parse(path, text));
}

/// <summary>The files that the history removed, and which of the removals are offboardings.</summary>
public sealed class RemovalsTests(SigningKeyFixture keys) : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly GitTestRepo _repo = new(keys);

    public void Dispose() => _repo.Dispose();

    private static string File(int generation, string lifecycle = "purge") => GitCliWriter.Render(new TenantSpec(
        "acme", "prod", generation, "standard", "customer", "pool-a", "standard", lifecycle == "purge" ? Lifecycle.Purge : Lifecycle.Active));

    [Fact]
    public async Task AnOffboardCommit_SpeaksForTheGenerationItRemoved_AndAnotherRemovalIsOnlyReported()
    {
        _repo.PushFromOtherClone("tenants/acme.yaml", File(1), keys.Fingerprint);
        _repo.Remove("acme", "tenant(acme): offboard", keys.Fingerprint);
        _repo.PushFromOtherClone("tenants/acme.yaml", File(2, "active"), keys.Fingerprint);
        _repo.Remove("acme", "fault", keys.Fingerprint);
        var reader = new GitTenantRepository(_repo.Options());
        var head = await reader.ReadHeadAsync(CancellationToken.None);

        var removals = await reader.RemovalsAsync(head.Sha!, CancellationToken.None);

        Assert.Equal([(2, false), (1, true)], removals.Select(r => (TenantFile.Parse("tenants/acme.yaml", r.File).Voice.Generation, r.Offboard)).ToArray());
        Assert.All(removals, r => Assert.Equal("acme", r.TenantId));
    }

    /// <summary>
    /// A merge shows a deletion against each parent that still had the file. It was made by another commit, which
    /// is listed itself; and the first parent need not have the file at all.
    /// </summary>
    [Fact]
    public async Task AHistoryWithAMerge_IsRead_AndEachRemovalIsCountedOnce()
    {
        _repo.PushFromOtherClone("tenants/acme.yaml", File(1), keys.Fingerprint);
        _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", keys.Fingerprint);
        _repo.MergeAcrossARemoval("acme", "tenant(acme): offboard", keys.Fingerprint);
        var reader = new GitTenantRepository(_repo.Options());
        var head = await reader.ReadHeadAsync(CancellationToken.None);

        var removal = Assert.Single(await reader.RemovalsAsync(head.Sha!, CancellationToken.None));

        Assert.Equal(("acme", true), (removal.TenantId, removal.Offboard));
        Assert.Equal(1, TenantFile.Parse("tenants/acme.yaml", removal.File).Voice.Generation);
    }

    /// <summary>
    /// The merge itself leaves a file out that one side had and no commit removed. The file is read from the side
    /// that had it, whichever parent that is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemovalThatOnlyAMergeMade_IsReported(bool theFirstParentHadIt)
    {
        _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", keys.Fingerprint);
        _repo.InClone("T", keys.Fingerprint, (dir, git) =>
        {
            git(["branch", "side"]);
            git(["checkout", "--quiet", theFirstParentHadIt ? "main" : "side"]);
            System.IO.File.WriteAllText(Path.Combine(dir, "tenants", "acme.yaml"), File(1));
            git(["add", "tenants/acme.yaml"]);
            git(["commit", "-m", "tenant(acme): onboard"]);
            git(["checkout", "--quiet", theFirstParentHadIt ? "side" : "main"]);
            git(["commit", "--allow-empty", "-m", "other"]);
            git(["checkout", "--quiet", "main"]);
            git(["merge", "--no-ff", "--no-commit", "side"]);
            git(["rm", "--quiet", "--force", "tenants/acme.yaml"]);
            git(["commit", "-m", "merge side"]);
        });
        var reader = new GitTenantRepository(_repo.Options());
        var head = await reader.ReadHeadAsync(CancellationToken.None);

        var removal = Assert.Single(await reader.RemovalsAsync(head.Sha!, CancellationToken.None));

        Assert.Equal(("acme", false, "merge side"), (removal.TenantId, removal.Offboard, removal.Subject));
        Assert.Equal(1, TenantFile.Parse("tenants/acme.yaml", removal.File).Voice.Generation);
    }

    /// <summary>One side offboarded generation 1, the other had generation 2 already: the offboarding does not explain that the merge leaves that out too.</summary>
    [Fact]
    public async Task AnOffboardingOfAnEarlierGeneration_DoesNotExplainAMergeThatRemovesTheNext()
    {
        _repo.PushFromOtherClone("tenants/globex.yaml", "id: \"globex\"\n", keys.Fingerprint);
        _repo.PushFromOtherClone("tenants/acme.yaml", File(1), keys.Fingerprint);
        _repo.InClone("T", keys.Fingerprint, (dir, git) =>
        {
            git(["checkout", "--quiet", "-b", "side"]);
            System.IO.File.WriteAllText(Path.Combine(dir, "tenants", "acme.yaml"), File(2));
            git(["commit", "-a", "-m", "tenant(acme): onboard"]);
            git(["checkout", "--quiet", "main"]);
            git(["rm", "--quiet", "tenants/acme.yaml"]);
            git(["commit", "-m", "tenant(acme): offboard"]);
            git(["merge", "--no-ff", "--no-commit", "-s", "ours", "side"]);
            git(["commit", "-m", "merge side"]);
        });
        var reader = new GitTenantRepository(_repo.Options());
        var head = await reader.ReadHeadAsync(CancellationToken.None);

        var removals = await reader.RemovalsAsync(head.Sha!, CancellationToken.None);

        Assert.Equal([(false, 2), (true, 1)], removals.Select(r => (r.Offboard, TenantFile.Parse("tenants/acme.yaml", r.File).Voice.Generation!)));
    }

    /// <summary>A copy without its whole history cannot say who was offboarded.</summary>
    [Fact]
    public async Task ARepositoryWithoutItsWholeHistory_IsRefused()
    {
        _repo.PushFromOtherClone("tenants/acme.yaml", File(1), keys.Fingerprint);
        _repo.Remove("acme", "tenant(acme): offboard", keys.Fingerprint);
        var options = _repo.Options();
        options.Remote = Path.Combine(_repo.Root, "shallow.git");
        _repo.Git(_repo.Root, "clone", "--quiet", "--bare", "--depth", "1", "file://" + _repo.Remote, options.Remote);
        var reader = new GitTenantRepository(options);
        var head = await reader.ReadHeadAsync(CancellationToken.None);

        await Assert.ThrowsAsync<RecoveryRefusedException>(() => reader.RemovalsAsync(head.Sha!, CancellationToken.None));
    }
}

/// <summary>Two different people sign the exact bytes of a list.</summary>
public sealed class ListSignaturesTests(SigningKeyFixture keys) : IClassFixture<SigningKeyFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tmlist").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string List(string text = "the list\n")
    {
        var path = Path.Combine(_dir, "list.txt");
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    private Task<IReadOnlyList<ListSignatures.Signature>> Verify(string list, IReadOnlyList<RecoverySigner> signers, params string[] signatures) =>
        ListSignatures.VerifyAsync(System.IO.File.ReadAllBytes(list), signatures, signers, keys.Fingerprint, keys.GnupgHome, CancellationToken.None);

    [Fact]
    public async Task TwoPeople_AreEnough_AndNothingLessIs()
    {
        var (rita, sara) = (keys.GenerateKey("rita <rita@cad.local>"), keys.GenerateKey("sara <sara@cad.local>"));
        var (rita2, stranger) = (keys.GenerateKey("rita two <rita2@cad.local>"), keys.GenerateKey("mallory <mallory@cad.local>"));
        RecoverySigner[] signers = [new() { Name = "Rita", Fingerprint = rita }, new() { Name = "Sara", Fingerprint = sara }, new() { Name = "Rita", Fingerprint = rita2 }];
        var list = List();
        string By(string key) => keys.Sign(list, key);

        Assert.Equal([new("Rita", rita), new("Sara", sara)], await Verify(list, signers, By(rita), By(sara)));

        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers));
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers, By(rita)));
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers, By(rita), By(rita)));
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers, By(rita), By(rita2))); // one person, two keys
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers, By(rita), By(stranger)));
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers, By(rita), Path.Combine(_dir, "missing.asc")));

        // The service signs commits by itself: it is nobody's signature, also if somebody lists it.
        await Assert.ThrowsAsync<RecoveryRefusedException>(() =>
            Verify(list, [.. signers, new() { Name = "Service", Fingerprint = keys.Fingerprint }], By(rita), By(keys.Fingerprint)));

        var signatures = new[] { By(rita), By(sara) };
        List("the list, changed\n");
        await Assert.ThrowsAsync<RecoveryRefusedException>(() => Verify(list, signers, signatures));
    }
}
