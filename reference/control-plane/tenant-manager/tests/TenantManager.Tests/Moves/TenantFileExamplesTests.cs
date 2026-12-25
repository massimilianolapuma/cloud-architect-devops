using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Recovery;

namespace TenantManager.Tests.Moves;

/// <summary>
/// `reference/gitops/tenants/examples/` has the tenant file of each state of a move, exactly as the service writes it.
/// The tests of the tenant chart read the same folder. After a change of the format:
/// <c>CAD_WRITE_EXAMPLES=1 dotnet test --filter TenantFileExamples</c>, and look at the difference.
/// </summary>
public class TenantFileExamplesTests
{
    // The public half of a pair that was thrown away.
    private const string Key = "MIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEAwl/Vu/g64owFy5bga3hiaacMa/w9Ex1JpRpySjFD0zWYgYiycnqeYCtK+UCaBWr+LxLDraktiNDIaZlQkBmkPmX5Am30/l/7QtO9roRQZczNG7yKe9XLbuaJpz5nSsAlwlw/RxB4CHbtNCSYhjrL8dw3EcMXZ2LjchiDLUlUMFjVyID8ISMG0OlQWZ1WXlDFbsTOnFM35dwfFYA5bExuZn6jFHAxRIlWt2N+baFGMFMV/CcXZC/Ek5ClGnsYh6LZh8K9eUMjMiE/yXkuEVVycVzp7DfOseO42DyQyp2+mONQ3V1SJd3SJyHbu1gZaWFZ/oPqO5z+sffwVvzUJLZT53HQuoTYeJSbuxdCAYzG1AENzcfC/5kbfWX5TyoN5hGfJMjZzo7EozVZBCYra1cOcQeXE+rUyyF3pbRr0AJ5EY+f2zARh3OHogCl3H9DoZ6oHGeaz4bTlUVd1ZQZpLmR6uy7VWX5h5LF0my5AqrZ6bpwRyrtVPuxZujDfN8uiJJ1WCvqpxRsl0hCz7EPVhljuR/iPCER4vpYOch5pzNfY3kGRttsjplSV5iQHBBvXVK7QybTRxmHRDuXOiunDoH7YUskNjFrdHPB8iBXj/FvzlINRpkhHZxaVRD85tUK8JWx5wh0PK3EfYp3ef2I2jnFbbymajZ5M5m2QALMIzr1Gj0CAwEAAQ==";
    private const string Columns = "public.orders.card,public.orders.iban";

    private static readonly DateTimeOffset Now = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Folder = Path.Combine(ProviderMigration.Folder, "..", "gitops", "tenants", "examples");
    private static readonly Dictionary<string, Tenant> Rows = Made();

    private static string Hash(char c) => "sha256:" + new string(c, 64);

    private static Tenant Row(string pool, string state, int generation, HubMove? move = null) =>
        new("acme", "Acme", "prod", "standard", pool, state, generation, Now) { HubMove = move };

    /// <summary>One tenant that goes from A, where it is generation 1, to B, where it is 2; the rules make every row that they can.</summary>
    private static Dictionary<string, Tenant> Made()
    {
        var made = new Dictionary<string, Tenant>();
        Tenant Do(Tenant? row, Decision decision)
        {
            Assert.True(decision.Kind == ResultKind.Accepted, decision.Reason);
            return decision.NewRow ?? TenantRules.Apply(row!, decision, null, Now);
        }

        var arrival = Records.Arrival() with { Build = Hash('a'), Key = Key };
        var ready = Row("pool-a", TenantStates.Ready, 1);
        made["source-rehearsal"] = Do(ready, TenantRules.StartRehearsal(ready, arrival, Columns, Records.A));
        var departing = made["source-departing"] = Do(ready, TenantRules.StopForMove(ready, [], arrival, Columns, Records.A));
        made["source-departing-closed"] = Do(departing, TenantRules.Suspend(departing));
        made["source-called-off"] = Do(departing, TenantRules.CallOffMove(departing)).MoveTo(TenantStates.Ready, null, Now);
        var departed = made["source-departed"] = Row("pool-a", TenantStates.Departed, 1, new HubMove { Stop = 1, Mark = ClosedMarks.None, Hub = Records.B, HubGeneration = 2, Paper = "departure", Stored = true, Taken = true, HasDeparted = true, PurgeAfter = Now });
        made["source-purge"] = Do(departed, TenantRules.StartPurgeAfterMove(departed, Now)).MoveTo(TenantStates.Deleting, null, Now);

        var plan = new ArrivalPlan("acme", "Acme", "prod", "standard", "customer", "standard", "pool-b", Records.A, 1, Hash('a'), Columns);
        var prepared = made["target-prepared"] = Do(null, TenantRules.Arrive(null, plan, Records.B, Now));
        made["target-prepared-closed"] = Do(prepared, TenantRules.Suspend(prepared));
        var arriving = made["target-arriving"] = prepared with { HubMove = prepared.HubMove! with { Paper = "arrival", Stored = true } };
        var rehearsed = made["target-arriving-rehearsal"] = Do(arriving, TenantRules.TakeCopied(arriving, Records.CopiedInRehearsal() with { Result = Hash('c') }, Records.B));
        var copied = made["target-arriving-copied"] = Do(rehearsed, TenantRules.TakeCopied(rehearsed, Records.Copied() with { Result = Hash('b') }, Records.B));
        made["target-arriving-copied-closed"] = Do(copied, TenantRules.Suspend(copied));
        made["target-refused"] = Do(copied, TenantRules.Refuse(copied, null, Records.B));
        made["target-refused-when-prepared"] = Do(prepared, TenantRules.Refuse(prepared, null, Records.B));
        var rest = copied.HubMove!.Rest()!;
        made["target-accepted"] = Row("pool-b", TenantStates.Ready, 2, rest);
        made["target-accepted-closed"] = Row("pool-b", TenantStates.Suspended, 2, rest with { NotOpenedYet = true, Mark = ClosedMarks.Suspended });
        return made;
    }

    public static TheoryData<string> States => [.. Rows.Keys];

    [Theory]
    [MemberData(nameof(States))]
    public void TheWriter_GivesExactlyTheExample(string state)
    {
        var path = Path.Combine(Folder, state + ".yaml");
        var text = GitCliWriter.Render(OutboxProcessor.SpecOf(Rows[state]));
        if (Environment.GetEnvironmentVariable("CAD_WRITE_EXAMPLES") == "1")
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(path, text);
        }
        Assert.Equal(File.ReadAllText(path), text);
    }

    [Fact]
    public void NoOtherExampleIsThere_AndTheComparisonReadsEachOne()
    {
        Assert.Equal(Rows.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(Folder).Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.Ordinal));
        foreach (var (state, row) in Rows)
        {
            var voice = TenantFile.Parse("tenants/acme.yaml", File.ReadAllText(Path.Combine(Folder, state + ".yaml"))).Voice;
            var open = row.State == TenantStates.Ready;
            Assert.True((row.Generation, open) == (voice.Generation, voice.Says == Closedness.Active), $"{state}: {voice}");
        }
    }
}
