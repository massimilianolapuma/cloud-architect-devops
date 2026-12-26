namespace TenantManager.Api.Recovery;

/// <summary>A person who may sign a list of the comparison, by the fingerprint of their GnuPG primary key.</summary>
public sealed class RecoverySigner
{
    public string Name { get; set; } = "";

    public string Fingerprint { get; set; } = "";
}

/// <summary>Settings of a recovery of the platform, section <c>Recovery</c>.</summary>
public sealed class RecoveryOptions
{
    /// <summary>
    /// The service writes nothing to Git, purges nothing, reconciles nothing, delivers no outbox entry, and
    /// its API refuses changes. The comparison runs only with this setting.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Whom to call for an urgent suspension meanwhile; part of every refusal.</summary>
    public string Contact { get; set; } = "";

    /// <summary>Who may sign. Two different people of these sign a list; the service's own key does not count.</summary>
    public List<RecoverySigner> Signers { get; set; } = [];

    /// <summary>GnuPG home with the signers' public keys; that of <c>GitOps</c> if not set.</summary>
    public string? GnupgHome { get; set; }

    public static RecoveryOptions From(IConfiguration config)
    {
        var options = config.GetSection("Recovery").Get<RecoveryOptions>() ?? new RecoveryOptions();
        if (options.Enabled && string.IsNullOrWhiteSpace(options.Contact))
        {
            throw new InvalidOperationException("Recovery:Enabled needs Recovery:Contact: a refused change says whom to call");
        }
        return options;
    }
}

public static class RecoveryMode
{
    /// <summary>
    /// Refuses every request that is not a read. It comes after the authorization, so a caller without
    /// the role learns nothing new, and before the endpoints, so nothing is written.
    /// </summary>
    public static void UseRecoveryMode(this IApplicationBuilder app, RecoveryOptions options)
    {
        if (!options.Enabled)
        {
            return;
        }
        app.Use((context, next) => HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
            ? next(context)
            : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Changes are refused",
                detail: $"the platform is being recovered: no change is accepted and none is queued. For an urgent suspension call: {options.Contact}")
                .ExecuteAsync(context));
    }
}
