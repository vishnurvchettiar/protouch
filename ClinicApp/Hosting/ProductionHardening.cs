using System.Threading.RateLimiting;
using ClinicApp.Data;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ClinicApp.Hosting;

/// <summary>Cookies, request limits, logs, tracing and health checks.</summary>
public static class ProductionHardening
{
    public static void AddProductionHardening(this WebApplicationBuilder builder)
    {
        var live = !builder.Environment.IsDevelopment();

        if (live)
        {
            // One JSON object per line, so the host's log search can filter by field.
            builder.Logging.ClearProviders();
            builder.Logging.AddJsonConsole(options =>
            {
                options.UseUtcTimestamp = true;
                options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
            });
            builder.Services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(180));
        }

        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = live ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        });
        builder.Services.AddAntiforgery(options => options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
                await context.HttpContext.Response.WriteAsync("Too many requests. Please wait a minute and try again.", token);
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var path = context.Request.Path;
                // Live page connections, health checks and delivery reports arrive in bursts that are normal.
                if (path.StartsWithSegments("/_blazor") || path.StartsWithSegments("/health") || path.StartsWithSegments("/webhooks"))
                    return RateLimitPartition.GetNoLimiter("unlimited");

                // Render sits behind Cloudflare, which sets this header to the visitor's real address.
                var visitor = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault()
                    ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var signIn = HttpMethods.IsPost(context.Request.Method) && path.StartsWithSegments("/Account");
                return RateLimitPartition.GetFixedWindowLimiter((signIn ? "account:" : "all:") + visitor, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = signIn ? 20 : 1000,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
            });
        });

        // Tracing and metrics (including request duration, for p95) are sent only when a collector is configured.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry()
                .ConfigureResource(resource => resource.AddService("protouch"))
                .WithTracing(tracing => tracing
                    // The webhook address contains a secret, so it must never reach a tracing service.
                    .AddAspNetCoreInstrumentation(options => options.Filter = context =>
                        !context.Request.Path.StartsWithSegments("/webhooks") && !context.Request.Path.StartsWithSegments("/health"))
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter())
                .WithMetrics(metrics => metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter());
        }
    }

    /// <summary>
    /// "/health" says the process is running. "/health/ready" also proves the database answers and the Blazor script
    /// was published, so the host can refuse to switch to a build that would not work.
    /// </summary>
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTime.UtcNow }));
        app.MapGet("/health/ready", async (ApplicationDbContext db, IWebHostEnvironment environment, ILoggerFactory loggers, CancellationToken cancelled) =>
        {
            var script = environment.WebRootFileProvider.GetFileInfo("_framework/blazor.web.js").Exists;
            var database = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                await db.Settings.AsNoTracking().Select(setting => setting.Id).FirstOrDefaultAsync(timeout.Token);
                database = true;
            }
            catch (Exception ex) { loggers.CreateLogger("Health").LogError(ex, "The database did not answer the readiness check."); }

            return Results.Json(new { status = script && database ? "ready" : "not ready", database, script },
                statusCode: script && database ? 200 : 503);
        });
    }
}
