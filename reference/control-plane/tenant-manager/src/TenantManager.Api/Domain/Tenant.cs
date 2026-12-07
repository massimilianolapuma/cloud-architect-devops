using System.Text.RegularExpressions;

namespace TenantManager.Api.Domain;

/// <summary>One row of the registry. A row stays for ever; a deleted tenant keeps its row in state <c>deleted</c>.</summary>
public sealed record Tenant(
    string Id,
    string DisplayName,
    string Tier,
    string State,
    int Generation,
    DateTimeOffset UpdatedAt);

public static class TenantStates
{
    public const string Provisioning = "provisioning";
    public const string Ready = "ready";
    public const string Migrating = "migrating";
    public const string Suspended = "suspended";
    public const string Deleting = "deleting";
    public const string Deleted = "deleted";
    public const string Failed = "failed";
}

/// <summary>The isolation provisioned, not the plan sold (ADR 0006, CP-D14, CP-D20).</summary>
public static class Tiers
{
    public const string Standard = "standard";
    public const string Premium = "premium";

    public static bool IsKnown(string? tier) => tier is Standard or Premium;
}

/// <summary>Kinds of entries in the append-only table <c>tenant_events</c>.</summary>
public static class EventKinds
{
    public const string Onboard = "onboard";
    public const string ChangeTier = "change-tier";
    public const string OffboardingRequested = "offboarding-requested";
    public const string OffboardingApproved = "offboarding-approved";

    /// <summary>An operator suspended the tenant alone, to cut access in an incident (CP-D24).</summary>
    public const string Suspended = "suspended";

    /// <summary>An operator lifted a suspension that an operator had made.</summary>
    public const string Resumed = "resumed";

    /// <summary>The outbox worker pushed the commit for an entry; the event carries its SHA.</summary>
    public const string Committed = "committed";

    /// <summary>Every absence after a purge was verified; a removal of the tenant file must name this event.</summary>
    public const string PurgeVerified = "purge-verified";
}

/// <summary>Kinds of entries in the outbox; each becomes one commit in the GitOps repository (Task 9).</summary>
public static class OutboxKinds
{
    public const string Onboard = "onboard";
    public const string ChangeTier = "change-tier";
    public const string Suspend = "suspend";
    public const string Purge = "purge";
    public const string Resume = "resume";
}

public static partial class TenantIds
{
    // 3 to 30 characters, lowercase letter first, letter or digit last, no two
    // consecutive hyphens (ADR 0006, CP-D13). A valid id is also a valid DNS
    // label and, with "tenant-" in front, a valid namespace name.
    [GeneratedRegex("^(?!.*--)[a-z][a-z0-9-]{1,28}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);
}
