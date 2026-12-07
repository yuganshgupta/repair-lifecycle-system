using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using RepairSystem.Web.Services.Authentication;

namespace RepairSystem.Web.Services.ServiceManagement;

public sealed class ServiceManagementClient(IHttpClientFactory factory,
    AuthenticationStateProvider auth, IApiTokenSessionStore store)
{
    public async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
        where T : class
    {
        var state = await auth.GetAuthenticationStateAsync();
        var id = state.User.FindFirst(WebAuthenticationDefaults.SessionIdClaimType)?.Value;
        if (id is null || !store.TryGet(id, out var session) || session is null)
            throw new InvalidOperationException("Session expired. Sign in again.");
        using var client = factory.CreateClient("RepairApi");
        using var request = new HttpRequestMessage(method, "api/service-management/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("Your API session is no longer valid. Sign out and sign in again.");
        if (!response.IsSuccessStatusCode)
        {
            var message = $"Request failed ({(int)response.StatusCode}).";
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("message", out var value) && value.ValueKind == JsonValueKind.String)
                    message = value.GetString() ?? message;
            }
            catch (JsonException) { }
            throw new InvalidOperationException(message);
        }
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct)
            ?? throw new InvalidOperationException("API returned an empty response.");
    }
}

public sealed record RateView(decimal InspectionFee, decimal? LaborRate, long Revision);
public sealed record DisputeView(int ComplaintId, string Category, string Reason,
    DateTime RaisedAtUtc, string? Resolution, int? ResolvedByUserId, DateTime? ResolvedAtUtc);
