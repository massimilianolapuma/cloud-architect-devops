using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TenantManager.Api.Domain;
using TenantManager.Api.GitOps;

namespace TenantManager.Api.Moves;

/// <summary>A record, a state or an answer that does not allow the step. Nothing was changed.</summary>
public sealed class MoveRefusedException(string message) : Exception(message);

/// <summary>The signed records of a move between hubs, and who may say each of them.</summary>
public static class RecordKinds
{
    /// <summary>By the target, before anything of the tenant is made: it will take the tenant under this generation.</summary>
    public const string Arrival = "arrival";

    /// <summary>
    /// By the source: these are the files of one stop, or of one rehearsal, by the hash of the result of the Job that
    /// made them. It gives no right: it only names what the target may open, because anybody with the public half of
    /// the pair could make such files.
    /// </summary>
    public const string Copied = "copied";

    /// <summary>By the source: the tenant is stopped, with these lists, and has left.</summary>
    public const string Departure = "departure";

    /// <summary>By the target: the tenant is its own from here on.</summary>
    public const string Taken = "taken";

    /// <summary>By the target, or by two people with the emergency key when the target is lost: the source takes the tenant back.</summary>
    public const string Refused = "refused";

    public static bool IsKnown(string? kind) => kind is Arrival or Copied or Departure or Taken or Refused;
}

/// <summary>Which files a <c>copied</c> names: those of a stop, or those of a rehearsal. The two are counted apart.</summary>
public sealed record MadeIn(bool Rehearsal, int Number)
{
    public static MadeIn Stop(int number) => new(false, number);

    public static MadeIn RehearsalRun(int number) => new(true, number);

    /// <summary>The last part of the record's name.</summary>
    public string Name => string.Create(CultureInfo.InvariantCulture, $"{RecordKinds.Copied}-{(Rehearsal ? "rehearsal-" : "")}{Number}");

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{(Rehearsal ? "rehearsal" : "stop")} {Number}");
}

/// <summary>What two people say when they refuse in the place of a target that is lost: who they are, and how it was shut out.</summary>
public sealed record ShutOut(string First, string Second, string Proof);

/// <summary>
/// One record of a move, a small text of <c>name: value</c> lines in a fixed order. All of them name both hubs,
/// the environment, the tenant and the generation at the target, and say whether the tenant is to stay closed.
/// <para>
/// The text is read strictly: a line that is missing, unknown, doubled, empty or in another place, or a value
/// that is not one, refuses the whole record. What was read is written again and has to be the same text, so
/// that no two texts mean the same record.
/// </para>
/// </summary>
public sealed partial record MoveRecord(string Kind, string Source, string Target, string Env, string Tenant, int Generation, string Closed)
{
    /// <summary>In <see cref="Departure"/> of a refusal, when no departure came. Said, never left out.</summary>
    public const string NoDeparture = "none";

    public const int MaxLength = 16 * 1024;
    private const int MinKeyBits = 4096;
    private const string First = "tenant-move-record 1";

    /// <summary>Digest of the product chart: in an arrival the one that the target will start, in a departure the one that ran at the source.</summary>
    public string? Build { get; init; }

    /// <summary>In an arrival: the public half of the pair made for this move, as the base64 of its SubjectPublicKeyInfo.</summary>
    public string? Key { get; init; }

    /// <summary>In a <c>copied</c> and a departure: the generation that the tenant has at the source.</summary>
    public int? Left { get; init; }

    /// <summary>In a departure: the hash of both lists of this stop.</summary>
    public string? Lists { get; init; }

    /// <summary>In a <c>copied</c>: the stop or the rehearsal.</summary>
    public MadeIn? MadeIn { get; init; }

    /// <summary>In a <c>copied</c> and a departure: the hash of the result line of the source's Job, which names lists, dump and sealed fields.</summary>
    public string? Result { get; init; }

    /// <summary>In a departure: what a person typed at the target too. The signed one counts.</summary>
    public string? Tier { get; init; }

    public string? Class { get; init; }

    /// <summary>In a departure: the ring at the moment of leaving, which the target takes over.</summary>
    public string? Ring { get; init; }

    /// <summary>In an answer: the <see cref="Digest"/> of the departure that it answers.</summary>
    public string? Departure { get; init; }

    /// <summary>In a refusal by two people, signed with the emergency key.</summary>
    public ShutOut? ShutOut { get; init; }

    /// <summary>The hub that says this kind. Not asked of a refusal with <see cref="ShutOut"/>.</summary>
    public string Signer => Kind is RecordKinds.Copied or RecordKinds.Departure ? Source : Target;

    /// <summary>Its name in a store. The id is a whole folder, so no other tenant's name can begin with it.</summary>
    public string Name => NameOf(Tenant, Generation, MadeIn?.Name ?? Kind);

    public string Digest => MoveText.Digest(Render());

    /// <summary><paramref name="last"/>: a kind, or <c>copied-&lt;stop&gt;</c> or <c>copied-rehearsal-&lt;n&gt;</c>.</summary>
    public static string NameOf(string tenant, int generation, string last) =>
        TenantIds.IsValid(tenant) && generation > 0 && LastPart().IsMatch(last)
            ? string.Create(CultureInfo.InvariantCulture, $"{tenant}/{generation}/{last}")
            : throw new MoveRefusedException("not the name of a record");

    public static bool IsLastPart(string? name) => name is not null && LastPart().IsMatch(name);

    [GeneratedRegex("^(arrival|departure|taken|refused|copied-(rehearsal-)?[1-9][0-9]{0,8})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LastPart();

    public string Render()
    {
        var sb = new StringBuilder(First).Append('\n');
        void Line(string name, string? value) => sb.Append(name).Append(": ").Append(value).Append('\n');
        void Number(string name, int? value) => Line(name, value?.ToString(CultureInfo.InvariantCulture));
        Line("kind", Kind);
        Line("source", Source);
        Line("target", Target);
        Line("environment", Env);
        Line("tenant", Tenant);
        Number("generation", Generation);
        Line("closed", Closed);
        switch (Kind)
        {
            case RecordKinds.Arrival:
                Line("build", Build);
                Line("key", Key);
                break;
            case RecordKinds.Copied:
                Number("left", Left);
                Line("made-in", MadeIn?.ToString());
                Line("result", Result);
                break;
            case RecordKinds.Departure:
                Number("left", Left);
                Line("tier", Tier);
                Line("class", Class);
                Line("ring", Ring);
                Line("build", Build);
                Line("lists", Lists);
                Line("result", Result);
                break;
            default:
                Line("departure", Departure);
                break;
        }
        if (ShutOut is { } shutOut)
        {
            Line("shut-out-by", shutOut.First);
            Line("shut-out-by-second", shutOut.Second);
            Line("shut-out-proof", shutOut.Proof);
        }
        return sb.ToString();
    }

    public static MoveRecord Parse(string text)
    {
        var lines = new MoveText(text, First, "record", MaxLength);
        var kind = lines.Next("kind");
        if (!RecordKinds.IsKnown(kind))
        {
            throw lines.Refused("unknown kind");
        }
        var record = new MoveRecord(kind, lines.Hub("source"), lines.Hub("target"), lines.Next("environment"), lines.Next("tenant"),
            lines.Number("generation"), lines.Next("closed"));
        record = kind switch
        {
            RecordKinds.Arrival => record with { Build = lines.Hash("build"), Key = lines.Next("key") },
            RecordKinds.Copied => record with { Left = lines.Number("left"), MadeIn = lines.MadeIn("made-in"), Result = lines.Hash("result") },
            RecordKinds.Departure => record with
            {
                Left = lines.Number("left"), Tier = lines.Next("tier"), Class = lines.Next("class"), Ring = lines.Next("ring"),
                Build = lines.Hash("build"), Lists = lines.Hash("lists"), Result = lines.Hash("result"),
            },
            RecordKinds.Refused => record with { Departure = lines.HashOr("departure", NoDeparture) },
            _ => record with { Departure = lines.Hash("departure") },
        };
        if (kind == RecordKinds.Refused && !lines.AtEnd)
        {
            record = record with { ShutOut = new ShutOut(lines.Next("shut-out-by"), lines.Next("shut-out-by-second"), lines.Next("shut-out-proof")) };
        }
        lines.End();
        var why = record.Source == record.Target ? "source and target are one hub"
            : !TenantEnvironments.IsKnown(record.Env) ? "unknown environment"
            : !TenantIds.IsValid(record.Tenant) ? "not the id of a tenant"
            : !ClosedMarks.IsKnown(record.Closed) ? "it does not say whether the tenant stays closed"
            : record.Left >= record.Generation ? "the generation at the target is not above the one that was left"
            : record.Tier is { } tier && !Tiers.IsKnown(tier) ? "unknown tier"
            : record.Tier is not null && (TenantClasses.Refusal(record.Class, record.Tier) ?? Rings.Refusal(record.Class!, record.Tier, record.Ring)) is { } unfit ? unfit
            : record.Key is { } key && !IsPublicKey(key) ? $"key is not the public half of an RSA pair of {MinKeyBits} bits or more"
            : record.ShutOut is { } s && string.Equals(s.First.Trim(), s.Second.Trim(), StringComparison.OrdinalIgnoreCase) ? "two different people shut a hub out"
            : record.ShutOut is not null && record.Closed == ClosedMarks.None ? "a refusal by two people keeps the tenant closed"
            : record.Render() != text ? "not written as a record is"
            : null;
        return why is null ? record : throw lines.Refused(why);
    }

    public static bool IsPublicKey(string? key)
    {
        try
        {
            var bytes = Convert.FromBase64String(key ?? "");
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(bytes, out var read);
            return read == bytes.Length && rsa.KeySize >= MinKeyBits && Convert.ToBase64String(bytes) == key;
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }
}

/// <summary>
/// The signed list of every id that a hub has ever used, deleted ones included. Signing it hands the right to
/// onboard to the other hub: list 1 is the source's, and if the waves are called off list 2 is the target's.
/// </summary>
public sealed record IdList(int Number, string Source, string Target, IReadOnlyList<string> Ids)
{
    public const string Folder = "_ids";
    private const string First = "tenant-id-list 1";
    private const int MaxLength = 4 * 1024 * 1024;

    public string Name => NameOf(Number);

    public static string NameOf(int number) => string.Create(CultureInfo.InvariantCulture, $"{Folder}/{number}");

    public string Render()
    {
        var sb = new StringBuilder(First).Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"number: {Number}\nsource: {Source}\ntarget: {Target}\nids: {Ids.Count}\n");
        foreach (var id in Ids)
        {
            sb.Append("id: ").Append(id).Append('\n');
        }
        return sb.ToString();
    }

    public static IdList Parse(string text)
    {
        var lines = new MoveText(text, First, "list of ids", MaxLength);
        var (number, source, target) = (lines.Number("number"), lines.Hub("source"), lines.Hub("target"));
        var count = lines.Next("ids");
        var ids = new List<string>();
        while (!lines.AtEnd)
        {
            var id = lines.Next("id");
            if (!TenantIds.IsValid(id) || (ids.Count > 0 && string.CompareOrdinal(ids[^1], id) >= 0))
            {
                throw lines.Refused("ids are valid, sorted, and each there once");
            }
            ids.Add(id);
        }
        var list = new IdList(number, source, target, ids);
        return count != ids.Count.ToString(CultureInfo.InvariantCulture) ? throw lines.Refused("it does not have the number of ids that it says")
            : source == target ? throw lines.Refused("source and target are one hub")
            : list.Render() != text ? throw lines.Refused("not written as a list is")
            : list;
    }
}

/// <summary>Reads <c>name: value</c> lines in the order in which they have to come.</summary>
internal sealed partial class MoveText
{
    public const int MadeInLimit = 999_999_999;
    private readonly string _what;
    private readonly string[] _lines;
    private int _at = 1;

    public MoveText(string text, string first, string what, int maxLength)
    {
        _what = what;
        if (text.Length > maxLength || !text.EndsWith('\n') || text.Any(c => c != '\n' && c is < ' ' or > '~'))
        {
            throw Refused("not a text of plain lines");
        }
        _lines = text[..^1].Split('\n');
        if (_lines[0] != first)
        {
            throw Refused($"its first line is not `{first}`");
        }
    }

    public bool AtEnd => _at == _lines.Length;

    public MoveRefusedException Refused(string why) => new($"{_what}: {why}");

    public string Next(string name)
    {
        var prefix = name + ": ";
        if (AtEnd || !_lines[_at].StartsWith(prefix, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(_lines[_at][prefix.Length..]))
        {
            throw Refused($"no `{name}` where it has to be");
        }
        return _lines[_at++][prefix.Length..];
    }

    public int Number(string name)
    {
        var value = Next(name);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and <= HubMove.MaxGeneration
            && number.ToString(CultureInfo.InvariantCulture) == value ? number : throw Refused($"{name} is not a number from 1");
    }

    public string Hub(string name) => Next(name) is var hub && PlacementOptions.IsClusterName(hub) ? hub : throw Refused($"{name} is not the name of a hub");

    public string Hash(string name) => Next(name) is var hash && IsHash(hash) ? hash : throw Refused($"{name} is not a SHA-256");

    public MadeIn MadeIn(string name) => Next(name).Split(' ') is ["stop" or "rehearsal", var number] words
        && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= MadeInLimit
        ? new MadeIn(words[0] == "rehearsal", n) : throw Refused($"{name} is neither a stop nor a rehearsal with its number");

    public string HashOr(string name, string word) => Next(name) is var hash && (hash == word || IsHash(hash)) ? hash : throw Refused($"{name} is neither a SHA-256 nor `{word}`");

    public void End()
    {
        if (!AtEnd)
        {
            throw Refused("a line that this kind does not have");
        }
    }

    public static bool IsHash(string? value) => value is not null && HashPattern().IsMatch(value);

    public static string Digest(string text) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex("^sha256:[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex HashPattern();
}
