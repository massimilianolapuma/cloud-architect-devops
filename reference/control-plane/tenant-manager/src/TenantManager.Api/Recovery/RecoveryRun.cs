using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Recovery;

/// <summary>
/// Where the sources are. <paramref name="KnownListFile"/> null and a cluster without a file are said by a
/// person ("none", "lost"), never guessed; so is an empty repository. <paramref name="NoMovesBy"/>: who says that this
/// hub has taken part in no move between hubs; null: its record store is read, and has to be.
/// </summary>
public sealed record RecoveryInputs(string IncidentFile, string? KnownListFile, IReadOnlyDictionary<string, string?> Clusters, bool AcceptEmptyRepository,
    RestoredTo Restored, string? NoMovesBy)
{
    /// <summary>
    /// Who says that a record store that came back older has everything again. Two people, because no program can check it: a record that
    /// both lost shows nowhere. Without a sign that something is missing nobody is asked, and nothing is said.
    /// </summary>
    public IReadOnlyList<string> StoreBy { get; init; } = [];

    /// <summary>The names of the keys in OpenBao's Transit; null: nobody read them, and the list says so.</summary>
    public string? TransitKeysFile { get; init; }
}

/// <summary>What was written, and by whose signatures.</summary>
public sealed record Applied(int Rows, int Files, IReadOnlyList<string> SignedBy)
{
    /// <summary>The files, beside the list, of the records that go to the other hub.</summary>
    public IReadOnlyList<string> HandedOut { get; init; } = [];
}

/// <summary>
/// Steps 11 and 12 of the runbook: makes the list, and writes a signed one. The writing makes the list
/// again from the sources as they are now and goes on only if it is the signed one, byte for byte. Rows
/// first, then the files in one push. Killed at any point, the way on is a new comparison.
/// </summary>
public sealed class RecoveryRun(IRecoveryStore store, GitOpsOptions gitOps, RecoveryOptions options, TimeProvider clock,
    Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<MovesRead>>? records = null)
{
    /// <summary>The product of a tenant has an Application of its own, in the settings of the service that goes on from here.</summary>
    public bool ProductApart { get; init; }

    /// <summary>Test seam: runs after each row, before the push and after it, to kill the run or to move a source.</summary>
    internal Func<string, Task>? StepForTests { get; set; }

    public async Task<Comparison> CompareAsync(RecoveryInputs inputs, CancellationToken ct)
    {
        await using var alone = await AloneAsync(ct);
        var now = clock.GetUtcNow();
        var madeAt = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        return Comparison.Of(await ReadAsync(inputs, null, ct), madeAt);
    }

    public async Task<Applied> ApplyAsync(string listFile, IReadOnlyList<string> signatures, RecoveryInputs inputs, CancellationToken ct)
    {
        if (!File.Exists(listFile))
        {
            throw new RecoveryRefusedException($"{listFile} does not exist");
        }
        await using var alone = await AloneAsync(ct);
        var bytes = await File.ReadAllBytesAsync(listFile, ct);
        var signed = await ListSignatures.VerifyAsync(bytes, signatures, options.Signers, gitOps.SigningKey, options.GnupgHome ?? gitOps.GnupgHome, ct);
        var signedBy = signed.Select(g => g.Name).ToList();
        var text = Encoding.UTF8.GetString(bytes);
        var madeAt = Comparison.MadeAtOf(text) ?? throw new RecoveryRefusedException("this is not a list of the comparison");

        var sources = await ReadAsync(inputs, madeAt, ct);
        var now = Comparison.Of(sources, madeAt);
        if (now.Text != text)
        {
            var moved = now.MovedSince(text);
            throw new RecoveryRefusedException(moved.Count > 0
                ? $"moved since the list was made: {string.Join(", ", moved)}; nothing was written: back to the comparison (step 11)"
                : "the signed list is not the one that the comparison makes from these sources; nothing was written");
        }
        var undecided = now.Entries.Where(e => e.Undecided is not null).Select(e => e.Id).ToList();
        if (undecided.Count > 0)
        {
            throw new RecoveryRefusedException($"a person decides first on {string.Join(", ", undecided)}; nothing was written");
        }

        var digest = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";
        // Stored first, and only then acted on: the kept records that the signed list names.
        foreach (var kept in now.Entries.SelectMany(e => e.PutBack))
        {
            await kept.PutBackAsync(ct);
        }
        var rows = 0;
        foreach (var entry in now.Entries)
        {
            if (entry.Row is not { } change)
            {
                continue;
            }
            var detail = change.Detail.DeepClone().AsObject();
            detail["signedBy"] = new JsonArray(signedBy.Select(n => (JsonNode?)n).ToArray());
            detail["signedWith"] = new JsonArray(signed.Select(g => (JsonNode?)g.Fingerprint).ToArray());
            detail["list"] = digest;
            if (!await store.WriteAsync(entry.AsRead, change with { Detail = detail }, ct))
            {
                throw new RecoveryRefusedException(
                    $"the row of {entry.Id} is not as it was read, and was not written; {rows} rows before it were, and no file: back to the comparison (step 11)");
            }
            rows++;
            await StepAsync($"row {entry.Id}");
        }
        var files = now.Entries.Select(e => e.File).OfType<FileChange>().ToList();
        // The files were decided on the rows as they were read: no file, if anything is not as the list left it.
        var written = Comparison.Of(await ReadAsync(inputs, madeAt, ct), madeAt);
        if (written.Entries.Any(e => e.Row is not null || e.Undecided is not null) || !written.Entries.Select(e => e.File).OfType<FileChange>().SequenceEqual(files))
        {
            var changed = written.Entries.Where(e => e.Row is not null || e.Undecided is not null || !files.Contains(e.File!) && e.File is not null).Select(e => e.Id);
            throw new RecoveryRefusedException($"changed while the rows were written: {string.Join(", ", changed)}; no file was written: back to the comparison (step 11)");
        }
        await new RecoveryWriter(gitOps).WriteAsync(sources.Head.Sha, files,
            $"Recovery {now.Incident}, list {digest}, signed by {string.Join(" and ", signedBy)}", () => StepAsync("push"), ct);
        await StepAsync("pushed");

        // Read back: the sources, compared again, leave nothing to write.
        var readBack = await ReadAsync(inputs, madeAt, ct);
        var after = Comparison.Of(readBack, madeAt);
        var left = after.Entries.Where(e => e.Row is not null || e.File is not null || e.Undecided is not null).Select(e => e.Id).ToList();
        if (left.Count > 0)
        {
            throw new RecoveryRefusedException($"written, and different again: {string.Join(", ", left)}; back to the comparison (step 11)");
        }
        await store.AcceptHeadAsync(readBack.Head.Sha, ct);
        await store.AcceptRecordStoreHeadAsync(readBack.Moves?.Head, ct);
        var handed = new List<string>();
        foreach (var record in after.Entries.Select(e => e.HandOut).OfType<HandedOut>())
        {
            var path = $"{listFile}.{record.Name.Replace('/', '-')}";
            await File.WriteAllTextAsync(path, await record.FileAsync(ct), new UTF8Encoding(false), ct);
            handed.Add(path);
        }
        return new Applied(rows, files.Count, signedBy) { HandedOut = handed };
    }

    private async Task<IAsyncDisposable> AloneAsync(CancellationToken ct) => await store.WithoutWritersAsync(ct)
        ?? throw new RecoveryRefusedException("an instance of the service in normal mode, or another recovery command, runs on this registry and could write meanwhile: stop it, or start the service with Recovery:Enabled; nothing was written");

    private Task StepAsync(string step) => StepForTests?.Invoke(step) ?? Task.CompletedTask;

    private async Task<RecoverySources> ReadAsync(RecoveryInputs inputs, DateTimeOffset? listMadeAt, CancellationToken ct)
    {
        var incident = IncidentFile.Parse(await TextAsync(inputs.IncidentFile, "incident file", ct));
        var known = inputs.KnownListFile is null ? null : KnownList.Parse(await TextAsync(inputs.KnownListFile, "last known list", ct));
        var clusters = new Dictionary<string, ClusterSnapshot?>(StringComparer.Ordinal);
        foreach (var (name, file) in inputs.Clusters)
        {
            if (file is not null && listMadeAt is { } madeAt && File.GetLastWriteTimeUtc(file) < madeAt.UtcDateTime)
            {
                throw new RecoveryRefusedException($"read cluster {name} again: its file is older than the list, so it cannot say that nothing has moved; nothing was written");
            }
            clusters[name] = file is null ? null : ClusterSnapshot.Parse(name, await TextAsync(file, $"cluster {name}", ct));
        }
        var (moves, storeBy) = await MovesAsync(inputs, known, ct);
        var repository = new GitTenantRepository(gitOps);
        var head = await repository.ReadHeadAsync(ct);
        if (head.Sha is null && !inputs.AcceptEmptyRepository)
        {
            throw new RecoveryRefusedException("the tenants repository is empty: if that is right, say so with --accept-empty-repository");
        }
        var removals = head.Sha is null ? [] : await repository.RemovalsAsync(head.Sha, ct);
        return new RecoverySources(incident, await store.SnapshotAsync(ct), head, removals, known, clusters, inputs.Restored, moves, inputs.NoMovesBy, options.Signers.Select(g => $"{g.Name.Trim()} ({g.Fingerprint.ToUpperInvariant()})").Order(StringComparer.Ordinal).ToList(), storeBy) { ClosedIds = await store.ClosedIdsAsync(ct), ProductApart = ProductApart, Keys = inputs.TransitKeysFile is null ? null : TransitKeys.Parse(await TextAsync(inputs.TransitKeysFile, "names of the keys in OpenBao", ct)) };
    }

    /// <summary>
    /// The records of the moves. An empty registry cannot know that its hub took part in one, so this is always asked:
    /// the store, or a person who says that there is none, by name, on the list that two people sign.
    /// </summary>
    private async Task<(MovesRead? Moves, string? StoreBy)> MovesAsync(RecoveryInputs inputs, KnownList? known, CancellationToken ct)
    {
        var noneBy = inputs.NoMovesBy;
        // The head of a store shows what no list of names can: that something was there and is not any more.
        var seen = new[] { (Who: "this registry", Head: await store.RecordStoreHeadAsync(ct)), (Who: "the last known list", Head: known?.RecordStore) }.Where(s => s.Head is not null).ToList();
        if (noneBy is not null && seen.Count > 0)
        {
            throw new RecoveryRefusedException($"{noneBy} says that this hub has taken part in no move, and {string.Join(" and ", seen.Select(s => s.Who))} saw a record store, at {seen[0].Head}: it is read");
        }
        if (noneBy is not null)
        {
            return records is null ? (null, null)
                : throw new RecoveryRefusedException($"{noneBy} says that this hub has taken part in no move, and its settings have a record store (Moves:Hub): the store is read");
        }
        if (records is null)
        {
            throw new RecoveryRefusedException("no record store is configured (Moves:Hub): set it, or say by name that this hub has taken part in no move");
        }
        try
        {
            var moves = await records(await store.PapersAsync(ct), ct);
            var lost = seen.Where(s => !moves.Heads.Contains(s.Head!)).Select(s => $"{s.Who} saw it at {s.Head}").ToList();
            if (lost.Count == 0)
            {
                return (moves, null);
            }
            var by = inputs.StoreBy.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return by.Count >= 2 ? (moves, string.Join(" and ", by))
                : throw new RecoveryRefusedException($"the record store of {moves.Hub} came back from an older copy: {string.Join(", ", lost)}, and it does not have that. {MoveWitness.WayOut}. Once every record of the other hub is here, and none is on its way with a person, two people say so by name: --move-records store:<name> and <name>");
        }
        catch (Exception e) when (e is RecordStoreException or MoveRefusedException)
        {
            throw new RecoveryRefusedException($"the records of the moves are not read: {e.Message}. Without them nobody can tell which tenants have left");
        }
    }

    private static async Task<string> TextAsync(string file, string what, CancellationToken ct) =>
        File.Exists(file) ? await File.ReadAllTextAsync(file, ct) : throw new RecoveryRefusedException($"{what}: {file} does not exist");
}
