using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using RepairSystem.Web.Services.Authentication;

namespace RepairSystem.Web.Services.Reporting;

public sealed class ReportingClient(IHttpClientFactory factory,
    AuthenticationStateProvider auth, IApiTokenSessionStore store)
{
    public async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class
    {
        var state = await auth.GetAuthenticationStateAsync();
        var sessionId = state.User.FindFirst(WebAuthenticationDefaults.SessionIdClaimType)?.Value;
        if (sessionId is null || !store.TryGet(sessionId, out var session) || session is null ||
            session.AccessTokenExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Your session has expired. Sign in again.");

        using var client = factory.CreateClient("RepairApi");
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/reporting/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Your session has expired. Sign in again.",
                HttpStatusCode.Forbidden => "You do not have access to these records.",
                HttpStatusCode.BadRequest => "Check your search filters and date range.",
                _ => $"Unable to load reporting data ({(int)response.StatusCode})."
            });
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct)
                ?? throw new InvalidOperationException("The API returned no reporting data.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The API returned an invalid reporting response.");
        }
    }
}

public sealed record ComplaintListEntry(int ComplaintId, string TicketNumber,
    string CustomerName, int? TechnicianId, string? TechnicianName, string DeviceType,
    string DeviceBrand, string DeviceModel, string Status, DateTime CreatedAt);
public sealed record ComplaintSearchPage(int Page, int PageSize, int TotalCount,
    IReadOnlyList<ComplaintListEntry> Items, bool HasMore = false);
public sealed record StatusCount(string Status, int Count);
public sealed record TechnicianWorkload(int TechnicianId, string Name, int OpenComplaints);
public sealed record DashboardStatistics(IReadOnlyList<StatusCount> Statuses,
    int Total, int Open, int Completed, int Cancelled, int Unassigned,
    int WarrantyQuotations, int OutOfWarrantyQuotations, int PendingQuotations,
    int OpenDisputes, int ActiveTechnicians, IReadOnlyList<TechnicianWorkload> Workload);
