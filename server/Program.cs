using ClipIt.Groups;
using System.Security.Cryptography;
using System.Text.Json;

const long maxClip = 512L * 1024 * 1024;
const long quota = 50L * 1024 * 1024 * 1024;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxClip);
var app = builder.Build();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.CacheControl = "private, no-store";
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Content-Security-Policy"] = "default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
string root = Path.GetFullPath(Environment.GetEnvironmentVariable("CLIPIT_STORAGE") ?? "data");
Directory.CreateDirectory(root);
using var instance = File.Open(Path.Combine(root, "server.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
using var creator = new GroupCreator(Path.Combine(root, "creator.pub"));
var groups = new Dictionary<Guid, Group>();
foreach (string file in Directory.EnumerateFiles(root, "*.json"))
{
    Group group = JsonSerializer.Deserialize<Group>(File.ReadAllText(file))!;
    groups.Add(group.Id, group);
}
foreach (string file in Directory.EnumerateFiles(root, "*.part")) File.Delete(file);
// Recover an interrupted removal using the committed group metadata.
foreach (string file in Directory.EnumerateFiles(root, "*.mp4.removing"))
{
    string video = Path.ChangeExtension(file, null);
    if (!Guid.TryParse(Path.GetFileNameWithoutExtension(video), out var id)) continue;
    if (groups.Values.Any(group => group.Clips.Any(clip => clip.Id == id))) File.Move(file, video);
    else
    {
        File.Delete(file);
        File.Delete(Path.ChangeExtension(video, ".jpg"));
    }
}
var uploads = new SemaphoreSlim(1);
var thumbnails = new ClipThumbnails(root);
string Video(Guid id) => Path.Combine(root, id + ".mp4");
static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
static string Token(HttpContext context)
{
    string header = context.Request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
}
void Save(Group group)
{
    string file = Path.Combine(root, group.Id + ".json");
    File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(group));
    File.Move(file + ".tmp", file, true);
    groups[group.Id] = group;
}

Group? FindGroup(string? input)
{
    string? code = GroupCode.Parse(input);
    if (code == null) return null;
    lock (groups) return groups.Values.FirstOrDefault(group => GroupCode.Format(group.Invite) == code);
}

app.MapGet("/health", () => "ClipIt Groups");
app.MapPost("/creator/challenge", creator.Issue);
app.MapPost("/groups", (HttpContext context, JoinRequest request) =>
{
    string token = Token(context);
    string? member = request.Member?.Trim();
    string? name = request.GroupName?.Trim();
    if (!Profiles.Characters.Contains(request.Avatar) || !Profiles.Colors.Contains(request.Color)) return Results.BadRequest();
    if (member is not { Length: > 0 and <= 64 } || name is { Length: 0 or > 64 }) return Results.BadRequest();
    lock (groups)
    {
        bool create = name != null;
        if (create && !creator.Verify(context)) return Results.StatusCode(403);
        Group? group = create ? new(Guid.NewGuid(), name!, Secret(), [], []) :
            FindGroup(token) ?? groups.Values.FirstOrDefault(g => g.Invite == token);
        if (group == null) return Results.Unauthorized();
        string credential = Secret();
        var members = new Dictionary<string, string>(group.Members) { [credential] = member };
        var avatars = new Dictionary<string, string>(group.Avatars ?? []);
        if (request.Avatar != null) avatars[credential] = request.Avatar;
        var colors = new Dictionary<string, string>(group.Colors ?? []);
        if (request.Color != null) colors[credential] = request.Color;
        var seen = new Dictionary<string, long>(group.Seen ?? []) { [credential] = group.Sequence };
        Save(group with { Members = members, Avatars = avatars, Colors = colors, Seen = seen,
            Owner = create ? credential : group.Owner });
        return Results.Ok(new Membership("", group.Id, group.Name, credential, create ? GroupCode.Format(group.Invite) : null, create));
    }
});

Group? Access(Guid id, HttpContext context)
{
    lock (groups)
        return groups.TryGetValue(id, out var group) && group.Members.ContainsKey(Token(context)) ? group : null;
}

app.MapGet("/groups/{id:guid}/info", (Guid id, HttpContext context) =>
{
    lock (groups)
    {
        if (!groups.ContainsKey(id)) return Results.StatusCode(410);
        var group = Access(id, context);
        return group == null ? Results.Unauthorized() : Results.Ok(new GroupInfo(group.Name, group.Owner == Token(context), group.Members.Count, group.Clips.Length));
    }
});

app.MapPut("/groups/{id:guid}", (Guid id, RenameGroup request, HttpContext context) =>
{
    string? name = request.Name?.Trim();
    if (name is not { Length: > 0 and <= 64 }) return Results.BadRequest();
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        if (group.Owner != Token(context)) return Results.StatusCode(403);
        Save(group with { Name = name });
        return Results.NoContent();
    }
});

app.MapGet("/groups/{id:guid}", (Guid id, HttpContext context) =>
{
    var group = Access(id, context);
    if (group == null) return Results.Unauthorized();
    string token = Token(context);
    return Results.Ok(group.Clips.Select(item => item with
    {
        CanManage = group.CanManage(item.Id, token),
        IsUploader = group.Uploaders?.GetValueOrDefault(item.Id) == token
    }));
});

app.MapGet("/groups/{id:guid}/unseen", (Guid id, HttpContext context) =>
{
    var group = Access(id, context);
    if (group == null) return Results.Unauthorized();
    string token = Token(context);
    long seen = group.Seen?.GetValueOrDefault(token) ?? 0;
    return Results.Ok(group.Clips.Count(item => item.Sequence > seen && group.Uploaders?.GetValueOrDefault(item.Id) != token));
});

app.MapPost("/groups/{id:guid}/seen", (Guid id, HttpContext context) =>
{
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        string token = Token(context);
        if ((group.Seen?.GetValueOrDefault(token) ?? 0) < group.Sequence)
        {
            var seen = new Dictionary<string, long>(group.Seen ?? []) { [token] = group.Sequence };
            Save(group with { Seen = seen });
        }
        return Results.NoContent();
    }
});

// Earlier servers didn't identify the creator. Only the host can assign an
// owner to those groups, once, without trusting a display name or invite code.
app.MapPost("/groups/{id:guid}/owner", (Guid id, HttpContext context) =>
{
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        if (!creator.Verify(context)) return Results.StatusCode(403);
        if (group.Owner != null) return Results.Conflict();
        Save(group with { Owner = Token(context) });
        return Results.NoContent();
    }
});

app.MapGet("/groups/{id:guid}/members", (Guid id, HttpContext context) =>
{
    var group = Access(id, context);
    if (group == null) return Results.Unauthorized();
    string token = Token(context);
    return Results.Ok(group.Members.Select(pair => new GroupMember(pair.Value, pair.Key == token,
            group.Avatar(pair.Key), group.Color(pair.Key), pair.Key == group.Owner))
        .OrderByDescending(member => member.IsSelf).ThenBy(member => member.Name));
});

app.MapPut("/groups/{id:guid}/members/me", (Guid id, Identity identity, HttpContext context) =>
{
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        string? name = identity.Name?.Trim();
        if (name is not { Length: > 0 and <= 64 } ||
            !Profiles.Characters.Contains(identity.Avatar) || !Profiles.Colors.Contains(identity.Color))
            return Results.BadRequest();
        string token = Token(context);
        var members = new Dictionary<string, string>(group.Members) { [token] = name };
        var avatars = new Dictionary<string, string>(group.Avatars ?? []) { [token] = identity.Avatar };
        var colors = new Dictionary<string, string>(group.Colors ?? []) { [token] = identity.Color };
        var clips = group.Clips.Select(clip => group.Uploaders?.GetValueOrDefault(clip.Id) == token
            ? clip with { Member = name, Avatar = identity.Avatar, Color = identity.Color }
            : clip).ToArray();
        Save(group with { Members = members, Avatars = avatars, Colors = colors, Clips = clips });
        return Results.NoContent();
    }
});

app.MapDelete("/groups/{id:guid}/members/me", (Guid id, HttpContext context) =>
{
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        var members = new Dictionary<string, string>(group.Members);
        members.Remove(Token(context));
        var avatars = new Dictionary<string, string>(group.Avatars ?? []);
        avatars.Remove(Token(context));
        var colors = new Dictionary<string, string>(group.Colors ?? []);
        colors.Remove(Token(context));
        var seen = new Dictionary<string, long>(group.Seen ?? []);
        seen.Remove(Token(context));
        Save(group with { Members = members, Avatars = avatars, Colors = colors, Seen = seen });
        return Results.NoContent();
    }
});

async Task<IResult> Thumbnail(Guid clip, HttpContext context, Func<Group?> access)
{
    var group = access();
    if (group == null) return Results.Unauthorized();
    if (!group.Clips.Any(item => item.Id == clip)) return Results.NotFound();
    var path = await thumbnails.Get(clip, Video(clip), context.RequestAborted);
    if (access() is not { } latest) return Results.Unauthorized();
    if (!latest.Clips.Any(item => item.Id == clip)) return Results.NotFound();
    return path == null ? Results.NotFound() : Results.File(path, "image/jpeg");
}

IResult Watch(Guid clip, Group? group)
{
    if (group == null) return Results.Unauthorized();
    return group.Clips.Any(item => item.Id == clip)
        ? Results.File(Video(clip), "video/mp4", enableRangeProcessing: true)
        : Results.NotFound();
}

app.MapGet("/groups/{id:guid}/{clip:guid}/thumbnail", (Guid id, Guid clip, HttpContext context) =>
    Thumbnail(clip, context, () => Access(id, context)));
app.MapGet("/groups/{id:guid}/{clip:guid}", (Guid id, Guid clip, HttpContext context) =>
    Watch(clip, Access(id, context)));

using var viewers = new WebViewers();
viewers.Map(app, FindGroup, id =>
{
    lock (groups) return groups.GetValueOrDefault(id);
}, Watch, Thumbnail);

app.MapPut("/groups/{id:guid}/{clip:guid}", (Guid id, Guid clip, RenameClip request, HttpContext context) =>
{
    string? title = request.Title?.Trim();
    if (title is not { Length: > 0 and <= 200 }) return Results.BadRequest();
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        if (!group.Clips.Any(item => item.Id == clip)) return Results.NotFound();
        if (!group.CanManage(clip, Token(context))) return Results.StatusCode(403);
        Save(group with { Clips = group.Clips.Select(item => item.Id == clip ? item with { Title = title } : item).ToArray() });
        return Results.NoContent();
    }
});

// The same removal transaction handles an individual clip or the whole group.
// Startup recovers staged files using the committed group metadata.
async Task<IResult> Remove(Guid id, Guid? clip, HttpContext context)
{
    if (Access(id, context) == null) return Results.Unauthorized();
    await uploads.WaitAsync(context.RequestAborted);
    try
    {
        Guid[] removed;
        lock (groups)
        {
            var group = Access(id, context);
            if (group == null) return Results.Unauthorized();
            string token = Token(context);
            if (clip is Guid clipId)
            {
                if (!group.Clips.Any(item => item.Id == clipId)) return Results.NotFound();
                if (!group.CanManage(clipId, token)) return Results.StatusCode(403);
                removed = [clipId];
            }
            else
            {
                if (group.Owner != token) return Results.StatusCode(403);
                removed = group.Clips.Select(item => item.Id).ToArray();
            }
            var staged = new List<string>();
            try
            {
                foreach (var item in removed)
                {
                    string video = Video(item);
                    File.Move(video, video + ".removing");
                    staged.Add(video);
                }
                if (clip is Guid single)
                {
                    var uploaders = new Dictionary<Guid, string>(group.Uploaders ?? []);
                    uploaders.Remove(single);
                    Save(group with { Clips = group.Clips.Where(item => item.Id != single).ToArray(), Uploaders = uploaders });
                }
                else
                {
                    File.Delete(Path.Combine(root, id + ".json"));
                    groups.Remove(id);
                }
            }
            catch
            {
                foreach (string video in staged) File.Move(video + ".removing", video);
                throw;
            }
        }
        foreach (var item in removed)
        {
            try
            {
                await thumbnails.Remove(item);
                File.Delete(Video(item) + ".removing");
            }
            catch (IOException ex) { app.Logger.LogWarning(ex, "Deferred clip cleanup until restart"); }
        }
        return Results.NoContent();
    }
    finally { uploads.Release(); }
}

app.MapDelete("/groups/{id:guid}/{clip:guid}", (Guid id, Guid clip, HttpContext context) => Remove(id, clip, context));
app.MapDelete("/groups/{id:guid}", (Guid id, HttpContext context) => Remove(id, null, context));

app.MapPost("/groups/{id:guid}/{clip:guid}", async (Guid id, Guid clip, string title, string? game, HttpContext context) =>
{
    if (Access(id, context) == null) return Results.Unauthorized();
    title = title.Trim();
    game = string.IsNullOrWhiteSpace(game) ? null : game.Trim();
    if (title.Length is < 1 or > 200 || game?.Length > 255 || context.Request.ContentLength is not (> 0 and <= maxClip))
        return Results.BadRequest();
    long size = context.Request.ContentLength.Value;
    await uploads.WaitAsync(context.RequestAborted);
    string temp = Video(clip) + ".part";
    try
    {
        if (File.Exists(Video(clip))) return Results.Conflict();
        if (Directory.EnumerateFiles(root, "*.mp4").Sum(path => new FileInfo(path).Length) + size > quota)
            return Results.StatusCode(507);
        await using (var stream = File.Create(temp))
        {
            await context.Request.Body.CopyToAsync(stream, context.RequestAborted);
            if (stream.Length != size) return Results.BadRequest();
        }
        lock (groups)
        {
            var group = Access(id, context);
            if (group == null) return Results.Unauthorized();
            string credential = Token(context);
            var item = new SharedClip(clip, title, group.Members[credential], DateTimeOffset.UtcNow, size,
                group.Avatar(credential), group.Color(credential), group.Sequence + 1, Game: game);
            var uploaders = new Dictionary<Guid, string>(group.Uploaders ?? []) { [clip] = credential };
            File.Move(temp, Video(clip));
            try { Save(group with { Clips = [item, .. group.Clips], Uploaders = uploaders, Sequence = item.Sequence }); }
            catch { File.Delete(Video(clip)); throw; }
            return Results.Ok(item with { CanManage = true, IsUploader = true });
        }
    }
    finally
    {
        try { File.Delete(temp); }
        finally { uploads.Release(); }
    }
});
app.Run();

record Group(Guid Id, string Name, string Invite, Dictionary<string, string> Members, SharedClip[] Clips,
    Dictionary<string, string>? Avatars = null, Dictionary<string, string>? Colors = null,
    string? Owner = null, Dictionary<Guid, string>? Uploaders = null,
    long Sequence = 0, Dictionary<string, long>? Seen = null)
{
    public bool CanManage(Guid clip, string token) => Owner == token || Uploaders?.GetValueOrDefault(clip) == token;
    public string? Avatar(string credential) => Avatars?.GetValueOrDefault(credential);
    public string? Color(string credential) => Colors?.GetValueOrDefault(credential);
}
