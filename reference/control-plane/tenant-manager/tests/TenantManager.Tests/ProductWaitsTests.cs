using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;
using TenantManager.Tests.Support;

namespace TenantManager.Tests;

/// <summary>
/// A product that waits for the platform's part of its tenant, and the first phase of a tier change: who sets it, who
/// takes it away, and that no closed tenant ever has it, in the row or in the file.
/// </summary>
public sealed class ProductWaitsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly Audit Olga = new("olga", "r");
    private static readonly string[] States =
    [
        TenantStates.Provisioning, TenantStates.Ready, TenantStates.Migrating, TenantStates.Failed, TenantStates.Suspended, TenantStates.Deleting,
        TenantStates.Deleted, TenantStates.Departing, TenantStates.Departed, TenantStates.Arriving, TenantStates.Refused,
    ];
    private static readonly string[] Open = [TenantStates.Provisioning, TenantStates.Ready, TenantStates.Migrating, TenantStates.Failed];
    private static readonly string?[] Phases = [null, MovePhases.Close, MovePhases.Copy, MovePhases.Retire];

    private readonly InMemoryTenantRegistry _registry = new();

    private static Tenant Row(string state, string? phase = null, bool waits = false, string tier = Tiers.Standard) =>
        new("acme", "Acme", TenantEnvironments.Prod, tier, "pool-a", state, 1, Now.AddHours(-1), phase)
        {
            ProductWaits = waits,
            HubMove = TenantStates.IsOfMove(state) ? new HubMove { Stop = 1, Hub = "site-b", HubGeneration = 2, Paper = "x", Stored = true, ArrivalGeneration = 2, ArrivalKey = "TUlJ", Build = "sha256:" + new string('a', 64) } : null,
        };

    public static IEnumerable<object[]> EveryStateInBothLayouts => States.SelectMany(s => new[] { new object[] { s, true }, [s, false] });

    // ---- who sets it

    [Theory]
    [MemberData(nameof(EveryStateInBothLayouts))]
    public void WhoeverOpensAClosedTenant_MakesItsProductWait_OnlyWhereItIsApart(string before, bool apart)
    {
        var opened = TenantRules.WithProductBehind(Row(before), Row(TenantStates.Provisioning), apart);

        Assert.Equal(apart && !Open.Contains(before) && before != TenantStates.Deleting, opened.ProductWaits);
        Assert.Equal(apart, TenantRules.WithProductBehind(null, Row(TenantStates.Provisioning), apart).ProductWaits);
    }

    /// <summary>A tenant that was suspended in the middle of its tier change goes on with it: there the phase holds the product.</summary>
    [Fact]
    public void AResumeInTheMiddleOfATierChange_LeavesThatToThePhase()
    {
        var resumed = TenantRules.WithProductBehind(Row(TenantStates.Suspended, MovePhases.Copy), Row(TenantStates.Provisioning, MovePhases.Copy), apart: true);

        Assert.Equal((false, true), (resumed.ProductWaits, resumed.ProductIsHeldBack));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnTheRegistry_AnOnboardingAndAResumeWait_AndASuspensionEndsThat(bool apart)
    {
        _registry.ProductApart = apart;
        var onboarded = (await _registry.OnboardAsync(new NewTenant("acme", "Acme", "prod", "standard", "pool-a", "customer", "standard"), Olga, default)).Tenant!;
        Assert.Equal(apart, onboarded.ProductWaits);

        Assert.False((await _registry.SuspendAsync("acme", Olga, default)).Tenant!.ProductWaits);
        Assert.Equal(apart, (await _registry.ResumeAsync("acme", Olga, default)).Tenant!.ProductWaits);
    }

    // ---- who takes it away

    [Fact]
    public void ARowThatWaits_KeepsThat_OnlyWhileTheTenantIsBeingOpened()
    {
        foreach (var state in States)
        {
            Assert.Equal((state, state is TenantStates.Provisioning or TenantStates.Failed), (state, Row(TenantStates.Provisioning, waits: true).MoveTo(state, null, Now).ProductWaits));
        }
    }

    [Fact]
    public void TheProductIsOpened_ByAStepOfItsOwn()
    {
        var opened = TenantRules.ProductOpened(Row(TenantStates.Failed, waits: true) with { HeldSince = Now, HeldReason = "w" }, Now);

        Assert.Equal((TenantStates.Provisioning, false, false, Now, (string?)null), (opened.State, opened.ProductWaits, opened.ProductIsHeldBack, opened.UpdatedAt, opened.HeldReason));
        Assert.Throws<InvalidOperationException>(() => TenantRules.ProductOpened(Row(TenantStates.Provisioning), Now));
    }

    // ---- the first phase of a tier change

    [Fact]
    public void ATierChange_BeginsWithTheDoorShut_AndChangesNothingElse()
    {
        var row = Row(TenantStates.Ready) with { Ring = Rings.Early };

        var closing = TenantRules.Apply(row, TenantRules.ChangeTier(row, Tiers.Premium, "pool-a"), Now);

        Assert.Equal((TenantStates.Migrating, MovePhases.Close, Tiers.Standard, Rings.Early), (closing.State, closing.MovePhase, closing.Tier, closing.Ring));
        Assert.Equal(GitCliWriter.Render(OutboxProcessor.SpecOf(row)) + "productWaits: true\n", GitCliWriter.Render(OutboxProcessor.SpecOf(closing)));

        var copying = TenantRules.CopyStarted(closing, Tiers.Premium, Rings.Premium, Now);
        Assert.Equal((TenantStates.Migrating, MovePhases.Copy, Tiers.Premium, Rings.Premium), (copying.State, copying.MovePhase, copying.Tier, copying.Ring));
        Assert.EndsWith("move: \"standard-to-premium\"\nproductWaits: true\n", GitCliWriter.Render(OutboxProcessor.SpecOf(copying)));

        var calledOff = TenantRules.TierChangeCalledOff(closing, Now);
        Assert.Equal((TenantStates.Provisioning, null, Tiers.Standard, Rings.Early), (calledOff.State, calledOff.MovePhase, calledOff.Tier, calledOff.Ring));
        Assert.Equal(GitCliWriter.Render(OutboxProcessor.SpecOf(row)), GitCliWriter.Render(OutboxProcessor.SpecOf(calledOff)));
    }

    [Theory]
    [InlineData(MovePhases.Copy)]
    [InlineData(MovePhases.Retire)]
    [InlineData(null)]
    public void OnlyTheFirstPhase_IsCalledOff_OrGoesOnToTheCopy(string? phase)
    {
        Assert.Throws<InvalidOperationException>(() => TenantRules.TierChangeCalledOff(Row(TenantStates.Migrating, phase), Now));
        Assert.Throws<InvalidOperationException>(() => TenantRules.CopyStarted(Row(TenantStates.Migrating, phase), Tiers.Premium, Rings.Premium, Now));
    }

    /// <summary>No data is on its way yet, and a product may run: access is cut at once, and the tier change is over.</summary>
    [Fact]
    public async Task InTheFirstPhase_ATenantIsClosedLikeAnyOther_AndThePhaseEnds()
    {
        Tenant Closing() => Row(TenantStates.Migrating, MovePhases.Close) with { Ring = Rings.Early };
        void IsClosed(RegistryResult result)
        {
            Assert.Equal(ResultKind.Accepted, result.Kind);
            Assert.Equal((TenantStates.Suspended, null, Tiers.Standard, Rings.Early), (result.Tenant!.State, result.Tenant.MovePhase, result.Tenant.Tier, result.Tenant.Ring));
        }

        _registry.Seed(Closing());
        IsClosed(await _registry.SuspendAsync("acme", Olga, default));

        _registry.Seed(Closing());
        var asked = await _registry.RequestOffboardingAsync("acme", Olga, default);
        Assert.Equal((ResultKind.Accepted, MovePhases.Close), (asked.Kind, asked.Tenant!.MovePhase)); // nothing changes until the approval
        IsClosed(await _registry.ApproveOffboardingAsync("acme", new Audit("bob", "r"), 0, default));

        foreach (var phase in new[] { MovePhases.Copy, MovePhases.Retire, null })
        {
            Assert.Equal(ResultKind.Conflict, TenantRules.Suspend(Row(TenantStates.Migrating, phase)).Kind);
            Assert.Equal(ResultKind.Conflict, TenantRules.RequestOffboarding(Row(TenantStates.Migrating, phase), null).Kind);
        }
        Assert.Equal(MovePhases.Copy, Row(TenantStates.Failed, MovePhases.Copy).MoveTo(TenantStates.Suspended, MovePhases.Copy, Now).MovePhase);
    }

    // ---- the file

    /// <summary>Every state, phase and value of the column: an open tenant in a phase has the field, whoever made its row, and a closed one never.</summary>
    [Fact]
    public void AFileHasTheField_IfItIsOpen_AndWaitsOrIsInAPhase()
    {
        foreach (var state in States.Where(s => s != TenantStates.Deleted))
        {
            foreach (var phase in TenantStates.IsOfMove(state) ? [null] : Phases)
            {
                foreach (var waits in new[] { true, false })
                {
                    var row = Row(state, phase, waits);
                    var file = GitCliWriter.Render(OutboxProcessor.SpecOf(row));
                    var expected = Open.Contains(state) && (waits || phase is not null);
                    Assert.Equal((state, phase, waits, expected), (state, phase, waits, file.Contains("\nproductWaits: true\n", StringComparison.Ordinal)));
                    Assert.Equal(expected, row.ProductIsHeldBack);
                    Assert.Equal(expected, TenantFile.Parse("tenants/acme.yaml", file).ProductWaits);
                }
            }
        }
    }

    [Fact]
    public void NoFileThatClosesATenant_CanBeWrittenWithTheField()
    {
        var spec = OutboxProcessor.SpecOf(Row(TenantStates.Provisioning, waits: true));

        Assert.EndsWith("lifecycle: \"active\"\nproductWaits: true\n", GitCliWriter.Render(spec));
        Assert.Throws<ArgumentException>(() => GitCliWriter.Render(spec with { Lifecycle = Lifecycle.Suspended }));
        Assert.Throws<ArgumentException>(() => GitCliWriter.Render(spec with { Lifecycle = Lifecycle.Purge }));
        Assert.Throws<ArgumentException>(() => GitCliWriter.Render(spec with { Move = TenantRules.Prepared }));
    }

    [Fact]
    public void AFileThatIsClosedInPlace_LosesTheField()
    {
        var waiting = GitCliWriter.Render(OutboxProcessor.SpecOf(Row(TenantStates.Provisioning, waits: true)));

        Assert.Equal(GitCliWriter.Render(OutboxProcessor.SpecOf(Row(TenantStates.Suspended))), GitCliWriter.Closed(waiting));
        Assert.DoesNotContain("productWaits", GitCliWriter.Closed(waiting, kept: true));
    }

    [Fact]
    public void TheCommits_SayWhatTheyDo()
    {
        string File(string state, string? phase = null, bool waits = false, string tier = Tiers.Standard) => GitCliWriter.Render(OutboxProcessor.SpecOf(Row(state, phase, waits, tier)));
        var (ready, waiting, copy) = (File(TenantStates.Ready), File(TenantStates.Provisioning, waits: true), File(TenantStates.Migrating, MovePhases.Copy, tier: Tiers.Premium));

        Assert.Equal("tenant(acme): onboard", GitCliWriter.Message("acme", waiting, null));
        Assert.Equal("tenant(acme): open-product", GitCliWriter.Message("acme", ready, waiting));
        Assert.Equal("tenant(acme): resume", GitCliWriter.Message("acme", waiting, File(TenantStates.Suspended)));
        Assert.Equal("tenant(acme): suspend", GitCliWriter.Message("acme", File(TenantStates.Suspended), waiting));
        Assert.Equal("tenant(acme): close-product", GitCliWriter.Message("acme", File(TenantStates.Migrating, MovePhases.Close), ready));
        Assert.Equal("tenant(acme): change tier to premium", GitCliWriter.Message("acme", copy, File(TenantStates.Migrating, MovePhases.Close)));
    }

    // ---- the setting

    [Fact]
    public async Task WithOneApplication_TheServiceDoesNotStart_WhileAProductWaits_AndNamesTheTenants()
    {
        var one = new ProductLayout(Apart: false);
        Tenant[] rows = [Row(TenantStates.Provisioning, waits: true), Row(TenantStates.Failed, waits: true) with { Id = "globex" }, Row(TenantStates.Ready) with { Id = "umbrella" }];

        var why = one.WhyNotStart(rows);
        Assert.Contains("acme, globex", why);
        foreach (var row in rows)
        {
            _registry.Seed(row);
        }
        Assert.Equal(why, (await Assert.ThrowsAsync<InvalidOperationException>(() => new ProductLayoutCheck(_registry, one).StartAsync(default))).Message);
        Assert.DoesNotContain("umbrella", why);
        Assert.Null(new ProductLayout(Apart: true).WhyNotStart(rows));
        // A phase of a tier change is not that: it runs with one Application too, and lets the product go itself.
        Assert.Null(one.WhyNotStart([Row(TenantStates.Migrating, MovePhases.Close), Row(TenantStates.Failed, MovePhases.Copy)]));
    }

    /// <summary>A service that ends reads nothing: its database may be the reason why it ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCheck_HasNothingToDo_WhenTheServiceStops(bool apart) =>
        Assert.Same(Task.CompletedTask, new ProductLayoutCheck(null!, new ProductLayout(apart)).StopAsync(default));

    /// <summary>The way back of the change-over: no file has the field, so the service has to start, or nobody could close a tenant.</summary>
    [Fact]
    public async Task ATenantThatWasSuspendedWhileItWaited_DoesNotKeepTheServiceFromStarting()
    {
        _registry.ProductApart = true;
        await _registry.OnboardAsync(new NewTenant("acme", "Acme", "prod", "standard", "pool-a", "customer", "standard"), Olga, default);
        await _registry.SuspendAsync("acme", Olga, default);

        Assert.Null(new ProductLayout(Apart: false).WhyNotStart(await _registry.ListAsync(default)));
    }
}
