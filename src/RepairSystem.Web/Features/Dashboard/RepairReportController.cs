using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Web.Services.Authentication;

namespace RepairSystem.Web.Features.Dashboard;

[Authorize(Roles = "Admin,Customer,Technician")]
[Route("repair-report")]
public sealed class RepairReportController(IHttpClientFactory factory, IApiTokenSessionStore store) : Controller
{
    private const int MaxPdfBytes = 20 * 1024 * 1024;

    [HttpGet("{complaintId:int:min(1)}")]
    public async Task<IActionResult> Download(int complaintId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        var sessionId = User.FindFirst(WebAuthenticationDefaults.SessionIdClaimType)?.Value;
        if (sessionId is null || !store.TryGet(sessionId, out var session) || session is null ||
            session.AccessTokenExpiresAtUtc <= DateTimeOffset.UtcNow)
            return Unauthorized();

        using var client = factory.CreateClient("RepairApi");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/reporting/complaints/{complaintId}/pdf");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var downloadToken = timeout.Token;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, downloadToken);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode == 429)
                    return new ContentResult { StatusCode = 429, Content = "A report is being generated. Return to the repair page and try again.", ContentType = "text/plain" };
                return StatusCode((int)response.StatusCode);
            }
            if (response.Content.Headers.ContentType?.MediaType != "application/pdf" ||
                response.Content.Headers.ContentLength > MaxPdfBytes)
                return StatusCode(502);

            await using var input = await response.Content.ReadAsStreamAsync(downloadToken);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            // A Content-Length header is optional and cannot substitute for a running bound.
            int count;
            while ((count = await input.ReadAsync(buffer, downloadToken)) > 0)
            {
                if (output.Length + count > MaxPdfBytes) return StatusCode(502);
                await output.WriteAsync(buffer.AsMemory(0, count), downloadToken);
            }
            var bytes = output.ToArray();
            if (!bytes.AsSpan().StartsWith("%PDF-"u8)) return StatusCode(502);
            return File(bytes, "application/pdf", $"repair-report-{complaintId}.pdf");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return StatusCode(503);
        }
    }
}
