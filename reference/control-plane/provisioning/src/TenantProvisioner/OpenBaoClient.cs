using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TenantProvisioner;

/// <summary>
/// The few calls of OpenBao's HTTP API the Job needs. The token is kept in memory only and
/// never logged; error messages carry the path and the status, not request bodies.
/// </summary>
public sealed class OpenBaoClient(HttpClient http)
{
    private string? _token;

    public async Task LoginKubernetesAsync(string mount, string role, string jwt, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"v1/auth/{mount}/login", new { role, jwt }, ct);
        await EnsureAsync(response, $"auth/{mount}/login", ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        _token = body.GetProperty("auth").GetProperty("client_token").GetString();
    }

    /// <summary>The response body, or null when the path does not exist.</summary>
    public async Task<JsonElement?> ReadAsync(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, path);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureAsync(response, path, ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task WriteAsync(string path, object body, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        await EnsureAsync(response, path, ct);
    }

    /// <summary>A request whose answer matters, such as a batch of fields to decrypt.</summary>
    public async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        await EnsureAsync(response, path, ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task DeleteAsync(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Delete, path);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        await EnsureAsync(response, path, ct);
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, "v1/" + path);
        if (_token is not null)
        {
            request.Headers.Add("X-Vault-Token", _token);
        }
        return request;
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        var detail = "";
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (body.TryGetProperty("errors", out var errors))
            {
                detail = ": " + string.Join("; ", errors.EnumerateArray().Select(e => e.GetString()));
            }
        }
        catch (JsonException)
        {
            // no JSON body
        }
        throw new HttpRequestException($"OpenBao {path}: {(int)response.StatusCode}{detail}", null, response.StatusCode);
    }
}
