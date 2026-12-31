using System.Security.Cryptography;
using ClipIt.Groups;

internal static class WebViewers
{
    private const string Cookie = "__Host-ClipItViewer";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(400);
    private sealed record Session(Guid Group, string Member);
    private sealed record Login(string Name, string Code);

    public static void Map(WebApplication app, Func<string?, Group?> find, Func<Guid, Group?> lookup,
        Func<Guid, Group?, IResult> watch, Func<Guid, HttpContext, Func<Group?>, Task<IResult>> thumbnail,
        Func<Guid, Guid, string, ClipLike?, NewComment?, Guid?, IResult> discussion,
        Func<Guid, string, string?, bool> setBrowser)
    {
        Session? Read(HttpContext context)
        {
            if (ReadCookie(context) is not { } key || lookup(key.Group) is not { } group ||
                group.Browsers?.GetValueOrDefault(key.Hash) is not { } browser ||
                browser.Member.StartsWith("web-", StringComparison.Ordinal) || !group.Members.ContainsKey(browser.Member)) return null;
            return new Session(group.Id, browser.Member);
        }

        Group? Access(HttpContext context) => Read(context) is { } session ? lookup(session.Group) : null;
        var web = app.MapGroup("/web");

        void Revoke(HttpContext context)
        {
            if (ReadCookie(context) is { } old) setBrowser(old.Group, old.Hash, null);
        }

        web.MapPost("/session", async (HttpContext context) =>
        {
            bool form = context.Request.HasFormContentType;
            Login? login;
            if (form)
            {
                if (context.Request.Headers["Sec-Fetch-Site"] is var site && site.Count > 0 && site != "same-origin")
                    return Results.StatusCode(403);
                var fields = await context.Request.ReadFormAsync();
                login = new Login(fields["username"].ToString(), fields["password"].ToString());
            }
            else if (context.Request.HasJsonContentType())
                login = await context.Request.ReadFromJsonAsync<Login>();
            else return Results.BadRequest();
            string? name = login?.Name?.Trim();
            if (name is not { Length: > 0 and <= 64 }) return Results.BadRequest();
            var group = find(login!.Code);
            if (group == null) return form ? Results.Redirect("/?login=invalid") : Results.Unauthorized();
            string id = group.Id.ToString("N") + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (!setBrowser(group.Id, Hash(id), name))
                return form ? Results.Redirect("/?login=invalid") : Results.Unauthorized();

            Revoke(context);
            context.Response.Cookies.Append(Cookie, id, Options());
            return form ? Results.Redirect("/") : Results.NoContent();
        });

        web.MapDelete("/session", (HttpContext context) =>
        {
            Revoke(context);
            context.Response.Cookies.Delete(Cookie, Options());
            return Results.NoContent();
        });

        web.MapGet("/clips", (HttpContext context) =>
        {
            var session = Read(context);
            if (session == null || lookup(session.Group) is not { } group ||
                !group.Members.TryGetValue(session.Member, out var viewer)) return Results.Unauthorized();
            // Browsers cap persistent cookies. Refresh the cookie on every visit, while the server grant stays valid until revoked.
            context.Response.Cookies.Append(Cookie, context.Request.Cookies[Cookie]!, Options());
            return Results.Ok(new { group.Name, Viewer = viewer, CanInteract = true,
                Clips = group.Feed(session.Member).Select(clip => clip with { CanManage = false, IsUploader = false }) });
        });
        IResult Discuss(Guid clip, HttpContext context, ClipLike? like = null, NewComment? comment = null, Guid? deleteId = null)
        {
            var session = Read(context);
            return session == null ? Results.Unauthorized() : discussion(session.Group, clip, session.Member, like, comment, deleteId);
        }
        const string path = "/clips/{clip:guid}/discussion";
        web.MapGet(path, (Guid clip, HttpContext context) => Discuss(clip, context));
        web.MapPut(path, (Guid clip, HttpContext context, ClipLike like) => Discuss(clip, context, like));
        web.MapDelete(path + "/{commentId:guid}", (Guid clip, Guid commentId, HttpContext context) =>
            Discuss(clip, context, deleteId: commentId));
        web.MapPost(path, (Guid clip, HttpContext context, NewComment comment) => Discuss(clip, context, comment: comment));
        web.MapGet("/clips/{clip:guid}", (Guid clip, HttpContext context) => watch(clip, Access(context)));
        web.MapGet("/clips/{clip:guid}/thumbnail", (Guid clip, HttpContext context) =>
            thumbnail(clip, context, () => Access(context)));
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(value)));

    private static (Guid Group, string Hash)? ReadCookie(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(Cookie, out string? value) || value.Length != 97 ||
            value[32] != '.' || !Guid.TryParseExact(value[..32], "N", out var group)) return null;
        return (group, Hash(value));
    }

    private static CookieOptions Options() => new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = CookieLifetime
    };
}
