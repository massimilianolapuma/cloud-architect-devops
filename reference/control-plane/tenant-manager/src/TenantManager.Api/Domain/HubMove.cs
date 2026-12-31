using System.Text.Json;
using System.Text.Json.Serialization;

namespace TenantManager.Api.Domain;

/// <summary>Whether a tenant that moves is to stay closed: the mark that its row and every record of the move carry.</summary>
public static class ClosedMarks
{
    public const string None = "no";
    public const string Suspended = "suspended";

    /// <summary>It is being offboarded: the highest one.</summary>
    public const string Offboarding = "offboarding";

    public static bool IsKnown(string? mark) => mark is None or Suspended or Offboarding;

    public static int Rank(string mark) => mark switch
    {
        None => 0,
        Suspended => 1,
        Offboarding => 2,
        _ => throw new ArgumentException($"unknown mark {mark}", nameof(mark)),
    };

    public static string Highest(string a, string b) => Rank(a) >= Rank(b) ? a : b;
}

/// <summary>
/// What the row holds of a move between hubs (ADR 0018). It is there while the tenant is in one of the four
/// states of a move; afterwards only what outlives it is left: the numbers of the last stop and rehearsal, the
/// build and the files with which it came, and that the id has departed.
/// </summary>
public sealed record HubMove
{
    /// <summary>Far below what an integer holds, so that a generation can always be raised.</summary>
    public const int MaxGeneration = 1_000_000;

    /// <summary>How often this generation was stopped for a move. The lists of a stop carry its number, so those of an earlier one never count.</summary>
    public int Stop { get; init; }

    /// <summary>How often a rehearsal was asked for. Counted apart from the stops.</summary>
    public int Rehearsal { get; init; }

    /// <summary>The rehearsal of that number runs: the tenant file says so, and the tenant goes on as it is. Every order, and every other state, ends it.</summary>
    public bool Rehearsing { get; init; }

    /// <summary>At the source, in a stop or a rehearsal: the generation that the stored <c>arrival</c> gives, which names the key pair.</summary>
    public int? ArrivalGeneration { get; init; }

    /// <summary>And its public key, for which the Job seals the encrypted fields.</summary>
    public string? ArrivalKey { get; init; }

    /// <summary>The columns encrypted with the tenant's key, as declared for this move: <c>schema.table.column,...</c>, empty for none, null when nobody said.</summary>
    public string? EncryptedColumns { get; init; }

    public string Mark { get; init; } = ClosedMarks.None;

    /// <summary>The other hub: the target once departed, the source while arriving and after a refusal.</summary>
    public string? Hub { get; init; }

    /// <summary>The generation at that hub: once departed the one it gives, while arriving the one it had, as a person said.</summary>
    public int? HubGeneration { get; init; }

    /// <summary>
    /// The build that the tenant ran at the source, which the target starts and no other. It stays for the life of this
    /// generation: the release writer gives the tenant its first release file with it.
    /// </summary>
    public string? Build { get; init; }

    /// <summary>The text of the record that this state has to say. It is signed again after a kill, never written anew.</summary>
    public string? Paper { get; init; }

    /// <summary>That record is in this hub's own store. Before that it was handed to nobody, and nothing was done on it.</summary>
    public bool Stored { get; init; }

    /// <summary>While arriving: the hash of the source's result whose files the Job here may open, from the <c>copied</c> of the highest stop that came.</summary>
    public string? Copied { get; init; }

    public int? CopiedStop { get; init; }

    /// <summary>The same for the rehearsal. It is never looked at for the acceptance.</summary>
    public string? RehearsalCopied { get; init; }

    public int? RehearsalRun { get; init; }

    /// <summary>The generation at the source as those records say it, with its signature. <see cref="HubGeneration"/> was typed.</summary>
    public int? Left { get; init; }

    /// <summary>Once refused: the copy and the key pair of this arrival were seen gone. The next arrival waits for it.</summary>
    public bool ArrivalGone { get; init; }

    /// <summary>While arriving: accepted, and <see cref="Paper"/> is <c>taken</c>. The product still does not start.</summary>
    public bool Accepted { get; init; }

    /// <summary>Once departed: the target's <c>taken</c> is in this hub's store.</summary>
    public bool Taken { get; init; }

    /// <summary>The date of an offboarding approved while arriving, or of the copy that a taken tenant left here.</summary>
    public DateTimeOffset? PurgeAfter { get; init; }

    /// <summary>
    /// Once departed and taken: the arrival back to which the first offboarder agreed, from which hub and generation. It
    /// removes the database and the credential of the copy that is still here, so a second one has to agree to the same.
    /// </summary>
    public string? ReturnFrom { get; init; }

    public int? ReturnGeneration { get; init; }

    public string? ReturnAskedBy { get; init; }

    public string? ReturnAgreedBy { get; init; }

    /// <summary>Once departed: the database and the credential of the copy were removed for a return that then ended. There is nothing left to agree about.</summary>
    public bool CopyGone { get; init; }

    /// <summary>While arriving over a departed tenant: what the row said before. If the arrival is refused, the tenant is departed again, with its old purge date.</summary>
    public DepartedBefore? Before { get; init; }

    /// <summary>
    /// A database and a credential of this id are to go, and are not seen gone. While prepared, and once that preparation was
    /// given up: those of the life before; no <c>arrival</c> is signed until then. Once an arrival with a database is refused: its own.
    /// </summary>
    public bool OldCopy { get; init; }

    /// <summary>
    /// From the acceptance until the provisioning Job of the acceptance is seen to succeed; for a tenant accepted while
    /// it was closed, that is at its first resume. Until then the key pair is there and the database has the mark of
    /// the load: the file says <c>accepting</c>, which keeps the files for that Job, and the tenant does not move on.
    /// </summary>
    public bool Accepting { get; init; }

    /// <summary>The id has left this hub and has not come back: it is never onboarded as new, also once deleted.</summary>
    public bool HasDeparted { get; init; }

    /// <summary>
    /// An earlier life of this id came from another hub, was accepted and was offboarded here: the id is this hub's now, although it is on
    /// the other one's list. All that a new life keeps of it.
    /// </summary>
    public bool LivedHere { get; init; }

    /// <summary>
    /// Written by a comparison: the records that a witness knew of and the store does not have (<c>Moves.Need</c>). The witness may be gone,
    /// and this stays. While it is set the service does nothing with this tenant but close it. Only a comparison takes it away.
    /// </summary>
    public string? Doubt { get; init; }

    /// <summary>What a new life of a deleted id keeps; null for nothing.</summary>
    public static HubMove? AfterOnboarding(HubMove? deleted) => deleted is { Copied: not null } or { LivedHere: true } ? new HubMove { LivedHere = true, Unknown = deleted.Unknown }
        : deleted?.Unknown is null ? null : new HubMove { Unknown = deleted.Unknown };

    /// <summary>
    /// Fields that this version does not know, written by a later one. Reading goes on without them. No write drops one
    /// (<see cref="WouldDrop"/>): after a return to an older version a closing could be lost that way.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Why the row may not go from one to the other: something would be lost that nobody here can read. Null when nothing would.</summary>
    public static string? WouldDrop(HubMove? from, HubMove? to)
    {
        static IEnumerable<string> Of(HubMove? m) => (m?.Unknown?.Keys ?? Enumerable.Empty<string>()).Concat(m?.Before?.Unknown?.Keys.Select(k => $"Before.{k}") ?? []);
        var lost = Of(from).Except(Of(to), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return lost.Count == 0 ? null : $"the row has fields of a move that this version does not know, and this change would drop them: {string.Join(", ", lost)}. The version that wrote them does it";
    }

    /// <summary>What is left when the tenant is in no state of a move.</summary>
    public HubMove? Rest()
    {
        var left = new HubMove { Stop = Stop, Rehearsal = Rehearsal, Build = Build, Copied = Copied, CopiedStop = CopiedStop, Left = Left, Accepting = Accepting, HasDeparted = HasDeparted, LivedHere = LivedHere, Unknown = Unknown };
        return left == new HubMove() ? null : left;
    }
}

/// <summary>The row of a departed tenant, as far as a return that is refused needs it again.</summary>
public sealed record DepartedBefore(int Generation, string Hub, int HubGeneration, string Paper, int Stop, string Mark, DateTimeOffset? PurgeAfter)
{
    /// <summary>The logins of that life, which the file names until its copy is gone (<see cref="TenantRules.LoginsInFile"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoginList? Logins { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoginList? LoginsLeave { get; init; }

    /// <summary>Of which request those lists are (<see cref="LoginsRequests"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoginsRequest { get; init; }

    /// <summary>As in <see cref="HubMove.Unknown"/>.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }
}
