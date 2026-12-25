using System.Text.Json;

namespace TenantProvisioner.Moves;

/// <summary>The Pods of one tenant's namespace, which the chart lets the Job of a move list.</summary>
public sealed class KubernetesPods : ITenantPods
{
    public async Task<int> LivingAsync(string ns, CancellationToken ct)
    {
        using var list = await KubernetesSecrets.GetAsync($"api/v1/namespaces/{ns}/pods", $"the Pods of {ns}", ct);
        return Living(list.RootElement);
    }

    /// <summary>A Pod whose phase is not known counts: only one that has ended for sure cannot write.</summary>
    internal static int Living(JsonElement list) => list.GetProperty("items").EnumerateArray().Count(pod =>
        !(pod.GetProperty("status").TryGetProperty("phase", out var phase) && phase.GetString() is "Succeeded" or "Failed"));
}
