using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RepairSystem.Api.Middleware;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Users;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class ApiExceptionMiddlewareTests
{
    [TestMethod]
    [DataRow(WorkflowError.Invalid, 400)]
    [DataRow(WorkflowError.Forbidden, 403)]
    [DataRow(WorkflowError.NotFound, 404)]
    [DataRow(WorkflowError.Conflict, 409)]
    public async Task WorkflowErrors_RetainClientMessage(WorkflowError error, int status)
    {
        await CheckAsync(new WorkflowException(error, "Expected validation message"), status, "Expected validation message");
    }

    [TestMethod]
    public async Task ConcurrencyError_Returns409() =>
        await CheckAsync(new DbUpdateConcurrencyException("Internal details"), 409,
            "The record changed. Refresh and try again.");

    [TestMethod]
    public async Task AccountConflict_Returns409()
    {
        var ex = new AccountChangeConflictException(new Exception("Internal details"));
        await CheckAsync(ex, 409, ex.Message);
    }

    [TestMethod]
    public async Task UnexpectedError_ReturnsSanitized500() =>
        await CheckAsync(new InvalidOperationException("Sensitive internal SQL text"), 500,
            "An unexpected error occurred. Please try again or contact an administrator.");

    [TestMethod]
    public async Task UnknownArgumentError_IsNotMisrepresentedAsClientValidation() =>
        await CheckAsync(new ArgumentException("Private diagnostic value"), 500,
            "An unexpected error occurred. Please try again or contact an administrator.");

    [TestMethod]
    public async Task WrappedNonSqlError_WithDeadlockText_StillReturns500() =>
        await CheckAsync(new InvalidOperationException("Transient failure",
                new DbUpdateException("Database error", new InvalidOperationException("SQL error 1205"))), 500,
            "An unexpected error occurred. Please try again or contact an administrator.");

    [TestMethod]
    public async Task SuccessfulRequest_IsUnchanged()
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        var middleware = new ApiExceptionMiddleware(c => { c.Response.StatusCode = 204; return Task.CompletedTask; },
            NullLogger<ApiExceptionMiddleware>.Instance);
        await middleware.InvokeAsync(context);
        Assert.AreEqual(204, context.Response.StatusCode);
        Assert.AreEqual(0L, body.Length);
    }

    private static async Task CheckAsync(Exception ex, int status, string message)
    {
        var context = new DefaultHttpContext { TraceIdentifier = "batch-g-test" };
        using var body = new MemoryStream();
        context.Response.Body = body;
        var middleware = new ApiExceptionMiddleware(_ => Task.FromException(ex),
            NullLogger<ApiExceptionMiddleware>.Instance);
        await middleware.InvokeAsync(context);

        Assert.AreEqual(status, context.Response.StatusCode);
        Assert.AreEqual("application/problem+json", context.Response.ContentType);
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        body.Position = 0;
        using var json = await JsonDocument.ParseAsync(body);
        Assert.AreEqual(status, json.RootElement.GetProperty("status").GetInt32());
        Assert.AreEqual(message, json.RootElement.GetProperty("message").GetString());
        Assert.AreEqual(message, json.RootElement.GetProperty("detail").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("traceId").GetString()));
    }
}
