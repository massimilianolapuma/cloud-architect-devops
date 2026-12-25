using System.Security.Cryptography;
using TenantManager.Api.Domain;
using TenantManager.Api.Moves;

namespace TenantManager.Tests.Moves;

/// <summary>Records and settings that the tests of a move share. No customer has these names.</summary>
internal static class Records
{
    public const string A = "site-a";
    public const string B = "site-b";
    public const string C = "site-c";

    public static readonly string Build = "sha256:" + new string('1', 64);
    public static readonly string Erased = "sha256:" + new string('e', 64);
    public static readonly string OtherBuild = "sha256:" + new string('2', 64);
    public static readonly string Hash = "sha256:" + new string('a', 64);
    public static readonly string OtherHash = "sha256:" + new string('b', 64);

    /// <summary>The public half of a pair made for the tests; the private half is thrown away.</summary>
    public static readonly string Key = NewKey(4096);

    public static string NewKey(int bits)
    {
        using var rsa = RSA.Create(bits);
        return Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
    }

    public static MoveRecord Arrival(int generation = 2, string source = A, string target = B, string id = "acme") =>
        new(RecordKinds.Arrival, source, target, "prod", id, generation, ClosedMarks.None) { Build = Build, Key = Key };

    /// <summary>The line that the Job at the source ends with. The name of the data stands for all of it.</summary>
    public static string Line(string data = "data", int? stop = 1, int generation = 1, string tenant = "acme")
    {
        static string Hex(string of) => MoveText.Digest(of)["sha256:".Length..];
        return $"move-result/1 purpose={(stop is null ? "rehearsal" : $"stop:{stop}")} tenant={tenant} generation={generation} lists-sha256={Hex("lists of " + data)} sealed-sha256={Hex("fields of " + data)} dump-sha256={Hex("dump of " + data)}";
    }

    public static string ListsOf(string data = "data") => MoveText.Digest("lists of " + data);

    public static MoveRecord Copied(int stop = 1, string data = "data", int generation = 2, string source = A, string target = B, int left = 1) =>
        new(RecordKinds.Copied, source, target, "prod", "acme", generation, ClosedMarks.None) { Left = left, MadeIn = MadeIn.Stop(stop), Result = MoveText.Digest(Line(data, stop, left)) };

    public static MoveRecord CopiedInRehearsal(int number = 1, string data = "data", int generation = 2) =>
        Copied(generation: generation) with { MadeIn = MadeIn.RehearsalRun(number), Result = MoveText.Digest(Line(data, null)) };

    public static MoveRecord Departure(int generation = 2, string source = A, string target = B, string closed = ClosedMarks.None) =>
        new(RecordKinds.Departure, source, target, "prod", "acme", generation, closed)
        {
            Left = 1, Tier = "standard", Class = "customer", Ring = "standard", Build = Build, Lists = ListsOf(), Result = MoveText.Digest(Line()),
        };

    public static MoveRecord Taken(int generation = 2, string source = A, string target = B, string closed = ClosedMarks.None) =>
        new(RecordKinds.Taken, source, target, "prod", "acme", generation, closed) { Departure = Departure(generation, source, target).Digest };

    public static MoveRecord Refused(int generation = 2, string source = A, string target = B, string closed = ClosedMarks.None) =>
        new(RecordKinds.Refused, source, target, "prod", "acme", generation, closed) { Departure = MoveRecord.NoDeparture };

    public static MoveRecord Emergency(int generation = 2, string source = A, string target = B) =>
        Refused(generation, source, target, ClosedMarks.Suspended) with { ShutOut = new ShutOut("Rita", "Omar", "credential of the store revoked, ticket 17") };

    public static IEnumerable<MoveRecord> All() => [Arrival(), Copied(), CopiedInRehearsal(), Departure(), Taken(), Refused(), Emergency()];
}
