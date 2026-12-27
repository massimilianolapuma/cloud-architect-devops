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
    /// The tenant is being opened and its product waits: the platform's part of its file is not seen applied yet. It is
    /// set only where the product has an Application of its own, and only while the tenant is <c>provisioning</c>, or
    /// <c>failed</c> on the way there; a tenant that is closed has none. During a tier change the file says so for the
    /// phase, not for this (<see cref="ProductIsHeldBack"/>).
    /// </summary>
    public bool ProductWaits { get; init; }

    /// <summary>The logins that the tenant is to have (ADR 0014); null for no list, which is the same as the owner alone.</summary>
    public LoginList? Logins { get; init; }

    /// <summary>
    /// Null: the list is settled. Otherwise it waits, and these leave; empty: nothing leaves, or what left is not in the file any more, and
    /// that file is not seen applied yet. No change of state touches the two: whatever closes the tenant names every login that exists.
    /// </summary>
    public LoginList? LoginsLeave { get; init; }

    /// <summary>Of which request the lists are (<see cref="LoginsRequests"/>); null without a list, and for one from before this field.</summary>
    public string? LoginsRequest { get; init; }

    /// <summary>What the row holds of a move between hubs; null for a tenant that was never in one.</summary>
    public HubMove? HubMove { get; init; }

    /// <summary>Whether the tenant file says <c>productWaits</c>: in an opening, and in every phase of a tier change. Never of a tenant that is closed.</summary>
    public bool ProductIsHeldBack => (ProductWaits || MovePhase is not null) && State is TenantStates.Provisioning or TenantStates.Ready or TenantStates.Migrating or TenantStates.Failed;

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
            // The first phase is of a tenant that is migrating: whoever closes it there ends it, and nothing was begun.
            MovePhase = movePhase == MovePhases.Close && state != TenantStates.Migrating ? null : movePhase,
            // No closed tenant keeps it: no file would show it, and the service would not start with one Application again.
            ProductWaits = ProductWaits && state is TenantStates.Provisioning or TenantStates.Failed,
            UpdatedAt = now,
            SuspensionAppliedAt = keep ? SuspensionAppliedAt : null,
            PurgeAfter = keep ? PurgeAfter : null,
            HeldSince = null,
            HeldReason = null,
            // A rehearsal goes on only while nothing changes, and so does the mark that a person who resumes has to see.
            HubMove = TenantStates.IsOfMove(state) || (state == State && state is (TenantStates.Ready or TenantStates.Suspended)) ? HubMove
                : state == TenantStates.Ready && HubMove is { Accepting: true } first ? (first with { Accepting = false }).Rest()
                : HubMove?.Rest(),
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
/// <c>close</c> (only the product is held back, and the service looks whether there is one: nothing is frozen, tier and
/// ring are still the old ones, and the change can be called off), <c>copy</c> (the source is frozen and imported into the tenant's own cluster, the
/// credential switched), <c>retire</c> (the source is dropped), then no phase while the
/// tenant is still <c>migrating</c> (the source objects are pruned).
/// </summary>
public static class MovePhases
{
    public const string Close = "close";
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

    /// <summary>Stopped here for a move to another hub (ADR 0018). It can still be called off.</summary>
    public const string Departing = "departing";

    /// <summary>It has left this hub. Only the target's refusal brings it back, only the target's <c>taken</c> lets its copy be purged.</summary>
    public const string Departed = "departed";

    /// <summary>It comes from another hub. No product starts, also once accepted, before <c>taken</c> is in the store.</summary>
    public const string Arriving = "arriving";

    /// <summary>It was arriving, and this hub gave it back.</summary>
    public const string Refused = "refused";

    /// <summary>The four states of a move between hubs. In each of them the tenant is closed here.</summary>
    public static bool IsOfMove(string state) => state is Departing or Departed or Arriving or Refused;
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

    /// <summary>A person named the head of the tenants repository that the service may go on from; the event is of no tenant.</summary>
    public const string HeadConfirmationAsked = "head-confirmation-asked";

    /// <summary>A second person named the same head: it is the recorded one.</summary>
    /// <summary>An order to close an id that had no row.</summary>
    public const string IdClosed = "id-closed";
    public const string HeadConfirmed = "head-confirmed";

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

    /// <summary>The platform's part of an opening was applied: the file lets the product start.</summary>
    public const string ProductOpened = "product-opened";

    /// <summary>The tenant has a product, or the first phase of its tier change was not applied: the tenant is as it was.</summary>
    public const string TierChangeCalledOff = "tier-change-called-off";

    /// <summary>The list of a tenant's logins changed: asked for, or the second file that names those that left no more.</summary>
    public const string ChangeLogins = "change-logins";

    /// <summary>The logins are as asked for: both files were seen applied.</summary>
    public const string LoginsSettled = "logins-settled";

    /// <summary>The logins cannot be applied, or are not for too long. The tenant stays as it is: its product runs.</summary>
    public const string LoginsLate = "logins-late";

    /// <summary>A purge that could begin is held up by Pods of the tenant, or because nobody can tell whether there are any.</summary>
    public const string PurgeWaitsForPods = "purge-waits-for-pods";

    /// <summary>A purge is not applied long after it started, or Applications or namespace are still there long after the tenant file was removed.</summary>
    public const string DeletionLate = "deletion-late";

    /// <summary>A move between hubs has been under way for longer than the limit. It goes on: this is only a report.</summary>
    public const string MoveLate = "move-late";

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

    /// <summary>The tenant was stopped for a move to another hub (ADR 0018).</summary>
    public const string MoveStopped = "move-stopped";

    /// <summary>The move was called off at the source, before the departure was signed.</summary>
    public const string MoveCalledOff = "move-called-off";

    public const string Departed = "departed";

    /// <summary>The record that the row had to say is in this hub's store; the detail names it.</summary>
    public const string RecordStored = "record-stored";

    /// <summary>A suspension ordered where the tenant is not: written down, and not in force (ADR 0018).</summary>
    public const string SuspensionNotInForce = "suspension-not-in-force";

    public const string OffboardingRequestedNotInForce = "offboarding-requested-not-in-force";

    public const string OffboardingApprovedNotInForce = "offboarding-approved-not-in-force";

    /// <summary>An offboarder took back a request that nobody had approved.</summary>
    public const string OffboardingRequestWithdrawn = "offboarding-request-withdrawn";

    /// <summary>The first of two offboarders agreed to the arrival of a tenant that had departed, which removes the copy that is still here.</summary>
    public const string ReturnAsked = "return-asked";

    public const string ReturnAgreed = "return-agreed";

    /// <summary>The database and the credential of that copy were seen gone.</summary>
    public const string OldCopyGone = "old-copy-gone";

    /// <summary>A refusal came for a tenant that never left, and carried an order to close: it is written down, and an alert is logged.</summary>
    public const string RefusedWithOrder = "refused-with-order";

    /// <summary>A return ended before it was accepted: the tenant is departed again, its copy here gone, its purge date as before.</summary>
    public const string ReturnRefused = "return-refused";

    public const string RehearsalAsked = "rehearsal-asked";

    public const string RehearsalEnded = "rehearsal-ended";

    /// <summary>The target may open the files that a `copied` names. No state changes.</summary>
    public const string CopiedTaken = "copied-taken";

    /// <summary>Copy and key pair of an arrival that ended were seen gone.</summary>
    public const string ArrivalGone = "arrival-gone";

    public const string ArrivalPrepared = "arrival-prepared";

    public const string ArrivalKeyGiven = "arrival-key-given";

    /// <summary>The target accepted the departure. The product does not start yet.</summary>
    public const string ArrivalAccepted = "arrival-accepted";

    /// <summary><c>taken</c> is in the store: the tenant is this hub's, open or closed as its marks say.</summary>
    public const string ArrivalOpened = "arrival-opened";

    /// <summary>The arrival ended: this hub refused it, or found a refusal in its store.</summary>
    public const string ArrivalRefused = "arrival-refused";

    /// <summary>The source took the tenant back with a refusal: suspended, until a person resumes it.</summary>
    public const string TakenBack = "taken-back";

    /// <summary>The source holds the target's <c>taken</c>.</summary>
    public const string TakenReceived = "taken-received";

    /// <summary>The same, and the target opened the tenant with a lower mark than this row has: an order to close did not reach it.</summary>
    public const string TakenWithLowerMark = "taken-with-lower-mark";

    /// <summary>The hub signed the list of its ids; the event is of no tenant.</summary>
    public const string OnboardingClosed = "onboarding-closed";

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

    /// <summary>The file lets the product start: the last commit of an opening, or of a tier change that is called off.</summary>
    public const string OpenProduct = "open-product";

    /// <summary>The file names another list of logins, or those that left no more.</summary>
    public const string ChangeLogins = "change-logins";

    /// <summary>A state of a move between hubs begins or ends.</summary>
    public const string Move = "move";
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
