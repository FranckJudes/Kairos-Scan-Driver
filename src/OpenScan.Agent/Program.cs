using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc;
using OpenScan.Agent;
using OpenScan.Backends.Mock;
using OpenScan.Backends.Sane;
using OpenScan.Backends.Wia;
using OpenScan.Backends.Twain;
using OpenScan.Backends.Escl;
using OpenScan.Contracts;
using OpenScan.Core;
using OpenScan.Core.Abstractions;
using OpenScan.Persistence;
using OpenScan.Core.Hosting;
using OpenScan.Pipeline;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWindowsService(options => options.ServiceName = "OpenScanAgent");
builder.Host.UseSystemd();

// En service Windows, la sortie console n'est visible nulle part — sans ce provider, tous les
// logs (notamment les échecs de découverte WIA/TWAIN, cf. WiaScannerBackend.DiscoverAsync) sont
// silencieusement perdus et l'utilisateur n'a aucun moyen de diagnostiquer "scanner branché mais
// non détecté". Visible ensuite dans l'Observateur d'événements Windows (Journaux des
// applications, source "OpenScanAgent").
if (OperatingSystem.IsWindows())
{
    builder.Logging.AddEventLog(settings => settings.SourceName = "OpenScanAgent");
}

var dataDirectory = DataDirectoryResolver.Resolve(
    builder.Configuration["DataDirectory"] ?? builder.Configuration["Data:Directory"]);
Directory.CreateDirectory(dataDirectory);

var lockTarget = OperatingSystem.IsWindows()
    ? SingleInstanceGuard.DefaultWindowsMutexName
    : Path.Combine(dataDirectory, SingleInstanceGuard.DefaultLinuxLockFileName);

if (!SingleInstanceGuard.TryAcquire(lockTarget, out var instanceLock))
{
    Console.Error.WriteLine($"[OpenScanAgent] Impossible de démarrer : une autre instance est déjà en cours d'exécution (verrou: {lockTarget}).");
    return 1;
}

using (instanceLock)
{
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    var dbPath = Path.Combine(dataDirectory, "openscan.db");
    var pagesDirectory = Path.Combine(dataDirectory, "pages");

builder.Services.AddSingleton(new SqliteConnectionFactory($"Data Source={dbPath}"));
builder.Services.AddSingleton<IJobRepository, SqliteJobRepository>();
builder.Services.AddSingleton<IPageRepository, SqlitePageRepository>();
builder.Services.AddSingleton<IProfileRepository, SqliteProfileRepository>();
builder.Services.AddSingleton<IPageStorage>(new FileSystemPageStorage(pagesDirectory));
builder.Services.AddSingleton<IEventBus, InMemoryEventBus>();
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<IScannerBackend, MockScannerBackend>();
}
builder.Services.AddSingleton<IScannerBackend, SaneScannerBackend>();
builder.Services.AddSingleton<IScannerBackend, WiaScannerBackend>(); 
builder.Services.AddHttpClient();
builder.Services.Configure<EsclOptions>(builder.Configuration.GetSection(EsclOptions.SectionName));
builder.Services.AddSingleton<ITwainLogger>(sp =>
    new AspNetTwainLogger(sp.GetRequiredService<ILogger<TwainScannerBackend>>()));
builder.Services.AddSingleton<IScannerBackend, TwainScannerBackend>();
builder.Services.AddSingleton<IScannerBackend, EsclScannerBackend>();
builder.Services.AddSingleton<IImageProcessor, ImageSharpProcessor>();
builder.Services.AddSingleton<IPdfExporter, MinimalPdfExporter>();
builder.Services.AddSingleton<DeviceManager>();
builder.Services.AddSingleton<JobManager>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy
        .AllowAnyOrigin()
        .AllowAnyMethod()
        .AllowAnyHeader());
});

var app = builder.Build();

SqliteSchema.EnsureCreated(app.Services.GetRequiredService<SqliteConnectionFactory>());
await app.Services.GetRequiredService<DeviceManager>().DiscoverAllAsync();
await app.Services.GetRequiredService<JobManager>().ReconcileOrphanedJobsAsync();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseStaticFiles();

app.Use(async (context, next) =>
{
    if (context.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
    {
        context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    }
    await next();
});

app.UseCors();

// Une erreur non prévue (pilote, COM, base locale) doit rester une réponse normale : sinon
// l'en-tête CORS est perdu et le navigateur masque la cause derrière une « erreur CORS ».
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError(ex, "Erreur non gérée sur {Method} {Path}", context.Request.Method, context.Request.Path);
        var problem = ex is ScanEngineException scanError
            ? scanError.ToProblem()
            : Results.Problem(
                title: nameof(ErrorCode.BackendError),
                detail: $"Erreur de l'agent de numérisation : {ex.Message}",
                statusCode: StatusCodes.Status500InternalServerError);
        await problem.ExecuteAsync(context);
    }
});
app.UseWebSockets(new WebSocketOptions
{
    // Ping régulier : évite qu'un antivirus / proxy / pare-feu coupe une connexion jugée inactive
    KeepAliveInterval = TimeSpan.FromSeconds(15),
});

var api = app.MapGroup("/api/v1");

api.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTimeOffset.UtcNow }));

api.MapGet("/scanners", async (DeviceManager devices, CancellationToken ct) =>
    Results.Ok(await devices.DiscoverAllAsync(ct)));

api.MapGet("/scanners/{id}", (string id, DeviceManager devices) =>
{
    try { return Results.Ok(devices.GetScanner(id)); }
    catch (ScanEngineException ex) { return ex.ToProblem(); }
});

api.MapGet("/scanners/{id}/capabilities", async (string id, DeviceManager devices, CancellationToken ct) =>
{
    try
    {
        var scanner = devices.GetScanner(id);
        var backend = devices.GetBackendFor(scanner);
        return Results.Ok(await backend.GetCapabilitiesAsync(id, ct));
    }
    catch (ScanEngineException ex) { return ex.ToProblem(); }
});

api.MapGet("/profiles", async (IProfileRepository repo, CancellationToken ct) =>
    Results.Ok(await repo.ListAsync(ct)));

api.MapPost("/profiles", async (ScanProfile profile, IProfileRepository repo, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(profile.Id))
    {
        profile.Id = Guid.NewGuid().ToString("n");
    }

    await repo.SaveAsync(profile, ct);
    return Results.Created($"/api/v1/profiles/{profile.Id}", profile);
});

api.MapGet("/profiles/{id}", async (string id, IProfileRepository repo, CancellationToken ct) =>
{
    var profile = await repo.GetAsync(id, ct);
    return profile is null ? Results.NotFound() : Results.Ok(profile);
});

api.MapPut("/profiles/{id}", async (string id, ScanProfile profile, IProfileRepository repo, CancellationToken ct) =>
{
    profile.Id = id;
    await repo.SaveAsync(profile, ct);
    return Results.Ok(profile);
});

api.MapDelete("/profiles/{id}", async (string id, IProfileRepository repo, CancellationToken ct) =>
{
    await repo.DeleteAsync(id, ct);
    return Results.NoContent();
});

api.MapPost("/scans", async (CreateScanRequest request, JobManager jobs, IProfileRepository profiles, CancellationToken ct) =>
{
    var profile = request.Profile ?? (request.ProfileId is not null ? await profiles.GetAsync(request.ProfileId, ct) : null);
    if (profile is null)
    {
        return Results.BadRequest(new { error = "'profile' ou 'profileId' est requis." });
    }

    try
    {
        var job = await jobs.StartScanAsync(request.ScannerId, profile, ct);
        return Results.Created($"/api/v1/scans/{job.Id}", job);
    }
    catch (ScanEngineException ex) { return ex.ToProblem(); }
});

api.MapGet("/scans/{id}", async (string id, IJobRepository repo, CancellationToken ct) =>
{
    var job = await repo.GetAsync(id, ct);
    return job is null ? Results.NotFound() : Results.Ok(job);
});

api.MapGet("/scans/{id}/pages", async (string id, IPageRepository repo, CancellationToken ct) =>
    Results.Ok(await repo.ListByJobAsync(id, ct)));

api.MapGet("/scans/{id}/pages/{pageId}", async (string id, string pageId, IPageRepository repo, CancellationToken ct) =>
{
    var page = await repo.GetAsync(pageId, ct);
    return page is null || page.JobId != id ? Results.NotFound() : Results.Ok(page);
});

api.MapGet("/scans/{id}/pages/{pageId}/image", (string id, string pageId, IPageRepository repo, IPageStorage storage, CancellationToken ct) =>
    ScanEndpoints.GetPageImageAsync(id, pageId, repo, storage, ct));

api.MapGet("/scans/{id}/export", (
    string id,
    [FromQuery] string? format,
    IJobRepository jobRepo,
    IPageRepository pageRepo,
    IPageStorage storage,
    IPdfExporter pdfExporter,
    CancellationToken ct) =>
    ScanEndpoints.ExportScanAsync(id, format, jobRepo, pageRepo, storage, pdfExporter, ct));

api.MapPost("/scans/{id}/cancel", async (string id, JobManager jobs, CancellationToken ct) =>
{
    try
    {
        await jobs.CancelJobAsync(id, ct);
        return Results.Accepted();
    }
    catch (ScanEngineException ex) { return ex.ToProblem(); }
});

api.MapPost("/scans/{id}/resume", (string id, [FromQuery] int? fromPage, JobManager jobs, CancellationToken ct) =>
    ScanEndpoints.ResumeScanAsync(id, fromPage, jobs, ct));

api.MapPost("/scans/{id}/retry", (string id, JobManager jobs, CancellationToken ct) =>
    ScanEndpoints.RetryScanAsync(id, jobs, ct));

app.Map("/ws", async (HttpContext context, IEventBus eventBus, ILoggerFactory loggerFactory) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var log = loggerFactory.CreateLogger("OpenScan.WebSocket");
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    var channel = Channel.CreateUnbounded<AgentEvent>();
    using var subscription = eventBus.Subscribe(evt =>
    {
        channel.Writer.TryWrite(evt);
        return Task.CompletedTask;
    });
    log.LogInformation("WebSocket client connecté ({Remote})", context.Connection.RemoteIpAddress);

    // Lecture : traite les trames de contrôle (pong, close) et détecte la fermeture côté client.
    var receiveTask = Task.Run(async () =>
    {
        var buffer = new byte[1024];
        try
        {
            while (!cts.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex) { log.LogInformation("WebSocket client interrompu : {Message}", ex.Message); }
        finally { cts.Cancel(); }
    });

    // Battement : un message applicatif toutes les 10 s quand aucun événement ne passe
    // (préchauffage du scanner, longues pages TWAIN…), pour que la connexion ne paraisse jamais inactive.
    var heartbeatTask = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(cts.Token))
                channel.Writer.TryWrite(new AgentEvent { Event = "agent.heartbeat" });
        }
        catch (OperationCanceledException) { }
    });

    try
    {
        await foreach (var evt in channel.Reader.ReadAllAsync(cts.Token))
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(evt, WebSocketJsonOptionsHolder.Options);
            await socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, cts.Token);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException ex)
    {
        log.LogWarning("Envoi WebSocket interrompu : {Message}", ex.Message);
    }
    finally
    {
        cts.Cancel();
        await Task.WhenAll(receiveTask, heartbeatTask);
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
            }
            catch (WebSocketException) { }
        }
        log.LogInformation("WebSocket client déconnecté");
    }
});

    app.Run();
    return 0;
}

sealed record CreateScanRequest(string ScannerId, string? ProfileId, ScanProfile? Profile);

static class WebSocketJsonOptionsHolder
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

sealed class AspNetTwainLogger(ILogger<TwainScannerBackend> logger) : ITwainLogger
{
    public void LogInfo(string message) => logger.LogInformation("{Message}", message);
    public void LogWarning(string message) => logger.LogWarning("{Message}", message);
    public void LogError(string message, Exception? ex = null) => logger.LogError(ex, "{Message}", message);
}
