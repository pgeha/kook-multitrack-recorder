using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KookRecorder.Web;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddSingleton<RecorderWebHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RecorderWebHost>());

WebApplication app = builder.Build();

string? webPassword = Environment.GetEnvironmentVariable("WEB_PASSWORD")?.Trim();
if (string.IsNullOrWhiteSpace(webPassword))
    webPassword = null;

string? authTokenHash = webPassword is not null
    ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"kook-rec-v1:{webPassword}")))
    : null;

const string AuthCookieName = "kook_rec_auth";

// Optional password protection middleware (only active when WEB_PASSWORD env var is set)
app.Use(async (context, next) =>
{
    if (authTokenHash is null)
    {
        await next();
        return;
    }

    PathString path = context.Request.Path;
    if (path == "/" ||
        path == "/index.html" ||
        path == "/api/health" ||
        path == "/api/auth/status" ||
        path == "/api/auth/login" ||
        path.StartsWithSegments("/assets"))
    {
        await next();
        return;
    }

    bool authorized = context.Request.Cookies.TryGetValue(AuthCookieName, out string? cookieVal)
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(cookieVal ?? string.Empty),
            Encoding.UTF8.GetBytes(authTokenHash));

    if (!authorized)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "未登录或访问密码无效", authRequired = true });
        return;
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/auth/status", (HttpContext ctx) =>
{
    if (authTokenHash is null)
        return Results.Ok(new { authRequired = false, authenticated = true });

    bool ok = ctx.Request.Cookies.TryGetValue(AuthCookieName, out string? cookieVal)
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(cookieVal ?? string.Empty),
            Encoding.UTF8.GetBytes(authTokenHash));

    return Results.Ok(new { authRequired = true, authenticated = ok });
});

app.MapPost("/api/auth/login", (HttpContext ctx, LoginRequest req) =>
{
    if (authTokenHash is null)
        return Results.Ok(new { ok = true });

    string candidate = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"kook-rec-v1:{req.Password ?? string.Empty}")));
    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(authTokenHash)))
        return Results.Json(new { error = "访问密码错误" }, statusCode: StatusCodes.Status401Unauthorized);

    ctx.Response.Cookies.Append(AuthCookieName, authTokenHash, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Expires = DateTimeOffset.UtcNow.AddDays(30)
    });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/logout", (HttpContext ctx) =>
{
    ctx.Response.Cookies.Delete(AuthCookieName);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/status", (RecorderWebHost host) => Results.Ok(host.GetStatusSnapshot(includeLogs: true)));

app.MapGet("/api/events", async (HttpContext ctx, RecorderWebHost host, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));

    try
    {
        while (!ct.IsCancellationRequested)
        {
            string payload = JsonSerializer.Serialize(host.GetStatusSnapshot(includeLogs: true), jsonOpts);
            await ctx.Response.WriteAsync($"data: {payload}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);

            if (!await timer.WaitForNextTickAsync(ct))
                break;
        }
    }
    catch (OperationCanceledException)
    {
        // Client disconnected
    }
});

app.MapPost("/api/config", (RecorderWebHost host, UpdateConfigRequest req) =>
{
    host.UpdateConfig(req.AutoConnectOnStartup, req.SliceDurationMinutes);
    return Results.Ok(host.GetStatusSnapshot(includeLogs: false));
});

app.MapPost("/api/bot/connect", async (RecorderWebHost host, ConnectBotRequest req, CancellationToken ct) =>
{
    try
    {
        await host.ConnectBotAsync(req.Token, req.RememberToken, req.AutoConnectOnStartup, ct);
        return Results.Ok(host.GetStatusSnapshot(includeLogs: true));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/bot/disconnect", async (RecorderWebHost host) =>
{
    await host.DisconnectBotAsync();
    return Results.Ok(host.GetStatusSnapshot(includeLogs: true));
});

app.MapGet("/api/guilds", (RecorderWebHost host) =>
{
    var guilds = host.GetGuilds()
        .Select(g => new { id = g.Id.ToString(), name = g.Name, voiceChannelCount = g.VoiceChannelCount });
    return Results.Ok(guilds);
});

app.MapGet("/api/guilds/{guildId}/channels", async (RecorderWebHost host, string guildId) =>
{
    if (!ulong.TryParse(guildId, out ulong gid))
        return Results.BadRequest(new { error = "无效的服务器 ID" });

    var channels = (await host.GetVoiceChannelsAsync(gid))
        .Select(c => new { id = c.Id.ToString(), guildId = c.GuildId.ToString(), name = c.Name, connectedUserCount = c.ConnectedUserCount });
    return Results.Ok(channels);
});

app.MapPost("/api/voice/join", async (RecorderWebHost host, JoinVoiceRequest req, CancellationToken ct) =>
{
    if (!ulong.TryParse(req.GuildId, out ulong gid) || !ulong.TryParse(req.ChannelId, out ulong cid))
        return Results.BadRequest(new { error = "无效的服务器或语音频道 ID" });

    try
    {
        await host.JoinVoiceChannelAsync(gid, cid, ct);
        return Results.Ok(host.GetStatusSnapshot(includeLogs: true));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/voice/leave", async (RecorderWebHost host) =>
{
    await host.LeaveVoiceChannelAsync();
    return Results.Ok(host.GetStatusSnapshot(includeLogs: true));
});

app.MapPost("/api/recording/start", (RecorderWebHost host) =>
{
    try
    {
        host.StartRecording();
        return Results.Ok(host.GetStatusSnapshot(includeLogs: true));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/recording/stop", async (RecorderWebHost host, CancellationToken ct) =>
{
    try
    {
        var summary = await host.StopRecordingAsync(ct);
        return Results.Ok(new { summary, status = host.GetStatusSnapshot(includeLogs: true) });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/logs/clear", (RecorderWebHost host) =>
{
    host.ClearLogs();
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/recordings", (RecorderWebHost host) => Results.Ok(host.ListRecordings()));

app.MapGet("/api/recordings/{folderName}/zip", async (HttpContext ctx, RecorderWebHost host, string folderName, CancellationToken ct) =>
{
    string? tempZip = null;
    try
    {
        tempZip = await host.CreateSessionZipTempFileAsync(folderName, ct);
        string zipPathToDelete = tempZip;
        ctx.Response.OnCompleted(() =>
        {
            try { if (File.Exists(zipPathToDelete)) File.Delete(zipPathToDelete); } catch { }
            return Task.CompletedTask;
        });

        return Results.File(tempZip, "application/zip", $"{folderName}.zip");
    }
    catch (Exception ex)
    {
        if (tempZip is not null)
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapDelete("/api/recordings/{folderName}", (RecorderWebHost host, string folderName) =>
{
    try
    {
        host.DeleteRecordingFolder(folderName);
        return Results.Ok(new { ok = true });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.Run();

public sealed record LoginRequest(string? Password);
public sealed record UpdateConfigRequest(bool? AutoConnectOnStartup, int? SliceDurationMinutes);
public sealed record ConnectBotRequest(string? Token, bool? RememberToken, bool? AutoConnectOnStartup);
public sealed record JoinVoiceRequest(string GuildId, string ChannelId);
