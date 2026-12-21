using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using RepairSystem.Web.Features.Dashboard;
using RepairSystem.Web.Services.Authentication;

namespace RepairSystem.Web.Tests;

[TestClass]
public sealed class RepairReportControllerTests
{
    [TestMethod]
    public async Task Download_NoSessionDoesNotContactApi()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var handler = new ResponseHandler();
        var controller = CreateController(cache, handler, authenticated: false);
        var result = await controller.Download(1, default);
        Assert.IsInstanceOfType<UnauthorizedResult>(result);
        Assert.AreEqual(0, handler.Calls);
    }

    [TestMethod]
    public async Task Download_ForwardsBearerAndReturnsPdfAttachment()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var handler = new ResponseHandler();
        var controller = CreateController(cache, handler);
        var result = await controller.Download(23, default);
        Assert.IsInstanceOfType<FileContentResult>(result);
        var file = (FileContentResult)result;
        Assert.AreEqual("repair-report-23.pdf", file.FileDownloadName);
        Assert.AreEqual("application/pdf", file.ContentType);
        Assert.AreEqual("Bearer test-token", handler.Authorization);
        Assert.AreEqual("/api/reporting/complaints/23/pdf", handler.Path);
        Assert.AreEqual("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [TestMethod]
    public async Task Download_RejectsNonPdfOrOversizedUpstreamResponse()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var handler = new ResponseHandler { ContentType = "text/html" };
        var controller = CreateController(cache, handler);
        var result = await controller.Download(1, default);
        Assert.AreEqual(502, ((StatusCodeResult)result).StatusCode);
        handler.ContentType = "application/pdf";
        handler.ContentLength = 21L * 1024 * 1024;
        result = await controller.Download(1, default);
        Assert.AreEqual(502, ((StatusCodeResult)result).StatusCode);
    }

    private static RepairReportController CreateController(IMemoryCache cache, ResponseHandler handler, bool authenticated = true)
    {
        var store = new MemoryApiTokenSessionStore(cache);
        var context = new DefaultHttpContext();
        if (authenticated)
        {
            var now = DateTimeOffset.UtcNow;
            store.Save("session-id", new("test-token", now.AddMinutes(5), now.AddHours(1)));
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(WebAuthenticationDefaults.SessionIdClaimType, "session-id")], "Test"));
        }
        return new RepairReportController(new Factory(handler), store)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private sealed class Factory(ResponseHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
            { BaseAddress = new Uri("https://example.invalid/") };
    }

    private sealed class ResponseHandler : HttpMessageHandler
    {
        public int Calls;
        public string? Authorization, Path;
        public string ContentType = "application/pdf";
        public long? ContentLength;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Authorization = request.Headers.Authorization?.ToString();
            Path = request.RequestUri?.AbsolutePath;
            var content = new ByteArrayContent("%PDF-test"u8.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue(ContentType);
            if (ContentLength.HasValue) content.Headers.ContentLength = ContentLength.Value;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
