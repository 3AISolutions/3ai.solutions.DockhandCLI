using DockhandCLI.Infrastructure;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.Dockhand;
using DockhandCLI.Mcp.Mcp;
using DockhandCLI.Mcp.OAuth;
using DockhandCLI.Mcp.Options;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile($"appsettings.{Environment.MachineName}.json", optional: true, reloadOnChange: true);

// The Dockhand installation this server acts on.
builder.Services.AddOptions<DockhandSettings>()
    .Bind(builder.Configuration.GetSection(DockhandSettings.SectionName))
    .Validate(settings => settings.HasValidBaseUrl, "Dockhand:BaseUrl must be the Dockhand server's absolute http or https URL.")
    .Validate(settings => settings.TokenLifetimeDays >= 0 && settings.RequestTimeoutSeconds > 0,
        "Dockhand:TokenLifetimeDays must be 0 or more and Dockhand:RequestTimeoutSeconds greater than zero.")
    .ValidateOnStart();
builder.Services.AddOptions<SignInSettings>()
    .Bind(builder.Configuration.GetSection(SignInSettings.SectionName));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMemoryCache();
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "dockhand_mcp_af";
    options.Cookie.Path = "/connect";
});
builder.Services.AddMcpDataProtection(builder.Configuration);

// Request timeouts come from Dockhand:RequestTimeoutSeconds, set on the endpoint (DockhandConnection).
builder.Services.AddDockhandApiClient("DockhandMcp");
builder.Services.AddSingleton<DockhandConnection>();
builder.Services.AddSingleton<DockhandAuthStatus>();
builder.Services.AddSingleton<SignInThrottle>();
builder.Services.AddScoped<DockhandSignIn>();
builder.Services.AddSingleton<ConnectTickets>();

builder.Services.AddDbContext<McpDbContext>(options =>
{
    options.UseSqlite(builder.Configuration.GetConnectionString("Database") ?? "Data Source=dockhand-mcp.db");
    options.UseOpenIddict();
});
builder.Services.AddScoped<CredentialStore>();
builder.Services.AddHostedService<HousekeepingService>();

builder.Services.AddOAuthServer(builder.Configuration, builder.Environment);
builder.Services.AddDockhandMcp(builder.Configuration);
builder.Services.AddAuthorization();

builder.Services.AddHealthChecks()
    .AddCheck<DockhandHealthCheck>("dockhand", tags: ["ready"])
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<McpDbContext>();
    await db.Database.MigrateAsync();
}

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    // Authorization URLs carry OAuth state: never send them on as a referrer.
    headers["Referrer-Policy"] = "no-referrer";
    await next(context);
});

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseMcpRequestGuards();
app.UseAuthentication();
app.UseAuthorization();
app.UseMcpRequestContext();

// Liveness: the process is up. Readiness: Dockhand and the database answer.
app.MapHealthChecks("/alive", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.MapGet("/", (DockhandConnection dockhand, IOptions<AppSettings> appSettings) => Results.Text(
    $"Dockhand MCP server for {dockhand.DisplayName}.\nAdd {OAuthUris.McpResource(appSettings.Value.PublicBaseUrl)} as a custom connector in your AI app; it will ask you to sign in to Dockhand.\n"));

app.MapDockhandMcp();

await app.RunAsync();

/// <summary>Readiness: Dockhand's health endpoint answers.</summary>
internal sealed class DockhandHealthCheck(DockhandConnection dockhand) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var health = await dockhand.Create(null).GetHealthAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy($"Dockhand: {health.Status}");
        }
        catch (DockhandCLI.Core.Models.DockhandException ex)
        {
            return HealthCheckResult.Unhealthy(ex.Message);
        }
    }
}

/// <summary>Readiness: the SQLite database opens.</summary>
internal sealed class DatabaseHealthCheck(IServiceScopeFactory scopeFactory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<McpDbContext>();
        return await db.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("The database can't be opened.");
    }
}

public partial class Program;
