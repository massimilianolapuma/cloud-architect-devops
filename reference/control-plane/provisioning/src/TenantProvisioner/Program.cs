using TenantProvisioner;

// The provisioning Job of the tenant chart (plan Task 10). Exit 0 only when every
// postcondition holds; the report names what changed and what was verified, never a
// password or a token.
try
{
    var options = JobOptions.Parse(args);
    Console.WriteLine($"tenant-provisioner: {options}");
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
    var ct = cts.Token;

    var credential = await KubernetesSecrets.ReadCredentialAsync(options.SecretNamespace, options.SecretName, ct);
    using var http = new HttpClient { BaseAddress = new Uri(options.OpenBaoAddress), Timeout = TimeSpan.FromSeconds(30) };
    var bao = new OpenBaoClient(http);
    await bao.LoginKubernetesAsync(options.OpenBaoAuthMount, options.OpenBaoRole, KubernetesSecrets.ServiceAccountToken(), ct);

    var provisioner = new Provisioner(bao, options.Bao, TimeSpan.FromMinutes(3));
    var connect = new DbEndpoint(options.Target.DbHost, options.Target.DbPort);
    var report = options.Mode == JobMode.Provision
        ? await provisioner.ProvisionAsync(options.Target, credential, connect, ct)
        : await provisioner.DeprovisionAsync(options.Target, credential, connect, ct);

    Console.WriteLine(report.Changes.Count == 0 ? "changed: nothing" : "changed:");
    report.Changes.ForEach(c => Console.WriteLine($"  - {c}"));
    Console.WriteLine("verified:");
    report.Verified.ForEach(v => Console.WriteLine($"  - {v}"));
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"tenant-provisioner FAILED: {e.GetType().Name}: {e.Message}");
    return 1;
}
