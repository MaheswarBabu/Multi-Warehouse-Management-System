using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Warehouse.Web.Data;
using Warehouse.Web.Endpoints;
using Warehouse.Web.Security;
using Warehouse.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddUserSecrets<Program>(optional: true);

builder.Services.AddHttpContextAccessor();
builder.Services.AddHealthChecks();

var connectionString = builder.Configuration
    .GetConnectionString("WarehouseDb")
    ?? throw new InvalidOperationException(
        "WarehouseDb connection string is not configured.");

builder.Services.AddDbContext<WarehouseDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddHealthChecks()
    .AddDbContextCheck<WarehouseDbContext>(
        "postgresql",
        tags: new[] { "ready" });

// -----------------------------------------------------------------------
// Authentication & Authorization
// -----------------------------------------------------------------------
// Development environment only: register the server-configured identity
// handler. This scheme is explicitly NOT registered in Production, so the
// only possible outcome for protected endpoints without a future trusted
// scheme is a 401 (fail-closed).
if (builder.Environment.IsDevelopment())
{
    builder.Services
        .AddAuthentication(DevIdentityAuthHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DevIdentityAuthHandler>(
            DevIdentityAuthHandler.SchemeName, _ => { });
}
else
{
    // Production: Fail closed when no trusted external authentication scheme
    // (JWT, OIDC) is configured. Protected endpoints reject unauthenticated
    // requests with 401 without activating any Development handlers.
    builder.Services
        .AddAuthentication(FailClosedAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, FailClosedAuthenticationHandler>(
            FailClosedAuthenticationHandler.SchemeName, _ => { });
}

builder.Services.AddAuthorization();

// Security and Master Data Services
builder.Services.AddScoped<IUserContext, UserContext>();
builder.Services.AddScoped<IScopeAuthorizationService, ScopeAuthorizationService>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddScoped<IMasterDataVersionService, MasterDataVersionService>();
builder.Services.AddScoped<IPlatformIdentityAuditService, PlatformIdentityAuditService>();
builder.Services.AddSingleton<IUomConversionService, UomConversionService>();

var app = builder.Build();

// -----------------------------------------------------------------------
// ScopeSecurityException middleware — must run before auth middleware so
// that 401/403 from business-layer authorization are translated correctly.
// -----------------------------------------------------------------------
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (ScopeSecurityException ex)
    {
        context.Response.StatusCode = ex.StatusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error = ex.Message,
            code = ex.ErrorCode
        });
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();

// ASP.NET Core authentication & authorization middleware (must follow
// routing and precede endpoint execution).
app.UseAuthentication();
app.UseAuthorization();

// -----------------------------------------------------------------------
// P00 Preservation — public, unauthenticated routes
// -----------------------------------------------------------------------
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false
}).AllowAnonymous();

app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
}).AllowAnonymous();

app.MapGet("/api/v1/platform", () => TypedResults.Ok(new
{
    product = "Multi-Warehouse Management & Distribution Execution",
    phase = "P01",
    profile = "facility-stock-identity",
    version = typeof(Program).Assembly.GetName().Version?.ToString(3)
})).AllowAnonymous();

// -----------------------------------------------------------------------
// P01 Master Data Routes — all require authentication
// -----------------------------------------------------------------------
app.MapMasterDataEndpoints();

app.Run();

public partial class Program { }
