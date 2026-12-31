using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;
using TenantManager.Tests.Moves;

namespace TenantManager.Tests.Recovery;

/// <summary>
/// The keys in OpenBao's Transit beside the list of a comparison: one that belongs to no tenant and to no move under way is
/// named, with the reason. The comparison only lists. Names that nobody read are said to be unread, never shown as none.
/// </summary>
public sealed class TransitKeysTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly RecoveryScenario _s;
    private readonly InMemoryRecordStore _store = new();

    public TransitKeysTests(SignersFixture people)
    {
        _s = new RecoveryScenario(people)
        {
            NoMovesBy = null,
            Records = (papers, ct) => RecoveryCommand.Records(_store, new MoveBook(HubInMemory.OptionsOf(Records.B), new WordSeal(HubInMemory.KeyOf(Records.B))), new PlacementOptions { StandardCluster = "pool-a", PremiumCluster = "pool-a" })(papers, ct),
        };
        _s.Tenant("globex", "ready/1", "active/1", list: "ready/1", cluster: "active/1");
    }

    public void Dispose() => _s.Dispose();

    private void Store(params MoveRecord[] records)
    {
        foreach (var r in records)
        {
            _store.Files[r.Name] = WordSeal.Sign(r.Render(), HubInMemory.KeyOf(r.Signer));
        }
    }

    private void Row(string state, HubMove? move, int generation = 2)
    {
        _s.Registry.Seed(RecoveryScenario.Row("acme", state, generation) with { HubMove = move });
        if (state != TenantStates.Deleted)
        {
            _s.Push("acme", GitCliWriter.Render(OutboxProcessor.SpecOf(_s.RowOf("acme")!)));
        }
    }

    private static HubMove Arriving() => new() { Hub = Records.A, HubGeneration = 1, Build = Records.Build, Paper = Records.Arrival().Render(), Stored = true, EncryptedColumns = "" };

    private static readonly string[] Living = ["tenant-initech", "tenant-globex"];

    private async Task<Comparison> With(params string[] keys)
    {
        _s.TransitKeys = [.. Living, .. keys];
        return await _s.Compare();
    }

    private static string[] Nobodys(Comparison c) => c.Keys!.Nobodys.Select(k => k.Key).ToArray();

    /// <summary>
    /// The gap of ADR 0018: the arrival was refused, its pair and database are gone, and the tenant's own key is still there. A pair that
    /// a backup brought back is no leftover for a person: this comparison lets the end of the arrival run once more, whose Job deletes it.
    /// </summary>
    [Fact]
    public async Task TheKeyOfARefusedArrival_IsListed_AndNothingElseChanges()
    {
        Store(Records.Arrival(), Records.Refused());
        Row(TenantStates.Refused, Arriving() with { Paper = Records.Refused().Render(), Build = null, ArrivalGone = true });

        var list = await With("tenant-acme", "tenant-acme--move-2");

        Assert.Equal(["tenant-acme"], Nobodys(list));
        Assert.Contains("KEYS OF NOBODY in OpenBao: 1, at the end of this list", list.Text);
        Assert.Contains("\n  nobody  tenant-acme: its arrival here as generation 2 was refused", list.Text);
        _s.TransitKeys = null;
        Assert.Equal((await _s.Compare()).Entries.Select(e => (e.Id, e.Row?.EventKind, e.File?.Content)), list.Entries.Select(e => (e.Id, e.Row?.EventKind, e.File?.Content))); // it is only a list
    }

    /// <summary>While the refusal goes on, the Job that deletes the pair may still run: the pair is not nobody's yet.</summary>
    [Fact]
    public async Task ThePairOfAnArrival_BelongsToIt_UntilItsEnd()
    {
        Store(Records.Arrival());
        Row(TenantStates.Arriving, Arriving());
        Assert.Equal(["tenant-acme--move-1", "tenant-acme--move-7"], Nobodys(await With("tenant-acme", "tenant-acme--move-2", "tenant-acme--move-1", "tenant-acme--move-7")));

        Store(Records.Refused());
        Row(TenantStates.Refused, Arriving() with { Paper = Records.Refused().Render(), Build = null, ArrivalGone = false });
        Assert.Equal(["tenant-acme"], Nobodys(await With("tenant-acme", "tenant-acme--move-2")));
    }

    /// <summary>A tenant that had lived here before: this hub's own key opens the backups of that life, and stays.</summary>
    [Fact]
    public async Task TheKeyOfATenantThatDepartedFromHere_StaysItsOwn()
    {
        var departure = Records.Departure(source: Records.B, target: Records.A);
        Store(Records.Arrival(source: Records.B, target: Records.A), departure, Records.Taken(source: Records.B, target: Records.A) with { Departure = departure.Digest });
        Row(TenantStates.Departed, new HubMove { Stop = 1, Hub = Records.A, HubGeneration = 2, Paper = departure.Render(), Stored = true, Taken = true, HasDeparted = true }, 1);

        Assert.Empty(Nobodys(await With("tenant-acme")));
    }

    [Fact]
    public async Task KeysOfTenantsThatAreGone_OrThatNobodyKnows_AreListed_AndOtherNamesAreOnlyNamed()
    {
        _s.Tenant("umbrella", "deleted/3", offboard: 3);

        var list = await With("tenant-umbrella", "tenant-ghost", "tenant-ghost--move-4", "release", "tenant-", "tenant-acme--x", "tenant-acme--move-02");

        Assert.Equal(["tenant-ghost", "tenant-ghost--move-4", "tenant-umbrella"], Nobodys(list));
        Assert.Equal(["release", "tenant-", "tenant-acme--move-02", "tenant-acme--x"], list.Keys!.Others);
        Assert.Contains("deleted", list.Keys.Nobodys.Single(k => k.Key == "tenant-umbrella").Why);
        Assert.Contains("no source", list.Keys.Nobodys.Single(k => k.Key == "tenant-ghost").Why);
    }

    /// <summary>As long as a person has not decided what becomes of a tenant, nobody is told to delete its key.</summary>
    [Fact]
    public async Task TheKeyOfATenantThatIsNotDecided_OrInDoubt_IsNotCalledNobodys()
    {
        Store(Records.Arrival(), Records.Departure(), Records.Taken(), Records.Refused()); // one move, two answers
        Row(TenantStates.Refused, Arriving() with { Paper = Records.Refused().Render(), Build = null, ArrivalGone = true });
        _s.Tenant("umbrella", "ready/2", "active/2", cluster: "active/2");
        _s.Order("umbrella", 1, "suspend");

        var list = await With("tenant-acme", "tenant-acme--move-2", "tenant-umbrella");

        Assert.Empty(Nobodys(list));
        Assert.Equal(["tenant-acme", "tenant-acme--move-2", "tenant-umbrella"], list.Keys!.Unclear.Select(k => k.Key));
        Assert.DoesNotContain("none belongs to nobody", list.Text); // nobody can say that yet
        Assert.Contains("Keys in OpenBao: 3 cannot be told yet", list.Text);
    }

    [Fact]
    public async Task NamesThatWereNotRead_AreSaidToBeUnread_AndNotShownAsNone()
    {
        var unread = await _s.Compare();
        Assert.Null(unread.Keys);
        Assert.Contains("KEYS NOT READ", unread.Text);
        Assert.Contains("  keys in OpenBao: NOT READ", unread.Text);
        Assert.DoesNotContain("none belongs to nobody", unread.Text);

        var read = await With();
        Assert.DoesNotContain("NOT READ", read.Text);
        Assert.Contains("none belongs to nobody", read.Text);
    }

    /// <summary>An answer that is empty, or of another OpenBao, looks like order. The tenants that live here show that it is not.</summary>
    [Fact]
    public async Task AListWithoutTheKeysOfTheLiving_SaysThatItIsNotWhole()
    {
        _s.TransitKeys = [];

        var list = await _s.Compare();

        Assert.Equal(["globex", "initech"], list.Keys!.Without);
        Assert.Contains("NOT THE WHOLE LIST", list.Text);
        Assert.DoesNotContain("none belongs to nobody", list.Text);
    }

    /// <summary>A purge that is held, or whose data is gone, may have deleted the key before the disaster: that says nothing against the list.</summary>
    [Fact]
    public async Task AKeyThatAPurgeMayHaveDeleted_IsNotMissed()
    {
        _s.Tenant("acme", "ready/1", "purge/1", cluster: "purge/1");

        Assert.Empty((await With()).Keys!.Without);
    }

    /// <summary>The names are a source like the others: the writing makes the list again from the same ones.</summary>
    [Fact]
    public async Task OtherNamesThanThoseOfTheSignedList_StopTheWriting()
    {
        _s.TransitKeys = Living;
        var (_, list, signatures) = await _s.CompareAndSign();
        _s.TransitKeys = [.. Living, "tenant-ghost"];
        Assert.Contains("keys in OpenBao", (await Assert.ThrowsAsync<RecoveryRefusedException>(() => _s.Apply(list, signatures))).Message);

        _s.TransitKeys = Living;
        await _s.Apply(list, signatures);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"errors":["permission denied"]}""")]
    [InlineData("""{"keys":["tenant-acme"]}""")]
    [InlineData("""{"kind":"TransitKeyNames"}""")]
    [InlineData("""{"kind":"TransitKeyNames","keys":null}""")]
    [InlineData("""{"kind":"TransitKeyNames","keys":[1]}""")]
    [InlineData("""{"kind":"TransitKeyNames","keys":[""]}""")]
    [InlineData("""{"kind":"TransitKeyNames","keys":["a\nb"]}""")]
    [InlineData("""{"kind":"TransitKeyNames","keys":["a","a"]}""")]
    [InlineData("""{"kind":"TransitKeyNames","keys":["a"],"keys":[]}""")]
    public void WhatIsNotTheListOfNames_IsRefused_NotTakenForAnEmptyOne(string json) =>
        Assert.Throws<RecoveryRefusedException>(() => TransitKeys.Parse(json));
}
