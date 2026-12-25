using System.Text.Json;

namespace TenantProvisioner.Moves;

/// <summary>
/// The list of the people whose rows were erased (ADR 0016; the form of reference/tenant-recovery): <c>since</c>, and
/// <c>lines</c> with <c>at</c>, <c>table</c>, <c>column</c> and <c>value</c>. It travels with every move, or a restore
/// of an older moment at the other hub would bring them back. Its values are personal data: no message repeats one.
/// </summary>
public static class Erasures
{
    /// <summary>How many lines the list has. What is not such a list is refused, and so is an empty file: a tenant without erasures has a list without lines.</summary>
    public static int Count(byte[] list) => Lines(list).Count;

    /// <summary>Whether every line of the other hub's list is in this hub's.</summary>
    public static bool Covers(byte[] ours, byte[] theirs) => Lines(theirs).IsSubsetOf(Lines(ours));

    private static HashSet<(string At, string Table, string Column, string Value)> Lines(byte[] list)
    {
        try
        {
            using var json = JsonDocument.Parse(list);
            _ = json.RootElement.GetProperty("since").GetDateTimeOffset();
            return [.. json.RootElement.GetProperty("lines").EnumerateArray().Select(l => (Text(l, "at"), Text(l, "table"), Text(l, "column"), Text(l, "value")))];
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new MoveRefusedException("the list of erasures cannot be read"); // without the cause, which can hold a value
        }

        static string Text(JsonElement line, string name) => line.GetProperty(name).GetString() ?? throw new FormatException(name);
    }
}
