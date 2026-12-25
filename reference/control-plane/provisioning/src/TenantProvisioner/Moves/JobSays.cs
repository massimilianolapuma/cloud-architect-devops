using System.Text.Json;
using System.Text.Json.Serialization;

namespace TenantProvisioner.Moves;

/// <summary>
/// What a Job of a move says to the service, in the termination message of its Pod: one line of JSON with the names of
/// the service's <c>MoveJobResult</c>. Only what the Job itself saw; what does not belong to its mode is left out. It
/// is written at the end of a run that succeeded, and holds no data of a tenant.
/// </summary>
/// <param name="Line">Out and rehearsal: the result line, as it is.</param>
/// <param name="Source">In: the hash of the source's result line whose files it opened.</param>
/// <param name="Lists">In: the hash of the lists that it made of the loaded data, equal to the source's.</param>
/// <param name="FieldsOpen">In: every encrypted field was read back and opened with this hub's key.</param>
/// <param name="ErasuresAdded">In: this hub's list of erasures, as it was handed to the Job, has every line of the source's.</param>
/// <param name="PublicKey">Pair: the public half, base64 of its SubjectPublicKeyInfo.</param>
public sealed record JobSays(string? Line = null, string? Source = null, string? Lists = null, bool? FieldsOpen = null, bool? ErasuresAdded = null, string? PublicKey = null)
{
    /// <summary>Where Kubernetes looks when the container has ended. Its limit is 4096 bytes.</summary>
    public const string TerminationLog = "/dev/termination-log";

    private static readonly JsonSerializerOptions Form = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ToText() => JsonSerializer.Serialize(this, Form);

    public static JobSays Of(SourceResult result) => new(Line: result.ToString());

    /// <summary>Of a load whose lists are equal. One of a rehearsal does not say anything of erasures: nothing stays of it.</summary>
    public static JobSays Of(string signedHash, Arrival arrival) => arrival.Comparison.Equal
        ? new(Source: "sha256:" + signedHash, Lists: "sha256:" + arrival.Lists.Hash, FieldsOpen: true, ErasuresAdded: arrival.Lists.Header.IsRehearsal ? null : true)
        : throw new PostconditionException("the lists are not equal: " + string.Join("; ", arrival.Comparison.Differences));
}
