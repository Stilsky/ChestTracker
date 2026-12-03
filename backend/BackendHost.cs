using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace ChestCounter;

public sealed class BackendInstance : IAsyncDisposable
{
    public WebApplication App { get; }
    public TrackerService Tracker { get; }
    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public BackendInstance(WebApplication app, TrackerService tracker, int port)
    {
        App = app;
        Tracker = tracker;
        Port = port;
    }

    public async ValueTask DisposeAsync()
    {
        try { await App.StopAsync(); } catch { }
        try { await App.DisposeAsync(); } catch { }
        Tracker.Dispose();
    }
}

public static class BackendHost
{
    public static (string? ReplayDir, string? DataDir, int Port, bool Once, bool Help) ParseArgs(string[] args)
    {
        string? replayDirArg = null;
        string? dataDirArg = null;
        int port = int.TryParse(Environment.GetEnvironmentVariable("CHESTTRACKER_PORT"), out var envPort) ? envPort : 17432;
        bool once = false;
        bool help = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--replay-dir":
                case "--demos":
                    if (i + 1 < args.Length) replayDirArg = args[++i];
                    break;
                case "--data":
                    if (i + 1 < args.Length) dataDirArg = args[++i];
                    break;
                case "--port":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var p)) port = p;
                    break;
                case "--once":
                    once = true;
                    break;
                case "-h":
                case "--help":
                    help = true;
                    break;
            }
        }

        return (replayDirArg, dataDirArg, port, once, help);
    }

    public static BackendInstance Build(string? replayDirArg, string? dataDirArg, int port, Action<OverlaySettings>? onOverlayChanged = null)
    {
        var dataDir = string.IsNullOrWhiteSpace(dataDirArg) ? Store.DefaultFolder() : ReplayDirectoryResolver.ExpandPath(dataDirArg);
        var sseHub = new SseHub();
        var trackerService = new TrackerService(dataDir, replayDirArg, sseHub);

        var baseDir = AppContext.BaseDirectory;
        var wwwrootPath = Path.Combine(baseDir, "wwwroot");
        if (!Directory.Exists(wwwrootPath))
        {
            wwwrootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = baseDir,
            WebRootPath = wwwrootPath,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        var app = builder.Build();

        if (Directory.Exists(wwwrootPath))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(wwwrootPath),
            });
        }

        // ---- Frontend Routes ----
        app.MapGet("/", async (HttpContext ctx) =>
        {
            var file = Path.Combine(wwwrootPath, "dashboard.html");
            if (!File.Exists(file))
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("dashboard.html not found");
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.SendFileAsync(file);
        });

        app.MapGet("/overlay", async (HttpContext ctx) =>
        {
            var file = Path.Combine(wwwrootPath, "overlay.html");
            if (!File.Exists(file))
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("overlay.html not found");
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.SendFileAsync(file);
        });

        // ---- JSON & SSE API (strictly 127.0.0.1) ----
        app.MapGet("/api/health", () => Results.Json(new
        {
            ok = true,
            version = AppInfo.VersionText,
            replayDir = trackerService.ReplayDir.Path,
            replayDirExists = Directory.Exists(trackerService.ReplayDir.Path),
        }, StatsMapper.JsonOptions));

        app.MapGet("/api/state", () => Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8"));

        app.MapGet("/api/events", async (HttpContext ctx, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var (clientId, reader) = sseHub.Subscribe();
            try
            {
                var initial = trackerService.GetStateJson();
                await ctx.Response.WriteAsync($"event: state\ndata: {initial}\n\n", Encoding.UTF8, ct);
                await ctx.Response.Body.FlushAsync(ct);

                using var pingTimer = new PeriodicTimer(TimeSpan.FromSeconds(15));
                while (!ct.IsCancellationRequested)
                {
                    var readTask = reader.WaitToReadAsync(ct).AsTask();
                    var tickTask = pingTimer.WaitForNextTickAsync(ct).AsTask();
                    var completed = await Task.WhenAny(readTask, tickTask);
                    if (completed == readTask)
                    {
                        if (!await readTask) break;
                        while (reader.TryRead(out var msg))
                        {
                            await ctx.Response.WriteAsync($"event: {msg.EventName}\ndata: {msg.Json}\n\n", Encoding.UTF8, ct);
                        }
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                    else
                    {
                        await ctx.Response.WriteAsync(": ping\n\n", Encoding.UTF8, ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                sseHub.Unsubscribe(clientId);
            }
        });

        app.MapPost("/api/manual", (ManualChestRequest req) =>
        {
            if (req.Amount == 0 || Math.Abs(req.Amount) > 10_000_000)
            {
                return Results.BadRequest(new { error = "Invalid amount" });
            }
            trackerService.AddManualChests(req.Amount);
            return Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8");
        });

        app.MapDelete("/api/manual/{id}", (string id) =>
        {
            trackerService.RemoveManualEntry(id);
            return Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8");
        });

        app.MapPost("/api/odds/toggle", (OddsToggleRequest req) =>
        {
            var owned = trackerService.ToggleOddsItem(req.Id);
            return Results.Json(new { id = req.Id, owned }, StatsMapper.JsonOptions);
        });

        app.MapGet("/api/overlay", () => Results.Json(trackerService.GetOverlaySettings(), StatsMapper.JsonOptions));

        app.MapPut("/api/overlay", (OverlayPatch patch) =>
        {
            var updated = trackerService.UpdateOverlay(patch);
            onOverlayChanged?.Invoke(updated);
            return Results.Json(updated, StatsMapper.JsonOptions);
        });

        app.MapGet("/api/settings", () => Results.Json(new
        {
            replayDir = trackerService.ReplayDir.Path,
            replayDirSource = trackerService.ReplayDir.Source,
            replayDirExists = Directory.Exists(trackerService.ReplayDir.Path),
            dataDir = trackerService.DataDir,
        }, StatsMapper.JsonOptions));

        app.MapPut("/api/settings", (SettingsPatch patch) =>
        {
            trackerService.UpdateSettings(patch);
            return Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8");
        });

        app.MapPost("/api/rescan", () =>
        {
            trackerService.TriggerScan();
            return Results.Json(new { ok = true }, StatsMapper.JsonOptions);
        });

        app.MapPost("/api/room/join", async (RoomJoinRequest req) =>
        {
            await trackerService.Room.JoinAsync(req.Url, req.Username, req.IncludeTotal);
            return Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8");
        });

        app.MapPost("/api/room/leave", async () =>
        {
            await trackerService.Room.LeaveAsync();
            return Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8");
        });

        app.MapDelete("/api/room/peer/{username}", (string username) =>
        {
            trackerService.Room.RemoveOfflinePeer(Uri.UnescapeDataString(username));
            return Results.Text(trackerService.GetStateJson(), "application/json; charset=utf-8");
        });

        return new BackendInstance(app, trackerService, port);
    }
}
