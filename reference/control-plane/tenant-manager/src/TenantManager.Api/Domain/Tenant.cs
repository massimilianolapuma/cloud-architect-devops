using System.Text.RegularExpressions;

namespace TenantManager.Api.Domain;

/// <summary>
/// One row of the registry. A row stays for ever; a deleted tenant keeps its row in state
/// <c>deleted</c>. <paramref name="MovePhase"/> is set only during a tier change (design D10).
/// </summary>
/// <remarks><paramref name="Env"/> and <paramref name="Cluster"/> are set at creation and never change
/// (ADR 0012): a move between clusters is not designed.</remarks>
public sealed record Tenant(
    string Id,
    string DisplayName,
    string Env,
    string Tier,
    string Cluster,
    string State,
    int Generation,
    DateTimeOffset UpdatedAt,
    string? MovePhase = null)
{
    /// <summary>Customer or internal unit; set at creation, no request changes it.</summary>
    public string Class { get; init; } = TenantClasses.Customer;

    /// <summary>The release ring (ADR 0009), read by the release writer in the tenant file.</summary>
    public string Ring { get; init; } = Rings.Default(TenantClasses.Customer, Tier);

    /// <summary>
    /// When the observer saw the current suspension applied. Null while it is only asked for, and
    /// whenever the tenant is not suspended.
    /// </summary>
    public DateTimeOffset? SuspensionAppliedAt { get; init; }

    /// <summary>From when an approved offboarding may purge; null for a suspension by an operator.</summary>
    public DateTimeOffset? PurgeAfter { get; init; }

    /// <summary>Since when the tenant waits for a closed sync window (TR-D25), and which.</summary>
    public DateTimeOffset? HeldSince { get; init; }

    public string? HeldReason { get; init; }

    /// <summary>
    /// A purge that waits for a person after a recovery of the platform; null otherwise. Only a
    /// suspended tenant has one, and no change of state removes it: the registry refuses the change.
    /// </summary>
    public HeldPurge? HeldPurge { get; init; }

    /// <summary>
    /// The date before which a purge that waits for a person may not run: the one that its approval had
    /// set, kept when the comparison took it out of <see cref="PurgeAfter"/>. Null when no copy knew it.
    /// </summary>
    public DateTimeOffset? PurgeNotBefore { get; init; }

    /// <summary>
    /// Who asked to withdraw the purge, until a second person approves or refuses that. While it is set no
    /// purge starts, also one that was confirmed before: it is in the row so that the start can depend on it.
    /// </summary>
    public string? PurgeWithdrawalBy { get; init; }

    /// <summary>
    /// The tenant's database was dropped, <see cref="TenantData.Gone"/>, or nobody can tell,
    /// <see cref="TenantData.Unknown"/>; null when nothing says so. A sync makes an empty database again under
    /// the same name, so the mark stays until a restore is recorded, and the tenant is not opened before.
    /// </summary>
    public string? DataGone { get; init; }

    /// <summary>
    /// Which write of the row this is: the registry raises it at every write, whoever writes. What was
    /// decided on a row is written only while the version is still the one that was read. The hour of the
    /// last change cannot say that: not every write moves it, and two may have the same.
    /// </summary>
    public long Version { get; init; }

    /// <summary>
    /// The row after a change of state: what belongs to a suspension stays only while the tenant is
    /// suspended or being deleted, and a new state is not held until the observer says so. The
    /// PostgreSQL registry writes the same in SQL.
    /// </summary>
    public Tenant MoveTo(string state, string? movePhase, DateTimeOffset now)
    {
        var keep = state is TenantStates.Suspended or TenantStates.Deleting && State is TenantStates.Suspended or TenantStates.Deleting;
        return this with
        {
            State = state,
            MovePhase = movePhase,
            UpdatedAt = now,
            SuspensionAppliedAt = keep ? SuspensionAppliedAt : null,
            PurgeAfter = keep ? PurgeAfter : null,
            HeldSince = null,
            HeldReason = null,
        };
    }
}

/// <summary>What <see cref="Tenant.DataGone"/> says.</summary>
public static class TenantData
{
    public const string Gone = "gone";

    /// <summary>In doubt it counts as gone, until a person has looked.</summary>
    public const string Unknown = "unknown";
}

/// <summary>The mark of a held purge: for which generation, since when, and which copies knew of the purge.</summary>
public sealed record HeldPurge(int Generation, DateTimeOffset Since, string Reason);

/// <summary>
/// The phases of a tier change from standard to premium (design D10), each one commit:
/// <c>copy</c> (the source is frozen and imported into the tenant's own cluster, the
/// credential switched), <c>retire</c> (the source is dropped), then no phase while the
/// tenant is still <c>migrating</c> (the source objects are pruned).
/// </summary>
public static class MovePhases
{
    public const string Copy = "copy";
    public const string Retire = "retire";
}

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

/// <summary>Whose tenant it is: a customer's, or an internal unit's, first to receive a release (ADR 0009).</summary>
public static class TenantClasses
{
    public const string Customer = "customer";
    public const string Internal = "internal";

    /// <summary>
    /// Why there is no tenant of this class and tier; null when there is. ADR 0009 knows one internal
    /// stamp, the shared cluster of the internal units, and gives a dedicated cluster to customers of
    /// the premium tier only, each in a window after everybody else: internal and premium exclude each other.
    /// </summary>
    public static string? Refusal(string? tenantClass, string tier) =>
        tenantClass is not (Customer or Internal) ? "class must be customer or internal"
        : tenantClass == Internal && tier == Tiers.Premium ? "the internal units share a cluster and are first to receive a release: tier premium is for customers"
        : null;
}

/// <summary>
/// The release rings in their order (ADR 0009). The default follows from class and tier. A standard
/// customer may ask for <c>early</c>; nobody gets a later ring than the default. A premium tenant gets
/// no earlier one either: ADR 0009 has it take only releases that have become current and "never" a
/// build still in rollout, which is what the earlier rings receive.
/// Not checked, because the record does not hold what it takes: that <c>early</c> is never a regulated
/// tenant's and at most 10% of a stamp (TR-D21).
/// </summary>
public static class Rings
{
    public const string Internal = "internal";
    public const string Early = "early";
    public const string Standard = "standard";
    public const string Premium = "premium";

    private static readonly string[] Order = [Internal, Early, Standard, Premium];

    public static bool IsKnown(string? ring) => Order.Contains(ring);

    public static string Default(string tenantClass, string tier) =>
        tenantClass == TenantClasses.Internal ? Internal : tier == Tiers.Premium ? Premium : Standard;

    /// <summary>Why a tenant of this class and tier may not have the ring; null when it may.</summary>
    public static string? Refusal(string tenantClass, string tier, string? ring)
    {
        var normal = Default(tenantClass, tier);
        return !IsKnown(ring) ? "ring must be internal, early, standard or premium"
            : ring == normal ? null
            : Array.IndexOf(Order, ring) > Array.IndexOf(Order, normal) ? $"ring {ring} is later than {normal}, the one of a {tier} tenant"
            : ring == Internal ? "ring internal is for internal units"
            : normal == Premium ? "a premium tenant takes only releases that have become current: its ring is premium"
            : null;
    }

    /// <summary>A ring chosen earlier than the default stays if the new tier allows it.</summary>
    public static string AfterTierChange(string tenantClass, string newTier, string ring) =>
        Refusal(tenantClass, newTier, ring) is null ? ring : Default(tenantClass, newTier);
}

/// <summary>The environment of a tenant, the first folder of its release file (ADR 0012).</summary>
public static class TenantEnvironments
{
    public const string Dev = "dev";
    public const string Test = "test";
    public const string Preprod = "preprod";
    public const string Prod = "prod";

    public static bool IsKnown(string? env) => env is Dev or Test or Preprod or Prod;
}

/// <summary>Kinds of entries in the append-only table <c>tenant_events</c>.</summary>
public static class EventKinds
{
    public const string Onboard = "onboard";
    public const string ChangeTier = "change-tier";
    public const string ChangeRing = "change-ring";
    public const string OffboardingRequested = "offboarding-requested";
    public const string OffboardingApproved = "offboarding-approved";

    /// <summary>An operator suspended the tenant alone, to cut access in an incident (CP-D24).</summary>
    public const string Suspended = "suspended";

    /// <summary>An operator lifted a suspension that an operator had made.</summary>
    public const string Resumed = "resumed";

    /// <summary>The outbox worker pushed the commit for an entry; the event carries its SHA.</summary>
    public const string Committed = "committed";

    /// <summary>A commit for the tenant was about to be pushed; the event carries its SHA, and so does the row.</summary>
    public const string Pushing = "pushing";

    /// <summary>A completed recovery left the registry in agreement with this head of the tenants repository. Of no tenant.</summary>
    public const string HeadAccepted = "head-accepted";

    /// <summary>The observer saw the suspension applied: synced at the suspended tenant file, and healthy.</summary>
    public const string SuspensionApplied = "suspension-applied";

    /// <summary>A suspension was still not applied after the deadline; the tenant stays suspended.</summary>
    public const string SuspensionLate = "suspension-late";

    /// <summary>The suspension is applied and the grace period over: the purge is queued.</summary>
    public const string PurgeStarted = "purge-started";

    /// <summary>The tenant waits for a closed sync window (TR-D25).</summary>
    public const string Held = "held";

    public const string HoldEnded = "hold-ended";

    /// <summary>The service started a sync in a closed window, for a suspension or a purge (PG-D11).</summary>
    public const string SyncStarted = "sync-started";

    /// <summary>Every absence after a purge was verified; a removal of the tenant file must name this event.</summary>
    public const string PurgeVerified = "purge-verified";

    /// <summary>The observer removed the tenant file after the purge was verified; the event carries the SHA.</summary>
    public const string FileRemoved = "file-removed";

    /// <summary>The observer saw the tenant's desired state applied (design D7).</summary>
    public const string Ready = "ready";

    /// <summary>A sync failed for the current state, or the deadline passed (design D7).</summary>
    public const string Failed = "failed";

    /// <summary>The copy phase of a tier change was applied: the data is on the new cluster.</summary>
    public const string MoveCopied = "move-copied";

    /// <summary>The retire phase of a tier change was applied: the source database is gone.</summary>
    public const string MoveRetired = "move-retired";

    /// <summary>Every absence was verified; the evidence of the deletion is in the event's detail.</summary>
    public const string Deleted = "deleted";

    /// <summary>The reconciler wrote back a missing or differing tenant file (design D3).</summary>
    public const string Restored = "restored";

    /// <summary>The comparison after a disaster found a purge and holds it: a person confirms it, or two withdraw it.</summary>
    public const string PurgeHeld = "purge-held";

    public const string PurgeConfirmed = "purge-confirmed";

    public const string PurgeWithdrawalRequested = "purge-withdrawal-requested";

    /// <summary>A second person refused the withdrawal: the purge waits, or runs at its date, as before.</summary>
    public const string PurgeWithdrawalRefused = "purge-withdrawal-refused";

    /// <summary>Two people withdrew the purge: an ordinary suspension is left.</summary>
    public const string PurgeWithdrawn = "purge-withdrawn";

    /// <summary>The cluster of a tenant that has the mark already was lost, again or in another incident.</summary>
    public const string DataLost = "data-lost";

    /// <summary>An offboarder recorded that the data of a tenant was restored (ADR 0016).</summary>
    public const string DataRestored = "data-restored";

    /// <summary>The comparison closed outbox entries of the tenant: its signed list has written them.</summary>
    public const string OutboxClosed = "outbox-closed";
}

/// <summary>Kinds of entries in the outbox; each becomes one commit in the GitOps repository (Task 9).</summary>
public static class OutboxKinds
{
    public const string Onboard = "onboard";
    public const string ChangeTier = "change-tier";
    public const string ChangeRing = "change-ring";
    public const string Suspend = "suspend";
    public const string Purge = "purge";
    public const string Resume = "resume";
}

public static partial class TenantIds
{
    // 3 to 30 characters, lowercase letter first, letter or digit last, no two
    // consecutive hyphens (ADR 0006, CP-D13). A valid id is also a valid DNS
    // label and, with "tenant-" in front, a valid namespace name.
    [GeneratedRegex("^(?!.*--)[a-z][a-z0-9-]{1,28}[a-z0-9]\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);
}
