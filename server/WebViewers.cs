using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

internal sealed class WebViewers : IDisposable
{
    private const string Cookie = "__Host-ClipItViewer";
    private static readonly TimeSpan Duration = TimeSpan.FromHours(12);
    private readonly MemoryCache sessions = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private sealed record Session(Guid Group, string Name);
    private sealed record Login(string Name, string Code);

    public void Map(WebApplication app, Func<string?, Group?> find, Func<Guid, Group?> lookup,
        Func<Guid, Group?, IResult> watch, Func<Guid, HttpContext, Func<Group?>, Task<IResult>> thumbnail)
    {
        Session? Read(HttpContext context) =>
            context.Request.Cookies.TryGetValue(Cookie, out var id) ? sessions.Get<Session>(id) : null;
        Group? Access(HttpContext context) => Read(context) is { } session ? lookup(session.Group) : null;

        var web = app.MapGroup("/web");
        web.MapPost("/session", (Login login, HttpContext context) =>
        {
            string? name = login.Name?.Trim();
            if (name is not { Length: > 0 and <= 64 }) return Results.BadRequest();
            var group = find(login.Code);
            if (group == null) return Results.Unauthorized();
            if (context.Request.Cookies.TryGetValue(Cookie, out var old)) sessions.Remove(old);
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            sessions.Set(id, new Session(group.Id, name), new MemoryCacheEntryOptions
            {
                Size = 1, AbsoluteExpirationRelativeToNow = Duration
            });
            context.Response.Cookies.Append(Cookie, id, Options());
            return Results.NoContent();
        });

        web.MapDelete("/session", (HttpContext context) =>
        {
            if (context.Request.Cookies.TryGetValue(Cookie, out var id)) sessions.Remove(id);
            context.Response.Cookies.Delete(Cookie, Options());
            return Results.NoContent();
        });

        web.MapGet("/clips", (HttpContext context) =>
        {
            var session = Read(context);
            if (session == null || lookup(session.Group) is not { } group) return Results.Unauthorized();
            return Results.Ok(new { group.Name, Viewer = session.Name, group.Clips });
        });
        web.MapGet("/clips/{clip:guid}", (Guid clip, HttpContext context) => watch(clip, Access(context)));
        web.MapGet("/clips/{clip:guid}/thumbnail", (Guid clip, HttpContext context) =>
            thumbnail(clip, context, () => Access(context)));
    }

    private static CookieOptions Options() => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = Duration
    };

    public void Dispose() => sessions.Dispose();
}
