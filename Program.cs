using AutoGeniusSync.BackgroundServices;
using AutoGeniusSync.Data;
using AutoGeniusSync.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ─────────────────────────────────────────────────────────────
// PORT — Always use 7005, never fall back to default 5000
// This prevents "port in use" errors with Windows system process
// ─────────────────────────────────────────────────────────────
if (!builder.Environment.IsDevelopment())
{
    builder.Host.UseWindowsService();
    builder.WebHost.UseUrls("http://0.0.0.0:7005");
}
else
{
    builder.WebHost.UseUrls("http://localhost:7005");
}

// ─────────────────────────────────────────────────────────────
// DATABASE
// ─────────────────────────────────────────────────────────────
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        sql =>
        {
            sql.CommandTimeout(300);
            sql.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(15),
                errorNumbersToAdd: null);
        }
    ), ServiceLifetime.Scoped);

// ─────────────────────────────────────────────────────────────
// HTTP CLIENT (DEFAULT API CLIENTS)
// ─────────────────────────────────────────────────────────────
builder.Services.AddHttpClient();

// ─────────────────────────────────────────────────────────────
// ERP API FIX (IMPORTANT - prevents HttpClient disposed issue)
// ─────────────────────────────────────────────────────────────
var erpTimeout = builder.Configuration.GetValue<int>(
    "AutoGeniusERP:HttpTimeoutSeconds",
    120
);

// One shared cookie container for all ERP calls (DJR needs the ASP.NET_SessionId session cookie).
AutoGeniusSync.Services.ErpCookies.Seed(builder.Configuration);
builder.Services.AddHttpClient("ErpApi", client =>
{
    client.Timeout = TimeSpan.FromSeconds(erpTimeout + 10);
})
.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    UseCookies = true,
    CookieContainer = AutoGeniusSync.Services.ErpCookies.Container
});

// ─────────────────────────────────────────────────────────────
// APPLICATION SERVICES
// IMPORTANT: DataSyncService must be Scoped (NOT Singleton)
// because it uses IServiceScopeFactory to create DB contexts.
// Using Singleton caused multiple concurrent scopes hitting the
// DB connection pool simultaneously → connection timeout.
// ─────────────────────────────────────────────────────────────
builder.Services.AddScoped<DataSyncService>();
builder.Services.AddSingleton<ErpApiService>();
builder.Services.AddSingleton<SyncAudit>();   // DMS_SyncAuditLog (never breaks the sync)

// ─────────────────────────────────────────────────────────────
// BACKGROUND SERVICE
// ─────────────────────────────────────────────────────────────
// Single entry point for the nightly full reload (daily timer + manual/Task-Scheduler endpoint share it,
// so two reloads can never run at once). Must be registered BEFORE the hosted service that uses it.
builder.Services.AddSingleton<SyncCoordinator>();   // one ERP sync at a time (process + database lock)
builder.Services.AddSingleton<NightlyReloadRunner>();
builder.Services.AddHostedService<SyncHostedService>();

// ─────────────────────────────────────────────────────────────
// API / SWAGGER
// ─────────────────────────────────────────────────────────────
// ReferenceLoopHandling.Ignore added as a safety net: DmsJobReportComplaint
// was missing [JsonIgnore] on its back-reference to DmsJobReport, which
// caused a "Self referencing loop detected" 500 on GET /api/jobreport (fixed
// separately in DmsJobReportComplaint.cs). This setting means any similar
// missed back-reference elsewhere in the app degrades to "loop member
// omitted" instead of a hard 500 — it does not replace fixing the model,
// just prevents this exact class of bug from taking an endpoint down again.
// IIS in-process: allow large Cogxim / upload payloads (default 30 MB). Must match web.config maxAllowedContentLength.
builder.Services.Configure<Microsoft.AspNetCore.Builder.IISServerOptions>(o => o.MaxRequestBodySize = 104_857_600);
builder.Services.AddControllers()
.ConfigureApiBehaviorOptions(o =>
{
    // A request rejected by model binding (400) was invisible before — e.g. a Cogxim job-card batch with a
    // value that cannot be read. Now every such 400 is logged (and written to DMS_SyncAuditLog for /api/jobreport).
    var defaultFactory = o.InvalidModelStateResponseFactory;
    o.InvalidModelStateResponseFactory = ctx =>
    {
        var errors = ctx.ModelState.Where(kv => kv.Value?.Errors.Count > 0)
            .Select(kv => $"{kv.Key}: {string.Join(" / ", kv.Value!.Errors.Select(e => e.ErrorMessage.Length > 0 ? e.ErrorMessage : e.Exception?.Message))}")
            .Take(20).ToList();
        var path = ctx.HttpContext.Request.Path.Value ?? "";
        var log = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RequestValidation");
        log.LogWarning("400 — request to {method} {path} rejected: {errors}", ctx.HttpContext.Request.Method, path, string.Join(" | ", errors));
        if (path.Contains("jobreport", StringComparison.OrdinalIgnoreCase))
        {
            var audit = ctx.HttpContext.RequestServices.GetService<AutoGeniusSync.Services.SyncAudit>();
            _ = audit?.LogAsync("JobReport", "cogxim-push", null, null, null, "Rejected400", 0, 0, 0,
                $"{ctx.HttpContext.Request.Method} {path}: " + string.Join(" | ", errors), "CogximPush");
        }
        return defaultFactory(ctx);
    };
})
.AddNewtonsoftJson(options =>
{
    options.SerializerSettings.ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore;
    // DateOnly from any date format Cogxim / uploads send (see NewtonsoftDateOnlyConverter)
    options.SerializerSettings.Converters.Add(new AutoGeniusSync.Json.NewtonsoftDateOnlyConverter());
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
    c.SwaggerDoc("v1", new() { Title = "AutoGenius DMS Sync API", Version = "v1" }));

// ─────────────────────────────────────────────────────────────
// CORS
// ─────────────────────────────────────────────────────────────
builder.Services.AddCors(options =>
    options.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

var app = builder.Build();

// ─────────────────────────────────────────────────────────────
// ENSURE DB TABLES EXIST
// ─────────────────────────────────────────────────────────────
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    try
    {
        await db.Database.EnsureCreatedAsync();
        app.Logger.LogInformation("Database connection verified.");

        // Checkpoint table + UniqueKey unique indexes (EnsureCreated never alters an existing database).
        await SyncSchema.EnsureAsync(db, app.Logger, app.Configuration);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Database connection failed.");
    }
}

// ─────────────────────────────────────────────────────────────
// MIDDLEWARE
// ─────────────────────────────────────────────────────────────
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "AutoGenius DMS v1"));

app.UseCors();
app.UseMiddleware<AutoGeniusSync.Middleware.ApiKeyMiddleware>();
app.MapControllers();

app.MapGet("/", () => Results.Redirect("/swagger"));
app.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTime.UtcNow }));

app.Run();