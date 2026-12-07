namespace TenantManager.Api.GitOps;

/// <summary>Settings of the GitOps writer, section <c>GitOps</c>.</summary>
public sealed class GitOpsOptions
{
    /// <summary>URL or path of the tenants repository.</summary>
    public string Remote { get; set; } = "";

    public string Branch { get; set; } = "main";

    /// <summary>The writer's own working clone; the writer resets it to the remote before every write.</summary>
    public string WorkDir { get; set; } = "";

    /// <summary>Fingerprint of the service's GnuPG key, which signs every commit.</summary>
    public string SigningKey { get; set; } = "";

    /// <summary>GnuPG home holding the key; the proof generates it for each run.</summary>
    public string? GnupgHome { get; set; }

    public string AuthorName { get; set; } = "tenant-manager";

    public string AuthorEmail { get; set; } = "tenant-manager@cad.local";
}

/// <summary>Which cluster a tenant goes to, section <c>Placement</c>.</summary>
public sealed class PlacementOptions
{
    /// <summary>The shared cluster (pool) of standard tenants.</summary>
    public string StandardCluster { get; set; } = "standard-1";

    /// <summary>The cluster of a premium tenant; <c>{id}</c> is replaced by the tenant id.</summary>
    public string PremiumCluster { get; set; } = "premium-{id}";
}

/// <summary>The head the writer would build on is not a commit signed with the service's key.</summary>
public sealed class UnsignedHeadException(string message) : Exception(message);

/// <summary>The push was rejected again after one rebuild on the new head.</summary>
public sealed class GitPushRejectedException(string message) : Exception(message);

/// <summary>Removal of a tenant file was asked without a verified purge.</summary>
public sealed class PurgeNotVerifiedException(string message) : Exception(message);

/// <summary>Looks up the purge verification event that a removal must name.</summary>
public interface IPurgeVerificationLookup
{
    Task<bool> IsPurgeVerifiedAsync(string tenantId, PurgeVerified proof, CancellationToken ct);
}
