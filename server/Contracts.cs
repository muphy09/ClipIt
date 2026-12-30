namespace ClipIt.Groups;

public record Invite(string Address, string Code);
public record Membership(string Address, Guid Group, string Name, string Token, string? InviteCode);
public record JoinRequest(string Member, string? GroupName);
public record SharedClip(Guid Id, string Title, string Member, DateTimeOffset Shared, long Size)
{
    public override string ToString() => $"{Title}   ·   {Member}   ·   {Shared.LocalDateTime:g}   ·   {Size / 1048576d:F1} MB";
}
