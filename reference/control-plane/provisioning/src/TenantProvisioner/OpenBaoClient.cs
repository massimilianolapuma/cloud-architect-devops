using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TenantProvisioner;

/// <summary>
/// The few calls of OpenBao's HTTP API the Job needs. The token is kept in memory only and
/// never logged; error messages carry the path and the status, not request bodies.
/// </summary>
public sealed class OpenBaoClient(HttpClient http, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private string? _token;
    private Func<CancellationToken, Task>? _signInAgain;
    private DateTimeOffset _signInAfter;

    public async Task LoginKubernetesAsync(string mount, string role, string jwt, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"v1/auth/{mount}/login", new { role, jwt }, ct);
        await EnsureAsync(response, $"auth/{mount}/login", ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var auth = body.GetProperty("auth");
        _token = auth.GetProperty("client_token").GetString();
        // With a third of the token's life left.
        var seconds = auth.TryGetProperty("lease_duration", out var lease) ? lease.GetInt64() : 0;
        _signInAfter = seconds > 0 ? _time.GetUtcNow() + TimeSpan.FromSeconds(seconds * 2 / 3.0) : DateTimeOffset.MaxValue;
    }

    /// <summary>
    /// Signs in, and again before a later request when the token is about to end. For a Job that can take longer than
    /// its token lives. <paramref name="jwt"/> is asked each time, because Kubernetes replaces the account's token too.
    /// </summary>
    public Task SignInAsync(string mount, string role, Func<string> jwt, CancellationToken ct)
    {
        _signInAgain = again => LoginKubernetesAsync(mount, role, jwt(), again);
        return _signInAgain(ct);
    }

    /// <summary>The response body, or null when the path does not exist.</summary>
    public async Task<JsonElement?> ReadAsync(string path, CancellationToken ct)
    {
        using var request = await RequestAsync(HttpMethod.Get, path, ct);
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
        using var request = await RequestAsync(HttpMethod.Post, path, ct);
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        await EnsureAsync(response, path, ct);
    }

    /// <summary>A request whose answer matters, such as a batch of fields to decrypt.</summary>
    public async Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
    {
        using var request = await RequestAsync(HttpMethod.Post, path, ct);
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        await EnsureAsync(response, path, ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task DeleteAsync(string path, CancellationToken ct)
    {
        using var request = await RequestAsync(HttpMethod.Delete, path, ct);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        await EnsureAsync(response, path, ct);
    }

    private async Task<HttpRequestMessage> RequestAsync(HttpMethod method, string path, CancellationToken ct)
    {
        if (_signInAgain is { } again && _time.GetUtcNow() >= _signInAfter)
        {
            await again(ct);
        }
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
