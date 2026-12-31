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
    if (group.Discussions?.Values.Any(activity => activity.Comments.Any(entry => entry.Id == Guid.Empty)) == true)
    {
        var discussions = group.Discussions.ToDictionary(pair => pair.Key, pair => pair.Value with
        {
            Comments = pair.Value.Comments.Select(entry => entry.Id == Guid.Empty
                ? entry with { Id = Guid.NewGuid() } : entry).ToArray()
        });
        Save(group with { Discussions = discussions });
    }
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
    string token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
    return token.StartsWith("web-", StringComparison.Ordinal) ? "" : token;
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
        if (group.NameTaken(member)) return Results.Conflict();
        string credential = Secret();
        var members = new Dictionary<string, string>(group.Members) { [credential] = member };
        var avatars = new Dictionary<string, string>(group.Avatars ?? []);
        if (request.Avatar != null) avatars[credential] = request.Avatar;
        var colors = new Dictionary<string, string>(group.Colors ?? []);
        if (request.Color != null) colors[credential] = request.Color;
        var seen = new Dictionary<string, long>(group.Seen ?? []) { [credential] = group.Sequence };
        group = group with { Members = members, Avatars = avatars, Colors = colors, Seen = seen,
            Owner = create ? credential : group.Owner };
        Save(group);
        return Results.Ok(new Membership("", group.Id, group.Name, credential, create ? GroupCode.Format(group.Invite) : null,
            create, group.ActiveMembers().Count(), group.Clips.Length));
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
        return group == null ? Results.Unauthorized() : Results.Ok(new GroupInfo(group.Name, group.Owner == Token(context),
            group.ActiveMembers().Count(), group.Clips.Length, group.FolderList(Token(context))));
    }
});

const string foldersPath = "/groups/{id:guid}/folders";
const string folderPath = foldersPath + "/{folder:guid}";
app.MapPost(foldersPath, (Guid id, NewFolder request, HttpContext context) =>
{
    string? name = request.Name?.Trim();
    if (name is not { Length: > 0 and <= 64 } || name.Any(char.IsControl)) return Results.BadRequest();
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        var folders = group.Folders ?? [];
        if (folders.Any(folder => Group.SameName(folder.Name, name))) return Results.Conflict();
        var created = new StoredFolder(Guid.NewGuid(), name, Token(context), []);
        return SaveFolders(group, [.. folders, created], context);
    }
});

app.MapDelete(folderPath, (Guid id, Guid folder, HttpContext context) =>
{
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        var target = group.Folders?.FirstOrDefault(item => item.Id == folder);
        if (target == null) return Results.Ok(group.FolderList(Token(context)));
        if (!target.CanDelete(group, Token(context))) return Results.StatusCode(403);
        return SaveFolders(group, group.Folders!.Where(item => item.Id != folder).ToArray(), context);
    }
});

app.MapPut(folderPath + "/{clip:guid}", (Guid id, Guid folder, Guid clip, HttpContext context) =>
    ChangeFolderClip(id, folder, clip, context, add: true));
app.MapDelete(folderPath + "/{clip:guid}", (Guid id, Guid folder, Guid clip, HttpContext context) =>
    ChangeFolderClip(id, folder, clip, context, add: false));

IResult ChangeFolderClip(Guid id, Guid folder, Guid clip, HttpContext context, bool add)
{
    lock (groups)
    {
        var group = Access(id, context);
        if (group == null) return Results.Unauthorized();
        var target = group.Folders?.FirstOrDefault(item => item.Id == folder);
        if (target == null || !group.Clips.Any(item => item.Id == clip)) return Results.NotFound();
        if (target.Clips.Contains(clip) == add) return Results.Ok(group.FolderList(Token(context)));
        var updated = target with { Clips = add ? [.. target.Clips, clip] : target.Clips.Where(id => id != clip).ToArray() };
        return SaveFolders(group, group.Folders!.Select(item => item.Id == folder ? updated : item).ToArray(), context);
    }
}

IResult SaveFolders(Group group, StoredFolder[] folders, HttpContext context)
{
    var updated = group with { Folders = folders };
    Save(updated);
    return Results.Ok(updated.FolderList(Token(context)));
}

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
    return Results.Ok(group.Feed(Token(context)));
});

IResult Discussion(Guid id, Guid clip, string token, ClipLike? like = null, NewComment? comment = null, Guid? deleteId = null)
{
    lock (groups)
    {
        if (!groups.TryGetValue(id, out var group) || !group.Members.ContainsKey(token))
            return Results.Unauthorized();
        if (!group.Clips.Any(item => item.Id == clip)) return Results.NotFound();
        var activity = group.Activity(clip);
        bool changed = false;
        if (like != null)
        {
            var likes = new HashSet<string>(activity.Likes);
            // A matching display name can never remove another credential's reaction.
            if (like.Liked && !group.HasLike(activity, token)) changed = likes.Add(token);
            if (!like.Liked) changed = likes.Remove(token);
            if (changed) activity = activity with { Likes = likes };
        }
        if (deleteId != null)
        {
            var remaining = activity.Comments.Where(entry => entry.Id != deleteId || entry.Author != token).ToArray();
            if (remaining.Length == activity.Comments.Length) return Results.NotFound();
            activity = activity with { Comments = remaining };
            changed = true;
        }
        if (comment != null)
        {
            string? text = comment.Text?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > 1000) return Results.BadRequest();
            var entry = new StoredComment(token, group.Members[token], text, DateTimeOffset.UtcNow, group.Color(token), Guid.NewGuid());
            activity = activity with { Comments = [.. activity.Comments, entry] };
            changed = true;
        }
        if (changed)
        {
            var discussions = new Dictionary<Guid, ClipActivity>(group.Discussions ?? []) { [clip] = activity };
            Save(group with { Discussions = discussions });
        }
        bool liked = group.HasLike(activity, token);
        return Results.Ok(new ClipDiscussion(
            group.LikedNames(activity).Order().ToArray(),
            liked,
            activity.Comments.Select(entry => new ClipComment(
                group.Members.GetValueOrDefault(entry.Author, entry.Name), entry.Text, entry.Posted,
                group.Color(entry.Author) ?? entry.Color, entry.Author == token ? entry.Id : null)).ToArray(),
            liked && !activity.Likes.Contains(token)));
    }
}

const string discussionPath = "/groups/{id:guid}/{clip:guid}/discussion";
app.MapGet(discussionPath, (Guid id, Guid clip, HttpContext context) => Discussion(id, clip, Token(context)));
app.MapPut(discussionPath, (Guid id, Guid clip, HttpContext context, ClipLike like) => Discussion(id, clip, Token(context), like));
app.MapDelete(discussionPath + "/{commentId:guid}", (Guid id, Guid clip, Guid commentId, HttpContext context) =>
    Discussion(id, clip, Token(context), deleteId: commentId));
app.MapPost(discussionPath, (Guid id, Guid clip, HttpContext context, NewComment comment) => Discussion(id, clip, Token(context), comment: comment));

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
    return Results.Ok(group.ActiveMembers(token).Select(pair => new GroupMember(pair.Value, pair.Key == token,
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
        if (group.NameTaken(name, token)) return Results.Conflict();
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
        var discussions = group.Discussions?.ToDictionary(pair => pair.Key, pair => pair.Value with
        {
            Likes = pair.Value.Likes.Where(member => member != Token(context)).ToHashSet(),
            Comments = pair.Value.Comments.Select(entry => entry.Author == Token(context)
                ? entry with { Color = group.Color(entry.Author) ?? entry.Color }
                : entry).ToArray()
        });
        var browsers = group.Browsers?.Where(pair => pair.Value.Member != Token(context)).ToDictionary();
        Save(group with { Members = members, Avatars = avatars, Colors = colors, Seen = seen,
            Discussions = discussions, Browsers = browsers });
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

bool SetBrowser(Guid groupId, string hash, string? name)
{
    lock (groups)
    {
        if (!groups.TryGetValue(groupId, out var group)) return false;
        var browsers = new Dictionary<string, WebBrowser>(group.Browsers ?? []);
        if (name == null)
        {
            if (!browsers.Remove(hash)) return false;
        }
        else
        {
            var matches = group.DesktopMembers().Where(pair => Group.SameName(pair.Value, name)).ToArray();
            if (matches.Length != 1) return false;
            browsers[hash] = new WebBrowser(matches[0].Key);
        }
        Save(group with { Browsers = browsers });
        return true;
    }
}

WebViewers.Map(app, FindGroup, id =>
{
    lock (groups) return groups.GetValueOrDefault(id);
}, Watch, Thumbnail, Discussion, SetBrowser);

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
IResult Remove(Guid id, Guid? clip, HttpContext context)
{
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    var requestId = Guid.TryParseExact(context.Request.Headers["X-ClipIt-Removal"], "N", out var request)
        ? request.ToString("N") : context.TraceIdentifier;
    app.Logger.LogInformation("Group removal {RequestId} received", requestId);
    // Uploads write into a private .part file. Only their final commit needs the group lock.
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
                var discussions = new Dictionary<Guid, ClipActivity>(group.Discussions ?? []);
                discussions.Remove(single);
                Save(group with { Clips = group.Clips.Where(item => item.Id != single).ToArray(),
                    Uploaders = uploaders, Discussions = discussions,
                    Folders = group.Folders?.Select(folder => folder.Without(single)).ToArray() });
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
    app.Logger.LogInformation("Group removal {RequestId} committed in {Elapsed} ms", requestId, elapsed.ElapsedMilliseconds);
    // The metadata commit is the point of deletion. Don't delay the response
    // for unrelated thumbnail jobs. Startup recovers any remaining staged files.
    context.Response.OnCompleted(async () =>
    {
        foreach (var item in removed)
        {
            try
            {
                await thumbnails.Remove(item);
                File.Delete(Video(item) + ".removing");
            }
            catch (IOException ex) { app.Logger.LogWarning(ex, "Deferred clip cleanup until restart"); }
        }
    });
    return Results.NoContent();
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
        lock (groups)
        {
            if (File.Exists(Video(clip)) || File.Exists(Video(clip) + ".removing")) return Results.Conflict();
        }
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

record StoredComment(string Author, string Name, string Text, DateTimeOffset Posted, string? Color = null, Guid Id = default);
record WebBrowser(string Member);
record ClipActivity(HashSet<string> Likes, StoredComment[] Comments);

record StoredFolder(Guid Id, string Name, string Creator, Guid[] Clips)
{
    public bool CanDelete(Group group, string token) => Creator == token || group.Owner == token;
    public StoredFolder Without(Guid clip) => this with { Clips = Clips.Where(id => id != clip).ToArray() };
}

record Group(Guid Id, string Name, string Invite, Dictionary<string, string> Members, SharedClip[] Clips,
    Dictionary<string, string>? Avatars = null, Dictionary<string, string>? Colors = null,
    string? Owner = null, Dictionary<Guid, string>? Uploaders = null,
    long Sequence = 0, Dictionary<string, long>? Seen = null, Dictionary<Guid, ClipActivity>? Discussions = null,
    Dictionary<string, WebBrowser>? Browsers = null, StoredFolder[]? Folders = null)
{
    public GroupFolder[] FolderList(string token) => (Folders ?? [])
        .Select(folder => new GroupFolder(folder.Id, folder.Name, folder.Clips, folder.CanDelete(this, token)))
        .ToArray();

    private static readonly ClipActivity Empty = new([], []);
    public static bool SameName(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    public bool NameTaken(string name, string? exclude = null) =>
        DesktopMembers().Any(member => member.Key != exclude && SameName(member.Value, name));
    public IEnumerable<KeyValuePair<string, string>> DesktopMembers() =>
        Members.Where(pair => !pair.Key.StartsWith("web-", StringComparison.Ordinal));
    public IEnumerable<KeyValuePair<string, string>> ActiveMembers(string? self = null)
    {
        // Historical browser profiles retain their comments but do not count as group members.
        return DesktopMembers().OrderByDescending(pair => pair.Key == self)
            .ThenByDescending(pair => pair.Key == Owner)
            .DistinctBy(pair => pair.Value.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public IEnumerable<string> LikedNames(ClipActivity activity) =>
        activity.Likes.Select(member => Members[member].Trim()).Distinct(StringComparer.OrdinalIgnoreCase);

    public bool HasLike(ClipActivity activity, string token) =>
        LikedNames(activity).Contains(Members[token].Trim(), StringComparer.OrdinalIgnoreCase);

    public IEnumerable<SharedClip> Feed(string token) => Clips.Select(item =>
    {
        var activity = Activity(item.Id);
        var names = LikedNames(activity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool liked = names.Contains(Members[token].Trim());
        return item with
        {
            CanManage = CanManage(item.Id, token),
            IsUploader = Uploaders?.GetValueOrDefault(item.Id) == token,
            LikeCount = names.Count,
            Liked = liked,
            LikeLocked = liked && !activity.Likes.Contains(token),
            CommentCount = activity.Comments.Length
        };
    });
    public ClipActivity Activity(Guid clip) => Discussions?.GetValueOrDefault(clip) ?? Empty;
    public bool CanManage(Guid clip, string token) => Owner == token || Uploaders?.GetValueOrDefault(clip) == token;
    public string? Avatar(string credential) => Avatars?.GetValueOrDefault(credential);
    public string? Color(string credential) => Colors?.GetValueOrDefault(credential);
}
