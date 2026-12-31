using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TenantProvisioner.Moves;

/// <summary>
/// A move refuses to go on: a list that cannot be read, two lists of different purposes, a sealed file for another
/// key pair. Never the same as "not equal", and never as "equal". The message holds no value of a tenant.
/// </summary>
public sealed class MoveRefusedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// What a list was made for. <paramref name="Generation"/> is the one that the tenant has at the source.
/// <paramref name="Stop"/> is the number of the stop, or null for a rehearsal: that is the mark which makes the
/// list useless for a departure.
/// </summary>
public sealed record ListHeader(string Tenant, long Generation, long? Stop)
{
    public bool IsRehearsal => Stop is null;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"purpose={(Stop is { } s ? $"stop:{s}" : "rehearsal")} tenant={Tenant} generation={Generation}");
}

/// <summary>A table: its rows and the keyed hash of its ordered export. <paramref name="LeftOut"/> names the encrypted columns.</summary>
public sealed record TableLine(string Name, long Rows, string Hmac, string LeftOut);

/// <summary>An encrypted column: the keyed hash (HMAC-SHA-256) of its plaintexts, each with the key of its row.</summary>
public sealed record FieldsLine(string Table, string Column, long Rows, string Hmac);

/// <summary>
/// A sequence. <paramref name="Called"/> is false when <paramref name="Last"/> is still to be given out; the view
/// pg_sequences shows no value at all for such a one.
/// </summary>
public sealed record SequenceValue(string Name, long Last, bool Called);

/// <summary>How many there are, and one keyed hash of them all.</summary>
public sealed record KeyedCount(long Count, string Hmac);

/// <summary>
/// The lists of one side, in one text: the first list (tables, sequences, large objects, schema) and the second one
/// (the encrypted columns). Every hash of data is keyed (HMAC-SHA-256), and the key is only in the sealed file: a plain
/// hash of a small table would tell its content to whoever can guess it. The text is canonical, so equal data in one stop give the same <see cref="Hash"/> at both
/// sides. The last line counts and hashes the others, so a cut list is unreadable. That is against accidents: anybody
/// can write a list with a last line that fits. Who made it is shown by the signed <see cref="SourceResult"/> only.
/// </summary>
public sealed class TenantLists
{
    private const string First = "tenant-lists\t2";

    public TenantLists(ListHeader header, string tool, IEnumerable<TableLine> tables, IEnumerable<FieldsLine> fields, IEnumerable<SequenceValue> sequences,
        KeyedCount largeObjects, KeyedCount settings, string schemaHmac)
    {
        Header = header;
        Tables = [.. tables.OrderBy(t => t.Name, StringComparer.Ordinal)];
        Fields = [.. fields.OrderBy(f => f.Table, StringComparer.Ordinal).ThenBy(f => f.Column, StringComparer.Ordinal)];
        Sequences = [.. sequences.OrderBy(s => s.Name, StringComparer.Ordinal)];
        LargeObjects = largeObjects;
        Settings = settings;
        SchemaHmac = schemaHmac;
        Tool = tool;
        Validate();
    }

    public ListHeader Header { get; }
    public IReadOnlyList<TableLine> Tables { get; }
    public IReadOnlyList<FieldsLine> Fields { get; }
    public IReadOnlyList<SequenceValue> Sequences { get; }
    public KeyedCount LargeObjects { get; }

    /// <summary>What ALTER DATABASE and ALTER ROLE have set. A dump does not carry it.</summary>
    public KeyedCount Settings { get; }

    public string SchemaHmac { get; }

    /// <summary>The version of pg_dump that wrote the schema and the dump. The target takes no other.</summary>
    public string Tool { get; }

    /// <summary>SHA-256 of the whole text, purpose included.</summary>
    public string Hash => Sha256(ToText());

    public string ToText()
    {
        var lines = new List<string>
        {
            First,
            $"tenant\t{Escape(Header.Tenant)}",
            Line($"generation\t{Header.Generation}"),
            Header.Stop is { } stop ? Line($"purpose\tstop\t{stop}") : "purpose\trehearsal",
            $"pg_dump\t{Escape(Tool)}",
        };
        lines.AddRange(Tables.Select(t => Line($"table\t{Escape(t.Name)}\trows={t.Rows}\thmac-sha256={t.Hmac}\tleft-out={Escape(t.LeftOut)}")));
        lines.AddRange(Fields.Select(f => Line($"fields\t{Escape(f.Table)}\t{Escape(f.Column)}\trows={f.Rows}\thmac-sha256={f.Hmac}")));
        lines.AddRange(Sequences.Select(s => Line($"sequence\t{Escape(s.Name)}\tlast={s.Last}\tcalled={(s.Called ? "true" : "false")}")));
        lines.Add(Line($"large-objects\tcount={LargeObjects.Count}\thmac-sha256={LargeObjects.Hmac}"));
        lines.Add(Line($"settings\tcount={Settings.Count}\thmac-sha256={Settings.Hmac}"));
        lines.Add($"schema\thmac-sha256={SchemaHmac}");
        var body = string.Concat(lines.Select(l => l + "\n"));
        return body + Line($"end\tlines={lines.Count}\tsha256={Sha256(body)}\n");
    }

    /// <summary>Reads a list. Anything but the exact text that <see cref="ToText"/> writes is refused.</summary>
    public static TenantLists Parse(string text)
    {
        try
        {
            var read = Read(text);
            // The strictest check of the form: the same content has one text only. It covers the last line too.
            return read.ToText() == text ? read : throw new MoveRefusedException("the list is not whole, or was changed");
        }
        catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or InvalidOperationException)
        {
            throw new MoveRefusedException("the list cannot be read", e);
        }
    }

    /// <summary>Reads the lists that a result names, and no others. The result has to be checked against its signed hash before.</summary>
    public static TenantLists Checked(string text, SourceResult result)
    {
        var lists = Parse(text);
        return lists.Hash == result.ListsSha256 && lists.Header == result.Header ? lists : throw new MoveRefusedException("the source's lists are not those of its result");
    }

    private static TenantLists Read(string text)
    {
        var lines = text.Split('\n').Select(l => l.Split('\t')).ToList();
        if (text.Length == 0 || lines[0] is not ["tenant-lists", "2"])
        {
            throw new MoveRefusedException("the list is empty or of an unknown form");
        }
        var header = new ListHeader(Unescape(lines[1][1]), Number(lines[2][1]), lines[3] switch
        {
            ["purpose", "stop", var stop] => Number(stop),
            ["purpose", "rehearsal"] => null,
            _ => throw new FormatException("purpose"),
        });
        var body = lines[5..];
        return new TenantLists(header, lines[4] is ["pg_dump", var tool] ? Unescape(tool) : throw new FormatException("pg_dump"),
            body.Where(l => l[0] == "table").Select(l => new TableLine(Unescape(l[1]), Number(After(l[2], "rows=")), After(l[3], "hmac-sha256="), Unescape(After(l[4], "left-out=")))),
            body.Where(l => l[0] == "fields").Select(l => new FieldsLine(Unescape(l[1]), Unescape(l[2]), Number(After(l[3], "rows=")), After(l[4], "hmac-sha256="))),
            body.Where(l => l[0] == "sequence").Select(l => new SequenceValue(Unescape(l[1]), Number(After(l[2], "last=")), After(l[3], "called=") == "true")),
            Counted("large-objects"), Counted("settings"), After(body.Single(l => l[0] == "schema")[1], "hmac-sha256="));

        KeyedCount Counted(string word) => body.Single(l => l[0] == word) is var l ? new KeyedCount(Number(After(l[1], "count=")), After(l[2], "hmac-sha256=")) : throw new FormatException(word);
    }

    private void Validate()
    {
        Require(Tables.Count > 0, "a list without a table compares nothing");
        Require(Tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() == Tables.Count, "a table is in the list twice");
        Require(Sequences.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() == Sequences.Count, "a sequence is in the list twice");
        Require(Tables.Select(t => t.Hmac).Concat(Fields.Select(f => f.Hmac)).Append(LargeObjects.Hmac).Append(Settings.Hmac).Append(SchemaHmac)
            .All(h => h.Length == 64 && h.All(char.IsAsciiHexDigitLower)), "a hash in the list is none");
        Require(LargeObjects.Count >= 0 && Settings.Count >= 0 && Tables.All(t => t.Rows >= 0), "a number in the list is below zero");
        foreach (var table in Tables)
        {
            var hashed = Fields.Where(f => f.Table == table.Name).ToList();
            Require(string.Join(',', hashed.Select(f => f.Column)) == table.LeftOut, $"table {table.Name}: a column is left out and not in the second list, or the reverse");
            Require(hashed.All(f => f.Rows == table.Rows), $"table {table.Name}: the two lists have different numbers of rows");
        }
        Require(Fields.All(f => Tables.Any(t => t.Name == f.Table)), "an encrypted column has no table in the list");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new MoveRefusedException(message);
        }
    }

    private static string Line(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static long Number(string text) => long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private static string After(string text, string start) =>
        text.StartsWith(start, StringComparison.Ordinal) ? text[start.Length..] : throw new FormatException(start);

    /// <summary>A quoted name may hold any character. These four would break the lines.</summary>
    private static string Escape(string name) => name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);

    private static string Unescape(string text)
    {
        var name = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            name.Append(text[i] != '\\' ? text[i] : text[++i] switch { 't' => '\t', 'n' => '\n', 'r' => '\r', '\\' => '\\', _ => throw new FormatException("name") });
        }
        return name.ToString();
    }

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>Two lists of the same purpose, compared. Every difference is named; equal means that there is none.</summary>
public sealed record ListComparison(IReadOnlyList<string> Differences)
{
    public bool Equal => Differences.Count == 0;

    public static ListComparison Of(TenantLists source, TenantLists target)
    {
        if (source.Header != target.Header)
        {
            throw new MoveRefusedException($"the lists are not of one purpose: {source.Header}, and {target.Header}");
        }
        var differences = new List<string>();
        Compare(source.Tables, target.Tables, t => $"table {t.Name}");
        Compare(source.Fields, target.Fields, f => $"encrypted column {f.Table}.{f.Column}");
        // Sequences do not belong to a snapshot: in a rehearsal the copy may be ahead of the list.
        var rehearsal = source.Header.IsRehearsal;
        Compare(source.Sequences.Select(Seen), target.Sequences.Select(Seen), s => $"sequence {s.Name}");
        SequenceValue Seen(SequenceValue s) => rehearsal ? new SequenceValue(s.Name, 0, false) : s;
        Counted("large objects", source.LargeObjects, target.LargeObjects);
        Counted("settings of database and role", source.Settings, target.Settings);
        if (source.Tool != target.Tool)
        {
            differences.Add($"pg_dump: {source.Tool} at the source, {target.Tool} at the target");
        }
        if (source.SchemaHmac != target.SchemaHmac)
        {
            differences.Add("schema: not equal");
        }
        // The hash is what the records name, so it has to say the same as the comparison.
        if (!rehearsal && differences.Count == 0 && source.Hash != target.Hash)
        {
            differences.Add("the lists have different hashes");
        }
        return new ListComparison(differences);

        void Counted(string what, KeyedCount left, KeyedCount right)
        {
            if (left != right)
            {
                differences.Add($"{what}: {left.Count} at the source, {right.Count} at the target, content not equal");
            }
        }

        void Compare<T>(IEnumerable<T> atSource, IEnumerable<T> atTarget, Func<T, string> name) where T : notnull
        {
            var left = atSource.ToDictionary(name, StringComparer.Ordinal);
            var right = atTarget.ToDictionary(name, StringComparer.Ordinal);
            differences.AddRange(left.Keys.Except(right.Keys, StringComparer.Ordinal).Select(n => $"{n}: missing at the target"));
            differences.AddRange(right.Keys.Except(left.Keys, StringComparer.Ordinal).Select(n => $"{n}: missing at the source"));
            differences.AddRange(left.Where(l => right.TryGetValue(l.Key, out var r) && !l.Value.Equals(r)).Select(l => $"{l.Key}: not equal"));
        }
    }
}
