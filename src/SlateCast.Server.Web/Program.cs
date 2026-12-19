using SlateCast.Server.Web.Hubs;
using SlateCast.Server.Web.Services;
using SlateCast.Shared.Contracts;
using SlateCast.Shared.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<RoomRegistry>();
builder.Services.AddSingleton<IceServerConfigService>();
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaximumReceiveMessageSize = 128 * 1024; // Signaling SDP/ICE only, never video bytes.
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy
            .AllowAnyHeader()
            .AllowAnyMethod()
            .SetIsOriginAllowed(_ => true)
            .AllowCredentials();
    });
});

var app = builder.Build();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        if (ctx.File.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
            ctx.File.Name.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
            ctx.File.Name.Equals("sw.js", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
    }
});

app.MapGet(HubPaths.Health, (RoomRegistry registry, IceServerConfigService ice) =>
    Results.Ok(new HealthStatusDto(
        Service: "SlateCast.Server.Web",
        Status: "ok",
        ActiveRooms: registry.ActiveRoomCount,
        ConnectedViewers: registry.ConnectedViewerCount,
        TurnConfigured: ice.HasTurnConfigured,
        UtcNow: DateTimeOffset.UtcNow)));

app.MapGet(HubPaths.IceConfig, async (
    HttpContext ctx,
    RoomRegistry registry,
    IceServerConfigService ice,
    string? room,
    string? hostToken,
    CancellationToken ct) =>
{
    var hasActiveRoom = !string.IsNullOrWhiteSpace(room) &&
                        RoomRegistry.IsValidPin(room) &&
                        registry.TryGetRoom(room, out _);

    // Allow host session token header/query or an active 6-digit room PIN
    var hasHostToken = !string.IsNullOrWhiteSpace(hostToken) ||
                       ctx.Request.Headers.ContainsKey("X-SlateCast-Host");

    var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var (config, rateLimited) = await ice.GetConfigAsync(room, clientIp, hasActiveRoom || hasHostToken, ct);

    if (rateLimited)
    {
        return Results.Json(config, statusCode: StatusCodes.Status429TooManyRequests);
    }

    return Results.Ok(config);
});

app.MapGet("/tv", async (HttpContext ctx, IWebHostEnvironment env) =>
{
    var tvPath = Path.Combine(env.WebRootPath, "tv.html");
    if (File.Exists(tvPath))
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.SendFileAsync(tvPath);
    }
    else
    {
        ctx.Response.StatusCode = 404;
    }
});

app.MapHub<SignalHub>(HubPaths.Signal);

app.MapFallbackToFile("index.html");

app.Run();
