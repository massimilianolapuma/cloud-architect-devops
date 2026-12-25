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
/// states of a move; afterwards only what outlives it is left: the numbers of the last stop and rehearsal, and that
/// the id has departed.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HubMove
{
    /// <summary>Far below what an integer holds, so that a generation can always be raised.</summary>
    public const int MaxGeneration = 1_000_000;

    /// <summary>How often this generation was stopped for a move. The lists of a stop carry its number, so those of an earlier one never count.</summary>
    public int Stop { get; init; }

    /// <summary>How often a rehearsal was asked for. Counted apart from the stops.</summary>
    public int Rehearsal { get; init; }

    /// <summary>The rehearsal of that number runs: the tenant file says so, and the tenant goes on as it is.</summary>
    public bool Rehearsing { get; init; }

    public string Mark { get; init; } = ClosedMarks.None;

    /// <summary>The other hub: the target once departed, the source while arriving and after a refusal.</summary>
    public string? Hub { get; init; }

    /// <summary>The generation at that hub: once departed the one it gives, while arriving the one it had, as a person said.</summary>
    public int? HubGeneration { get; init; }

    /// <summary>While arriving: the build that the tenant runs at the source, which the target will start and no other.</summary>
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

    /// <summary>The first of the two people who end the grace period of that copy at once, and why.</summary>
    public string? GraceEndAskedBy { get; init; }

    public string? GraceEndReason { get; init; }

    /// <summary>The id has left this hub and has not come back: it is never onboarded as new, also once deleted.</summary>
    public bool HasDeparted { get; init; }

    /// <summary>What is left when the tenant is in no state of a move.</summary>
    public HubMove? Rest()
    {
        var left = new HubMove { Stop = Stop, Rehearsal = Rehearsal, Rehearsing = Rehearsing, HasDeparted = HasDeparted };
        return left == new HubMove() ? null : left;
    }
}
