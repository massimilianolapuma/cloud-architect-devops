using TenantProvisioner;
using TenantProvisioner.Moves;

// The provisioning Job of the tenant chart (plan Task 10), its freeze Job (tier change,
// design D10), its Job that ends sessions before a purge (ADR 0012), the Jobs of a move to another hub
// (Moves/), and the probe of reference/control-plane/check.sh. Exit 0 only when every
// postcondition holds, 12 when `out` waited for the tenant's Pods in vain, 1 for every other failure; the report names what changed and what was verified, never a
// password or a token.
if (args.Length > 0 && args[0] == "probe")
{
    try
    {
        return await Probe.RunAsync(args[1..]);
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"probe FAILED: {Failures.Describe(e)}");
        return 2;
    }
}

if (args is ["--mode", "carry"])
{
    // SIGTERM ends the wait at once: a Pod is deleted without its 30 seconds of grace.
    using var stop = new CancellationTokenSource();
    using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, signal =>
    {
        signal.Cancel = true;
        stop.Cancel();
    });
    Console.WriteLine($"tenant-provisioner: carry, waits for {ModeLimits.Of("carry").TotalDays} days at most");
    await MoveProgram.CarryAsync(ModeLimits.Of("carry"), stop.Token);
    return 0;
}

try
{
    var mode = Array.IndexOf(args, "--mode") is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : "";
    using var cts = new CancellationTokenSource(ModeLimits.Of(mode));
    var ct = cts.Token;
    Report report;
    if (MoveOptions.Knows(mode))
    {
        var move = MoveOptions.Parse(args);
        Console.WriteLine($"tenant-provisioner: {move}");
        report = await MoveProgram.RunAsync(move, ct);
    }
    else if (mode is "freeze" or "end-sessions")
    {
        var job = DatabaseJobOptions.Parse(args);
        Console.WriteLine($"tenant-provisioner: {job}");
        var owner = await KubernetesSecrets.ReadCredentialAsync(job.SecretNamespace, job.SecretName, ct);
        var database = job.Database;
        report = mode == "freeze"
            ? await Provisioner.FreezeAsync(database, owner, job.DbName, TimeSpan.FromMinutes(3), ct)
            : await Provisioner.EndSessionsAsync(database, owner, job.DbName, TimeSpan.FromMinutes(3), ct, logins: job.Logins);
    }
    else
    {
        var options = JobOptions.Parse(args);
        Console.WriteLine($"tenant-provisioner: {options}");
        var credential = await KubernetesSecrets.ReadCredentialAsync(options.SecretNamespace, options.SecretName, ct);
        // At a purge only the names are needed: their entry goes, and with the file the roles.
        var logins = await TenantLogins.ReadAsync(options.Mode == JobMode.Provision ? options.Logins : null, options.Target,
            name => KubernetesSecrets.ReadCredentialAsync(options.SecretNamespace, name, ct));
        using var http = BaoTls.Client(options.OpenBaoAddress, options.OpenBaoCaFile);
        var bao = new OpenBaoClient(http);
        await bao.LoginKubernetesAsync(options.OpenBaoAuthMount, options.OpenBaoRole, KubernetesSecrets.ServiceAccountToken(), ct);

        var provisioner = new Provisioner(bao, options.Bao, TimeSpan.FromMinutes(3));
        var connect = options.Database;
        var first = new Report();
        DbCredential? sourceCredential = null;
        if (options.Source is { } src)
        {
            sourceCredential = await KubernetesSecrets.ReadCredentialAsync(src.SecretNamespace, src.SecretName, ct);
        }
        if (options.Mode == JobMode.Provision && options.Move == MovePhase.Copy)
        {
            // The copy is verified before the credential in OpenBao is switched to the new cluster.
            first = await Provisioner.VerifyCopyAsync(options.SourceDatabase!, sourceCredential!, options.Target.DbName,
                connect, credential, options.Target.DbName, ct, TimeSpan.FromMinutes(5));
        }
        Task<Report> OrdinaryAsync() => options.Mode == JobMode.Provision
            ? provisioner.ProvisionAsync(options.Target, credential, connect, ct, logins)
            : provisioner.DeprovisionAsync(options.Target, credential, connect, ct, options.KeepKey, options.Logins);
        report = options.MoveState is null && options.Stop is null
            ? await OrdinaryAsync()
            : await MoveProgram.ProvisionAsync(options, bao, credential, OrdinaryAsync, ct);
        report.Verified.InsertRange(0, first.Verified);
        if (options.SourceMustBeGone)
        {
            await Provisioner.VerifyAbsentAsync(options.SourceDatabase!, sourceCredential!, options.Target.DbName,
                TimeSpan.FromMinutes(3), report, ct);
        }
    }

    Console.WriteLine(report.Changes.Count == 0 ? "changed: nothing" : "changed:");
    report.Changes.ForEach(c => Console.WriteLine($"  - {c}"));
    Console.WriteLine("verified:");
    report.Verified.ForEach(v => Console.WriteLine($"  - {v}"));
    return 0;
}
catch (Exception e)
{
    // The time in UTC, to find the server's own line about it.
    Console.Error.WriteLine($"tenant-provisioner FAILED at {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z: {Failures.Describe(e)}");
    if (args.Contains("--move-state") || args.Contains("--move-key") || args.Contains("erasures"))
    {
        JobSays.Refusing(e).Write();
    }
    return Failures.ExitCode(e);
}
