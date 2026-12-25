namespace TenantProvisioner.Moves;

/// <summary>
/// What the lists ask PostgreSQL. Two servers with another default collation, time zone or date format gave equal data
/// different hashes until these were fixed (trial T5). Names come from the catalog, quoted by the server.
/// </summary>
public static class ListSql
{
    /// <summary>pg_dump writes a random key of its own into every dump unless it is given one.</summary>
    public const string RestrictKey = "tenantlists";

    /// <summary>
    /// Trial T5's settings, and four more. <c>search_path</c> and <c>quote_all_identifiers</c> decide how names and
    /// types are written. With <c>row_security = off</c> a policy that would hide rows is an error, as in pg_dump:
    /// both lists would lack the same rows and be equal. The timeouts may be set on the database.
    /// </summary>
    public const string Settings =
        "SET timezone = 'UTC'; SET datestyle = 'ISO, YMD'; SET intervalstyle = 'iso_8601'; SET extra_float_digits = 1; " +
        "SET bytea_output = 'hex'; SET client_encoding = 'UTF8'; SET lc_monetary = 'C'; SET search_path = ''; " +
        "SET quote_all_identifiers = off; SET row_security = off; SET statement_timeout = 0; SET idle_in_transaction_session_timeout = 0";

    /// <summary>
    /// Every column of every table that has rows of its own, with the place that it has in the primary key.
    /// A partitioned table has none: its partitions are listed.
    /// </summary>
    public const string Tables = """
        SELECT format('%I.%I', n.nspname, c.relname), quote_ident(a.attname), format_type(a.atttypid, a.atttypmod),
               coalesce(t.typcategory = 'S', false),
               coalesce(array_position((i.indkey::int2[])[0:i.indnkeyatts - 1], a.attnum), -1)
          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
          LEFT JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
          LEFT JOIN pg_type t ON t.oid = a.atttypid
          LEFT JOIN pg_index i ON i.indrelid = c.oid AND i.indisprimary
         WHERE c.relkind = 'r' AND c.relpersistence <> 't' AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
         ORDER BY c.oid, a.attnum
        """;

    public const string Sequences = """
        SELECT format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
         WHERE c.relkind = 'S' AND c.relpersistence <> 't' AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
        """;

    /// <summary>The numbers are kept by a dump. The table with the content is for superusers only, so <c>lo_get</c> reads it.</summary>
    public const string LargeObjects = "SELECT oid FROM pg_largeobject_metadata ORDER BY oid";

    /// <summary>Types whose own order is the same on every server. All others are ordered by their text, byte by byte.</summary>
    private static readonly HashSet<string> OwnOrder =
        ["smallint", "integer", "bigint", "oid", "uuid", "boolean", "date", "timestamp with time zone", "timestamp without time zone"];

    public static string Export(TableShape table, IReadOnlyList<string> columns)
    {
        var list = string.Join(", ", columns.Select(c => $"t.{c}"));
        // Without a key, rows with the same text may stand in any order: they are the same lines.
        return $"COPY (SELECT {list} FROM ONLY {table.Name} t ORDER BY {(table.Key.Count > 0 ? KeyOrder(table) : $"ROW({list})::text COLLATE \"C\"")}) TO STDOUT";
    }

    public static string Encrypted(TableShape table, string column) =>
        $"SELECT ARRAY[{string.Join(", ", table.Key.Select(k => $"t.{k}::text"))}], t.{column}::text FROM ONLY {table.Name} t ORDER BY {KeyOrder(table)}";

    /// <summary>
    /// Writes a batch: one array for each part of the key, and one with the values. The value is not cast, so one that
    /// is too long for its column is an error; a cast would cut it.
    /// </summary>
    public static string Update(TableShape table, string column)
    {
        var parts = table.Key.Count;
        var arrays = string.Join(", ", Enumerable.Range(1, parts + 1).Select(i => $"${i}::text[]"));
        var names = string.Join(", ", Enumerable.Range(0, parts).Select(i => $"k{i}"));
        var where = string.Join(" AND ", table.Key.Select((k, i) => $"t.{k} = v.k{i}::{Type(table, k)}"));
        return $"UPDATE ONLY {table.Name} t SET {column} = v.value FROM unnest({arrays}) AS v({names}, value) WHERE {where}";
    }

    private static string KeyOrder(TableShape table) =>
        string.Join(", ", table.Key.Select(k => OwnOrder.Contains(Type(table, k)) ? $"t.{k}" : $"t.{k}::text COLLATE \"C\""));

    private static string Type(TableShape table, string column) => table.Columns.Single(c => c.Name == column).Type;
}
