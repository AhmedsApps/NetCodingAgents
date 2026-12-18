using Microsoft.EntityFrameworkCore;
using CodingAgents.Server;
using CodingAgents.Server.Data;
using CodingAgents.Server.Hubs;
using CodingAgents.Server.Services;
using Microsoft.Extensions.AI;
using OllamaSharp;

var builder = WebApplication.CreateBuilder(args);

// Configure settings
builder.Services.Configure<AppSettings>(builder.Configuration);

// Add Database Context
builder.Services.AddDbContext<ChatDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// Add services based on config
builder.Services.AddSingleton(sp =>
{
    var config = builder.Configuration.GetSection("WhatsApp").Get<WhatsAppConfig>();
    return new WhatsAppService(config ?? new WhatsAppConfig());
});

builder.Services.AddSingleton(sp =>
{
    var config = builder.Configuration.GetSection("Email").Get<EmailConfig>();
    return new EmailService(config ?? new EmailConfig());
});

// Add SignalR. Raise the receive-message cap well above the 32 KB default so the worker
// can upload screenshots/images to be shown in the chat. The auth filter gates every hub
// method so an unauthenticated caller cannot drive the local agent worker.
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 20 * 1024 * 1024; // 20 MB
    Microsoft.AspNetCore.SignalR.HubOptionsExtensions.AddFilter(options, new CodingAgents.Server.Hubs.AuthHubFilter());
});

// Track connected local PC workers
builder.Services.AddSingleton<WorkerRegistry>();

// App access password (hashed, single credential) and session tokens
builder.Services.AddSingleton<PasswordService>();
builder.Services.AddSingleton<TokenStore>();

// Add Workflow Manager
builder.Services.AddSingleton<WorkflowStatusService>();
builder.Services.AddSingleton<WorkflowManager>();

// Add Background monitoring service
builder.Services.AddHostedService<RateLimitService>();

// CORS configuration. Only the configured client origins may call the API with credentials;
// previously any origin was allowed, which let any web page drive the hub from a browser.
// Set "AllowedOrigins" in configuration (comma-separated) to add your client URLs.
var allowedOrigins = (builder.Configuration["AllowedOrigins"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();

        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins);
        }
        else
        {
            // Safe default: local development clients only.
            policy.SetIsOriginAllowed(origin =>
                Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback);
        }
    });
});

var app = builder.Build();

// Automatically ensure DB is created
try
{
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        db.Database.EnsureCreated();

        // Safe SQL Schema Patch to add the new settings columns if they don't exist
        try
        {
            db.Database.ExecuteSqlRaw(@"
                IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='ModelConfigurations' and xtype='U')
                BEGIN
                    CREATE TABLE ModelConfigurations (
                        Id uniqueidentifier NOT NULL PRIMARY KEY,
                        Name nvarchar(max) NOT NULL,
                        Provider nvarchar(max) NOT NULL,
                        ModelName nvarchar(max) NOT NULL,
                        BaseUrl nvarchar(max) NULL,
                        ApiKey nvarchar(max) NULL
                    );
                END

                IF COL_LENGTH('Settings', 'MaxReviewIterations') IS NULL
                BEGIN
                    ALTER TABLE Settings ADD MaxReviewIterations int NOT NULL DEFAULT 3;
                    ALTER TABLE Settings ADD AnalystModel nvarchar(max) NOT NULL DEFAULT 'Ollama:llama3.2:latest';
                    ALTER TABLE Settings ADD EngineerModel nvarchar(max) NOT NULL DEFAULT 'Ollama:llama3.2:latest';
                    ALTER TABLE Settings ADD ExecutorModel nvarchar(max) NOT NULL DEFAULT 'Ollama:llama3.2:latest';
                    ALTER TABLE Settings ADD DotNetReviewerModel nvarchar(max) NOT NULL DEFAULT 'Ollama:llama3.2:latest';
                    ALTER TABLE Settings ADD ArchitectReviewerModel nvarchar(max) NOT NULL DEFAULT 'Ollama:llama3.2:latest';
                    ALTER TABLE Settings ADD OpenAIApiKey nvarchar(max) NOT NULL DEFAULT '';
                    ALTER TABLE Settings ADD OpenAIBaseUrl nvarchar(max) NOT NULL DEFAULT '';
                    ALTER TABLE Settings ADD AnthropicApiKey nvarchar(max) NOT NULL DEFAULT '';
                    ALTER TABLE Settings ADD AnthropicBaseUrl nvarchar(max) NOT NULL DEFAULT '';
                END

                IF COL_LENGTH('Settings', 'ChatModel') IS NULL
                BEGIN
                    ALTER TABLE Settings ADD ChatModel nvarchar(max) NOT NULL DEFAULT 'Ollama:llama3.2:latest';
                END

                IF COL_LENGTH('Sessions', 'Summary') IS NULL
                BEGIN
                    ALTER TABLE Sessions ADD Summary nvarchar(max) NOT NULL DEFAULT '';
                    ALTER TABLE Sessions ADD SummarizedThroughUtc datetime2 NULL;
                END

                IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='MemoryFacts' and xtype='U')
                BEGIN
                    CREATE TABLE MemoryFacts (
                        Id uniqueidentifier NOT NULL PRIMARY KEY,
                        Scope nvarchar(450) NOT NULL,
                        Topic nvarchar(450) NOT NULL,
                        Content nvarchar(max) NOT NULL,
                        CreatedAt datetime2 NOT NULL,
                        UpdatedAt datetime2 NOT NULL
                    );
                    CREATE INDEX IX_MemoryFacts_Scope ON MemoryFacts (Scope);
                END

                IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='MessageEmbeddings' and xtype='U')
                BEGIN
                    CREATE TABLE MessageEmbeddings (
                        Id uniqueidentifier NOT NULL PRIMARY KEY,
                        SessionId uniqueidentifier NOT NULL,
                        MessageId uniqueidentifier NOT NULL,
                        Role nvarchar(50) NOT NULL,
                        Content nvarchar(max) NOT NULL,
                        Vector nvarchar(max) NOT NULL,
                        CreatedAt datetime2 NOT NULL
                    );
                    CREATE INDEX IX_MessageEmbeddings_SessionId ON MessageEmbeddings (SessionId);
                END

                IF COL_LENGTH('Workflows', 'WorkspacePath') IS NULL
                BEGIN
                    ALTER TABLE Workflows ADD WorkspacePath nvarchar(max) NOT NULL DEFAULT '';
                END

                IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='AppCredentials' and xtype='U')
                BEGIN
                    -- Id must be IDENTITY to match EF's convention for int primary keys,
                    -- otherwise inserts fail depending on which path created the table.
                    CREATE TABLE AppCredentials (
                        Id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        PasswordHash nvarchar(max) NOT NULL,
                        PasswordSalt nvarchar(max) NOT NULL
                    );
                END

                -- Loop-detection / context settings (added after databases restored from older
                -- backups were created). Add-only: never alters or drops existing data.
                IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='AgentMemories' and xtype='U')
                BEGIN
                    CREATE TABLE AgentMemories (
                        Id uniqueidentifier NOT NULL PRIMARY KEY,
                        WorkspaceKey nvarchar(400) NOT NULL,
                        Role nvarchar(100) NOT NULL,
                        MessagesJson nvarchar(max) NOT NULL,
                        UpdatedAt datetime2 NOT NULL
                    );
                    CREATE UNIQUE INDEX IX_AgentMemories_WorkspaceKey_Role ON AgentMemories (WorkspaceKey, Role);
                END

                IF COL_LENGTH('Settings', 'MaxContextTokens') IS NULL
                    ALTER TABLE Settings ADD MaxContextTokens int NOT NULL DEFAULT 32000;
                IF COL_LENGTH('Settings', 'MaxRepeatedToolCalls') IS NULL
                    ALTER TABLE Settings ADD MaxRepeatedToolCalls int NOT NULL DEFAULT 5;
                IF COL_LENGTH('Settings', 'CommandIdleTimeoutMinutes') IS NULL
                    ALTER TABLE Settings ADD CommandIdleTimeoutMinutes int NOT NULL DEFAULT 5;
                IF COL_LENGTH('Settings', 'ReflectionTurnInterval') IS NULL
                    ALTER TABLE Settings ADD ReflectionTurnInterval int NOT NULL DEFAULT 20;
                IF COL_LENGTH('Settings', 'MaxConsecutiveErrors') IS NULL
                    ALTER TABLE Settings ADD MaxConsecutiveErrors int NOT NULL DEFAULT 4;
            ");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Schema Patch Error] Failed to update Settings table: {ex.Message}");
        }

        // Seed default settings if empty
        if (!db.Settings.Any())
        {
            db.Settings.Add(new CodingAgents.Shared.SystemSettings
            {
                DefaultExecutor = "Antigravity",
                EnableWhatsApp = true,
                EnableEmail = false
            });
            db.SaveChanges();
        }

        // Reconcile workflows left unfinished by a previous server run. Pending ones never
        // reached a worker and are queued. In-flight ones are NOT failed here: a deploy
        // restarts the server while the worker keeps running them, and failing them made the
        // status flip Failed -> running again when the worker reported in. They are checked
        // after a grace period instead (WorkflowManager.FailUnclaimedAfterGraceAsync).
        try
        {
            var pending = db.Workflows.Where(w => w.Status == "Pending").ToList();
            foreach (var wf in pending) wf.Status = "Queued";
            if (pending.Count > 0)
            {
                db.SaveChanges();
                Console.WriteLine($"[Startup Reconcile] Queued {pending.Count} workflow(s) that never started.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Startup Reconcile Error] Failed to reconcile workflows: {ex.Message}");
        }
    }
}
catch (Exception ex)
{
    Console.WriteLine($"[Database Setup Error] Failed to initialize database: {ex.Message}");
}

// Warn loudly if the deployment is still using shipped default secrets.
if (string.IsNullOrEmpty(builder.Configuration["WorkerKey"]))
{
    Console.WriteLine("[SECURITY WARNING] 'WorkerKey' is not configured; using the built-in default. Set a unique WorkerKey on both the server and the worker.");
}
if (allowedOrigins.Length == 0)
{
    Console.WriteLine("[SECURITY] No 'AllowedOrigins' configured; only loopback origins are permitted. Set AllowedOrigins to expose the app to other hosts.");
}

app.UseStaticFiles();

// Serve agent-generated artifacts (screenshots/images) at /artifacts. Uses an explicit
// provider rooted at ContentRoot/artifacts so it doesn't depend on a wwwroot folder.
var artifactsRoot = Path.Combine(app.Environment.ContentRootPath, "artifacts");
Directory.CreateDirectory(artifactsRoot);

// Gate /artifacts behind a capability token. Screenshots and uploaded files are private, and
// browsers can't attach hub credentials to an <img> request, so the client appends a
// short-lived token issued after login. This middleware must run before the static handler.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/artifacts"))
    {
        var tokens = context.RequestServices.GetRequiredService<TokenStore>();
        var token = context.Request.Query["t"].FirstOrDefault()
                    ?? context.Request.Cookies["artifact_token"];

        if (!tokens.ValidateArtifactToken(token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized");
            return;
        }

        // Don't leak the token via the Referer header, and keep these out of shared caches.
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cache-Control"] = "private, max-age=300";
    }
    await next();
});

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(artifactsRoot),
    RequestPath = "/artifacts"
});

app.UseCors();

app.MapGet("/", () => "CodingAgents ASP.NET Core SignalR Server is running.");

app.MapHub<ChatHub>("/chathub");

// Workflows that were in progress when the server (re)started: give the worker time to
// reconnect and claim them, then fail only those nobody is running.
_ = app.Services.GetRequiredService<WorkflowManager>().FailUnclaimedAfterGraceAsync(TimeSpan.FromSeconds(90));

app.Run();
