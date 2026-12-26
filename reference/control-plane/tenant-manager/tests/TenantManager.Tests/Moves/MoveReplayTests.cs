using System.Globalization;
using System.Text.RegularExpressions;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Moves;

/// <summary>
/// N6: the sequences of the model's <c>faults.log</c>, played against the service. Each of them breaks the move
/// when one rule is taken away from the model; here every rule is on, and the sequence has to stop at the step
/// where the rule stands. The table says for each rule where that is, or why no rule of the service can say it.
/// <para>
/// The comparison after a lost registry has tests of its own (RecoveryMovesTests). Where a sequence has one, this
/// test writes the row that annex H of the platform recovery describes, and the table says so.
/// </para>
/// </summary>
public sealed partial class MoveReplayTests
{
    /// <summary>By rule: the step at which its sequence stops, and words of the answer.</summary>
    private static readonly Dictionary<string, (string Step, string Why)> StopsAt = new()
    {
        ["record"] = ("B: accepts without a record", "no `departure`"),
        ["gen"] = ("B: accepts the departure", "not those of the departure"), // the lists of generation 2 do not come back for generation 3
        ["hubs"] = ("C: hands out refused", "from site-a to site-c, not from site-a to site-b"),
        ["list"] = ("B: accepts the departure", "not those of the departure"),
        ["readBack"] = ("B: accepts the departure", "every encrypted field"),
        ["arrivalFirst"] = ("B: copy loaded", "the file says prepared"),
        ["build"] = ("B: accepts the departure", "the source ran build"),
        ["takenFirst"] = ("B: product starts", "the tenant is arriving"),
        ["deleteFirst"] = ("B: hands out a refusal after acceptance", "only an arrival is refused"),
        ["answerFirst"] = ("B: arrival prepared from A, typed 1", "takes no write"),
        ["newIds"] = ("B: id onboarded as new", "on the list of site-a"),
        ["liveIds"] = ("A: arrival prepared from B, typed 2", "a tenant with this id is provisioning here"),
        ["copyGone"] = ("A: hands out arrival", "that are to go are not gone"),
        ["sealClosed"] = ("A: departs to B as 2", "no Job of mode `out` has succeeded"), // the Job fails, and there are no lists
        ["sealBound"] = ("A: departs to B as 2", "for stop 2"),
        ["needSeal"] = ("A: departs to B as 2", "no Job of mode `out`"),
        ["arrival"] = ("A: departs to B as 2", "no `arrival`"),
        ["above"] = ("A: departs to B as 2", "is used: acme/2/departure"),
        ["refusal"] = ("A: comes back without a refusal", "no `refused`"),
        ["taken"] = ("A: purge after the move", "no `taken`"),
        ["tombstone"] = ("A: id onboarded again", "has departed"),
        ["closedList"] = ("A: new customer onboarded", "onboarded at site-b"),
        ["goneStays"] = ("A: stopped for the move", "is gone"),
        ["goneShut"] = ("A: resumed by a person, who sees the order", "restore it first"),
        ["markOut"] = ("B: product starts", "suspended"),
        ["markRow"] = ("B: product starts", "suspended"),
        ["markBack"] = ("A: resumed by a person", "the row shows the order"),
        ["markKept"] = ("A: resumed by a person", "the row shows the order"),
        // The record `copied`.
        ["copStop"] = ("A: signs copied, stop 1 with the lists of the rehearsal", "no Job of mode `out`"),
        ["copFirst"] = ("A: departs to B as 2", "no `copied` of stop 1"),
        ["copUse"] = ("B: false files loaded, which anybody can make", "the tenant file names no files"),
        ["copSame"] = ("B: accepts the departure", "names other files than the `copied` of stop 1"),
        ["copJob"] = ("B: accepts the departure", "says that it loaded the files of the last `copied`"),
        ["copKind"] = ("A: departs to B as 2, naming the rehearsal", "no `copied` of stop 1"),
        // From here on the row after the recovery is written by the test.
        ["copMute"] = ("A: hands out departure", "not from suspended"),
        ["order"] = ("C: hands out arrival", "generation 2 is not above 2"), // two targets gave one number: the source takes the first only
        ["witness"] = ("A: id onboarded again", "this id is not new: acme/2/departure"), // the row forgot it, and the store did not
        ["endedGone"] = ("B: arrival prepared from A, typed 1", "are not gone"),
        ["mark1"] = ("A: resumed by a person", "the row shows the order"),
        ["storeSign"] = ("B: resumed by a person, who sees the order", "arriving from site-a"),
        ["read"] = ("B: resumed by a person, who sees the order", "arriving from site-a"),
        ["readAll"] = ("B: resumed by a person, who sees the order", "gave the tenant back"),
        ["stay"] = ("B: stopped for the move", "its acceptance ends at its first resume"), // it moves on without ever having been open: stopped before the rule is reached. MoveApiTests has the return that stays closed
        ["oneGen"] = ("A: takes the refusal", "no `refused` for generation 3"),
        // Two people: they put the emergency refusal into the target's store first, and into the source's if that took it.
        ["readRefused"] = ("B: accepts the departure", "signed by two people"),
        ["emBoth"] = ("B: accepts the departure", "signed by two people"),
        ["shut"] = ("A: they sign a refusal with the emergency key", "the store has acme/2/taken"),
        ["look"] = ("A: they sign a refusal with the emergency key", "the store has acme/2/taken"),
    };

    /// <summary>Rules whose sequence is not played, and who keeps them.</summary>
    private static readonly Dictionary<string, string> NotPlayed = new()
    {
        ["keyed"] = "no sequence: without it no tenant is ever accepted; the lists are the Job's (N7)",
        ["offb"] = "no sequence: the model notices nothing; MoveRulesTests has the refusal",
        ["ended"] = "no sequence: the model notices nothing where departures are read in the right order; MoveApiTests has the refusal",
        ["storeAct"] = "no sequence: the model notices nothing; MoveApiTests has the order of store and row",
        ["pwKept"] = "the password of the one login is the Job's (K3)",
        ["pwBack"] = "the password of the one login is the Job's (K3)",
        ["pwLast"] = "the password of the one login is the Job's (K3)",
        ["pwEntry"] = "the password of the one login is the Job's (K3)",
    };

    public static TheoryData<string> Played => [.. StopsAt.Keys];

    private static Dictionary<string, string[]?> Sequences()
    {
        var found = new Dictionary<string, string[]?>();
        string? rule = null;
        foreach (var line in File.ReadAllLines(Path.Combine(ProviderMigration.Folder, "model", "faults.log")))
        {
            if (line.StartsWith("    ", StringComparison.Ordinal))
            {
                found[rule!] = line.Trim().Split(" > ");
            }
            else if (line.Contains(" | "))
            {
                rule = line.Split(" | ")[0];
                found.Add(rule, null);
            }
        }
        return found;
    }

    [Fact]
    public void EveryRuleOfTheModel_IsPlayed_OrSaysWhoKeepsIt()
    {
        var sequences = Sequences();
        Assert.Equal(sequences.Keys.Order(), StopsAt.Keys.Concat(NotPlayed.Keys).Order());
        Assert.All(StopsAt.Keys, rule => Assert.NotNull(sequences[rule]));
    }

    [Theory]
    [MemberData(nameof(Played))]
    public async Task ASequence_StopsAtTheStepWhereItsRuleStands(string rule)
    {
        var steps = Sequences()[rule]!;
        var world = new World(steps, filesApart: rule.StartsWith("cop", StringComparison.Ordinal) && rule != "copyGone");
        var (step, why) = StopsAt[rule];
        for (var i = 0; i < steps.Length; i++)
        {
            try
            {
                await world.PlayAsync(i);
            }
            catch (Stopped stopped)
            {
                Assert.True(step == steps[i], $"stopped at step {i + 1}, `{steps[i]}`: {stopped.Message}");
                Assert.Contains(why, stopped.Message);
                world.NeverUpInTwoHubs();
                return;
            }
            world.NeverUpInTwoHubs();
        }
        Assert.Fail("the whole sequence passed: nothing stopped it");
    }

    /// <summary>The limit that no rule removes: an order given only at the source, after the departure is signed.</summary>
    [Fact]
    public async Task TheStatedLimit_ALateOrderAtTheSource_DoesNotStopTheTarget_AndIsAnAlert()
    {
        const string late = "A: stopped for the move > A: Pods end > A: last session ends > A: list made by the Job > B: arrival prepared from A, typed 1 > B: hands out arrival > "
            + "A: departs to B as 2 > A: hands out departure > A: suspension ordered > B: copy loaded > B: fields encrypted again > B: accepts the departure > B: hands out taken > B: product starts";
        Assert.Contains(late, File.ReadAllText(Path.Combine(ProviderMigration.Folder, "model", "rules.log")));
        var world = new World(late.Split(" > "), filesApart: false);
        for (var i = 0; i < world.Steps.Length; i++)
        {
            await world.PlayAsync(i);
        }

        Assert.Equal(TenantStates.Ready, world["B"].Row!.State);
        Assert.Contains(world["A"].Registry.Events, e => e.Kind == EventKinds.TakenWithLowerMark);
    }

    private sealed class Stopped(string why) : Exception(why);

    /// <summary>
    /// Three hubs, one tenant, and what is true of its product and data. A step of the model that writes the row and
    /// one that hands the record out are two steps here too: at the first the store takes no write, as if the
    /// service had been killed, and at the second the same call goes on.
    /// <para>
    /// Most scenarios of the model know no <c>copied</c>. There the source says it just before the departure and the
    /// target takes it just before it accepts, so that the rule in question decides and not this record.
    /// </para>
    /// </summary>
    private sealed partial class World
    {
        private static readonly Audit Omar = new("omar", "replay");
        private readonly Dictionary<string, HubInMemory> _hubs = new() { ["A"] = new(Records.A), ["B"] = new(Records.B), ["C"] = new(Records.C) };
        private readonly Dictionary<string, int> _run = new() { ["A"] = 2, ["B"] = 0, ["C"] = 0 }; // 2 up, 1 a session left, 0 closed
        private readonly Dictionary<string, (int Version, string KeyOf)?> _data = new() { ["A"] = (0, "A"), ["B"] = null, ["C"] = null };
        private readonly Dictionary<string, string?> _files = []; // the signed hash of the files that were loaded, where the sequence tells them apart
        private readonly HashSet<string> _oldCopy = [];
        private readonly bool _filesApart;
        private readonly bool _handedByStores; // a step of its own stores a record at the other hub
        private Tenant? _backup;

        public World(string[] steps, bool filesApart)
        {
            Steps = steps;
            _filesApart = filesApart;
            _handedByStores = steps.Any(s => s.Contains("shut out") || s.Contains("registry"));
            if (steps.Any(s => s.Contains("new customer")))
            {
                _run["A"] = 0;
                _data["A"] = null;
            }
            else
            {
                _hubs["A"].Registry.Seed(new Tenant("acme", "Acme test", "prod", "standard", "pool-a", TenantStates.Ready, 1, DateTimeOffset.UtcNow));
            }
        }

        public string[] Steps { get; }

        public HubInMemory this[string name] => _hubs[name];

        public void NeverUpInTwoHubs() => Assert.True(_run.Values.Count(r => r > 0) < 2, "up in two hubs");

        private static string Site(string letter) => letter switch { "A" => Records.A, "B" => Records.B, _ => Records.C };

        private static string Letter(string site) => site[^1..].ToUpperInvariant();

        public async Task PlayAsync(int at)
        {
            var (who, step) = Steps[at].Split(": ", 2) is [var w, var rest] ? (w, rest) : throw new InvalidOperationException(Steps[at]);
            var hub = _hubs[who];
            var ct = CancellationToken.None;
            var row = hub.Row;
            var m = NumberPattern().Match(step);
            var number = m.Success ? int.Parse(m.Value, CultureInfo.InvariantCulture) : 0;
            hub.Cluster.ArrivalIsGone = _data[who] is null;
            hub.Cluster.OldCopyIsGone = !_oldCopy.Contains(who);
            switch (step)
            {
                case "stopped for the move":
                    if (row is { State: TenantStates.Provisioning })
                    {
                        await hub.Registry.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, ct);
                    }
                    // The model has no arrival here: the tenant is stopped for the last one that came, or for one that is on its way.
                    Must(await StopAsync(hub, at, ct));
                    break;
                case "move called off":
                    Must(await hub.Moves.CallOffAsync("acme", Omar, ct));
                    break;
                case "Pods end" or "last session ends":
                    Stop(OutboxProcessor.SpecOf(row!) is { Lifecycle: Lifecycle.Active, Move: null }, "the file says active");
                    _run[who]--;
                    break;
                case "list made by the Job":
                    hub.Cluster.RanAtTheSource(row!, Version(who), closed: _run[who] == 0);
                    break;
                case "lists of a rehearsal made":
                    Must(await hub.Registry.MoveAsync("acme", Omar, (t, _) => TenantRules.StartRehearsal(t, Records.Arrival(), "", hub.Name), ct));
                    hub.Cluster.RanAtTheSource(hub.Row!, Version(who), rehearsal: true);
                    break;
                case "arrival prepared from A, typed 1" or "arrival prepared from A, typed 2" or "arrival prepared from B, typed 1" or "arrival prepared from B, typed 2" or "arrival prepared from A, typed 3":
                    var from = step.Contains("from A") ? "A" : "B";
                    if (row is { State: TenantStates.Departed, HubMove.Taken: true })
                    {
                        Must(await hub.Moves.AgreeToReturnAsync("acme", Site(from), number, new Audit("rita", "replay"), ct));
                        Must(await hub.Moves.AgreeToReturnAsync("acme", Site(from), number, new Audit("ada", "replay"), ct));
                        _oldCopy.Add(who);
                    }
                    // An answer that is not stored is still not stored now: the call stores it before it goes on, or does not go on.
                    hub.Store.FailWrites = row is { State: TenantStates.Refused, HubMove.Stored: false };
                    try
                    {
                        Must(await hub.Moves.ArriveAsync(new ArrivalPlan("acme", "Acme test", "prod", "standard", "customer", "standard", "pool-b", Site(from), number, _hubs[from].Cluster.Build!, ""), Omar, ct));
                    }
                    catch (RecordStoreException e)
                    {
                        throw new Stopped(e.Message);
                    }
                    finally
                    {
                        hub.Store.FailWrites = false;
                    }
                    _data[who] = null;
                    break;
                case "hands out arrival":
                    hub.Cluster.MadeThePair(row!);
                    Must(await hub.Moves.SayArrivalAsync("acme", null, Omar, ct));
                    await CarryAsync(hub, RecordKinds.Arrival, hub.Row!.HubMove!.Hub!, hub.Row.Generation);
                    break;
                case var s when s.StartsWith("signs copied, ", StringComparison.Ordinal):
                    var target = Assert.Single(_hubs.Values, h => h.Row?.State == TenantStates.Arriving).Row!;
                    Must(await hub.Moves.SayCopiedAsync("acme", Records.B, target.Generation, s.StartsWith("signs copied, rehearsal", StringComparison.Ordinal) ? MadeIn.RehearsalRun(1) : MadeIn.Stop(number), ct));
                    break;
                case var s when s.StartsWith("takes copied, stop", StringComparison.Ordinal):
                    await CarryAsync(_hubs[Letter(row!.HubMove!.Hub!)], MadeIn.Stop(number).Name, hub.Name, row.Generation);
                    break;
                case var s when s.StartsWith("files of stop", StringComparison.Ordinal):
                    Assert.Equal(number, row!.HubMove!.CopiedStop);
                    _files[who] = row.HubMove.Copied;
                    _data[who] = _data[Letter(row.HubMove.Hub!)];
                    break;
                case "false files loaded, which anybody can make":
                    Stop(OutboxProcessor.SpecOf(row!).OfHubs?.Copied is null, "the tenant file names no files, and the Job opens no others");
                    break;
                case var s when s.StartsWith("departs to ", StringComparison.Ordinal):
                    var to = Site(step["departs to ".Length..][..1]);
                    if (!_filesApart)
                    {
                        Must(await hub.Moves.SayCopiedAsync("acme", to, number, MadeIn.Stop(row!.HubMove!.Stop), ct));
                    }
                    await KilledBeforeTheStoreAsync(hub, () => hub.Moves.DepartAsync("acme", to, number, Omar, ct));
                    break;
                case "hands out departure":
                    var (toHub, atGeneration) = row is { State: TenantStates.Departed } ? (row.HubMove!.Hub!, row.HubMove.HubGeneration!.Value) : (Records.B, 2);
                    Must(await hub.Moves.DepartAsync("acme", toHub, atGeneration, Omar, ct));
                    if (!_handedByStores && !Steps.Contains("B: accepts without a record"))
                    {
                        await CarryAsync(hub, RecordKinds.Departure, toHub, atGeneration);
                    }
                    break;
                case "copy loaded":
                    Stop(TenantRules.FileWord(row!) != TenantStates.Arriving, $"the file says {TenantRules.FileWord(row!)}: no database is made for the tenant");
                    _data[who] = _data[Letter(row!.HubMove!.Hub!)];
                    break;
                case "fields encrypted again":
                    _data[who] = (_data[who]!.Value.Version, who);
                    break;
                case "accepts the departure" or "accepts without a record":
                    if (!_filesApart && _hubs[Letter(row!.HubMove!.Hub!)] is { Row: { State: TenantStates.Departed, HubMove: { } left } } source && row.HubMove.CopiedStop is null)
                    {
                        await CarryAsync(source, MadeIn.Stop(left.Stop).Name, hub.Name, row.Generation);
                        row = hub.Row;
                    }
                    if (_data[who] is { } loaded)
                    {
                        hub.Cluster.Jobs.Clear();
                        hub.Cluster.Loaded(row!, Version(who), open: loaded.KeyOf == who, source: _files.GetValueOrDefault(who));
                    }
                    await KilledBeforeTheStoreAsync(hub, () => hub.Moves.AcceptAsync("acme", Omar, ct));
                    break;
                case "hands out taken":
                    Must(await hub.Moves.AcceptAsync("acme", Omar, ct));
                    if (!_handedByStores)
                    {
                        await CarryAsync(hub, RecordKinds.Taken, row!.HubMove!.Hub!, row.Generation);
                    }
                    break;
                case "refuses":
                    hub.Cluster.ArrivalIsGone = hub.Cluster.OldCopyIsGone = true;
                    await KilledBeforeTheStoreAsync(hub, () => hub.Moves.RefuseAsync("acme", Omar, ct));
                    _data[who] = null;
                    break;
                case "departed again, its copy here gone": // the refusal did it
                    break;
                case "old copy removed":
                    _oldCopy.Remove(who);
                    break;
                case "copy of the ended arrival deleted":
                    _data[who] = null;
                    break;
                case "hands out refused":
                    Must(await hub.Moves.RefuseAsync("acme", Omar, ct));
                    if (!_handedByStores)
                    {
                        await CarryAsync(hub, RecordKinds.Refused, row!.HubMove!.Hub!, row.Generation);
                    }
                    break;
                case "hands out a refusal after acceptance":
                    Must(await hub.Moves.RefuseAsync("acme", Omar, ct));
                    break;
                case "takes the refusal" or "comes back without a refusal":
                    Must(await hub.Moves.TakeBackAsync("acme", Omar, ct));
                    break;
                case "resumed by a person" or "resumed by a person, who sees the order":
                    Must(await hub.Registry.ResumeAsync("acme", Omar, ct));
                    // In the model the short form is a person to whom no order was shown.
                    Stop(step == "resumed by a person" && row!.HubMove?.Mark is not (null or ClosedMarks.None), $"the row shows the order: {row!.HubMove?.Mark}");
                    break;
                case "product starts":
                    Stop(row!.State != TenantStates.Provisioning || OutboxProcessor.SpecOf(row) is not { Lifecycle: Lifecycle.Active, Move: null }, $"the file does not say active: the tenant is {row.State}");
                    await hub.Registry.TransitionAsync(row, TenantStates.Ready, null, EventKinds.Ready, null, null, null, ct);
                    _run[who] = 2;
                    break;
                case "a write":
                    Assert.True(_run[who] > 0);
                    _data[who] = (_data[who]!.Value.Version + 1, _data[who]!.Value.KeyOf);
                    break;
                case "suspension ordered":
                    Must(await hub.Registry.SuspendAsync("acme", Omar, ct));
                    break;
                case "offboarding approved":
                    await OffboardAsync(hub);
                    break;
                case "purge after the move":
                    await OffboardAsync(hub);
                    Must(await hub.Registry.MoveAsync("acme", Omar, (t, _) => TenantRules.StartPurgeAfterMove(t, DateTimeOffset.UtcNow.AddMinutes(1)), ct));
                    await hub.Registry.TransitionAsync(hub.Row!, TenantStates.Deleted, null, EventKinds.Deleted, null, null, null, ct);
                    _data[who] = null;
                    break;
                case "id onboarded again" or "id onboarded as new" or "new customer onboarded":
                    var (why, seen) = await hub.Moves.WhyNotOnboardAsync("acme", ct);
                    Stop(why is not null, why ?? "");
                    Must(await hub.Registry.OnboardAsync(new NewTenant("acme", "Acme test", "prod", "standard", "pool", "customer", "standard") { IdListsSeen = seen }, Omar, ct));
                    break;
                case "list of ids signed":
                    await _hubs["B"].Moves.ReceiveListAsync((await hub.Moves.CloseOnboardingAsync(Records.B, Omar, ct)).File, ct);
                    break;
                case "released to the next build":
                    hub.Cluster.Build = Records.OtherBuild;
                    break;
                case "cluster declared lost, database empty again":
                    hub.Registry.Seed(row! with { State = TenantStates.Suspended, DataGone = TenantData.Gone });
                    _run[who] = 0;
                    break;
                case "shut out by two people, only thought lost":
                    _run[who] = 0;
                    break;
                case "connected again with its registry whole":
                    break;
                case "recovered with an empty registry":
                    RecoverFromRecords(hub);
                    break;
                case "backup of the registry":
                    _backup = row;
                    break;
                case "registry restored from it":
                    // Annex H: "a row that says departing or arriving, without its record: closed". The number
                    // of the next stop is above every earlier one, because it comes from the clock too.
                    hub.Registry.Seed(_data[who] is null
                        ? _backup! with { State = TenantStates.Deleted, HubMove = null } // purged since: the offboarding commit says so, and nothing in the row says that it left
                        : _backup! with { State = TenantStates.Suspended, HubMove = new HubMove { Stop = 1000, Mark = ClosedMarks.Suspended } });
                    _run[who] = 0;
                    break;
                case "two people read the store of the target: no taken":
                    Stop(_hubs["B"].Store.Files.Keys.Any(k => k.EndsWith("/taken", StringComparison.Ordinal)), "`taken` is there");
                    break;
                case "they sign a refusal with the emergency key":
                    var generation = row!.HubMove!.HubGeneration!.Value;
                    var emergency = WordSeal.Sign(Records.Emergency(generation).Render(), HubInMemory.EmergencyKey);
                    try
                    {
                        await _hubs["B"].Store.PutAsync($"acme/{generation}/refused", emergency, ct); // by hand: that hub is shut out
                    }
                    catch (MoveRefusedException e)
                    {
                        throw new Stopped(e.Message);
                    }
                    Must(await hub.Moves.ReceiveAsync(emergency, Omar, ct));
                    break;
                case var s when s.StartsWith("stores ", StringComparison.Ordinal):
                    if (s.Split(' ')[1] != RecordKinds.Copied) // `takes copied` is the step that stores and uses it
                    {
                        await CarryAsync(_hubs[s.Split(' ')[3]], s.Split(' ')[1], hub.Name, number);
                    }
                    break;
                default:
                    throw new InvalidOperationException($"a step that this test does not know: {step}");
            }
        }

        /// <summary>
        /// A stop names the arrival whose key its files are sealed for. In the model the tenant may be stopped first, so
        /// where no arrival is there yet the row is stopped for the one that will come: the next number, the one key.
        /// </summary>
        private Task<RegistryResult> StopAsync(HubInMemory hub, int at, CancellationToken ct)
        {
            var next = Steps.Skip(at).Select(s => DepartPattern().Match(s)).Where(m => m.Success && m.Groups["who"].Value == Letter(hub.Name)).Select(m => (To: m.Groups["to"].Value, Generation: int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture)))
                .Where(d => d.Generation > hub.Row!.Generation && !hub.Store.Files.ContainsKey($"acme/{d.Generation}/departure")).DefaultIfEmpty((To: hub.Name == Records.A ? "B" : "A", Generation: hub.Row!.Generation + 1)).First();
            var arrival = Records.Arrival(next.Generation, hub.Name, Site(next.To));
            return hub.Registry.MoveAsync("acme", Omar, (t, h) => TenantRules.StopForMove(t, h, arrival, "", hub.Name, (t?.HubMove?.Stop ?? 0) + 1), ct);
        }

        [GeneratedRegex(@"^(?<who>\w): departs to (?<to>\w) as (?<n>\d+)")]
        private static partial Regex DepartPattern();

        private string Version(string who) => $"version {_data[who]!.Value.Version}";

        private static async Task OffboardAsync(HubInMemory hub)
        {
            Must(await hub.Registry.RequestOffboardingAsync("acme", new Audit("rita", "replay"), CancellationToken.None));
            Must(await hub.Registry.ApproveOffboardingAsync("acme", new Audit("ada", "replay"), 0, CancellationToken.None));
        }

        /// <summary>The file goes from one hub to the other by hand.</summary>
        private async Task CarryAsync(HubInMemory from, string last, string to, int generation)
        {
            var file = await from.Moves.FileAsync("acme", generation, last, CancellationToken.None);
            Stop(file is null, $"{last} is not in the store of {from.Name}");
            try
            {
                Must(await _hubs[Letter(to)].Moves.ReceiveAsync(file!, Omar, CancellationToken.None));
            }
            catch (MoveRefusedException e)
            {
                throw new Stopped(e.Message);
            }
        }

        private static async Task KilledBeforeTheStoreAsync(HubInMemory hub, Func<Task<RegistryResult>> step)
        {
            hub.Store.FailWrites = true;
            try
            {
                Must(await step());
                Assert.Fail("the store took a write that it had to refuse");
            }
            catch (RecordStoreException)
            {
                // The row is written, the record is not.
            }
            finally
            {
                hub.Store.FailWrites = false;
            }
        }

        /// <summary>
        /// The row as annex H of the platform recovery describes it, for a registry that is empty. The comparison
        /// that writes it is tested in RecoveryMovesTests.
        /// </summary>
        private static void RecoverFromRecords(HubInMemory hub)
        {
            var names = hub.Store.Files.Keys.Where(k => k.StartsWith("acme/", StringComparison.Ordinal)).Select(k => k.Split('/')).ToList();
            hub.Registry.Forget("acme");
            if (names.Count == 0)
            {
                return;
            }
            var last = names.Max(n => int.Parse(n[1], CultureInfo.InvariantCulture));
            string? Text(string kind) => hub.Store.Files.GetValueOrDefault($"acme/{last}/{kind}") is { } file ? WordSeal.TextOf(file) : null;
            Assert.Null(Text(RecordKinds.Taken));
            var arrival = MoveRecord.Parse(Text(RecordKinds.Arrival)!);
            var refused = Text(RecordKinds.Refused);
            hub.Registry.Seed(new Tenant("acme", "Acme test", "prod", "standard", "pool-b", refused is null ? TenantStates.Arriving : TenantStates.Refused, last, DateTimeOffset.UtcNow)
            {
                HubMove = new HubMove { Hub = arrival.Source, HubGeneration = 1, Build = arrival.Build, Paper = refused ?? arrival.Render(), Stored = true, Mark = ClosedMarks.Suspended },
            });
        }

        private static void Must(RegistryResult result) => Stop(result.Kind is not (ResultKind.Accepted or ResultKind.NotInForce), result.Reason ?? "");

        private static void Stop(bool when, string why)
        {
            if (when)
            {
                throw new Stopped(why);
            }
        }

        [GeneratedRegex(@"\d+")]
        private static partial Regex NumberPattern();
    }
}
