using ClipIt.Groups;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Wpf = System.Windows;
using C = System.Windows.Controls;

namespace ClipIt;

public partial class GroupsWindow : Wpf.Window
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromMinutes(15) };

    private readonly string? path;
    private readonly string file = Path.Combine(Settings.DataDirectory, "groups.json");
    private readonly List<Membership> memberships = [];
    private CancellationTokenSource? operation;
    private Membership? Current => GroupsList.SelectedItem as Membership;

    public GroupsWindow(string? clip)
    {
        InitializeComponent();
        path = clip;
        Member.Text = Environment.UserName;
        ShareButton.IsEnabled = path != null;
        Status.Text = path == null ? "Right-click a library clip to share it." : Path.GetFileName(path);
        try
        {
            if (File.Exists(file))
                memberships.AddRange(JsonSerializer.Deserialize<Membership[]>(File.ReadAllText(file)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Status.Text = ex.Message;
            Setup.IsEnabled = false;
        }
        Setup.IsExpanded = memberships.Count == 0;
        GroupsList.ItemsSource = memberships;
        GroupsList.SelectedIndex = memberships.Count == 0 ? -1 : 0;
        CopyInvite.IsEnabled = Current?.InviteCode != null;
        Closed += (_, _) => operation?.Cancel();
    }

    private static string Server(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new FormatException("Enter a server address without a path.");
        if (uri.Scheme == "https") return uri.GetLeftPart(UriPartial.Authority);
        if (uri.Scheme == "http" && IPAddress.TryParse(uri.Host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            if (bytes.Length == 4 && (bytes[0] is 10 or 127 ||
                bytes[0] == 192 && bytes[1] == 168 ||
                bytes[0] == 172 && bytes[1] is >= 16 and <= 31))
                return uri.GetLeftPart(UriPartial.Authority);
        }
        throw new FormatException("Use HTTPS or a private IPv4 address for local testing.");
    }

    private static async Task<HttpResponseMessage> Send(string url, string credential, CancellationToken token, HttpContent? body = null)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url)
        {
            Content = body
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new IOException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Check your invite or host key.",
            HttpStatusCode.RequestEntityTooLarge => "This server accepts clips up to 512 MB.",
            HttpStatusCode.InsufficientStorage => "The server storage limit has been reached.",
            _ => $"Server returned HTTP {(int)response.StatusCode}."
        });
    }

    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (operation != null) return;
        using var source = new CancellationTokenSource();
        operation = source;
        GroupsList.IsEnabled = Setup.IsEnabled = false;
        Status.Text = "Connecting…";
        try { await action(source.Token); }
        catch (OperationCanceledException) { Status.Text = source.IsCancellationRequested ? "Canceled." : "Connection timed out."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            operation = null;
            GroupsList.IsEnabled = Setup.IsEnabled = true;
        }
    }

    private async void Join(object sender, Wpf.RoutedEventArgs e) => await Connect(false);
    private async void Create(object sender, Wpf.RoutedEventArgs e) => await Connect(true);

    private Task Connect(bool create) => Run(async token =>
    {
        var invite = create ? new Invite(Address.Text, HostKey.Password.Trim()) :
            JsonSerializer.Deserialize<Invite>(Convert.FromBase64String(Code.Text.Trim()))!;
        string address = Server(invite.Address);
        string? name = create ? GroupName.Text.Trim() : null;
        if (Member.Text.Trim().Length == 0 || name == "") throw new FormatException("Enter a display name and group name.");
        using var response = await Send(address + "/groups", invite.Code, token,
            JsonContent.Create(new JoinRequest(Member.Text.Trim(), name)));
        var group = (await response.Content.ReadFromJsonAsync<Membership>(token))! with { Address = address };
        if (memberships.Any(item => item.Group == group.Group && item.Address == address))
            throw new IOException("You already joined this group.");
        Directory.CreateDirectory(Settings.DataDirectory);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(memberships.Append(group)));
        File.Move(file + ".tmp", file, true);
        memberships.Add(group);
        GroupsList.Items.Refresh();
        GroupsList.SelectedItem = group;
        Setup.IsExpanded = false;
        HostKey.Clear();
        Code.Clear();
        await LoadClips(token);
    });

    private void Copy(object sender, Wpf.RoutedEventArgs e)
    {
        if (Current is not { InviteCode: string code } group) return;
        try
        {
            Wpf.Clipboard.SetText(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new Invite(group.Address, code))));
            Status.Text = "Invite copied.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void Selected(object sender, C.SelectionChangedEventArgs e)
    {
        CopyInvite.IsEnabled = Current?.InviteCode != null;
        await Run(LoadClips);
    }

    private async void Refresh(object sender, Wpf.RoutedEventArgs e) => await Run(LoadClips);
    private void Cancel(object sender, Wpf.RoutedEventArgs e) => operation?.Cancel();

    private async Task LoadClips(CancellationToken token)
    {
        Clips.ItemsSource = null;
        if (Current is not { } group) { Status.Text = "Create or join a group first."; return; }
        using var response = await Send($"{group.Address}/groups/{group.Group}", group.Token, token);
        Clips.ItemsSource = await response.Content.ReadFromJsonAsync<SharedClip[]>(token);
        Status.Text = path == null ? $"{Clips.Items.Count} shared clips" : $"Ready to share {Path.GetFileName(path)}";
    }

    private async void Share(object sender, Wpf.RoutedEventArgs e) => await Run(async token =>
    {
        if (path == null || Current is not { } group) { Status.Text = "Select a group first."; return; }
        string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        try
        {
            Status.Text = "Preparing a copy with one audio mix…";
            await MediaTools.PrepareShare(path, temp, token);
            using var stream = File.OpenRead(temp);
            if (stream.Length > 512L * 1024 * 1024) throw new IOException("The clip exceeds 512 MB.");
            Status.Text = "Uploading…";
            string title = Uri.EscapeDataString(Path.GetFileNameWithoutExtension(path));
            using var response = await Send($"{group.Address}/groups/{group.Group}/{Guid.NewGuid()}?title={title}",
                group.Token, token, new StreamContent(stream));
            await LoadClips(token);
            Status.Text = "Shared with " + group.Name;
        }
        finally { File.Delete(temp); }
    });

    private async void Play(object sender, Wpf.RoutedEventArgs e) => await Run(async token =>
    {
        if (Current is not { } group || Clips.SelectedItem is not SharedClip clip)
        {
            Status.Text = "Select a clip first.";
            return;
        }
        string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        try
        {
            Status.Text = "Downloading for playback…";
            using var response = await Send($"{group.Address}/groups/{group.Group}/{clip.Id}", group.Token, token);
            await using (var stream = File.Create(temp))
                await response.Content.CopyToAsync(stream, token);
            var player = new C.MediaElement { Source = new Uri(temp), LoadedBehavior = C.MediaState.Play, UnloadedBehavior = C.MediaState.Close };
            var window = new Wpf.Window { Owner = this, Title = clip.Title, Content = player, Width = 900, Height = 540,
                Background = Wpf.Media.Brushes.Black, WindowStartupLocation = Wpf.WindowStartupLocation.CenterOwner };
            player.MediaFailed += (_, args) => { Status.Text = args.ErrorException.Message; window.Close(); };
            Status.Text = clip.Title;
            window.ShowDialog();
        }
        finally { File.Delete(temp); }
    });
}
