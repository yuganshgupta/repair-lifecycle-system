using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using RepairSystem.Api.OpenApi;
using RepairSystem.Api.Security;
using RepairSystem.Application.Interfaces.Auth;
using RepairSystem.Application.Interfaces.BusinessActivity;
using RepairSystem.Application.Interfaces.Complaints;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Interfaces.SystemLogs;
using RepairSystem.Application.Interfaces.Users;
using RepairSystem.Application.Services.Auth;
using RepairSystem.Application.Services.BusinessActivity;
using RepairSystem.Application.Services.Complaints;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Application.Services.SystemLogs;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;
using RepairSystem.Infrastructure.Repositories.BusinessActivity;
using RepairSystem.Infrastructure.Repositories.Complaints;
using RepairSystem.Infrastructure.Repositories.RepairWorkflow;
using RepairSystem.Infrastructure.Repositories.SystemLogs;
using RepairSystem.Infrastructure.Repositories.Users;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.MSSqlServer;
using System.Collections.ObjectModel;
using System.Data;
using System.Diagnostics;
using System.Security.Claims;


// start the API and load its configuration
var importLegacyPhotos = args.Contains("--import-legacy-photos", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--import-legacy-photos").ToArray());

// Configure Serilog for API diagnostic logging.
var logDirectory = Path.Combine(
    builder.Environment.ContentRootPath,
    "logs");

Directory.CreateDirectory(logDirectory);

builder.Services.AddSerilog((services, loggerConfiguration) =>
{
    loggerConfiguration
        .MinimumLevel.Information()
            .MinimumLevel.Override(
                "Microsoft.AspNetCore",
                LogEventLevel.Warning)
           .MinimumLevel.Override(
                "Microsoft.EntityFrameworkCore",
                 LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.WithProperty(
            "Application",
            "RepairSystem.Api")
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(logDirectory, "repair-api-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 7);

    // SQL logging is explicitly controlled by configuration.
    var sqlLoggingEnabled = builder.Configuration.GetValue<bool>(
        "Serilog:SqlServer:Enabled");

    // Integration tests set this to false.
    if (!sqlLoggingEnabled)
    {
        return;
    }

    var sqlConnectionString = builder.Configuration
        .GetConnectionString("RepairDatabase");

    if (string.IsNullOrWhiteSpace(sqlConnectionString))
    {
        throw new InvalidOperationException(
            "SQL logging is enabled, but the RepairDatabase connection string is missing.");
    }

    var columnOptions = new ColumnOptions
    {
        AdditionalColumns = new Collection<SqlColumn>
        {
            new()
            {
                ColumnName = "ActorUserId",
                DataType = SqlDbType.Int,
                AllowNull = true,
                NonClusteredIndex = true
            },
            new()
            {
                ColumnName = "ActorRole",
                DataType = SqlDbType.NVarChar,
                DataLength = 32,
                AllowNull = true
            },
            new()
            {
                ColumnName = "RequestMethod",
                DataType = SqlDbType.NVarChar,
                DataLength = 16,
                AllowNull = true
            },
            new()
            {
                ColumnName = "RequestPath",
                DataType = SqlDbType.NVarChar,
                DataLength = 512,
                AllowNull = true
            },
            new()
            {
                ColumnName = "StatusCode",
                DataType = SqlDbType.Int,
                AllowNull = true
            },
            new()
            {
                ColumnName = "Elapsed",
                DataType = SqlDbType.Float,
                AllowNull = true
            },
            new()
            {
                ColumnName = "CorrelationId",
                DataType = SqlDbType.NVarChar,
                DataLength = 64,
                AllowNull = true
            },
            new()
            {
                ColumnName = "Action",
                DataType = SqlDbType.NVarChar,
                DataLength = 64,
                AllowNull = true
            },
            new()
            {
                ColumnName = "ResourceType",
                DataType = SqlDbType.NVarChar,
                DataLength = 64,
                AllowNull = true
            },
            new()
            {
                ColumnName = "ResourceId",
                DataType = SqlDbType.Int,
                AllowNull = true
            },
            new()
            {
                ColumnName = "Outcome",
                DataType = SqlDbType.NVarChar,
                DataLength = 32,
                AllowNull = true
            },
            new()
            {
                ColumnName = "Application",
                DataType = SqlDbType.NVarChar,
                DataLength = 64,
                AllowNull = true
            }
        }
    };

    // Store timestamps in UTC and optimize recent-log queries.
    columnOptions.TimeStamp.ConvertToUtc = true;
    columnOptions.TimeStamp.NonClusteredIndex = true;
    columnOptions.TimeStamp.NonClusteredIndexDirection =
        SqlIndexDirection.Desc;

    var sinkOptions = new MSSqlServerSinkOptions
    {
        TableName = "SystemLogs",
        SchemaName = "dbo",
        AutoCreateSqlTable = false,
        BatchPostingLimit = 50,
        BatchPeriod = TimeSpan.FromSeconds(5)
    };

    loggerConfiguration.WriteTo.MSSqlServer(
        connectionString: sqlConnectionString,
        sinkOptions: sinkOptions,
        columnOptions: columnOptions,
        restrictedToMinimumLevel: LogEventLevel.Information);
});


// get the JWT key from User Secrets
// we don't want to store the actual key in appsettings.json
var jwtKeyBase64 = builder.Configuration["Jwt:SigningKey"]
    ?? throw new InvalidOperationException(
        "JWT signing key was not found.");

// convert the key from a Base64 string back into its original bytes
var signingKeyBytes = Convert.FromBase64String(jwtKeyBase64);

// wrap the bytes in the security key object that the JWT library expects
var signingKey = new SymmetricSecurityKey(signingKeyBytes);

// get the issuer value that our tokens should contain
var jwtIssuer = builder.Configuration["Jwt:Issuer"]
    ?? throw new InvalidOperationException(
        "JWT issuer was not found.");

// get the audience value so we can check that tokens are meant for our API
var jwtAudience = builder.Configuration["Jwt:Audience"]
    ?? throw new InvalidOperationException(
        "JWT audience was not found.");

// get the token lifetime from appsettings.json
var accessTokenMinutesText = builder.Configuration["Jwt:AccessTokenMinutes"]
    ?? throw new InvalidOperationException(
        "JWT access token lifetime was not found.");

// make sure the lifetime is a valid positive number
if (!int.TryParse(accessTokenMinutesText, out var accessTokenMinutes) ||
    accessTokenMinutes <= 0)
{
    throw new InvalidOperationException(
        "JWT access token lifetime must be a positive integer.");
}

// get the connection string for our LocalDB database
var connectionString = builder.Configuration
    .GetConnectionString("RepairDatabase")
    ?? throw new InvalidOperationException(
        "Connection string 'RepairDatabase' was not found.");

// configure EF Core to use SQL Server and register the context
// so the API can request RepairDbContext through dependency injection
builder.Services.AddDbContext<RepairDbContext>(options =>
    options.UseSqlServer(connectionString));

// Register the services needed for user registration
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();

builder.Services.AddScoped<
    IComplaintRepository,
    ComplaintRepository>();

builder.Services.AddScoped<
    IComplaintService,
    ComplaintService>();

builder.Services.AddScoped<
    ISystemLogRepository,
    SystemLogRepository>();

builder.Services.AddScoped<
    ISystemLogService,
    SystemLogService>();

builder.Services.AddScoped<
    IBusinessActivityRepository,
    BusinessActivityRepository>();

builder.Services.AddScoped<
    IBusinessActivityService,
    BusinessActivityService>();

builder.Services.AddScoped<
    IRepairWorkflowRepository,
    RepairWorkflowRepository>();

builder.Services.AddScoped<RepairWorkflowService>();
builder.Services.AddScoped<RepairSystem.Application.Interfaces.ServiceManagement.IServiceManagementRepository,
    RepairSystem.Infrastructure.Repositories.ServiceManagement.ServiceManagementRepository>();
builder.Services.AddScoped<RepairSystem.Application.Services.ServiceManagement.ServiceManagementService>();
builder.Services.AddScoped<RepairSystem.Application.Interfaces.Reporting.IReportingRepository,
    RepairSystem.Infrastructure.Repositories.Reporting.ReportingRepository>();
builder.Services.AddScoped<RepairSystem.Application.Services.Reporting.ReportingService>();
builder.Services.AddSingleton<RepairSystem.Api.Reporting.RepairReportPdf>();

builder.Services.AddSingleton<
    IAccessTokenGenerator,
    JwtAccessTokenGenerator>();


// These are the checks the API uses before trusting a JWT
builder.Services.AddAuthentication(
    JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateLifetime = true
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var principal = context.Principal;
                var userIdClaim = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var roleClaim = principal?.FindFirst(ClaimTypes.Role)?.Value;

                if (!int.TryParse(userIdClaim, out var userId) || userId <= 0 ||
                    !Enum.TryParse<UserRole>(roleClaim, out var role) ||
                    !Enum.IsDefined(role) || role.ToString() != roleClaim ||
                    principal!.FindAll(ClaimTypes.Role).Count() != 1)
                {
                    context.Fail("Invalid account claims.");
                    return;
                }

                var users = context.HttpContext.RequestServices
                    .GetRequiredService<IUserRepository>();

                if (!await users.IsActiveInRoleAsync(
                    userId, role, context.HttpContext.RequestAborted))
                {
                    context.Fail("Account is inactive, missing or its role has changed.");
                }
            }
        };
    });

builder.Services.AddAuthorization();


// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<JwtBearerOpenApiTransformer>();
    options.AddOperationTransformer<JwtBearerOpenApiTransformer>();
});

builder.Services.AddScoped<
    RepairSystem.Application.Interfaces.Assignments.ITicketAssignmentRepository,
    RepairSystem.Infrastructure.Repositories.Assignments.TicketAssignmentRepository>();
builder.Services.AddScoped<RepairSystem.Application.Services.Assignments.TicketAssignmentService>();

var app = builder.Build();

if (importLegacyPhotos)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<RepairDbContext>();
    var directory = Path.Combine(app.Environment.ContentRootPath, "App_Data", "attachments");
    Environment.ExitCode = await RepairSystem.Api.Evidence.LegacyPhotoImporter.RunAsync(db, directory);
    return;
}

app.UseSerilogRequestLogging(options =>
{
    // Categorise failed requests appropriately.
    options.GetLevel = (httpContext, elapsed, exception) =>
    {
        if (exception is not null ||
            httpContext.Response.StatusCode >= 500)
        {
            return LogEventLevel.Error;
        }

        if (httpContext.Response.StatusCode >= 400)
        {
            return LogEventLevel.Warning;
        }

        return LogEventLevel.Information;
    };

    // Attach authenticated user and request information.
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        var userId = httpContext.User
            .FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (int.TryParse(userId, out var actorUserId))
        {
            diagnosticContext.Set("ActorUserId", actorUserId);
        }

        var role = httpContext.User
            .FindFirst(ClaimTypes.Role)?.Value;

        if (!string.IsNullOrWhiteSpace(role))
        {
            diagnosticContext.Set("ActorRole", role);
        }

        var correlationId =
            Activity.Current?.TraceId.ToString()
            ?? httpContext.TraceIdentifier;

        diagnosticContext.Set("CorrelationId", correlationId);
    };
});

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint(
            "/openapi/v1.json",
            "RepairSystem API v1");
    });
}

app.UseHttpsRedirection();

// Handle optimistic concurrency conflicts in both old and new complaint endpoints.
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { message = "The ticket changed. Refresh and try again." });
    }
    catch (RepairSystem.Application.Contracts.Users.AccountChangeConflictException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { message = ex.Message });
    }
});

app.UseAuthentication();

app.UseAuthorization();

app.MapControllers();

app.Run();

public partial class Program
{
}