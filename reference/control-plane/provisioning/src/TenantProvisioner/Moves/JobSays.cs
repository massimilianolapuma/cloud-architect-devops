using System.Text.Json;
using System.Text.Json.Serialization;

namespace TenantProvisioner.Moves;

/// <summary>
/// What a Job of a move says to the service, in the termination message of its Pod: one line of JSON with the names of
/// the service's <c>MoveJobResult</c>. Only what the Job itself saw; what does not belong to its mode is left out. It
/// holds no data of a tenant. A run that failed says only why (<paramref name="Refused"/>).
/// </summary>
/// <param name="Line">Out and rehearsal: the result line, as it is.</param>
/// <param name="Source">In and erasures: the hash of the source's result line whose files it is about.</param>
/// <param name="Lists">In: the hash of the lists that it made of the loaded data, equal to the source's.</param>
/// <param name="FieldsOpen">In: every encrypted field was read back and opened with this hub's key.</param>
/// <param name="Erasures">In and erasures: the hash of the file with the source's erasures, which the one wrote and the other compared. They have to be equal.</param>
/// <param name="ErasuresAdded">Erasures: this hub's list, as it was handed to the Job, has every line of the source's.</param>
/// <param name="PublicKey">Pair: the public half, base64 of its SubjectPublicKeyInfo.</param>
/// <param name="Refused">Of a run that failed: the reason, as <see cref="Failures"/> tells it. No result stands beside it.</param>
public sealed record JobSays(string? Line = null, string? Source = null, string? Lists = null, bool? FieldsOpen = null, string? Erasures = null, bool? ErasuresAdded = null, string? PublicKey = null, string? Refused = null)
{
    /// <summary>Where Kubernetes looks when the container has ended. Its limit is 4096 bytes.</summary>
    public const string TerminationLog = "/dev/termination-log";

    private static readonly JsonSerializerOptions Form = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ToText() => JsonSerializer.Serialize(this, Form);

    public static JobSays Refusing(Exception e) => new(Refused: Failures.Describe(e));

    public void Write()
    {
        if (File.Exists(TerminationLog))
        {
            File.WriteAllText(TerminationLog, ToText());
        }
    }

    public static JobSays Of(SourceResult result) => new(Line: result.ToString());

    /// <summary>Of a load whose lists are equal. One of a rehearsal does not say anything of erasures: nothing stays of it.</summary>
    public static JobSays Of(string signedHash, Arrival arrival) => arrival.Comparison.Equal
        ? new(Source: "sha256:" + signedHash, Lists: "sha256:" + arrival.Lists.Hash, FieldsOpen: true, Erasures: arrival.Erasures is { } hash ? "sha256:" + hash : null)
        : throw new PostconditionException("the lists are not equal: " + string.Join("; ", arrival.Comparison.Differences));

    /// <summary>Of the run <c>erasures</c>.</summary>
    public static JobSays Of(string signedHash, string erasuresSha256) => new(Source: "sha256:" + signedHash, Erasures: "sha256:" + erasuresSha256, ErasuresAdded: true);
}
