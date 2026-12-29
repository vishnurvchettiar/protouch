using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using System.Security.Claims;
using ClinicApp.Components;
using ClinicApp.Components.Account;
using ClinicApp.Data;
using ClinicApp.Hosting;

var sqliteMigrationPath = args.Length == 2 && args[0] == "--migrate-sqlite" ? args[1] : null;
var builder = WebApplication.CreateBuilder(sqliteMigrationPath == null ? args : []);

// Required for Render/proxy deployment - forward headers from reverse proxy
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// ── Performance: Brotli + Gzip response compression ──────────────────
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true; // safe: no CRIME attack risk for our static CSS/JS
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
    options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(new[]
    {
        "text/css", "application/javascript", "text/javascript",
        "text/html", "application/json", "image/svg+xml"
    });
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(options =>
    options.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(options =>
    options.Level = System.IO.Compression.CompressionLevel.Fastest);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(options =>
    {
        options.DisconnectedCircuitMaxRetained = 100;
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(3);
    });

builder.Services.AddSignalR(options =>
{
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
    options.HandshakeTimeout = TimeSpan.FromSeconds(15);
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.MaximumReceiveMessageSize = 32 * 1024; // 32KB
    options.StreamBufferCapacity = 10;
});

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthorization();
builder.Services.AddHttpClient("MetaWhatsApp", client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<IdentityUserAccessor>();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();

// Use absolute DB path so the database survives Render restarts/cold starts
var rawConnStr = builder.Configuration.GetConnectionString("DefaultConnection") 
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

// Make the SQLite path absolute, relative to ContentRootPath (not CWD)
var connectionString = rawConnStr;
if (rawConnStr.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
{
    var dbRelative = rawConnStr.Substring("Data Source=".Length);
    if (!System.IO.Path.IsPathRooted(dbRelative))
    {
        var dbAbsolute = System.IO.Path.Combine(
            builder.Environment.ContentRootPath, dbRelative);
        // Ensure the directory exists
        var dbDir = System.IO.Path.GetDirectoryName(dbAbsolute)!;
        System.IO.Directory.CreateDirectory(dbDir);
        connectionString = $"Data Source={dbAbsolute}";
    }
}

// Prefer Atlas when configured; keep PostgreSQL support for services that still use it.
var mongoConnection = builder.Configuration["ConnectionStrings:MongoDb"]
    ?? Environment.GetEnvironmentVariable("MONGODB_URI");
var mongoDatabaseName = builder.Configuration["MongoDb:DatabaseName"] ?? "protouch";
var useMongo = !string.IsNullOrWhiteSpace(mongoConnection);

var postgresConnection = ClinicApp.Services.DatabaseConnection.PostgresFromEnvironment(
    Environment.GetEnvironmentVariable("DATABASE_URL"),
    builder.Configuration.GetConnectionString("Postgres"));
var usePostgres = postgresConnection != null;

if (useMongo)
{
    mongoConnection = ClinicApp.Services.MongoConnectionString.Normalize(mongoConnection!);
    var mongoClient = new MongoClient(mongoConnection);
    var mongoDatabase = mongoClient.GetDatabase(mongoDatabaseName);
    builder.Services.AddSingleton<IMongoClient>(mongoClient);
    builder.Services.AddSingleton(mongoDatabase);
    builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseMongoDB(mongoClient, mongoDatabaseName));
}
else if (usePostgres)
{
    // Keep DateTime behaving as it always has here (stored exactly as given, no time zone conversion).
    AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    AppContext.SetSwitch("Npgsql.DisableDateTimeInfinityConversions", true);
    builder.Services.AddDbContext<ApplicationDbContext, PgApplicationDbContext>(options =>
        options.UseNpgsql(postgresConnection!, npgsql =>
        {
            npgsql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorCodesToAdd: null);
            npgsql.CommandTimeout(60);
        }));
}
else
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("Production requires MONGODB_URI or DATABASE_URL. Configure MONGODB_URI in Render to use MongoDB Atlas.");
    builder.Services.AddDbContext<ApplicationDbContext>(options =>
        options.UseSqlite(connectionString));
}

// Files that may still exist from before photos and documents moved into the database.
// They are read once at startup and copied into the database; nothing new is written there.
var legacyRoot = ClinicApp.Services.AppStorage.FolderFromConnectionString(connectionString, builder.Environment.ContentRootPath)
    ?? System.IO.Path.Combine(builder.Environment.ContentRootPath, "Data");
var appStorage = new ClinicApp.Services.AppStorage(legacyRoot);
builder.Services.AddSingleton(appStorage);

// Sign-in keys live in the database, so a deploy or restart never logs people out.
builder.Services.AddDataProtection()
    .SetApplicationName("ProTouch")
    .PersistKeysToDbContext<ApplicationDbContext>();
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddScoped<ClinicApp.Services.ClinicService>();
builder.Services.AddScoped<ClinicApp.Services.FileUploadService>();
builder.Services.AddScoped<ClinicApp.Services.DietPlanDocumentService>();
builder.Services.AddSingleton<ClinicApp.Services.AdminNotificationService>();
builder.Services.AddHostedService<ClinicApp.Services.AppointmentReminderService>();

// The public forms submit over the Blazor connection, which request rate limiting cannot see, so they count uses here.
builder.Services.AddSingleton<ClinicApp.Services.PublicFormLimiter>();
builder.Services.AddSingleton<ClinicApp.Services.BookingChanges>();

builder.Services.AddIdentityCore<ApplicationUser>(options => 
    {
        // Security focused defaults
        options.SignIn.RequireConfirmedAccount = false; // Clinic invitations confirm email ownership before activation
        options.Password.RequireDigit = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;

        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.AllowedForNewUsers = true;

        options.User.RequireUniqueEmail = true;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager<ClinicSignInManager>()
    .AddDefaultTokenProviders();

// A changed password or a deactivated client ends that account's other sessions within 5 minutes (default: 30).
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
    options.ValidationInterval = TimeSpan.FromMinutes(5));

builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
    options.TokenLifespan = TimeSpan.FromHours(1));

if (useMongo)
    builder.Services.AddScoped<IUserStore<ApplicationUser>, MongoCompatibleUserStore>();

// Email sender selection
if (!string.IsNullOrEmpty(builder.Configuration["Smtp:Host"]))
{
    builder.Services.AddSingleton<SmtpEmailSender>();
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>>(services => services.GetRequiredService<SmtpEmailSender>());
    builder.Services.AddSingleton<IClientInvitationEmailSender>(services => services.GetRequiredService<SmtpEmailSender>());
}
else
{
    builder.Services.AddSingleton<IdentityNoOpEmailSender>();
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>>(services => services.GetRequiredService<IdentityNoOpEmailSender>());
    builder.Services.AddSingleton<IClientInvitationEmailSender>(services => services.GetRequiredService<IdentityNoOpEmailSender>());
}

builder.AddProductionHardening();

var app = builder.Build();

if (sqliteMigrationPath != null)
{
    await ClinicApp.Data.MongoDataMigrator.MigrateAsync(app.Services, sqliteMigrationPath, app.Environment.ContentRootPath);
    return;
}

app.UseForwardedHeaders();

// ── Security Headers ─────────────────────────────────────────────────
app.Use(async (context, next) =>
{
    var resp = context.Response.Headers;
    // Prevent clickjacking
    resp["X-Frame-Options"] = "DENY";
    // Prevent MIME type sniffing
    resp["X-Content-Type-Options"] = "nosniff";
    // Legacy XSS protection for older browsers
    resp["X-XSS-Protection"] = "1; mode=block";
    // Control referrer info
    resp["Referrer-Policy"] = "strict-origin-when-cross-origin";
    // Remove server fingerprint
    resp["X-Powered-By"] = "";
    // Only this site and Google Fonts may supply content. Inline scripts stay allowed because App.razor uses them.
    if (!app.Environment.IsDevelopment())
        resp["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; "
            + "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' https://fonts.gstatic.com; "
            + "img-src 'self' data: blob:; connect-src 'self' wss:; object-src 'none'; base-uri 'self'; "
            + "form-action 'self'; frame-ancestors 'none'";
    resp.Remove("Server");
    await next();
});

app.UseRateLimiter();

app.UseResponseCompression(); // must be placed after security headers

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

app.Logger.LogInformation("Database: {Provider}. Clinic records, uploads, and sign-in keys are stored durably.", useMongo ? $"MongoDB Atlas ({mongoDatabaseName})" : usePostgres ? "PostgreSQL" : "SQLite (local development)");

// Seed database
await ClinicApp.Data.DbInitializer.SeedDataAsync(app.Services);

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
    // Suppress Blazor SignalR "unload" Permissions-Policy warning in Chrome 115+
    app.Use(async (context, next) =>
    {
        context.Response.Headers["Permissions-Policy"] = "unload=()";
        await next();
    });
}

app.UseHttpsRedirection();


app.UseAntiforgery();

// Task 8.4: Cache-Control for static images (max-age 1 year, immutable)
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        if (ctx.Context.Request.Path.StartsWithSegments("/images"))
        {
            ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
        }
    }
});

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

// Diet plan documents are stored outside wwwroot and only served to the assigned client or an admin.
app.MapGet("/diet-plan-documents/{id:guid}/download", async (
    Guid id,
    ClaimsPrincipal user,
    ApplicationDbContext db,
    ClinicApp.Services.DietPlanDocumentService documents) =>
{
    var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
    if (string.IsNullOrWhiteSpace(userId) || !(user.IsInRole("Admin") || user.IsInRole("Client")))
        return Results.Forbid();

    var document = await db.DietPlanDocuments.AsNoTracking()
        .FirstOrDefaultAsync(item => item.Id == id);
    if (document == null || (!user.IsInRole("Admin") && document.ClientUserId != userId))
        return Results.NotFound();

    var content = await documents.ReadContentAsync(document);
    if (content == null)
        return Results.NotFound();

    return Results.File(content, "application/octet-stream", document.OriginalFileName);
})
    .RequireAuthorization();

// PDF diet plans can also be opened in the browser instead of downloaded.
app.MapGet("/diet-plan-documents/{id:guid}/view", async (
    Guid id,
    ClaimsPrincipal user,
    ApplicationDbContext db,
    ClinicApp.Services.DietPlanDocumentService documents) =>
{
    var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
    if (string.IsNullOrWhiteSpace(userId) || !(user.IsInRole("Admin") || user.IsInRole("Client")))
        return Results.Forbid();

    var document = await db.DietPlanDocuments.AsNoTracking()
        .FirstOrDefaultAsync(item => item.Id == id);
    if (document == null || (!user.IsInRole("Admin") && document.ClientUserId != userId))
        return Results.NotFound();

    // Only PDFs can be shown in the browser. Word files are downloaded.
    if (!document.OriginalFileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        return Results.Redirect($"/diet-plan-documents/{id}/download");

    var content = await documents.ReadContentAsync(document);
    if (content == null)
        return Results.NotFound();

    return Results.File(content, "application/pdf", enableRangeProcessing: true);
})
    .RequireAuthorization();

// Uploaded photos (meals, profiles) are stored durably and served from here.
app.MapGet("/uploads/{folder}/{name}", async (string folder, string name, ClaimsPrincipal user, ApplicationDbContext db, HttpContext http) =>
{
    var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
    if (string.IsNullOrWhiteSpace(userId) || (!user.IsInRole("Admin") &&
        !string.Equals(userId, folder, StringComparison.Ordinal) && !name.StartsWith(userId + "_", StringComparison.Ordinal)))
        return Results.Forbid();

    var path = $"uploads/{folder}/{name}";
    var file = await db.StoredFiles.AsNoTracking()
        .Where(f => f.Path == path)
        .Select(f => new { f.ContentType, f.Data })
        .FirstOrDefaultAsync();
    if (file == null)
        return Results.NotFound();
    http.Response.Headers["Cache-Control"] = "private, max-age=300";
    return Results.File(file.Data, file.ContentType);
}).RequireAuthorization();

// Admins receive new booking requests without reloading the dashboard.
app.MapGet("/admin-notifications", async (HttpContext context, ClinicApp.Services.AdminNotificationService notifications) =>
{
    context.Response.ContentType = "text/event-stream";
    context.Response.Headers["Cache-Control"] = "no-cache, no-transform";
    context.Response.Headers["X-Accel-Buffering"] = "no";
    await context.Response.WriteAsync(": connected\n\n", context.RequestAborted);
    await context.Response.Body.FlushAsync(context.RequestAborted);
    var stream = notifications.Subscribe(context.RequestAborted).GetAsyncEnumerator(context.RequestAborted);
    Task<bool>? next = null;
    try
    {
        next = stream.MoveNextAsync().AsTask();
        while (!context.RequestAborted.IsCancellationRequested)
        {
            var heartbeat = Task.Delay(TimeSpan.FromSeconds(20), context.RequestAborted);
            if (await Task.WhenAny(next, heartbeat) == heartbeat)
            {
                if (context.RequestAborted.IsCancellationRequested) break;
                await context.Response.WriteAsync(": keep-alive\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                continue;
            }
            if (!await next) break;
            var notification = stream.Current;
            var json = System.Text.Json.JsonSerializer.Serialize(notification, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            await context.Response.WriteAsync($"data: {json}\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            next = stream.MoveNextAsync().AsTask();
        }
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // A browser closing its EventSource cancels this request normally.
    }
    finally
    {
        // Finish a pending read before disposing its async iterator.
        if (next is { IsCompleted: false })
        {
            try { await next; }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        }
        await stream.DisposeAsync();
    }
}).RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute { Roles = "Admin" });

// MSG91 posts WhatsApp delivery reports here. MSG91 pauses the webhook for good after a 4xx answer, so with the
// right secret every body gets a 200, even one we do not use. Errors on our side become 5xx, which MSG91 retries.
app.MapPost("/webhooks/msg91/{secret}", async (string secret, HttpContext http, ClinicApp.Services.ClinicService clinic) =>
{
    if (!await clinic.IsWebhookSecretAsync(secret)) return Results.NotFound();
    const int maxChars = 256 * 1024;
    using var reader = new StreamReader(http.Request.Body);
    var buffer = new char[maxChars];
    var length = await reader.ReadBlockAsync(buffer, http.RequestAborted);
    var reports = ClinicApp.Services.WhatsAppDeliveryReports.Parse(new string(buffer, 0, length));
    if (reports.Count > 0) await clinic.SaveDeliveryReportsAsync(reports);
    return Results.Ok();
}).DisableAntiforgery();

app.MapHealthEndpoints();

app.Run();
