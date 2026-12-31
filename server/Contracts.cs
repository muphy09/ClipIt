namespace ClipIt.Groups;

public record Invite(string Address, string Code);
public static class GroupCode
{
    public const string PublicServer = "https://clips.bkummer.com";

    // Use the first 80 random bits of the existing invite so older groups work too.
    public static string Format(string invite)
    {
        string code = invite.Replace("-", "").ToUpperInvariant();
        return string.Join("-", Enumerable.Range(0, 5).Select(i => code.Substring(i * 4, 4)));
    }

    public static string? Parse(string? input)
    {
        string code = (input ?? "").Replace("-", "").Replace(" ", "").ToUpperInvariant();
        return code.Length == 20 && code.All(char.IsAsciiHexDigit) ? Format(code) : null;
    }
}
public record Membership(string Address, Guid Group, string Name, string Token, string? InviteCode, bool IsOwner = false,
    int? MemberCount = null, int? ClipCount = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int UnseenCount { get; init; }

    public string MembersLabel => MemberCount == 1 ? "1 member" : $"{MemberCount?.ToString() ?? "–"} members";
    public string ClipsLabel => ClipCount == 1 ? "1 clip" : $"{ClipCount?.ToString() ?? "–"} clips";
}
public record GroupInfo(string Name, bool IsOwner, int? MemberCount = null, int? ClipCount = null,
    GroupFolder[]? Folders = null);
public record NewFolder(string Name);
public record GroupFolder(Guid Id, string Name, Guid[] Clips, bool CanDelete)
{
    public string ClipsLabel => Clips.Length == 1 ? "1 clip" : $"{Clips.Length} clips";
}
public record RenameGroup(string Name);
public static class Profiles
{
    public static IReadOnlyList<string> Characters { get; } =
        ["Fox", "Astronaut", "Dragon", "Cat", "Axolotl", "Robot", "Owl", "Ghost", "Bear", "Eagle"];
    public static IReadOnlyList<string> Colors { get; } =
        ["#FF974C", "#B4A7FF", "#86DB82", "#FFD559", "#FF99B9", "#75D7FA", "#F2C39B", "#CB93FA", "#E99F75", "#89E5D1"];
}

public record GroupMember(string Name, bool IsSelf, string? Avatar = null, string? Color = null, bool IsOwner = false);
public record JoinRequest(string Member, string? GroupName, string? Avatar = null, string? Color = null);
public record Identity(string Name, string Avatar, string Color);
public record RenameClip(string Title);
public record ClipLike(bool Liked);
public record NewComment(string Text);
public record ClipComment(string Member, string Text, DateTimeOffset Posted, string? Color = null,
    Guid? DeleteId = null);
public record ClipDiscussion(string[] LikedBy, bool Liked, ClipComment[] Comments, bool LikeLocked = false);
public record SharedClip(Guid Id, string Title, string Member, DateTimeOffset Shared, long Size,
    string? Avatar = null, string? Color = null, long Sequence = 0, bool CanManage = false, string? Game = null, bool? IsUploader = null)
{
    public int LikeCount { get; init; }
    public bool Liked { get; init; }
    public bool LikeLocked { get; init; }
    public int CommentCount { get; init; }
    public override string ToString() => $"{Title}   ·   {Member}   ·   {Shared.LocalDateTime:g}   ·   {Size / 1048576d:F1} MB";
}
