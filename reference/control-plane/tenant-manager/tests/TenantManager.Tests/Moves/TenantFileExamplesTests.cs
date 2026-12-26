using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;

namespace TenantManager.Tests.Moves;

/// <summary>
/// `reference/gitops/tenants/examples/` has the tenant file of each state of a move. The tests of the tenant chart
/// render the same files, so what the service writes is what the chart was tried with.
/// </summary>
public class TenantFileExamplesTests
{
    private const string Columns = "public.orders.card,public.orders.note";
    private const int Stop = 123456789;
    private const int Rehearsal = 123450000;

    private static readonly DateTimeOffset Now = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Folder = Path.Combine(ProviderMigration.Folder, "..", "gitops", "tenants", "examples");
    private static readonly Dictionary<string, Tenant> Rows = Made();

    private static string Hash(char c) => "sha256:" + new string(c, 64);

    /// <summary>One tenant that goes from A, where it is generation 3, to B, where it is 5. The rules make every row that they can.</summary>
    private static Dictionary<string, Tenant> Made()
    {
        var made = new Dictionary<string, Tenant>();
        static Tenant Row(string state, int generation, HubMove? move = null) => new("acme", "Acme", "prod", "standard", "in-cluster", state, generation, Now) { HubMove = move };
        static Tenant Do(Tenant? row, Decision decision)
        {
            Assert.True(decision.Kind == ResultKind.Accepted, decision.Reason);
            return decision.NewRow ?? TenantRules.Apply(row!, decision, Now);
        }

        // The key of the examples is a word, not a key: the writer does not look into it, the signed `arrival` was checked before.
        static Tenant Sealing(Tenant row) => row with { HubMove = row.HubMove! with { ArrivalKey = "TUlJQ0lqQU4=" } };
        var arrival = Records.Arrival(5);
        var ready = Row(TenantStates.Ready, 3);
        made["rehearsal-source"] = Sealing(Do(ready, TenantRules.StartRehearsal(ready, arrival, Columns, Records.A, Rehearsal)));
        var departing = made["departing"] = Sealing(Do(ready, TenantRules.StopForMove(ready, [], arrival, Columns, Records.A, Stop)));
        var closed = made["departing-suspended"] = Do(departing, TenantRules.Suspend(departing));
        made["called-off"] = Do(departing, TenantRules.CallOffMove(departing)).MoveTo(TenantStates.Ready, null, Now);
        made["called-off-suspended"] = Do(closed, TenantRules.CallOffMove(closed));
        var departed = made["departed"] = Row(TenantStates.Departed, 3, new HubMove { Stop = Stop, Hub = Records.B, HubGeneration = 5, Paper = "departure", Stored = true, Taken = true, HasDeparted = true, PurgeAfter = Now });
        made["departed-purge"] = Do(departed, TenantRules.StartPurgeAfterMove(departed, Now)).MoveTo(TenantStates.Deleting, null, Now);

        var prepared = made["prepared"] = Do(null, TenantRules.Arrive(Row(TenantStates.Deleted, 4), new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "in-cluster", Records.A, 3, Hash('a'), Columns), Records.B, Now));
        var back = made["prepared-old-copy"] = prepared with { HubMove = prepared.HubMove! with { OldCopy = true, Before = new DepartedBefore(3, Records.B, 4, "departure", Stop, ClosedMarks.None, Now) } };
        made["refused-old-copy"] = Do(back, TenantRules.Refuse(back, null, Records.B));
        made["refused-prepared"] = Do(prepared, TenantRules.Refuse(prepared, null, Records.B));
        var arriving = made["arriving"] = prepared with { HubMove = prepared.HubMove! with { Paper = "arrival", Stored = true } };
        var rehearsed = made["rehearsal-target"] = Do(arriving, TenantRules.TakeCopied(arriving, Records.CopiedInRehearsal(Rehearsal, generation: 5) with { Left = 3, Result = Hash('c') }, Records.B));
        var copied = made["copied"] = Do(rehearsed, TenantRules.TakeCopied(rehearsed, Records.Copied(Stop, generation: 5, left: 3) with { Result = Hash('b') }, Records.B));
        made["arriving-suspended"] = Do(copied, TenantRules.Suspend(copied));
        made["refused"] = Do(copied, TenantRules.Refuse(copied, null, Records.B));
        made["accepted"] = Row(TenantStates.Ready, 5, copied.HubMove!.Rest());
        var accepting = copied.HubMove.Rest()! with { Accepting = true };
        made["accepting"] = Row(TenantStates.Provisioning, 5, accepting);
        // The first of the two commits of an opening, where the product has an Application of its own; the first one of a tier change is the same.
        made["accepting-waits"] = made["accepting"] with { ProductWaits = true };
        made["opening"] = Row(TenantStates.Provisioning, 3) with { ProductWaits = true };
        made["accepting-suspended"] = Row(TenantStates.Suspended, 5, accepting with { Mark = ClosedMarks.Suspended });
        made["accepted-suspended"] = Row(TenantStates.Suspended, 5, copied.HubMove.Rest()! with { Mark = ClosedMarks.Suspended });
        return made;
    }

    public static TheoryData<string> States => [.. Rows.Keys];

    [Theory]
    [MemberData(nameof(States))]
    public void TheWriter_GivesExactlyTheExample(string state) =>
        Assert.Equal(File.ReadAllText(Path.Combine(Folder, state + ".yaml")), GitCliWriter.Render(OutboxProcessor.SpecOf(Rows[state])));

    [Fact]
    public void EveryExampleIsWritten_AndTheComparisonReadsEachOne()
    {
        Assert.Equal(Directory.GetFiles(Folder).Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal), Rows.Keys.Order(StringComparer.Ordinal));
        foreach (var (state, row) in Rows)
        {
            var voice = TenantFile.Parse("tenants/acme.yaml", File.ReadAllText(Path.Combine(Folder, state + ".yaml"))).Voice;
            Assert.True((row.Generation, row.State is TenantStates.Ready or TenantStates.Provisioning) == (voice.Generation, voice.Says == Closedness.Active), $"{state}: {voice}");
        }
    }
}
