using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TenantManager.Api.Domain;

/// <summary>
/// The logins of a tenant's releases (ADR 0014): release numbers, and the word <c>owner</c> for the role that owns the
/// database, with which a tenant from before that decision works. Always in one order, newest first and the owner last,
/// each once, and compared by what it holds: a row that is read twice is the same row.
/// </summary>
[JsonConverter(typeof(AsArray))]
[CollectionBuilder(typeof(LoginList), nameof(Of))]
public sealed partial class LoginList : IReadOnlyList<string>, IEquatable<LoginList>
{
    public const string Owner = "owner";

    /// <summary>How many the schemas of the two charts take in <c>logins</c>, and in <c>loginsLeave</c>.</summary>
    public const int Most = 4, MostThatLeave = 8;

    /// <summary>What a tenant without a list has.</summary>
    public static readonly LoginList OwnerAlone = [Owner];

    private readonly string[] _entries;

    /// <summary>Every entry is read, also one that stands alone and needs no order.</summary>
    private LoginList(IEnumerable<string> entries) => _entries = entries.Select(e => (Entry: e, Number: NumberOf(e))).DistinctBy(e => e.Entry, StringComparer.Ordinal).ToList().OrderByDescending(e => e.Number).Select(e => e.Entry).ToArray();

    public static LoginList Of(ReadOnlySpan<string> entries) => new(entries.ToArray());

    /// <summary>Why a request does not name a list; null when it does.</summary>
    public static string? WhyNot(IReadOnlyList<string?>? entries) =>
        entries is null or { Count: 0 or > Most } ? $"logins names 1 to {Most} releases, or `{Owner}`"
        : entries.Any(e => e is null || !Pattern().IsMatch(e)) ? $"a login is the number of a release, like 1.8, or `{Owner}`"
        : entries.Distinct(StringComparer.Ordinal).Count() != entries.Count ? "a login is named once"
        : null;

    public int Count => _entries.Length;

    public string this[int index] => _entries[index];

    public LoginList With(IEnumerable<string> more) => new(_entries.Concat(more));

    public LoginList Without(IEnumerable<string> others) => new(_entries.Except(others, StringComparer.Ordinal));

    /// <summary>
    /// What the labels <c>tenant.cad/logins</c> and <c>tenant.cad/logins-leave</c> say, each of its field: the first eight digits of the SHA-256 of the entries, sorted by byte and
    /// joined with a comma. The tenant chart computes the same (<c>sortAlpha | join "," | sha256sum | trunc 8</c>).
    /// </summary>
    public string Digest => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(',', _entries.Order(StringComparer.Ordinal)))))[..8];

    /// <summary>As the tenant file has it.</summary>
    public string InFile => $"[{string.Join(", ", _entries.Select(e => $"\"{e}\""))}]";

    public override string ToString() => Count == 0 ? "none" : string.Join(", ", _entries);

    public bool Equals(LoginList? other) => other is not null && _entries.SequenceEqual(other._entries, StringComparer.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as LoginList);

    public override int GetHashCode() => _entries.Aggregate(0, (h, e) => HashCode.Combine(h, StringComparer.Ordinal.GetHashCode(e)));

    public static bool operator ==(LoginList? a, LoginList? b) => a is null ? b is null : a.Equals(b);

    public static bool operator !=(LoginList? a, LoginList? b) => !(a == b);

    public IEnumerator<string> GetEnumerator() => _entries.AsEnumerable().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static (int, int) NumberOf(string entry)
    {
        if (entry is null || Pattern().Match(entry) is not { Success: true } match)
        {
            throw new ArgumentException($"not a login: {entry}", nameof(entry));
        }
        return entry == Owner ? (-1, -1) : (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"^(?:owner|(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3}))\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    private sealed class AsArray : JsonConverter<LoginList>
    {
        public override LoginList Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            new(JsonSerializer.Deserialize<string[]>(ref reader, options) ?? throw new JsonException("a list of logins is a list"));

        public override void Write(Utf8JsonWriter writer, LoginList value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value._entries, options);
    }
}
