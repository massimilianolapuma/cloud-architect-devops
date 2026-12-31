using Microsoft.Extensions.Logging.Abstractions;
using TenantManager.Api.Domain;
using TenantManager.Api.Moves;
using TenantManager.Tests.Support;

namespace TenantManager.Tests.Moves;

/// <summary>A store in memory with the rules of the real one, and one that can be told to fail.</summary>
internal sealed class InMemoryRecordStore : IRecordStore
{
    public SortedDictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public bool FailReads { get; set; }

    public bool FailWrites { get; set; }

    /// <summary>The write lands and the answer is lost: the caller is told that it failed.</summary>
    public bool LoseTheAnswer { get; set; }

    /// <summary>Runs once, between the look of the caller and its write.</summary>
    public Action? BeforeNextWrite { get; set; }

    private readonly HashSet<string> _heads = [];

    /// <summary>Runs before the head is told: something happens after the caller has read the registry.</summary>
    public Action? OnHead { get; set; }

    public Task<string> HeadAsync(CancellationToken ct)
    {
        OnHead?.Invoke();
        var head = FailReads ? throw new RecordStoreException("the store does not answer", unreachable: true) : MoveText.Digest(string.Join('\n', Files.Select(f => f.Key + MoveText.Digest(f.Value))));
        _heads.Add(head);
        return Task.FromResult(head);
    }

    public async Task<RecordFiles> ReadAllAsync(CancellationToken ct) => new(await HeadAsync(ct), new HashSet<string>(_heads), new Dictionary<string, string>(Files));

    /// <summary>Runs before each read of a name, to let something happen while a step looks around.</summary>
    public Action<string>? OnRead { get; set; }

    public Task<string?> ReadAsync(string name, CancellationToken ct)
    {
        OnRead?.Invoke(name);
        return Read(name);
    }

    private Task<string?> Read(string name) => FailReads ? throw new RecordStoreException("the store does not answer", unreachable: true) : Task.FromResult(Files.GetValueOrDefault(name));

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        FailReads ? throw new RecordStoreException("the store does not answer") : Task.FromResult<IReadOnlyList<string>>(Files.Keys.ToList());

    public Task PutAsync(string name, string file, CancellationToken ct)
    {
        var before = BeforeNextWrite;
        BeforeNextWrite = null;
        before?.Invoke();
        if (FailWrites)
        {
            throw new RecordStoreException("the store takes no write");
        }
        if (!RecordStoreRules.IsThere(name, file, Files.GetValueOrDefault(name), RecordStoreRules.OppositeOf(name) is { } other && Files.ContainsKey(other)))
        {
            Files[name] = file;
        }
        return LoseTheAnswer ? throw new RecordStoreException("the answer was lost") : Task.CompletedTask;
    }
}

/// <summary>The cluster as a test says it is. Not a cluster: what a chart, a Job or Argo CD does is not seen here.</summary>
internal sealed class StandInCluster : IMoveCluster
{
    public List<MoveJob> Jobs { get; } = [];

    public string? Build { get; set; } = Records.Build;

    public bool? ArrivalIsGone { get; set; } = true;

    public bool? OldCopyIsGone { get; set; } = true;

    public bool Down { get; set; }

    public Task<IReadOnlyList<MoveJob>> JobsAsync(string tenantId, CancellationToken ct) => Answer<IReadOnlyList<MoveJob>>(Jobs.ToList());

    public Task<string?> BuildAsync(string tenantId, CancellationToken ct) => Answer(Build);

    public Task<bool?> ArrivalIsGoneAsync(Tenant tenant, CancellationToken ct) => Answer(ArrivalIsGone);

    public Task<bool?> OldCopyIsGoneAsync(Tenant tenant, CancellationToken ct) => Answer(OldCopyIsGone);

    private Task<T> Answer<T>(T value) => Down ? throw new HttpRequestException("no route to the API server") : Task.FromResult(value);

    /// <summary>The Job that a tenant file of this row has: labels as the chart gives them. With something open it fails, and says no line.</summary>
    public void RanAtTheSource(Tenant row, string data, bool closed = true, bool rehearsal = false)
    {
        var number = rehearsal ? row.HubMove!.Rehearsal : row.HubMove!.Stop;
        var mode = rehearsal ? MoveJobModes.Rehearsal : MoveJobModes.Out;
        Add(row, mode, number, closed, closed ? new(Line: Records.Line(data, rehearsal ? null : number, row.Generation, row.Id)) : null);
    }

    public void MadeThePair(Tenant row, string? key = null) => Add(row, MoveJobModes.Pair, null, true, new(PublicKey: key ?? Records.Key));

    /// <summary><paramref name="source"/>: the hash of the files that it opened; what the tenant file names, if not given.</summary>
    public void Loaded(Tenant row, string data, bool open = true, string? source = null)
    {
        Add(row, MoveJobModes.In, row.HubMove?.CopiedStop, true, new(Source: source ?? row.HubMove?.Copied, Lists: Records.ListsOf(data), FieldsOpen: open, Erasures: Records.Erased));
        ErasuresAreListed(row, source);
    }

    /// <summary>The run that looks at the list of erasures, for the files that were loaded.</summary>
    public void ErasuresAreListed(Tenant row, string? source = null) =>
        Add(row, MoveJobModes.Erasures, row.HubMove?.CopiedStop, true, new(Source: source ?? row.HubMove?.Copied, Erasures: Records.Erased, ErasuresAdded: true));

    private void Add(Tenant row, string mode, int? number, bool succeeded, MoveJobResult? result) =>
        Jobs.Add(new MoveJob($"move-{row.Id}--{mode}-{Jobs.Count}", row.Id, row.Generation, mode, number, succeeded, result));
}

/// <summary>A seal without GnuPG, for the many moves of the replay. That a signature cannot be forged is shown with the real one.</summary>
internal sealed class WordSeal(string key) : IMoveSeal
{
    /// <summary>When every signature here was made, but one that says another hour.</summary>
    public static readonly DateTimeOffset Always = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static string Sign(string text, string key, DateTimeOffset? at = null) => $"{text}signed: {key} {MoveText.Digest(text)}{(at is { } t ? $" {t.ToUnixTimeSeconds()}" : "")}\n";

    public static string TextOf(string file) => file[..file.LastIndexOf("signed: ", StringComparison.Ordinal)];

    public Task<string> SignAsync(string text, CancellationToken ct) => Task.FromResult(Sign(text, key));

    public Task<(string Text, string Fingerprint, DateTimeOffset At)> OpenAsync(string file, CancellationToken ct)
    {
        var at = file.LastIndexOf("signed: ", StringComparison.Ordinal);
        var words = at < 0 ? [] : file[at..].TrimEnd('\n').Split(' ');
        return words.Length is 3 or 4 && words[2] == MoveText.Digest(file[..at])
            ? Task.FromResult((file[..at], words[1], words.Length == 4 ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(words[3], System.Globalization.CultureInfo.InvariantCulture)) : Always)) : throw new MoveRefusedException("no good signature of this text");
    }
}

/// <summary>One hub without its HTTP server: the real service on a registry and a store in memory.</summary>
internal sealed class HubInMemory
{
    private static readonly string[] Names = [Records.A, Records.B, Records.C];
    public static readonly string EmergencyKey = new('E', 40);

    /// <summary>Three hubs at once, which the settings refuse: the rules for them stay as a net, and the tests keep that net whole.</summary>
    public static MoveOptions OptionsOf(string name) => new()
    {
        Hub = name, OnboardsFirst = Records.A, SigningKey = KeyOf(name), EmergencyKey = EmergencyKey,
        Peers = Names.Where(n => n != name).Select(n => new MovePeer { Name = n, Fingerprint = KeyOf(n) }).ToList(),
    };

    public static string KeyOf(string hub) => new((char)('A' + Array.IndexOf(Names, hub)), 40);

    /// <summary>The numbers of stops then begin with 1, which a test can read.</summary>
    public sealed class FirstDay : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public HubInMemory(string name, InMemoryTenantRegistry? registry = null, InMemoryRecordStore? store = null, TimeProvider? clock = null)
    {
        Name = name;
        Registry = registry ?? new();
        Store = store ?? new();
        var options = OptionsOf(name);
        Moves = new MoveService(Registry, Store, new MoveBook(options, new WordSeal(options.SigningKey)), options, clock ?? new FirstDay(), NullLogger<MoveService>.Instance, Cluster, Registry);
    }

    public string Name { get; }

    public InMemoryTenantRegistry Registry { get; }

    public InMemoryRecordStore Store { get; }

    public StandInCluster Cluster { get; } = new();

    public MoveService Moves { get; }

    public Tenant? Row => Registry.GetAsync("acme", CancellationToken.None).Result;
}
