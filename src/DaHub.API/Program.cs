using DaHub.API;
using DaHub.API.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using DaHub.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using DaHub.Infrastructure.Notifications;
using DaHub.API.OrganizationSeeds;
using DaHub.API.Lookups;
using DaHub.API.AccessTemplates;
using DaHub.API.Employees;
using DaHub.API.Workers;
using DaHub.Core.Directory;
using DaHub.Infrastructure.Directory;
using DaHub.API.Approvals;
using DaHub.API.Onboarding;
using DaHub.Infrastructure.Approvals;

if (args.Contains("--worker", StringComparer.Ordinal))
{
    try
    {
        using var worker = WorkerHost.Build(args.Where(arg => arg != "--worker").ToArray());
        await worker.RunAsync();
    }
    catch (Exception)
    {
        // Configuration and hosting exceptions can contain secret source paths or SQL data.
        Console.Error.WriteLine("Worker startup or shutdown failed; inspect protected configuration.");
        Environment.ExitCode = 1;
    }
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.AddApiFoundation();
builder.Services.AddOpenApi();
builder.Services.AddNotificationQueue();
builder.Services.AddScoped<SeedImporter>();
builder.Services.AddScoped<EnrollmentService>();
builder.Services.AddScoped<DelegationResolver>();
builder.Services.AddApprovalRouting(builder.Configuration);
builder.Services.AddDaHubAuthentication(builder.Configuration);
builder.Services.AddDbContext<DaHubDbContext>(options =>
{
    var path = builder.Configuration["Database:ConnectionStringFile"];
    var connection = string.IsNullOrWhiteSpace(path)
        ? builder.Configuration.GetConnectionString("DaHub")
        : File.ReadAllText(path).Trim();
    options.UseSqlServer(DatabaseConnection.Validate(connection, builder.Environment.IsDevelopment()),
        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", DaHubDbContext.Schema));
});
builder.AddDependencyHealth();
// WRK-02 directory reads for existing-worker import. Only the Development mock exists until live AD read is accepted.
var directoryImport = builder.Configuration.GetSection("DirectoryImport").Get<DirectoryImportSettings>() ?? new();
directoryImport.Validate(builder.Environment.IsDevelopment());
if (directoryImport.Mode == "Mock")
    builder.Services.AddSingleton<IDirectoryReader>(new MockDirectoryReader(directoryImport.MockSeed));
var onboarding = builder.Configuration.GetSection("Onboarding").Get<OnboardingSettings>() ?? new();
onboarding.Validate();
builder.Services.AddSingleton(onboarding);

var app = builder.Build();

app.UseApiFoundation();
if (app.Services.GetRequiredService<ApprovalFallback>().Destinations.Count == 0)
    app.Logger.LogWarning("Notifications:ApprovalFallback has no HR or IT destinations; unroutable approvals are audited only");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "DaHub API v1"));
}

app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api")
        && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
        && !HttpMethods.IsOptions(context.Request.Method))
    {
        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
    }
    await next(context);
});
app.MapDaHubAuthentication();
app.MapEnrollment();
app.MapOrganizationSeeds();
app.MapLookups();
app.MapAccessTemplates();
app.MapEmployees();
app.MapWorkers();
app.MapDelegations();
app.MapOnboarding();
app.MapApprovals();
app.MapFallback("{**path}", () => Results.NotFound()).AllowAnonymous();

app.MapGet("/api/health/live", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store, no-cache";
    return Results.Text("Healthy");
})
    .AllowAnonymous()
    .WithName("Liveness")
    .WithSummary("Checks that the API process is running; does not check dependencies.")
    .Produces<string>(StatusCodes.Status200OK, "text/plain");
app.MapGet("/health", DependencyHealth.AggregateAsync).AllowAnonymous();
app.MapGet("/api/health", DependencyHealth.AggregateAsync).AllowAnonymous();
app.MapGet("/api/health/ready", async (HttpContext context, HealthCheckService checks, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store, no-cache";
    var report = await checks.CheckHealthAsync(check => check.Tags.Contains("ready"), cancellationToken);
    return report.Status == HealthStatus.Healthy ? Results.Text(report.Status.ToString())
        : Results.Problem(statusCode: 503, title: "Service Unavailable", detail: "Database is unavailable or migrations are pending.");
})
    .AllowAnonymous()
    .WithName("Readiness")
    .WithSummary("Checks SQL connectivity and pending migrations; does not check directory or identity providers.")
    .Produces<string>(StatusCodes.Status200OK, "text/plain")
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

app.Run();

// Allow the integration test host to start this entry point.
public partial class Program { }
