using System.Text;
using TenantManager.Api.GitOps;
using TenantManager.Api.Moves;
using TenantManager.Api.Registry;

namespace TenantManager.Api.Recovery;

/// <summary>
/// The command of steps 11 and 12 of the runbook, with the settings of the service:
/// <c>dotnet TenantManager.Api.dll recovery compare|apply</c>. The last line begins with OK and the exit
/// status is 0, or the step failed: 1 for a refusal, 2 for a call that leaves something unsaid.
/// </summary>
public static class RecoveryCommand
{
    private const string Usage = """
        usage:
          recovery compare <sources> --out <new file>
          recovery apply   <sources> --list <file> --signature <file> --signature <file>
          recovery add-record <file>...     puts signed records of the moves, or signed lists of ids, that the other hub gave
                                            back into this hub's store. It opens nothing
        sources:
          --incident-file <json>
          --known-list <json>|none          the last known list, or a person says that there is none
          --cluster <name>=<json>|lost      once for each cluster that a copy names, by its name in Argo CD: what
                                            reference/platform-recovery/read-cluster.sh printed, or a person
                                            says that it is lost
          --registry-at <moment>|living|unknown
          --openbao-at  <moment>|living|unknown
                                            the moment that each was brought back to, with its offset; two known
                                            moments that differ are refused
          --move-records store|"store:<name> and <name>"|none:<name>
                                            the signed records of the moves between hubs, from the store of the settings
                                            (Moves:*); the two people who say that a store that came back older has
                                            everything again; or the one who says that this hub has taken part in no move
          --accept-empty-repository         a person says that an empty tenants repository is right
        """;

    public static bool Is(string[] args) => args is ["recovery", ..];

    public static async Task<int> RunAsync(string[] args, IConfiguration config, TextWriter output, Func<string, IRecoveryStore> openRegistry, CancellationToken ct)
    {
        if (args is ["recovery", "add-record", _, ..] && args.Skip(2).All(a => a.Length > 0 && !a.StartsWith("--", StringComparison.Ordinal)))
        {
            return await AddRecordsAsync(args[2..], config, output, ct);
        }
        if (Parse(args) is not { } call)
        {
            await output.WriteLineAsync(Usage);
            return 2;
        }
        try
        {
            var options = RecoveryOptions.From(config);
            if (!options.Enabled)
            {
                throw new RecoveryRefusedException("Recovery:Enabled is not set: the comparison runs only while the service writes nothing");
            }
            var gitOps = config.GetSection("GitOps").Get<GitOpsOptions>();
            if (string.IsNullOrEmpty(gitOps?.Remote) || string.IsNullOrEmpty(gitOps.WorkDir) || string.IsNullOrEmpty(gitOps.SigningKey))
            {
                throw new RecoveryRefusedException("GitOps:Remote, GitOps:WorkDir and GitOps:SigningKey are needed");
            }
            using var store = MoveOptions.From(config) is { } m ? new GitRecordStore(m.Hub, m.StoreRemote, m.StoreWorkDir.TrimEnd(Path.DirectorySeparatorChar) + "-recovery") : null;
            var records = store is null ? null : Records(MoveOptions.From(config)!, store, config);
            var run = new RecoveryRun(openRegistry(config.GetConnectionString("Registry") ?? ""), gitOps, options, TimeProvider.System, records);
            return call.Out is { } file ? await CompareAsync(run, call.Inputs, file, output, ct) : await ApplyAsync(run, call, output, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await output.WriteLineAsync($"REFUSED {GitCliWriter.Redact(ex.Message)}");
            return 1;
        }
    }

    /// <summary>
    /// A record that is lost here is brought back as it was signed. What counts is the signature of the hub that may say it,
    /// pinned in the settings; the store refuses another file under a name, and the opposite answer.
    /// </summary>
    private static async Task<int> AddRecordsAsync(string[] files, IConfiguration config, TextWriter output, CancellationToken ct)
    {
        try
        {
            if (!RecoveryOptions.From(config).Enabled)
            {
                throw new RecoveryRefusedException("Recovery:Enabled is not set: records are brought back only while the service writes nothing");
            }
            var moves = MoveOptions.From(config) ?? throw new RecoveryRefusedException("no record store is configured (Moves:Hub)");
            using var store = new GitRecordStore(moves.Hub, moves.StoreRemote, moves.StoreWorkDir.TrimEnd(Path.DirectorySeparatorChar) + "-recovery");
            await AddRecordsAsync(files, store, new MoveBook(moves, new GnupgSeal(moves.SigningKey, moves.GnupgHome)), output, ct);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await output.WriteLineAsync($"REFUSED {GitCliWriter.Redact(ex.Message)}");
            return 1;
        }
    }

    internal static async Task AddRecordsAsync(IReadOnlyList<string> files, IRecordStore store, MoveBook book, TextWriter output, CancellationToken ct)
    {
        // All are looked at before the first is written.
        var records = new List<(string Name, string Text)>();
        foreach (var file in files)
        {
            var text = await File.ReadAllTextAsync(file, ct);
            try
            {
                records.Add((text.Contains("\nids: ", StringComparison.Ordinal) ? (await book.OpenListAsync(text, ct)).List.Name : (await book.OpenAsync(text, ct)).Record.Name, text));
            }
            catch (MoveRefusedException e)
            {
                throw new RecoveryRefusedException($"{file} is not put into the store: {e.Message}");
            }
        }
        foreach (var (name, text) in records)
        {
            await store.PutAsync(name, text, ct);
            await output.WriteLineAsync($"OK {name}");
        }
    }

    private static Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<MovesRead>> Records(MoveOptions moves, IRecordStore store, IConfiguration config) =>
        Records(store, new MoveBook(moves, new GnupgSeal(moves.SigningKey, moves.GnupgHome)), config.GetSection("Placement").Get<PlacementOptions>() ?? new PlacementOptions());

    /// <summary>The store as a comparison reads it: first it gets back what this hub signed and only its registry still has.</summary>
    internal static Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<MovesRead>> Records(IRecordStore store, MoveBook book, PlacementOptions placement)
    {
        return async (papers, ct) =>
        {
            await PutBackAsync(papers, store, book, ct);
            return await MovesRead.ReadAsync(store, book, placement, ct);
        };
    }

    /// <summary>
    /// The records that this hub signed and its registry kept, if the store lacks them. Only with a good signature, under their own name,
    /// and never beside the opposite answer: then two people had answered in its place, and the store decides.
    /// </summary>
    internal static async Task PutBackAsync(IReadOnlyDictionary<string, string> papers, IRecordStore store, MoveBook book, CancellationToken ct)
    {
        var there = (await store.ReadAllAsync(ct)).Files;
        foreach (var (name, file) in papers.Where(p => !there.ContainsKey(p.Key) && !(RecordStoreRules.OppositeOf(p.Key) is { } other && there.ContainsKey(other))).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var record = (await book.OpenAsync(file, ct)).Record;
            if (record.Name != name || (record.Signer != book.Hub))
            {
                throw new MoveRefusedException($"the registry keeps {name}, and the file is {record.Name} of {record.Signer}");
            }
            await store.PutAsync(name, file, ct);
        }
    }

    private static async Task<int> CompareAsync(RecoveryRun run, RecoveryInputs inputs, string file, TextWriter output, CancellationToken ct)
    {
        if (File.Exists(file))
        {
            throw new RecoveryRefusedException($"{file} exists: a list that people may have signed is not replaced, give the new one another name");
        }
        var comparison = await run.CompareAsync(inputs, ct);
        // Whole or not at all: a list cut short by a kill must not be there to sign.
        var part = $"{file}.{Guid.NewGuid():N}.part";
        await File.WriteAllTextAsync(part, comparison.Text, new UTF8Encoding(false), ct);
        File.Move(part, file, overwrite: false);
        await output.WriteLineAsync(comparison.Text);
        var undecided = comparison.Entries.Where(e => e.Undecided is not null).Select(e => e.Id).ToList();
        if (undecided.Count > 0)
        {
            await output.WriteLineAsync($"NOT TO BE SIGNED: {file}; a person decides first on {string.Join(", ", undecided)}");
            return 1;
        }
        await output.WriteLineAsync($"OK {file}: to be signed by two people");
        return 0;
    }

    private static async Task<int> ApplyAsync(RecoveryRun run, Call call, TextWriter output, CancellationToken ct)
    {
        var applied = await run.ApplyAsync(call.List!, call.Signatures, call.Inputs, ct);
        await output.WriteLineAsync($"OK {applied.Rows} rows and {applied.Files} files written, 0 differences; signed by {string.Join(" and ", applied.SignedBy)}");
        return 0;
    }

    private sealed record Call(RecoveryInputs Inputs, string? Out, string? List, IReadOnlyList<string> Signatures);

    /// <summary>Null for anything unclear: an unknown or repeated option, one without its value, a source of which nothing is said.</summary>
    private static Call? Parse(string[] args)
    {
        if (args is not ["recovery", "compare" or "apply", ..])
        {
            return null;
        }
        string? incident = null, known = null, file = null, list = null, registryAt = null, openBaoAt = null, moves = null;
        var clusters = new Dictionary<string, string?>(StringComparer.Ordinal);
        var signatures = new List<string>();
        var acceptEmpty = false;
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--accept-empty-repository")
            {
                acceptEmpty = true;
                continue;
            }
            if (i + 1 >= args.Length || args[i + 1].Length == 0 || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                return null;
            }
            var value = args[i + 1];
            var clear = args[i] switch
            {
                "--incident-file" => Once(ref incident, value),
                "--known-list" => Once(ref known, value),
                "--registry-at" => Once(ref registryAt, value),
                "--openbao-at" => Once(ref openBaoAt, value),
                "--move-records" => (value == "store" || (value.Split(':', 2) is ["none" or "store", var who] && !string.IsNullOrWhiteSpace(who) && who == Read.Printable(who) && (value[0] == 'n' || TwoNames(who).Length is 1 or 2))) && Once(ref moves, value),
                "--out" => Once(ref file, value),
                "--list" => Once(ref list, value),
                "--signature" => Add(signatures, value),
                "--cluster" => value.Split('=', 2) is [{ Length: > 0 } name, { Length: > 0 } source] && clusters.TryAdd(name, source == "lost" ? null : source),
                _ => false,
            };
            if (!clear)
            {
                return null;
            }
            i++;
        }
        var compare = args[1] == "compare";
        return incident is null || known is null || registryAt is null || openBaoAt is null || moves is null || clusters.Count == 0 || (compare ? file is null || list is not null || signatures.Count > 0 : list is null || file is not null)
            ? null
            : new Call(new RecoveryInputs(incident, known == "none" ? null : known, clusters, acceptEmpty, new RestoredTo(registryAt, openBaoAt), moves.StartsWith("none:", StringComparison.Ordinal) ? moves["none:".Length..].Trim() : null) { StoreBy = moves.StartsWith("store:", StringComparison.Ordinal) ? TwoNames(moves["store:".Length..]) : [] }, file, list, signatures);
    }

    /// <summary>`Bea, Cleo` or `Bea and Cleo`; the second form passes the runbook's script as one person's name does.</summary>
    private static string[] TwoNames(string said) => said.Split([",", " and "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool Once(ref string? target, string value)
    {
        var first = target is null;
        target = value;
        return first;
    }

    private static bool Add(List<string> list, string value)
    {
        list.Add(value);
        return true;
    }
}
