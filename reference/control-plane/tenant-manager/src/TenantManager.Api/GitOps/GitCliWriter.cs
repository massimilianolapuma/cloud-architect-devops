using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TenantManager.Api.Domain;
using TenantManager.Api.Moves;

namespace TenantManager.Api.GitOps;

/// <summary>
/// Writes <c>tenants/&lt;id&gt;.yaml</c> with the <c>git</c> command line (plan
/// Task 9, ADR 0006). Every write starts from the remote head, which must be a
/// commit signed with the service's key; every commit is signed with that key.
/// The file is a pure function of the spec, so writing the same spec twice
/// writes no commit. A rejected push is retried once on the new head: since the
/// file does not depend on the rest of the tree, rebuilding the commit there is
/// the rebase, without conflicts to resolve.
/// <para>
/// It writes only on a head that the registry recorded (<see cref="IRepositoryHeads"/>), and looks at that also
/// before it says that a file is already as wanted.
/// </para>
/// </summary>
public sealed partial class GitCliWriter(GitOpsOptions options, IPurgeVerificationLookup purges, IRepositoryHeads? heads = null) : IGitOpsWriter
{
    private readonly GitRemote _remote = GitRemote.Of(options.Remote);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Test seam: runs before each push, to make the remote move under the writer.</summary>
    internal Func<Task>? BeforePushForTests { get; set; }

    /// <summary>How long a push may take. While it runs, a request for the same tenant waits.</summary>
    internal TimeSpan PushLimit { get; set; } = TimeSpan.FromSeconds(20);

    public async Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct, PushGuard? guard = null) =>
        (await WriteAsync(spec, verb: null, guard, ct)).Sha;

    /// <summary>
    /// The reconciler's repair (design D3): writes the file of a live tenant back when it is
    /// missing or differs, with the message <c>tenant(&lt;id&gt;): restore</c>. Null when the
    /// file on the head is already the wanted one, so nothing was written.
    /// </summary>
    public async Task<string?> RestoreTenantAsync(TenantSpec spec, CancellationToken ct, PushGuard? guard = null)
    {
        var (sha, written) = await WriteAsync(spec, verb: "restore", guard, ct);
        return written ? sha : null;
    }

    private async Task<(string Sha, bool Written)> WriteAsync(TenantSpec spec, string? verb, PushGuard? guard, CancellationToken ct)
    {
        var content = Render(spec);
        var path = FilePath(spec.Id);
        await _gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var (blocked, foreign) = await SyncAsync(spec.Id, ct, mayClose: verb is null && spec.Lifecycle != Lifecycle.Active);
                var full = Path.Combine(options.WorkDir, path);
                var old = File.Exists(full) ? await File.ReadAllTextAsync(full, ct) : null;
                if (old == content)
                {
                    return (await HeadAsync(ct), false);
                }
                // Whatever else waits for this tenant, a row that is closed closes the file that is there, and changes nothing more of it.
                var written = blocked is null ? content : old is null ? null : Closed(old);
                if (written is null || written == old)
                {
                    throw new UnknownHeadException(blocked!);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, written, new UTF8Encoding(false), ct);
                await GitOk(ct, "add", "--", path);
                var sha = await CommitAsync(verb is null ? Message(spec.Id, written, old) : $"tenant({spec.Id}): {verb}", ct);
                if (await PushAsync(spec.Id, sha, foreign, guard, ct))
                {
                    return written == content ? (sha, true) : throw new UnknownHeadException($"tenants/{spec.Id}.yaml is closed in {sha}, and the rest of what its row says waits: {blocked}");
                }
                if (attempt == 1)
                {
                    throw new GitPushRejectedException($"push of {path} rejected twice");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RemoveTenantAsync(string id, PurgeVerified proof, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (!TenantIds.IsValid(id))
        {
            throw new ArgumentException($"invalid tenant id {id}", nameof(id));
        }
        if (!await purges.IsPurgeVerifiedAsync(id, proof, ct))
        {
            throw new PurgeNotVerifiedException($"no purge verification event {proof.EventId} for tenant {id}");
        }

        var path = FilePath(id);
        await _gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await SyncAsync(id, ct);
                var full = Path.Combine(options.WorkDir, path);
                if (!File.Exists(full))
                {
                    return await HeadAsync(ct);
                }
                if (!(await File.ReadAllTextAsync(full, ct)).Contains("lifecycle: \"purge\"\n", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"{path} is not in lifecycle purge; the purge commit comes first");
                }

                await GitOk(ct, "rm", "--quiet", "--", path);
                var sha = await CommitAsync($"tenant({id}): offboard", ct);
                if (await PushAsync(id, sha, false, null, ct))
                {
                    return sha;
                }
                if (attempt == 1)
                {
                    throw new GitPushRejectedException($"push removing {path} rejected twice");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The file, fields in a fixed order, every string quoted.</summary>
    public static string Render(TenantSpec spec)
    {
        if (!TenantIds.IsValid(spec.Id))
        {
            throw new ArgumentException($"invalid tenant id {spec.Id}", nameof(spec));
        }
        if (!TenantEnvironments.IsKnown(spec.Env))
        {
            throw new ArgumentException($"invalid environment {spec.Env}", nameof(spec));
        }
        if (spec.Generation < 1)
        {
            throw new ArgumentException("generation must be positive", nameof(spec));
        }
        if (!Tiers.IsKnown(spec.Tier))
        {
            throw new ArgumentException($"invalid tier {spec.Tier}", nameof(spec));
        }
        if (spec.Class is not ("customer" or "internal"))
        {
            throw new ArgumentException($"invalid class {spec.Class}", nameof(spec));
        }
        if (!PlacementOptions.IsClusterName(spec.Cluster))
        {
            throw new ArgumentException("invalid cluster name", nameof(spec));
        }
        if (!Rings.IsKnown(spec.Ring))
        {
            throw new ArgumentException($"invalid ring {spec.Ring}", nameof(spec));
        }
        // Only the move from standard to premium is built (design D10): its copy and retire phases.
        // The other words are the states of a move between hubs (ADR 0018).
        if (spec.Move is not (null or "standard-to-premium" or "standard-to-premium-retire") && !TenantRules.IsFileWord(spec.Move))
        {
            throw new ArgumentException($"invalid move {spec.Move}", nameof(spec));
        }
        if (spec.ProductWaits && (spec.Lifecycle != Lifecycle.Active || TenantRules.IsFileWord(spec.Move)))
        {
            throw new ArgumentException("a file that closes a tenant has no productWaits", nameof(spec));
        }
        if (spec.Logins is { Count: 0 or > LoginList.Most } || (spec.LoginsLeave is { } leaving && (spec.Logins is null || leaving.Count is 0 or > LoginList.MostThatLeave || leaving.Any(spec.Logins.Contains))))
        {
            throw new ArgumentException($"no such lists of logins: {spec.Logins}; leaving {spec.LoginsLeave}", nameof(spec));
        }
        // A list without a value is written: it may be one that closes the tenant, and nothing may stand in the way of that.
        if (spec.LoginsRequest is { } request && (spec.Logins is null || !LoginsRequests.IsOne(request)))
        {
            throw new ArgumentException($"no such loginsRequest beside the logins {spec.Logins}: {request}", nameof(spec));
        }
        if (WhyNotWritten(spec) is { } unfit)
        {
            throw new ArgumentException($"the fields of a move between hubs do not fit together: {unfit}", nameof(spec));
        }

        var sb = new StringBuilder();
        sb.Append($"id: \"{spec.Id}\"\n");
        sb.Append($"env: \"{spec.Env}\"\n");
        sb.Append($"generation: {spec.Generation}\n");
        sb.Append($"tier: \"{spec.Tier}\"\n");
        sb.Append($"class: \"{spec.Class}\"\n");
        sb.Append($"cluster: \"{spec.Cluster}\"\n");
        sb.Append($"ring: \"{spec.Ring}\"\n");
        sb.Append($"lifecycle: \"{LifecycleValue(spec.Lifecycle)}\"\n");
        if (spec.Move is not null)
        {
            sb.Append($"move: \"{spec.Move}\"\n");
        }
        if (spec.ProductWaits)
        {
            sb.Append("productWaits: true\n");
        }
        sb.Append(LoginLines(spec.Logins, spec.LoginsLeave, spec.LoginsRequest));
        if (spec.OfHubs is { } move)
        {
            static string Files(SourceFiles f) => f.Result is null ? $"{{\"stop\": {f.Stop}}}" : $"{{\"result\": \"{f.Result}\", \"generation\": {f.Generation}, \"stop\": {f.Stop}}}";
            void Line(string name, string? value)
            {
                if (value is not null)
                {
                    sb.Append(name).Append(": ").Append(value).Append('\n');
                }
            }
            Line("oldCopy", move.OldCopy ? "true" : null);
            Line("stop", move.Stop?.ToString(CultureInfo.InvariantCulture));
            Line("arrival", move.Arrival is { } arrival ? $"{{\"generation\": {arrival.Generation}, \"publicKey\": \"{arrival.PublicKey}\"}}" : null);
            Line("arrivalChart", move.ArrivalChart is null ? null : $"\"{move.ArrivalChart}\"");
            Line("copied", move.Copied is null ? null : Files(move.Copied));
            Line("accepting", move.Accepting ? "true" : null);
            Line("rehearsal", move.Rehearsal is null ? null : Files(move.Rehearsal));
            Line("encryptedColumns", move.EncryptedColumns is null ? null : $"\"{move.EncryptedColumns}\"");
        }
        return sb.ToString();
    }

    private static string LoginLines(LoginList? logins, LoginList? leave, string? request) => (logins is null ? "" : $"logins: {logins.InFile}\n") + (leave is null ? "" : $"loginsLeave: {leave.InFile}\n")
        + (request is null ? "" : $"loginsRequest: \"{request}\"\n");

    /// <summary>The same file with these logins, of this request, and no other change: for one that a comparison closes without knowing the rest.</summary>
    internal static string Naming(string file, LoginList logins, LoginList? leave, string request)
    {
        var lines = file.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("logins", StringComparison.Ordinal)).ToList();
        var after = lines.FindLastIndex(l => l.StartsWith("lifecycle:", StringComparison.Ordinal) || l.StartsWith("move:", StringComparison.Ordinal) || l.StartsWith("productWaits:", StringComparison.Ordinal)) + 1;
        return string.Concat(lines.Take(after).Select(l => l + "\n")) + LoginLines(logins, leave, request) + string.Concat(lines.Skip(after).Select(l => l + "\n"));
    }

    /// <summary>One line without the frame. Whether it is a key that may be used was looked at in the signed <c>arrival</c>.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Base64Pattern();

    /// <summary>What the tenant chart would refuse, so that no file is written that nobody can render.</summary>
    private static string? WhyNotWritten(TenantSpec spec)
    {
        var (of, word) = (spec.OfHubs ?? new HubFields(), TenantRules.IsFileWord(spec.Move) ? spec.Move : null);
        static bool Whole(SourceFiles f) => f.Result?.Length == 64 && MoveText.IsHash("sha256:" + f.Result) && f is { Generation: > 0, Stop: > 0 };
        var atSource = of.Rehearsal is { Result: null };
        var rehearsalFits = of.Rehearsal is not { } run || (atSource
            ? spec is { Move: null, Lifecycle: Lifecycle.Active } && run is { Generation: null, Stop: > 0 }
            : word == TenantStates.Arriving && Whole(run) && run.Result != of.Copied?.Result);
        var arrivalFits = (of.Arrival is not null) == (word == TenantStates.Departing || atSource) && (of.Arrival is not { } a || (a.Generation > 0 && Base64Pattern().IsMatch(a.PublicKey)));
        return new (bool Wrong, string Why)[]
        {
            ((word is not null || of.Rehearsal is not null) && spec.Tier != Tiers.Standard, "only a standard tenant moves"),
            (word is TenantStates.Departed or TenantStates.Refused && spec.Lifecycle == Lifecycle.Active, "it is not here, and its file is closed"),
            (word is TenantRules.Prepared or TenantStates.Arriving or TenantStates.Departing && spec.Lifecycle == Lifecycle.Purge, "no purge before the move ends"),
            (of.Stop < 1 || (word == TenantStates.Departing && of.Stop is null), "the number of the stop"),
            (of.ArrivalChart is { } chart ? !MoveText.IsHash(chart) : word == TenantStates.Arriving, "the digest of the product chart"),
            (of.Copied is { } copied && (word is TenantRules.Prepared or TenantStates.Refused || of.ArrivalChart is null || !Whole(copied)), "copied is of a tenant that arrived with a chart, and is whole"),
            (of.OldCopy && !(word is TenantRules.Prepared or TenantStates.Refused && (of.Stop is not null || of.ArrivalChart is not null) && of == new HubFields(of.Stop, ArrivalChart: word == TenantStates.Refused ? of.ArrivalChart : null, OldCopy: true)),
                "oldCopy is of a return that was only prepared, with the last stop here, or of a refused arrival that had a database"),
            (of.Accepting && (of.Copied is null || spec.Move is not null || spec.Lifecycle == Lifecycle.Purge), "accepting is of a tenant that is accepted, and not purged"),
            (!rehearsalFits, "a rehearsal is of a tenant that is active, or of an arrival, and never of the files of a stop"),
            (!arrivalFits, "the source names the arrival in a stop and in a rehearsal"),
            (of.EncryptedColumns is { } columns && (columns.Length == 0 || !TenantRules.IsColumns(columns)), "encryptedColumns"),
        }.FirstOrDefault(c => c.Wrong).Why;
    }

    private static string LifecycleValue(Lifecycle lifecycle) => LifecycleNames.Of(lifecycle);

    /// <summary>
    /// <c>tenant(&lt;id&gt;): onboard|change tier to &lt;tier&gt;|change ring to &lt;ring&gt;|suspend|resume|purge</c>,
    /// from what changes against the file on the head; <c>offboard</c> is the
    /// removal; <c>move &lt;state&gt;</c> and <c>move ended</c> are those of a move between hubs;
    /// <c>change logins</c> are both files of such a change; <c>close-product</c> is the first commit of a tier change, <c>open-product</c> the last one of an opening. A change
    /// outside these is <c>update</c>.
    /// </summary>
    internal static string Message(string id, string? content, string? old)
    {
        bool Becomes(string lifecycle) => Field(content!, "lifecycle") == lifecycle && Field(old!, "lifecycle") != lifecycle;
        static bool Waits(string yaml) => yaml.Contains("\nproductWaits: true\n", StringComparison.Ordinal);
        static string Logins(string yaml) => string.Join('\n', yaml.Split('\n').Where(l => l.StartsWith("logins", StringComparison.Ordinal)));
        string? HubMoveIn(string yaml) => Field(yaml, "move") is { } move && TenantRules.IsFileWord(move) ? move : null;
        var verb = content is null ? "offboard"
            : HubMoveIn(content) is { } now && (old is null || now != HubMoveIn(old)) ? $"move {now}"
            : old is not null && HubMoveIn(old) is not null && HubMoveIn(content) is null && Field(content, "lifecycle") != "purge" ? "move ended"
            : old is null
            ? "onboard"
            : Becomes("suspended") ? "suspend"
            : Becomes("purge") ? "purge"
            : Field(content, "lifecycle") == "active" && Field(old, "lifecycle") == "suspended" ? "resume"
            : Field(content, "tier") != Field(old, "tier") || Field(content, "move") != Field(old, "move") ? $"change tier to {Field(content, "tier")}"
            : Field(content, "ring") != Field(old, "ring") ? $"change ring to {Field(content, "ring")}"
            : Waits(content) != Waits(old) ? Waits(content) ? "close-product" : "open-product"
            : Logins(content) != Logins(old) ? "change logins"
            : "update";
        return $"tenant({id}): {verb}";
    }

    private static string? Field(string yaml, string name)
    {
        var prefix = name + ": \"";
        var line = yaml.Split('\n').FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
        return line?[prefix.Length..^1];
    }

    private static string FilePath(string id) => $"tenants/{id}.yaml";

    private string RemoteRef => $"refs/remotes/origin/{options.Branch}";

    /// <summary>
    /// Brings the working clone to the remote head, discarding anything local,
    /// and refuses a head that is not signed with the service's key. An empty
    /// remote (no branch yet) is accepted: the first commit has no parent.
    /// </summary>
    /// <returns>Why only what closes this tenant may be written, null when anything may; and whether the head is not one that this registry recorded.</returns>
    private async Task<(string? Blocked, bool Foreign)> SyncAsync(string tenant, CancellationToken ct, bool mayClose = false)
    {
        if (!Directory.Exists(Path.Combine(options.WorkDir, ".git")))
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(options.WorkDir))!;
            Directory.CreateDirectory(parent);
            var clone = await GitCli.RunAsync(parent, ["clone", "--quiet", _remote.Url, options.WorkDir], options.GnupgHome, ct, _remote);
            if (clone.ExitCode != 0)
            {
                throw new InvalidOperationException($"git clone failed: {Redact(clone.StdErr)}");
            }
        }

        // Also for a clone from before the credential was kept out of the address.
        await GitOk(ct, "remote", "set-url", "origin", _remote.Url);
        await GitOk(ct, "fetch", "--quiet", "--prune", "origin");
        var remoteHead = await Git(ct, "rev-parse", "--verify", "-q", RemoteRef);
        if (remoteHead.ExitCode == 0)
        {
            await GitOk(ct, "checkout", "--quiet", "--force", "-B", options.Branch, RemoteRef);
            await GitOk(ct, "reset", "--quiet", "--hard", RemoteRef);
            await GitOk(ct, "clean", "--quiet", "-fdx");
            await VerifyHeadAsync(ct);
            return await CheckHeadAsync(remoteHead.StdOut.Trim(), tenant, mayClose, ct);
        }
        else
        {
            var why = await CheckHeadAsync(null, tenant, mayClose, ct);
            await GitOk(ct, "symbolic-ref", "HEAD", $"refs/heads/{options.Branch}");
            await Git(ct, "update-ref", "-d", $"refs/heads/{options.Branch}");
            await Git(ct, "rm", "-r", "--quiet", "--cached", "--ignore-unmatch", ".");
            await GitOk(ct, "clean", "--quiet", "-fdx");
            return why;
        }
    }

    private async Task<(string? Blocked, bool Foreign)> CheckHeadAsync(string? head, string tenant, bool mayClose, CancellationToken ct)
    {
        if (heads is null || await heads.WhyNotAsync(head, tenant, ct) is not { } why)
        {
            return (null, false);
        }
        return mayClose ? (why, await heads.WhyForeignAsync(head, ct) is not null) : throw new UnknownHeadException(why);
    }

    /// <summary>
    /// The same file, `suspended`, without `productWaits`, which only an open tenant has, and without what removes data: `oldCopy`, and a rehearsal with what only its Job needs. A tenant may live here all the
    /// same: the file can be older than that. All fields of the logins stay: a login that no file names would stay open. It opens and deletes nothing, whatever the row says besides; the service writes a removal itself, for a tenant in no doubt.
    /// The rest stays, also `prepared` and `refused` and the stop of an old copy: the file may be the only witness of them. <paramref name="kept"/>: a comparison has
    /// written down what the file says, so these go too, and the tenant chart sees an ordinary tenant that is closed. Null for a file that is being purged: that one is closed.
    /// </summary>
    internal static string? Closed(string file, bool kept = false)
    {
        var lines = file.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        bool Has(string field) => lines.Any(l => l.StartsWith(field + ":", StringComparison.Ordinal));
        if (lines.Contains("lifecycle: \"purge\"") || !Has("lifecycle"))
        {
            return null;
        }
        var absent = lines.Any(l => l is "move: \"prepared\"" or "move: \"refused\"");
        string[] leaves = ["productWaits", "oldCopy", "rehearsal", .. Has("rehearsal") && !Has("move") ? ["arrival", "encryptedColumns"] : Array.Empty<string>(),
            .. kept && absent ? ["move", "stop", "arrivalChart", "copied", "encryptedColumns"] : Array.Empty<string>()];
        return string.Concat(lines.Where(l => !leaves.Any(f => l.StartsWith(f + ":", StringComparison.Ordinal))).Select(l => (l.StartsWith("lifecycle:", StringComparison.Ordinal) ? "lifecycle: \"suspended\"" : l) + "\n"));
    }

    private async Task VerifyHeadAsync(CancellationToken ct)
    {
        var result = await GitOk(ct, "log", "-1", "--format=%G?|%GF|%GP", RemoteRef);
        var parts = result.Trim().Split('|');
        var status = parts[0];
        var signedByService = (status is "G" or "U") && parts.Skip(1)
            .Any(fpr => string.Equals(fpr, options.SigningKey, StringComparison.OrdinalIgnoreCase));
        if (!signedByService)
        {
            throw new UnsignedHeadException(
                $"head of {options.Branch} is not signed by the service key (signature status {status}); nothing written");
        }
    }

    private async Task<string> CommitAsync(string message, CancellationToken ct)
    {
        await GitOk(ct,
            "-c", $"user.name={options.AuthorName}",
            "-c", $"user.email={options.AuthorEmail}",
            "commit", "--quiet", $"-S{options.SigningKey}", "-m", message);
        return await HeadAsync(ct);
    }

    /// <summary>
    /// One try. With a guard the push runs only while the row is the one that the file was made from, also at
    /// the try after a rejected one: a file that opens a tenant never lands after the commit that closed it.
    /// </summary>
    private async Task<bool> PushAsync(string id, string sha, bool foreign, PushGuard? guard, CancellationToken ct)
    {
        // Before it leaves: after a crash the registry has to know a commit that arrived.
        var parent = await Git(ct, "rev-parse", "--verify", "-q", $"{sha}^");
        if (heads is not null && !foreign && !await heads.AboutToPushAsync(parent.ExitCode == 0 ? parent.StdOut.Trim() : null, sha, ct))
        {
            throw new UnknownHeadException($"the recorded head moved while the commit for {id} was made: nothing written");
        }
        if (BeforePushForTests is not null)
        {
            await BeforePushForTests();
        }
        if (guard is null)
        {
            return await PushOnceAsync(ct);
        }
        var accepted = false;
        if (!await guard(async held => accepted = await PushOnceAsync(held), ct))
        {
            throw new RowChangedException($"the row of {id} changed before its file was pushed: nothing written");
        }
        return accepted;
    }

    private async Task<bool> PushOnceAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PushLimit);
        try
        {
            return await PushToRemoteAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"git push took longer than {PushLimit.TotalSeconds:0} s and was ended");
        }
    }

    private async Task<bool> PushToRemoteAsync(CancellationToken ct)
    {
        var push = await Git(ct, "push", "--porcelain", "origin", $"HEAD:refs/heads/{options.Branch}");
        if (push.ExitCode == 0)
        {
            return true;
        }
        var output = push.StdOut + push.StdErr;
        if (output.Contains("[rejected]", StringComparison.Ordinal) || output.Contains("fetch first", StringComparison.Ordinal)
            || output.Contains("non-fast-forward", StringComparison.Ordinal))
        {
            return false;
        }
        throw new InvalidOperationException($"git push failed: {Redact(push.StdErr)}");
    }

    private async Task<string> HeadAsync(CancellationToken ct) => (await GitOk(ct, "rev-parse", "HEAD")).Trim();

    private Task<GitResult> Git(CancellationToken ct, params string[] args) =>
        GitCli.RunAsync(options.WorkDir, args, options.GnupgHome, ct, _remote);

    private async Task<string> GitOk(CancellationToken ct, params string[] args)
    {
        var result = await Git(ct, args);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {args.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('='))} failed: {Redact(result.StdErr.Trim())}");
        }
        return result.StdOut;
    }

    [GeneratedRegex(@"(?<scheme>[A-Za-z][A-Za-z0-9+.-]*://)[^/@\s]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfo();

    /// <summary>
    /// Removes the user information (user, password or token) from every URL in
    /// git's output before it enters an exception message and so the logs: the
    /// remote may be configured with credentials in its URL.
    /// </summary>
    internal static string Redact(string text) => UrlUserInfo().Replace(text, "${scheme}***@");
}
