using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using CampusLink.App;
using CampusLink.Core;

using var singleInstance = new Mutex(true, "CampusStudio.Shared.Server", out var firstInstance);
if (!firstInstance) return;

Directory.CreateDirectory(FileSystem.AppDataDirectory);
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var tokenPath = Path.Combine(FileSystem.AppDataDirectory, "viewer-token");
await File.WriteAllTextAsync(tokenPath, token);
if (!OperatingSystem.IsWindows())
    File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

var service = await CampusService.CreateAsync();
var gate = new StudioGate(new MauiSecretStore());
var offers = new ConcurrentDictionary<string, (TrustedPeer Peer, WireMessage Offer)>();
service.FileOffered += (peer, offer) => offers[peer.Fingerprint + ":" + offer.FileId] = (peer, offer);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.WebHost.UseUrls("http://127.0.0.1:5052");
var app = builder.Build();
var sessions = new ConcurrentDictionary<string, DateTimeOffset>();
var idleLimit = TimeSpan.FromSeconds(30);

app.Use(async (context, next) =>
{
    if (!IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? IPAddress.None))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Method != "GET" && context.Request.Headers.Origin is { Count: > 0 } origin &&
        !string.Equals(origin.ToString(), "http://127.0.0.1:5052", StringComparison.Ordinal))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next();
});

bool HasViewer(HttpContext context) =>
    context.Request.Cookies.TryGetValue("viewer", out var value) &&
    CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(value), System.Text.Encoding.UTF8.GetBytes(token));

bool Unlocked(HttpContext context)
{
    if (!HasViewer(context) || !context.Request.Cookies.TryGetValue("chat", out var id) ||
        !sessions.TryGetValue(id, out var last)) return false;
    if (DateTimeOffset.UtcNow - last < idleLimit) return true;
    sessions.TryRemove(id, out _);
    return false;
}

IResult Require(HttpContext context, Func<IResult> action) =>
    Unlocked(context) ? action() : Results.Unauthorized();

async Task<IResult> RequireAsync(HttpContext context, Func<Task<IResult>> action) =>
    Unlocked(context) ? await action() : Results.Unauthorized();

app.MapGet("/health", () => Results.Ok(new { ready = true, service = "CampusStudio" }));
app.MapGet("/open", (HttpContext context, string access, string? mode) =>
{
    if (!CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(access), System.Text.Encoding.UTF8.GetBytes(token)))
        return Results.Unauthorized();
    context.Response.Cookies.Append("viewer", token, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = false, Path = "/"
    });
    if (mode is "desktop" or "standard")
    {
        OpenChatSession(context);
        context.Response.Cookies.Append("native", mode, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/"
        });
    }
    return Results.Redirect("/");
});
app.MapGet("/native-close", () => Results.Redirect("/"));
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/key", async (HttpContext context) =>
    HasViewer(context) ? Results.Ok(new { count = await gate.CountAsync() }) : Results.Unauthorized());
app.MapGet("/api/session", (HttpContext context) => HasViewer(context)
    ? Results.Ok(new { unlocked = Unlocked(context), mode = context.Request.Cookies["native"] })
    : Results.Unauthorized());
app.MapGet("/api/preview", (HttpContext context) =>
{
    if (!HasViewer(context)) return Results.Unauthorized();
    var path = Path.Combine(FileSystem.AppDataDirectory, "workspace-preview.tsv");
    var rows = File.Exists(path)
        ? File.ReadAllLines(path).Take(40).Select(line => line.Split('\t')).Where(parts => parts.Length == 3)
            .Select(parts => new { name = parts[0], type = parts[1], size = parts[2] }).ToArray()
        : [];
    return Results.Ok(rows);
});
app.MapPost("/api/key/setup", async (HttpContext context, SetKeyRequest request) =>
{
    if (!HasViewer(context)) return Results.Unauthorized();
    await gate.SetAsync(request.First, request.Repeat);
    return OpenChatSession(context);
});
app.MapPost("/api/key/verify", async (HttpContext context, KeysRequest request) =>
{
    if (!HasViewer(context)) return Results.Unauthorized();
    if (!await gate.VerifyAsync(request.Keys)) return Results.Unauthorized();
    return OpenChatSession(context);
});
IResult OpenChatSession(HttpContext context)
{
    var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    sessions[id] = DateTimeOffset.UtcNow;
    context.Response.Cookies.Append("chat", id, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = false, Path = "/"
    });
    return Results.Ok(new { open = true });
}

app.MapPost("/api/activity", (HttpContext context) => Require(context, () =>
{
    sessions[context.Request.Cookies["chat"]!] = DateTimeOffset.UtcNow;
    return Results.Ok();
}));
app.MapPost("/api/lock", (HttpContext context) =>
{
    if (context.Request.Cookies.TryGetValue("chat", out var id)) sessions.TryRemove(id, out _);
    context.Response.Cookies.Delete("chat");
    return Results.Ok();
});

app.MapGet("/api/state", (HttpContext context) => Require(context, () => Results.Ok(new
{
    service.Invite,
    service.Fingerprint,
    Peers = service.Peers,
    Groups = service.Groups,
    Broadcasts = service.Broadcasts,
    Messages = service.Messages,
    Receipts = service.Receipts,
    Online = service.ConnectedFingerprints,
    Offers = offers.Values.Select(item => new { item.Peer.Name, item.Peer.Fingerprint,
        item.Offer.FileId, item.Offer.FileName, item.Offer.FileLength }).ToArray()
})));

app.MapPost("/api/peer", (HttpContext c, AddPeerRequest r) => RequireAsync(c, async () =>
{ await service.AddPeerAsync(r.Name, r.Invite); return Results.Ok(); }));
app.MapPost("/api/peer/rename", (HttpContext c, RenamePeerRequest r) => RequireAsync(c, async () =>
{ await service.RenamePeerAsync(r.Fingerprint, r.Name); return Results.Ok(); }));
app.MapPost("/api/peer/remove", (HttpContext c, FingerprintRequest r) => RequireAsync(c, async () =>
{ await service.RemovePeerAsync(r.Fingerprint); return Results.Ok(); }));
app.MapPost("/api/peer/connect", (HttpContext c, FingerprintRequest r) => RequireAsync(c, async () =>
{
    var peer = service.Peers.FirstOrDefault(item => item.Fingerprint == r.Fingerprint);
    if (peer is null) return Results.NotFound();
    await service.ConnectPeerAsync(peer);
    return Results.Ok();
}));
app.MapPost("/api/text", (HttpContext c, ChatTextRequest r) => RequireAsync(c, async () =>
{ await service.SendTextAsync(r.ChatId, r.Text); return Results.Ok(); }));
app.MapPost("/api/seen", (HttpContext c, ChatIdRequest r) => RequireAsync(c, async () =>
{ await service.MarkSeenAsync(r.ChatId); return Results.Ok(); }));
app.MapPost("/api/chat/delete", (HttpContext c, ChatIdRequest r) => RequireAsync(c, async () =>
{ await service.DeleteChatAsync(r.ChatId); return Results.Ok(); }));
app.MapPost("/api/group", (HttpContext c, NamedTargetsRequest r) => RequireAsync(c, async () =>
    Results.Ok(await service.CreateGroupAsync(r.Name, r.Targets))));
app.MapPost("/api/group/delete", (HttpContext c, ChatIdRequest r) => RequireAsync(c, async () =>
{ await service.DeleteGroupAsync(r.ChatId); return Results.Ok(); }));
app.MapPost("/api/broadcast", (HttpContext c, NamedTargetsRequest r) => RequireAsync(c, async () =>
    Results.Ok(await service.CreateBroadcastAsync(r.Name, r.Targets))));
app.MapPost("/api/broadcast/delete", (HttpContext c, ChatIdRequest r) => RequireAsync(c, async () =>
{ await service.DeleteBroadcastAsync(r.ChatId); return Results.Ok(); }));
app.MapPost("/api/offer/accept", (HttpContext c, OfferRequest r) => RequireAsync(c, async () =>
{
    if (!offers.TryRemove(r.Fingerprint + ":" + r.FileId, out _)) return Results.NotFound();
    await service.AcceptFileAsync(r.Fingerprint, r.FileId);
    return Results.Ok();
}));
app.MapPost("/api/offer/decline", (HttpContext c, OfferRequest r) => Require(c, () =>
{
    offers.TryRemove(r.Fingerprint + ":" + r.FileId, out _);
    service.DeclineFile(r.Fingerprint, r.FileId);
    return Results.Ok();
}));
app.MapPost("/api/file", async (HttpContext c) =>
{
    if (!Unlocked(c)) return Results.Unauthorized();
    var form = await c.Request.ReadFormAsync();
    var upload = form.Files.GetFile("file");
    var chatId = form["chatId"].ToString();
    if (upload is null || upload.Length > 10_000_000_000) return Results.BadRequest("Invalid file.");
    var outgoing = Path.Combine(FileSystem.AppDataDirectory, "CampusCalc", "Outgoing");
    Directory.CreateDirectory(outgoing);
    var path = Path.Combine(outgoing, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(upload.FileName));
    await using (var file = File.Create(path)) await upload.CopyToAsync(file);
    await service.SendFileAsync(chatId, path, upload.FileName);
    return Results.Ok();
}).DisableAntiforgery();
app.MapGet("/api/download/{id:guid}", (HttpContext c, Guid id) => Require(c, () =>
{
    var message = service.Messages.FirstOrDefault(item => item.Id == id && item.Kind == "file" &&
        item.SenderFingerprint != service.Fingerprint && item.LocalPath is not null);
    if (message?.LocalPath is null || !File.Exists(message.LocalPath)) return Results.NotFound();
    var received = Path.GetFullPath(Path.Combine(FileSystem.AppDataDirectory, "CampusCalc", "Received")) +
        Path.DirectorySeparatorChar;
    var full = Path.GetFullPath(message.LocalPath);
    if (!full.StartsWith(received, StringComparison.OrdinalIgnoreCase)) return Results.NotFound();
    return Results.File(full, "application/octet-stream", message.FileName ?? Path.GetFileName(full));
}));

app.Lifetime.ApplicationStopping.Register(() => service.DisposeAsync().AsTask().GetAwaiter().GetResult());
await app.RunAsync();

internal sealed record KeysRequest(List<string> Keys);
internal sealed record SetKeyRequest(List<string> First, List<string> Repeat);
internal sealed record AddPeerRequest(string Name, string Invite);
internal sealed record RenamePeerRequest(string Fingerprint, string Name);
internal sealed record FingerprintRequest(string Fingerprint);
internal sealed record ChatIdRequest(string ChatId);
internal sealed record ChatTextRequest(string ChatId, string Text);
internal sealed record NamedTargetsRequest(string Name, List<string> Targets);
internal sealed record OfferRequest(string Fingerprint, string FileId);
