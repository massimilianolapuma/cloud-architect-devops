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

    public static MoveRecord Departure(int generation = 2, string source = A, string target = B, string closed = ClosedMarks.None) =>
        new(RecordKinds.Departure, source, target, "prod", "acme", generation, closed) { Left = 1, Build = Build, Lists = Hash };

    public static MoveRecord Taken(int generation = 2, string source = A, string target = B, string closed = ClosedMarks.None) =>
        new(RecordKinds.Taken, source, target, "prod", "acme", generation, closed) { Departure = Departure(generation, source, target).Digest };

    public static MoveRecord Refused(int generation = 2, string source = A, string target = B, string closed = ClosedMarks.None) =>
        new(RecordKinds.Refused, source, target, "prod", "acme", generation, closed) { Departure = MoveRecord.NoDeparture };

    public static MoveRecord Emergency(int generation = 2, string source = A, string target = B) =>
        Refused(generation, source, target, ClosedMarks.Suspended) with { ShutOut = new ShutOut("Rita", "Omar", "credential of the store revoked, ticket 17") };

    public static IEnumerable<MoveRecord> All() => [Arrival(), Departure(), Taken(), Refused(), Emergency()];
}
