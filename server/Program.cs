using ClipIt.Groups;
using System.Security.Cryptography;
using System.Text.Json;

const long maxClip = 512L * 1024 * 1024;
const long quota = 50L * 1024 * 1024 * 1024;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxClip);
var app = builder.Build();
string root = Path.GetFullPath(Environment.GetEnvironmentVariable("CLIPIT_STORAGE") ?? "data");
Directory.CreateDirectory(root);
using var instance = File.Open(Path.Combine(root, "server.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
string keyFile = Path.Combine(root, "host.key");
if (!File.Exists(keyFile)) File.WriteAllText(keyFile, Secret());
string hostKey = File.ReadAllText(keyFile).Trim();
var groups = new Dictionary<Guid, Group>();
foreach (string file in Directory.EnumerateFiles(root, "*.json"))
{
    Group group = JsonSerializer.Deserialize<Group>(File.ReadAllText(file))!;
    groups.Add(group.Id, group);
}
foreach (string file in Directory.EnumerateFiles(root, "*.part")) File.Delete(file);
var uploads = new SemaphoreSlim(1);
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

app.MapGet("/health", () => "ClipIt Groups");
app.MapPost("/groups", (HttpContext context, JoinRequest request) =>
{
    string token = Token(context);
    string? member = request.Member?.Trim();
    string? name = request.GroupName?.Trim();
    if (member is not { Length: > 0 and <= 64 } || name is { Length: 0 or > 64 }) return Results.BadRequest();
    lock (groups)
    {
        bool create = name != null;
        if (create && token != hostKey) return Results.Unauthorized();
        Group? group = create ? new(Guid.NewGuid(), name!, Secret(), [], []) :
            groups.Values.FirstOrDefault(g => g.Invite == token);
        if (group == null) return Results.Unauthorized();
        string credential = Secret();
        var members = new Dictionary<string, string>(group.Members) { [credential] = member };
        Save(group with { Members = members });
        return Results.Ok(new Membership("", group.Id, group.Name, credential, create ? group.Invite : null));
    }
});

Group? Access(Guid id, HttpContext context)
{
    lock (groups)
        return groups.TryGetValue(id, out var group) && group.Members.ContainsKey(Token(context)) ? group : null;
}

app.MapGet("/groups/{id:guid}", (Guid id, HttpContext context) =>
    Access(id, context) is { } group ? Results.Ok(group.Clips) : Results.Unauthorized());

app.MapGet("/groups/{id:guid}/{clip:guid}", (Guid id, Guid clip, HttpContext context) =>
{
    var group = Access(id, context);
    if (group == null) return Results.Unauthorized();
    return group.Clips.Any(item => item.Id == clip)
        ? Results.File(Video(clip), "video/mp4", enableRangeProcessing: true)
        : Results.NotFound();
});

app.MapPost("/groups/{id:guid}/{clip:guid}", async (Guid id, Guid clip, string title, HttpContext context) =>
{
    if (Access(id, context) == null) return Results.Unauthorized();
    if (title.Length is < 1 or > 200 || context.Request.ContentLength is not (> 0 and <= maxClip))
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
            var item = new SharedClip(clip, title, group.Members[Token(context)], DateTimeOffset.UtcNow, size);
            File.Move(temp, Video(clip));
            try { Save(group with { Clips = [item, .. group.Clips] }); }
            catch { File.Delete(Video(clip)); throw; }
            return Results.Ok(item);
        }
    }
    finally
    {
        try { File.Delete(temp); }
        finally { uploads.Release(); }
    }
});
app.Run();

record Group(Guid Id, string Name, string Invite, Dictionary<string, string> Members, SharedClip[] Clips);
