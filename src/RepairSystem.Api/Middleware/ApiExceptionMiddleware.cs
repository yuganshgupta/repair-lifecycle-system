using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Users;

namespace RepairSystem.Api.Middleware;

// Request logging remains outside this middleware so it observes the final status.
public sealed class ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // A disconnected client is not an internal application failure.
            context.Abort();
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            if (context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
                return;
            }

            var (status, message) = Describe(ex);
            var traceId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
            // Avoid logging exception messages, request bodies, credentials and image bytes.
            if (status >= 500)
                logger.LogError("Unhandled API exception {ExceptionType}, {CorrelationId}", ex.GetType().Name, traceId);
            else
                logger.LogInformation("API rejected operation {ExceptionType}, status {StatusCode}, {CorrelationId}",
                    ex.GetType().Name, status, traceId);

            context.Response.Clear();
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/problem+json";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            var problem = new ProblemDetails
            {
                Status = status,
                Title = status switch
                {
                    400 => "Bad Request",
                    403 => "Forbidden",
                    404 => "Not Found",
                    409 => "Conflict",
                    _ => "Internal Server Error"
                },
                Detail = message
            };
            // Existing Blazor clients consume message; keep that contract.
            problem.Extensions["message"] = message;
            problem.Extensions["traceId"] = traceId;
            await JsonSerializer.SerializeAsync(context.Response.Body, problem, JsonOptions, context.RequestAborted);
        }
    }

    private static (int Status, string Message) Describe(Exception ex) => ex switch
    {
        WorkflowException { Error: WorkflowError.Invalid } invalid => (400, invalid.Message),
        WorkflowException { Error: WorkflowError.Forbidden } forbidden => (403, forbidden.Message),
        WorkflowException { Error: WorkflowError.NotFound } missing => (404, missing.Message),
        WorkflowException { Error: WorkflowError.Conflict } conflict => (409, conflict.Message),
        AccountChangeConflictException account => (409, account.Message),
        DbUpdateConcurrencyException => (409, "The record changed. Refresh and try again."),
        _ when SqlServerErrors.HasNumber(ex, 1205) =>
            (409, "A competing database operation occurred. Refresh and try again."),
        _ => (500, "An unexpected error occurred. Please try again or contact an administrator.")
    };
}
