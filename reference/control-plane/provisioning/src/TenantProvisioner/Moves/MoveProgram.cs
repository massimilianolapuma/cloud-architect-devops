namespace TenantProvisioner.Moves;

/// <summary>Runs one Job of a move with the real database, OpenBao, Kubernetes and programs.</summary>
public static class MoveProgram
{
    private const string Scratch = "/tmp";
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(3);

    public static async Task<Report> RunAsync(MoveOptions o, CancellationToken ct)
    {
        // Before anything is touched: without a folder nothing could be handed over.
        var folder = o.Header is null ? null : new MoveFolder(o.Folder ?? throw new ArgumentException("missing --move-folder: where the files of the move are"), Scratch);
        if (o.Mode == MoveMode.Erasures)
        {
            var compared = new Report();
            var (sha256, lines) = await new ErasuresJob(folder!).RunAsync(o.SourceResult!, ct);
            compared.Verified.Add($"this hub's list of erasures has all {lines} lines of the source's");
            Say(JobSays.Of(o.SourceResult!, sha256), compared);
            return compared;
        }
        using var http = new HttpClient { BaseAddress = new Uri(o.OpenBaoAddress), Timeout = TimeSpan.FromSeconds(30) };
        var bao = new OpenBaoClient(http);
        await bao.SignInAsync(o.Mounts.AuthMount, o.OpenBaoRole, KubernetesSecrets.ServiceAccountToken, ct);
        var pair = new MovePair(bao, o.Mounts.TransitMount, o.Pair);
        var report = new Report();
        if (o.Mode == MoveMode.EndMove)
        {
            await pair.DeleteAsync(ct);
            report.Verified.Add($"key pair {o.Pair} absent");
            return report;
        }
        if (o.Mode == MoveMode.Pair)
        {
            Say(new JobSays(PublicKey: await pair.EnsureAsync(ct)), report);
            return report;
        }

        var (server, task) = (o.Server!, new MoveTask(o.Header!, o.Encrypted));
        var credential = await KubernetesSecrets.ReadCredentialAsync(o.SecretNamespace, o.SecretName, ct);
        var cipher = new TransitFields(bao, o.Mounts.TransitMount);
        if (o.Mode == MoveMode.In)
        {
            var arrival = await new InJob(pair, cipher, new PostgresData(server, credential.Username, o.DbName, await PgTools.VersionAsync("pg_dump", ct)),
                new PostgresArrival(server, credential.Username, o.DbName, Wait), new PostgresFields(server, credential, o.DbName), folder!)
                .RunAsync(task, credential.Password, o.Mark!, ct);
            Say(JobSays.Of(o.SourceResult!, arrival), report);
            return report;
        }

        var data = new PostgresData(server, credential.Username, o.DbName, await PgTools.VersionAsync("pg_dump", ct));
        var target = new TargetKey(o.Pair, o.PublicKey!);
        var result = o.Mode == MoveMode.Rehearsal
            ? await new RehearsalJob(data, cipher, folder!).RunAsync(task, credential.Password, target, ct)
            : await new OutJob(new StopPassword(new BaoMoveEntries(bao, o.Mounts.KvMount, o.Tenant), new PostgresLogin(server, credential.Username, o.DbName, Wait), credential.Password),
                new KubernetesPods(), data, cipher, folder!) { PodsWait = o.PodsWait }.RunAsync(task, target, ct);
        Say(JobSays.Of(result), report);
        return report;
    }

    /// <summary>
    /// The Pod <c>carry</c>, through which the files of a run are read and written with <c>exec</c>: it waits, and does
    /// nothing else. It ends by itself after the longest time that a move may take, if nobody has deleted it by then.
    /// </summary>
    public static async Task CarryAsync(TimeSpan limit, CancellationToken stop)
    {
        try
        {
            await Task.Delay(limit, stop);
        }
        catch (OperationCanceledException)
        {
            // Asked to end: that is no failure.
        }
    }

    /// <summary>The provisioning Job in a state of a move: its ordinary work, with what the move asks before and after it.</summary>
    public static async Task<Report> ProvisionAsync(JobOptions o, OpenBaoClient bao, DbCredential credential, Func<Task<Report>> ordinary, CancellationToken ct)
    {
        var report = new Report();
        var entries = new BaoMoveEntries(bao, o.Bao.KvMount, o.Target.Id);
        var password = new StopPassword(entries, new PostgresLogin(o.Database, credential.Username, o.Target.DbName, Wait), credential.Password);
        var goOn = await MoveStates.BeforeAsync(o, entries, password, () => Acceptance.RunAsync(
            new PostgresArrival(o.Database, credential.Username, o.Target.DbName, Wait), credential.Password,
            new MovePair(bao, o.Bao.TransitMount, MoveNames.Pair(o.Target.Id, o.Generation!.Value)), o.Accepted, token => SignedListsAsync(o, token), report, ct), report, ct);
        if (goOn)
        {
            var done = await ordinary();
            report.Changes.AddRange(done.Changes);
            report.Verified.AddRange(done.Verified);
            await MoveStates.AfterAsync(o, entries, password, report, ct);
        }
        return report;
    }

    /// <summary>The source's lists out of the folder of the move, if this Job has it, checked against the accepted hash.</summary>
    private static async Task<TenantLists?> SignedListsAsync(JobOptions o, CancellationToken ct)
    {
        if (o.MoveFolder is null)
        {
            return null;
        }
        var folder = new MoveFolder(o.MoveFolder, Scratch);
        if (!folder.HasResult)
        {
            throw new MoveRefusedException("the source's result is not in the folder of the move"); // no waiting here: it was there for the load
        }
        var accepted = o.Accepted!;
        var result = SourceResult.Checked(await folder.ResultAsync(ct), accepted.ResultHash, new ListHeader(o.Target.Id, o.SourceGeneration!.Value, accepted.Number));
        return TenantLists.Checked(await folder.ListsAsync(ct), result);
    }

    private static void Say(JobSays says, Report report)
    {
        report.Verified.Add($"result: {says.ToText()}");
        says.Write();
    }
}
