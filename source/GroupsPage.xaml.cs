using ClipIt.Groups;
using static ClipIt.GroupClient;
using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows.Media.Imaging;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using Wpf = System.Windows;
using C = System.Windows.Controls;

namespace ClipIt;

public partial class GroupsPage : C.UserControl, IDisposable
{
    private enum Dialog { Create, Join, JoinIdentity, Members, Leave, Identity, Rename, Remove, RenameGroup, DeleteGroup, VerifyOwner, Created, NewFolder, DeleteFolder }
    private static string DefaultServer => Environment.GetEnvironmentVariable("CLIPIT_GROUP_SERVER") ?? GroupCode.PublicServer;

    private CancellationTokenSource? thumbnails;
    private readonly List<Membership> memberships = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private CancellationTokenSource? operation;
    private Membership? current;
    private Membership? selectedGroup;
    private Invite? pendingInvite;
    private SharedClip? selectedClip;
    private Dialog dialog;

    private GroupPlayback? playback;
    private readonly DispatcherTimer startupDelay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer playbackDeadline = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer overlayTimer = new() { Interval = TimeSpan.FromSeconds(2.2) };
    private Wpf.Window? fullscreen;
    private bool opening;
    private bool ready;
    private bool primed;
    private readonly DispatcherTimer seekDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private SharedClip? viewedClip;
    private bool resumeAfterRetry;
    private TimeSpan? seekTarget;
    private TimeSpan? retryPosition;
    private bool dragging;
    private bool buffering;
    private bool updatingPosition;
    private bool playing;
    private bool disposed;
    private bool canSave = true;
    private string GroupUrl => $"{current!.Address}/groups/{current.Group}";

    private readonly GroupNotifications notifications;

    internal GroupsPage(GroupNotifications notifications)
    {
        this.notifications = notifications;
        InitializeComponent();
        CreateButton.Visibility = CreatorDevice.IsEnrolled ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        Member.Text = Environment.UserName;
        AvatarPicker.ItemsSource = Profiles.Characters;
        ColorPicker.ItemsSource = Profiles.Colors;
        Player.SetBinding(C.MediaElement.VolumeProperty, new Wpf.Data.Binding("Value") { Source = Volume });
        clock.Tick += (_, _) => UpdatePosition();
        seekDelay.Tick += (_, _) => ApplySeek();
        startupDelay.Tick += (_, _) => FinishStartup();
        playbackDeadline.Tick += (_, _) => ShowPlaybackFailure(new TimeoutException("The video stream stopped responding."));
        overlayTimer.Tick += (_, _) =>
        {
            overlayTimer.Stop();
            if (fullscreen != null && playing && !PlaybackOverlay.IsMouseOver && !dragging &&
                !Volume.IsMouseCaptureWithin && !PlaybackSpeed.IsDropDownOpen) HideOverlay();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) PausePlayback(); };
        try
        {
            memberships.AddRange(Memberships());
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            canSave = false;
            Status.Text = "Could not read groups.json. " + ex.Message;
        }
        GroupsList.ItemsSource = memberships;
        UpdateBadges();
    }

    internal void UpdateBadges(bool refresh = true)
    {
        bool changed = false;
        for (int i = 0; i < memberships.Count; i++)
        {
            var group = memberships[i];
            int count = notifications.Count(group.Group);
            if (group.UnseenCount == count) continue;
            memberships[i] = group with { UnseenCount = count };
            changed = true;
        }
        if (changed && refresh) GroupsList.Items.Refresh();
    }

    internal void ShowGroups()
    {
        if (operation != null) return;
        ResetBrowser();
        if (memberships.Count > 0) _ = Run(RefreshGroups, "Checking groups…");
    }

    private async Task RefreshGroups(CancellationToken token)
    {
        var results = await Task.WhenAll(memberships.Select(group => RefreshGroup(group, token)));
        var available = results.OfType<Membership>().ToArray();
        if (!memberships.SequenceEqual(available))
        {
            SaveMemberships(available);
            memberships.Clear();
            memberships.AddRange(available);
            UpdateBadges(refresh: false);
            GroupsList.Items.Refresh();
        }
        Summary.Text = $"{memberships.Count} {(memberships.Count == 1 ? "group" : "groups")}";
        Status.Text = memberships.Count == 0 ? "Create a group or join one with a Group Code." : "";
    }

    private static async Task<Membership?> RefreshGroup(Membership group, CancellationToken token, Action<GroupFolder[]?>? receiveFolders = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            string url = $"{group.Address}/groups/{group.Group}";
            var info = await Read<GroupInfo?>(url + "/info", group.Token, timeout.Token, allowGone: true);
            if (info == null) return null;
            receiveFolders?.Invoke(info.Folders);
            group = group with { Name = info.Name, IsOwner = info.IsOwner };
            if (info.MemberCount != null && info.ClipCount != null)
                return group with { MemberCount = info.MemberCount, ClipCount = info.ClipCount };

            // Older servers expose counts through the existing membership and clip lists.
            var members = await Read<GroupMember[]>(url + "/members", group.Token, timeout.Token);
            var clips = await Read<SharedClip[]>(url, group.Token, timeout.Token);
            return group with { MemberCount = members.Length, ClipCount = clips.Length };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            token.ThrowIfCancellationRequested();
            return group;
        }
    }

    private void ResetBrowser()
    {
        CloseDialog();
        ClosePlayer();
        current = null;
        folders = null;
        openFolder = null;
        discussions.Clear();
        StopThumbnails();
        visibleClips.Clear();
        GroupsList.Items.Refresh();
        GroupsList.SelectedIndex = -1;
        GroupsList.Visibility = GroupActions.Visibility = Wpf.Visibility.Visible;
        BackButton.Visibility = FolderActions.Visibility = FolderBar.Visibility = Clips.Visibility = Wpf.Visibility.Collapsed;
        feed = [];
        Heading.Text = "Groups";
        Summary.Text = $"{memberships.Count} {(memberships.Count == 1 ? "group" : "groups")}";
        GroupActions.IsEnabled = canSave;
        if (canSave) Status.Text = memberships.Count > 0 ? "" : CreateButton.Visibility == Wpf.Visibility.Visible
            ? "Create a group or join one with a Group Code." : "Join a group with a Group Code.";
    }

    private C.TextBlock Feedback => Overlay.Visibility == Wpf.Visibility.Visible ? DialogStatus : Status;

    private async Task Run(Func<CancellationToken, Task> action, string message)
    {
        if (operation != null || disposed) return;
        using var source = new CancellationTokenSource();
        operation = source;
        bool modal = Overlay.Visibility == Wpf.Visibility.Visible;
        Feedback.Text = message;
        GroupActions.IsEnabled = FolderActions.IsEnabled = FolderBar.IsEnabled = false;
        GroupsList.IsEnabled = Clips.IsEnabled = false;
        Confirm.IsEnabled = Setup.IsEnabled = false;
        CancelTransfer.Visibility = modal ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        try { await action(source.Token); }
        catch (OperationCanceledException) { Feedback.Text = source.IsCancellationRequested ? "Canceled." : "Connection timed out."; }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        finally
        {
            operation = null;
            GroupActions.IsEnabled = canSave;
            FolderActions.IsEnabled = FolderBar.IsEnabled = true;
            GroupsList.IsEnabled = Clips.IsEnabled = true;
            Confirm.IsEnabled = Setup.IsEnabled = true;
            CancelTransfer.Visibility = Wpf.Visibility.Collapsed;
        }
    }

    private void OpenDialog(Dialog kind, string title, string action)
    {
        if (operation != null && kind != Dialog.Created) return;
        dialog = kind;
        PausePlayback();
        Browse.IsEnabled = false;
        Overlay.Visibility = Wpf.Visibility.Visible;
        DialogTitle.Text = title;
        DialogStatus.Text = "";
        Setup.Visibility = kind is Dialog.Create or Dialog.Join or Dialog.JoinIdentity or Dialog.Identity ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        ProfileFields.Visibility = kind == Dialog.Join ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        CreateFields.Visibility = kind == Dialog.Create ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        JoinFields.Visibility = kind == Dialog.Join ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        Members.Visibility = kind == Dialog.Members ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        Question.Visibility = kind is Dialog.Leave or Dialog.Remove or Dialog.DeleteGroup or Dialog.VerifyOwner or Dialog.DeleteFolder ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        RenameInput.Visibility = kind is Dialog.Rename or Dialog.RenameGroup or Dialog.NewFolder ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        VerifyOwner.Visibility = Wpf.Visibility.Collapsed;
        bool showCode = (kind is Dialog.Created or Dialog.Members) && current?.InviteCode != null;
        CodePanel.Visibility = InviteButton.Visibility = showCode ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        GroupCodeDisplay.Text = showCode ? GroupCode.Format(current!.InviteCode!) : "";
        Dismiss.Content = kind is Dialog.Created or Dialog.Members ? "Close" : "Cancel";
        Confirm.Content = action;
        Confirm.Visibility = kind is Dialog.Created or Dialog.Members ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        if (kind == Dialog.Create)
        {
            Member.Text = Environment.UserName;
            AvatarPicker.SelectedIndex = ColorPicker.SelectedIndex = 0;
        }
        if (kind == Dialog.Create) GroupName.Focus();
        else if (kind == Dialog.Join) Code.Focus();
        else if (kind == Dialog.JoinIdentity)
        {
            Member.Clear();
            AvatarPicker.SelectedIndex = ColorPicker.SelectedIndex = -1;
            Member.Focus();
        }
        else Dismiss.Focus();
    }

    private void CloseDialog()
    {
        Overlay.Visibility = Wpf.Visibility.Collapsed;
        Browse.IsEnabled = true;
        selectedClip = null;
        selectedFolder = null;
        selectedGroup = null;
        pendingInvite = null;
        Code.Clear();
        GroupCodeDisplay.Clear();
        Members.ItemsSource = null;
        RetryMembers.Visibility = Wpf.Visibility.Collapsed;
    }

    private void Dismiss_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (operation != null)
        {
            operation.Cancel();
            if (dialog != Dialog.Members) return;
        }
        CloseDialog();
    }

    private void Create_Click(object sender, Wpf.RoutedEventArgs e) => OpenDialog(Dialog.Create, "Create Group", "Create Group");
    private void Join_Click(object sender, Wpf.RoutedEventArgs e) => OpenDialog(Dialog.Join, "Join Group", "Continue");
    private void CancelTransfer_Click(object sender, Wpf.RoutedEventArgs e) => operation?.Cancel();

    private async void Confirm_Click(object sender, Wpf.RoutedEventArgs e)
    {
        switch (dialog)
        {
            case Dialog.Join:
                try
                {
                    var invite = ParseInvite(Code.Text) ?? throw new FormatException("Enter a valid Group Code.");
                    if (string.IsNullOrWhiteSpace(invite.Code)) throw new FormatException("Enter a valid Group Code.");
                    pendingInvite = invite with { Address = Server(invite.Address) };
                    OpenDialog(Dialog.JoinIdentity, "Identity", "Join Group");
                }
                catch (FormatException ex) { DialogStatus.Text = ex.Message; }
                break;
            case Dialog.Create:
            case Dialog.JoinIdentity:
                await Run(Connect, "Connecting…");
                break;
            case Dialog.Leave:
                await Run(Leave, "Leaving group…");
                break;
            case Dialog.Identity:
                await Run(SaveIdentity, "Saving identity…");
                break;
            case Dialog.Rename:
            case Dialog.Remove:
                await Run(ChangeClip, dialog == Dialog.Rename ? "Renaming…" : "Removing…");
                break;
            case Dialog.NewFolder:
            case Dialog.DeleteFolder:
                await Run(ChangeFolder, "Updating folders…");
                break;
            case Dialog.VerifyOwner:
                await Run(ClaimOwnership, "Verifying owner…");
                break;
            case Dialog.RenameGroup:
            case Dialog.DeleteGroup:
                await Run(ChangeGroup, dialog == Dialog.RenameGroup ? "Renaming group…" : "Deleting group…");
                break;
        }
    }

    private async Task Connect(CancellationToken token)
    {
        bool create = dialog == Dialog.Create;
        var invite = create ? new Invite(DefaultServer, "") : pendingInvite;
        if (invite == null || string.IsNullOrWhiteSpace(invite.Address)) throw new FormatException("Enter a valid Group Code.");
        string address = Server(invite.Address);
        string? name = create ? GroupName.Text.Trim() : null;
        if (Member.Text.Trim().Length == 0 || AvatarPicker.SelectedItem == null || ColorPicker.SelectedItem == null)
            throw new FormatException("Enter a name and select a profile icon and color.");
        if (name == "") throw new FormatException("Enter a group name.");
        string? proof = create ? await CreatorDevice.Proof(address, token) : null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await Send(address + "/groups", invite.Code, timeout.Token,
            JsonContent.Create(new JoinRequest(Member.Text.Trim(), name, AvatarPicker.SelectedItem as string, ColorPicker.SelectedItem as string)),
            creatorProof: proof);
        var group = (await response.Content.ReadFromJsonAsync<Membership>(timeout.Token))! with { Address = address };
        if (memberships.Any(item => item.Group == group.Group))
            throw new IOException("You already joined this group.");
        SaveMemberships(memberships.Append(group));
        memberships.Add(group);
        GroupName.Clear();
        CloseDialog();
        ShowFolder(group);
        if (create) OpenDialog(Dialog.Created, "Group created", "");
        await LoadClips(token);
    }

    private static Invite? ParseInvite(string text)
    {
        if (GroupCode.Parse(text) is { } code) return new Invite(DefaultServer, code);
        // Keep accepting invitations issued before the public site existed.
        try { return JsonSerializer.Deserialize<Invite>(Convert.FromBase64String(text.Trim())); }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new FormatException("Enter a valid Group Code.");
        }
    }

    private void Copy_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (current?.InviteCode == null) return;
        try
        {
            Wpf.Clipboard.SetText(GroupCodeDisplay.Text);
            DialogStatus.Text = "Group Code copied.";
        }
        catch (Exception ex) { DialogStatus.Text = ex.Message; }
    }

    private async Task<GroupMember[]> ReadMembers(CancellationToken token)
    {
        return await Read<GroupMember[]>(GroupUrl + "/members", current!.Token, token);
    }

    private async void Identity_Click(object sender, Wpf.RoutedEventArgs e)
    {
        OpenDialog(Dialog.Identity, "Identity", "Save");
        Member.Clear();
        AvatarPicker.SelectedIndex = ColorPicker.SelectedIndex = -1;
        await Run(async token =>
        {
            var self = (await ReadMembers(token)).Single(member => member.IsSelf);
            Member.Text = self.Name;
            AvatarPicker.SelectedItem = self.Avatar ?? Profiles.Characters[0];
            ColorPicker.SelectedItem = self.Color ?? Profiles.Colors[0];
            DialogStatus.Text = "";
            Member.Focus();
        }, "Loading identity…");
    }

    private async Task SaveIdentity(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(Member.Text) || AvatarPicker.SelectedItem is not string avatar ||
            ColorPicker.SelectedItem is not string color)
            throw new FormatException("Enter a name and select a profile icon and color.");
        var profile = new Identity(Member.Text.Trim(), avatar, color);
        using var response = await Send(GroupUrl + "/members/me", current!.Token, token, JsonContent.Create(profile), HttpMethod.Put);
        CloseDialog();
        await LoadClips(token);
        Status.Text = "Identity saved for " + current.Name;
    }

    private async void Members_Click(object sender, Wpf.RoutedEventArgs e)
    {
        OpenDialog(Dialog.Members, "Members", "");
        RetryMembers.Visibility = Wpf.Visibility.Collapsed;
        await Run(async token =>
        {
            var members = await ReadMembers(token);
            Members.ItemsSource = members;
            VerifyOwner.Visibility = CreatorDevice.IsEnrolled && current?.InviteCode != null && !members.Any(member => member.IsOwner)
                ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            DialogTitle.Text = $"Members ({members.Length})";
            DialogStatus.Text = "";
        }, "Loading members…");
        if (Overlay.Visibility == Wpf.Visibility.Visible && Members.ItemsSource == null)
        {
            if (DialogStatus.Text == "Connection timed out.") DialogStatus.Text = "Couldn’t load members. Try again.";
            RetryMembers.Visibility = Wpf.Visibility.Visible;
        }
    }

    private void VerifyOwner_Click(object sender, Wpf.RoutedEventArgs e)
    {
        OpenDialog(Dialog.VerifyOwner, "Verify group owner", "Verify");
        Question.Text = "Verify this PC as the owner of this existing group?";
    }

    private async Task ClaimOwnership(CancellationToken token)
    {
        string address = Server(DefaultServer);
        string proof = await CreatorDevice.Proof(address, token);
        using var response = await Send($"{address}/groups/{current!.Group}/owner", current.Token, token,
            method: HttpMethod.Post, creatorProof: proof);
        ReplaceMembership(current with { IsOwner = true });
        current = current with { IsOwner = true };
        CloseDialog();
        await LoadClips(token);
        Status.Text = "Owner verified. You can now manage clips in this group.";
    }

    private void Card_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not C.ListBox list) return;
        list.SelectedItem = e.OriginalSource is Wpf.DependencyObject source &&
            C.ItemsControl.ContainerFromElement(list, source) is C.ListBoxItem item ? item.DataContext : null;
    }

    private void GroupMenu_Opened(object sender, Wpf.RoutedEventArgs e)
    {
        if (operation != null || GroupsList.SelectedItem is not Membership { IsOwner: true })
            GroupsList.ContextMenu.IsOpen = false;
    }

    private void RenameGroup_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (GroupsList.SelectedItem is not Membership { IsOwner: true } group) return;
        selectedGroup = group;
        OpenDialog(Dialog.RenameGroup, "Rename group", "Save");
        RenameInput.MaxLength = 64;
        RenameInput.Text = group.Name;
        RenameInput.Focus();
        RenameInput.SelectAll();
    }

    private void DeleteGroup_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (GroupsList.SelectedItem is not Membership { IsOwner: true } group) return;
        selectedGroup = group;
        OpenDialog(Dialog.DeleteGroup, "Delete group?", "Delete group");
        Question.Text = $"Permanently delete “{group.Name}” and all its shared clips for everyone? This cannot be undone.";
    }

    private void ReplaceMembership(Membership group)
    {
        int index = memberships.FindIndex(item => item.Group == group.Group);
        var updated = memberships.ToArray();
        updated[index] = group;
        SaveMemberships(updated);
        memberships[index] = group;
        GroupsList.Items.Refresh();
    }

    private async Task ChangeGroup(CancellationToken token)
    {
        if (selectedGroup is not { IsOwner: true } group) return;
        bool rename = dialog == Dialog.RenameGroup;
        string name = RenameInput.Text.Trim();
        if (rename && name.Length == 0) throw new FormatException("Enter a group name.");
        using var response = await Send($"{group.Address}/groups/{group.Group}", group.Token, token,
            rename ? JsonContent.Create(new RenameGroup(name)) : null, rename ? HttpMethod.Put : HttpMethod.Delete);
        if (rename) ReplaceMembership(group with { Name = name });
        else
        {
            SaveMemberships(memberships.Where(item => item.Group != group.Group));
            memberships.RemoveAll(item => item.Group == group.Group);
        }
        ResetBrowser();
        Status.Text = rename ? "Group renamed." : "Group deleted.";
    }

    private GroupFolder[]? folders;
    private Guid? openFolder;
    private GroupFolder? selectedFolder;
    private SharedClip? dragClip;
    private Wpf.Point dragStart;

    private static Wpf.Visibility MenuVisibility(bool visible) => visible ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;

    private IEnumerable<GroupFolder> AvailableFolders(SharedClip clip) =>
        (folders ?? []).Where(folder => !folder.Clips.Contains(clip.Id)).OrderBy(folder => folder.Name);

    private void NewFolder_Click(object sender, Wpf.RoutedEventArgs e)
    {
        OpenDialog(Dialog.NewFolder, "New Folder", "Create Folder");
        RenameInput.Clear();
        RenameInput.Focus();
    }

    private void DeleteFolder_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (Clips.SelectedItem is not GroupFolder { CanDelete: true } folder) return;
        OpenDialog(Dialog.DeleteFolder, "Delete Folder?", "Delete Folder");
        selectedFolder = folder;
        Question.Text = $"Delete {folder.Name}? Its clips will stay in the group.";
    }

    private async Task ChangeFolder(CancellationToken token)
    {
        string url = GroupUrl + "/folders";
        if (dialog == Dialog.NewFolder)
        {
            string name = RenameInput.Text.Trim();
            if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
                throw new FormatException("Enter a folder name of 1 to 64 characters.");
            folders = await Read<GroupFolder[]>(url, current!.Token, token, () => JsonContent.Create(new NewFolder(name)));
        }
        else
        {
            folders = await Read<GroupFolder[]>($"{url}/{selectedFolder!.Id}", current!.Token, token, method: HttpMethod.Delete);
        }
        CloseDialog();
        ApplyFilters();
    }

    private void AddToFolder_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (Clips.SelectedItem is not SharedClip clip) return;
        var menu = new C.ContextMenu { Style = Clips.ContextMenu.Style, PlacementTarget = Clips,
            Placement = C.Primitives.PlacementMode.MousePoint, MaxHeight = 340 };
        foreach (var folder in AvailableFolders(clip))
        {
            var item = new C.MenuItem { Header = folder.Name, Style = AddToFolderItem.Style };
            item.Click += async (_, _) => await ChangeFolderClip(folder.Id, clip, true);
            menu.Items.Add(item);
        }
        menu.Template = (C.ControlTemplate)FindResource("FolderMenuTemplate");
        Dispatcher.BeginInvoke(() => menu.IsOpen = true);
    }

    private async void RemoveFromFolder_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (Clips.SelectedItem is SharedClip clip && openFolder is Guid folder)
            await ChangeFolderClip(folder, clip, false);
    }

    private Task ChangeFolderClip(Guid folder, SharedClip clip, bool add) => Run(async token =>
    {
        folders = await Read<GroupFolder[]>($"{GroupUrl}/folders/{folder}/{clip.Id}", current!.Token, token,
            method: add ? HttpMethod.Put : HttpMethod.Delete);
        ApplyFilters();
    }, add ? "Adding to folder…" : "Removing from folder…");

    private void ClipDrag_Start(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        dragClip = null;
        if (openFolder != null || folders?.Length is not > 0 || e.OriginalSource is not Wpf.DependencyObject source) return;
        for (var element = source; element != null; element = Wpf.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is C.Button) return;
            if (element is not C.ListBoxItem item) continue;
            dragClip = item.DataContext as SharedClip;
            dragStart = e.GetPosition(Clips);
            break;
        }
    }

    private void ClipDrag_Move(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (dragClip == null || e.LeftButton != MouseButtonState.Pressed || operation != null) return;
        var delta = e.GetPosition(Clips) - dragStart;
        if (Math.Abs(delta.X) < Wpf.SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < Wpf.SystemParameters.MinimumVerticalDragDistance) return;
        var clip = dragClip;
        dragClip = null;
        Wpf.DragDrop.DoDragDrop(Clips, clip, Wpf.DragDropEffects.Move);
    }

    private void Folder_DragOver(object sender, Wpf.DragEventArgs e)
    {
        e.Effects = e.Data.GetData(typeof(SharedClip)) is SharedClip clip && feed.Contains(clip)
            ? Wpf.DragDropEffects.Move : Wpf.DragDropEffects.None;
        e.Handled = true;
    }

    private async void Folder_Drop(object sender, Wpf.DragEventArgs e)
    {
        e.Handled = true;
        if (sender is Wpf.FrameworkElement { DataContext: GroupFolder folder } &&
            e.Data.GetData(typeof(SharedClip)) is SharedClip clip && feed.Contains(clip))
            await ChangeFolderClip(folder.Id, clip, true);
    }

    private void ClipMenu_Opened(object sender, Wpf.RoutedEventArgs e)
    {
        var clip = Clips.SelectedItem as SharedClip;
        var folder = Clips.SelectedItem as GroupFolder;
        NewFolderItem.Visibility = MenuVisibility(Clips.SelectedItem == null && openFolder == null && folders != null);
        DeleteFolderItem.Visibility = MenuVisibility(folder?.CanDelete == true);
        AddToFolderItem.Visibility = MenuVisibility(clip != null && folders != null);
        AddToFolderItem.IsEnabled = clip != null && AvailableFolders(clip).Any();
        RemoveFromFolderItem.Visibility = MenuVisibility(clip != null && openFolder != null);
        SaveClipItem.Visibility = MenuVisibility(clip != null && !(clip.IsUploader ?? clip.CanManage));
        RenameClipItem.Visibility = RemoveClipItem.Visibility = MenuVisibility(clip?.CanManage == true);
        if (operation != null || Clips.ContextMenu.Items.OfType<C.MenuItem>().All(item => item.Visibility == Wpf.Visibility.Collapsed))
            Clips.ContextMenu.IsOpen = false;
    }

    private async void SaveClip_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (current == null || Clips.SelectedItem is not SharedClip clip || (clip.IsUploader ?? clip.CanManage)) return;
        await Run(async token =>
        {
            string path = await Download(current, clip, Settings.Load().Folder, token);
            Status.Text = $"Saved to Your Clips · {Path.GetFileName(path)}";
        }, "Saving to Your Clips…");
    }

    private void Rename_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (Clips.SelectedItem is not SharedClip { CanManage: true } clip) return;
        selectedClip = clip;
        OpenDialog(Dialog.Rename, "Rename clip", "Save");
        RenameInput.MaxLength = 200;
        RenameInput.Text = clip.Title;
        RenameInput.Focus();
        RenameInput.SelectAll();
    }

    private void Rename_Key(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter || operation != null) return;
        e.Handled = true;
        Confirm_Click(sender, e);
    }

    private void Remove_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (Clips.SelectedItem is not SharedClip { CanManage: true } clip) return;
        selectedClip = clip;
        OpenDialog(Dialog.Remove, "Remove from group?", "Remove");
        Question.Text = $"Remove “{clip.Title}” from {current!.Name} for everyone? This deletes the shared copy from the server.";
    }

    private async Task ChangeClip(CancellationToken token)
    {
        if (selectedClip is not { CanManage: true } clip) return;
        bool rename = dialog == Dialog.Rename;
        string name = RenameInput.Text.Trim();
        if (rename && name.Length == 0) throw new FormatException("Enter a clip name.");
        if (rename)
        {
            using var response = await Send($"{GroupUrl}/{clip.Id}", current!.Token, token,
                JsonContent.Create(new RenameClip(name)), HttpMethod.Put);
        }
        else
        {
            await RemoveClip(current!, clip, token);
        }
        CloseDialog();
        if (rename)
        {
            var updated = clip with { Title = name };
            int index = Array.FindIndex(feed, item => item.Id == clip.Id);
            if (index >= 0) feed[index] = updated;
            int visible = visibleClips.IndexOf(clip);
            if (visible >= 0) visibleClips[visible] = updated;
        }
        else
        {
            discussions.Remove(clip.Id);
            folders = folders?.Select(folder => folder with { Clips = folder.Clips.Where(id => id != clip.Id).ToArray() }).ToArray();
            SetFeed(feed.Where(item => item.Id != clip.Id).ToArray());
        }
        Status.Text = rename ? "Clip renamed." : "Clip removed from the group.";
    }

    private void Leave_Click(object sender, Wpf.RoutedEventArgs e)
    {
        OpenDialog(Dialog.Leave, "Leave group?", "Leave group");
        Question.Text = $"Do you really want to leave {current!.Name}? Your shared clips will stay in the group.";
    }

    private async Task Leave(CancellationToken token)
    {
        using var response = await Send(GroupUrl + "/members/me", current!.Token, token, method: HttpMethod.Delete);
        SaveMemberships(memberships.Where(item => item.Group != current.Group));
        memberships.RemoveAll(item => item.Group == current.Group);
        ResetBrowser();
        Status.Text = "You left the group.";
    }

    private async void Card_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not Wpf.DependencyObject source) return;
        for (var element = source; element != null; element = System.Windows.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is C.Button) return;
            if (element is C.ListBoxItem) break;
        }
        if (sender is C.ListBox list &&
            C.ItemsControl.ContainerFromElement(list, source) is C.ListBoxItem item)
        {
            e.Handled = true;
            await OpenCard(item.DataContext);
        }
    }

    private async void Card_Key(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is C.ListBox list && e.OriginalSource is not C.Button)
        {
            e.Handled = true;
            await OpenCard(list.SelectedItem);
        }
    }

    private async Task OpenCard(object? item)
    {
        if (operation != null) return;
        if (item is Membership group)
        {
            ShowFolder(group);
            await Run(LoadClips, "Loading clips…");
        }
        else if (item is GroupFolder folder)
        {
            openFolder = folder.Id;
            ResetFiltersToDefault();
        }
        else if (item is SharedClip clip)
        {
            OpenPlayer(clip);
        }
    }

    private void ShowFolder(Membership group)
    {
        current = group;
        folders = null;
        openFolder = null;
        Heading.Text = group.Name;
        BackButton.ToolTip = "All groups";
        BackButton.Visibility = Wpf.Visibility.Visible;
        feed = [];
        ResetFiltersToDefault();
        GroupActions.Visibility = GroupsList.Visibility = Wpf.Visibility.Collapsed;
        FolderActions.Visibility = FolderBar.Visibility = Clips.Visibility = Wpf.Visibility.Visible;
        StopThumbnails();
        visibleClips.Clear();
    }

    private async void Refresh_Click(object sender, Wpf.RoutedEventArgs e) => await Run(LoadClips, "Loading clips…");

    private async Task LoadClips(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var group = current!;
        GroupFolder[]? loadedFolders = folders;
        var counts = LoadCounts(group, timeout.Token, list => loadedFolders = list);
        SharedClip[] clips;
        try
        {
            clips = await Read<SharedClip[]>(GroupUrl, group.Token, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The group server took too long to respond. Select Refresh to try again.");
        }
        catch
        {
            timeout.Cancel();
            await counts;
            throw;
        }
        StopThumbnails();
        thumbnails = new CancellationTokenSource();
        await counts;
        folders = loadedFolders;
        SetFeed(clips);
        _ = notifications.MarkSeen(current!);
    }

    private void SetFeed(SharedClip[] clips)
    {
        if (current!.ClipCount != clips.Length)
        {
            current = current with { ClipCount = clips.Length };
            ReplaceMembership(current);
        }
        feed = clips;
        updatingFilters = true;
        UpdateChoices(MemberFilter, "All members", clips.Select(clip => clip.Member));
        UpdateChoices(GameFilter, "All games", clips.Select(clip => clip.Game).OfType<string>());
        updatingFilters = false;
        ApplyFilters();
    }

    private async Task LoadCounts(Membership group, CancellationToken token, Action<GroupFolder[]?> receiveFolders)
    {
        Membership? info;
        try { info = await RefreshGroup(group, token, receiveFolders); }
        catch (OperationCanceledException) { return; }
        if (info == null || current?.Group != group.Group || token.IsCancellationRequested) return;
        if (current != group) info = info with { ClipCount = current.ClipCount };
        if (info == current) return;
        current = info;
        ReplaceMembership(info);
    }

    private SharedClip[] feed = [];
    private bool updatingFilters;
    private readonly ObservableCollection<object> visibleClips = [];

    private void Options_Click(object sender, Wpf.RoutedEventArgs e)
    {
        var button = (C.Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = C.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    private static void UpdateChoices(C.ComboBox filter, string label, IEnumerable<string> values)
    {
        var selected = filter.SelectedIndex > 0 ? filter.SelectedItem : null;
        filter.ItemsSource = new[] { label }.Concat(values.Distinct().Order()).ToArray();
        filter.SelectedIndex = selected == null ? 0 : Math.Max(0, filter.Items.IndexOf(selected));
    }

    private void Reset_Click(object sender, Wpf.RoutedEventArgs e) => ResetFiltersToDefault();

    private void ResetFiltersToDefault()
    {
        updatingFilters = true;
        MemberFilter.SelectedIndex = GameFilter.SelectedIndex = DateOrder.SelectedIndex = 0;
        updatingFilters = false;
        ApplyFilters();
    }

    private void Filter_Changed(object sender, C.SelectionChangedEventArgs e)
    {
        if (Clips != null && !updatingFilters) ApplyFilters();
    }

    private void ApplyFilters()
    {
        var folder = folders?.FirstOrDefault(item => item.Id == openFolder);
        openFolder = folder?.Id;
        var folderClips = folder == null
            ? (folders ?? []).SelectMany(item => item.Clips).ToHashSet()
            : folder.Clips.ToHashSet();
        var dashboard = feed.Where(clip => folderClips.Contains(clip.Id) == (folder != null)).ToArray();
        var matches = dashboard.Where(clip =>
            (MemberFilter.SelectedIndex <= 0 || clip.Member == (string)MemberFilter.SelectedItem) &&
            (GameFilter.SelectedIndex <= 0 || clip.Game == (string)GameFilter.SelectedItem));
        var ordered = DateOrder.SelectedIndex == 1
            ? matches.OrderBy(clip => clip.Shared)
            : matches.OrderByDescending(clip => clip.Shared);
        visibleClips.Clear();
        if (folder == null && folders != null)
            foreach (var item in folders.OrderBy(item => item.Name)) visibleClips.Add(item);
        foreach (var clip in ordered) visibleClips.Add(clip);
        Clips.ItemsSource = visibleClips;
        bool filtered = MemberFilter.SelectedIndex > 0 || GameFilter.SelectedIndex > 0;
        ResetFilters.Visibility = filtered || DateOrder.SelectedIndex == 1 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        UpdateSummary(folder, dashboard.Length, filtered);
        Status.Text = folder?.Clips.Length == 0 ? "This folder is empty."
            : feed.Length == 0 ? "Open a clip in Your Clips and select Upload to Group."
            : dashboard.Length > 0 && !visibleClips.OfType<SharedClip>().Any() ? "No clips match these filters." : "";
    }

    private void UpdateSummary(GroupFolder? folder, int total, bool filtered)
    {
        if (current == null) return;
        Heading.Text = folder?.Name ?? current.Name;
        BackButton.ToolTip = folder == null ? "All groups" : "Back to group";
        string count = filtered ? $"{visibleClips.OfType<SharedClip>().Count()} of {total} clips"
            : total == 1 ? "1 clip" : $"{total} clips";
        Summary.Text = $"{current.MembersLabel}  ·  {count}";
    }

    private void StopThumbnails()
    {
        thumbnails?.Cancel();
        thumbnails?.Dispose();
        thumbnails = null;
    }

    private async void Thumbnail_Loaded(object sender, Wpf.RoutedEventArgs e)
    {
        if (sender is not C.Image { DataContext: SharedClip clip } image || thumbnails == null || current == null) return;
        var token = thumbnails.Token;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await Send($"{GroupUrl}/{clip.Id}/thumbnail", current.Token, timeout.Token, media: true);
            using var data = new MemoryStream(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 480;
            bitmap.StreamSource = data;
            bitmap.EndInit();
            if (!token.IsCancellationRequested && ReferenceEquals(image.DataContext, clip)) image.Source = bitmap;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Write("Group thumbnail unavailable: " + ex.GetType().Name);
            if (!token.IsCancellationRequested && ex is IOException) Status.Text = ex.Message;
        }
    }

    private void OpenPlayer(SharedClip clip, TimeSpan? resume = null)
    {
        ClosePlayer();
        viewedClip = clip;
        retryPosition = resume;
        resumeAfterRetry = resume.HasValue;
        Viewer.DataContext = clip;
        BackButton.ToolTip = "Back to clips";
        Clips.Visibility = FolderActions.Visibility = FolderBar.Visibility = Wpf.Visibility.Collapsed;
        RefreshDiscussion(clip);
        Viewer.Visibility = Wpf.Visibility.Visible;
        Progress.IsEnabled = PlayButton.IsEnabled = FullscreenButton.IsEnabled = false;
        opening = true;
        playbackDeadline.Start();
        ready = primed = false;
        Player.IsMuted = true;
        Player.Opacity = 0;
        PlayerPlaceholder.Text = "Loading clip…";
        PlayerPlaceholder.Visibility = Wpf.Visibility.Visible;
        Status.Text = "Opening stream…";
        PlaybackSpeed.SelectedIndex = 3;
        Player.SpeedRatio = 1;
        if (VideoArea.IsMouseOver) ShowOverlay();
        try
        {
            playback = new GroupPlayback(MediaClient, $"{GroupUrl}/{clip.Id}", current!.Token);
            Player.Source = playback.Source;
            Player.Play();
        }
        catch (Exception ex) { ShowPlaybackFailure(ex); }
    }

    private void Comment_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (operation != null || ((C.Button)sender).DataContext is not SharedClip clip) return;
        OpenPlayer(clip);
        CommentInput.Focus();
    }

    private async void Like_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (sender is not C.Button { DataContext: SharedClip clip } button || pendingWrites.Contains(clip.Id)) return;
        if (clip.LikeLocked)
        {
            Status.Text = "This name already liked the clip. Use the original sign-in to remove that like.";
            return;
        }
        button.IsEnabled = false;
        try { await UpdateDiscussion(clip, new ClipLike(!clip.Liked)); }
        finally { button.IsEnabled = true; }
    }

    private void Comment_Changed(object sender, C.TextChangedEventArgs e)
    {
        PostComment.IsEnabled = !CommentInput.IsReadOnly && !string.IsNullOrWhiteSpace(CommentInput.Text);
    }

    private void Comment_Key(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Post_Click(sender, e);
    }

    private async void Post_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (viewedClip == null || !PostComment.IsEnabled) return;
        var clip = viewedClip;
        var comment = new NewComment(CommentInput.Text);
        if (await UpdateDiscussion(clip, comment: comment) && viewedClip?.Id == clip.Id && CommentInput.Text == comment.Text)
            CommentInput.Clear();
    }

    private readonly Dictionary<Guid, ClipDiscussion> discussions = [];
    private readonly HashSet<Guid> pendingWrites = [];
    private CancellationTokenSource? discussionRead;

    private void RetryDiscussion_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (viewedClip != null) RefreshDiscussion(viewedClip);
    }

    private void RefreshDiscussion(SharedClip clip)
    {
        RetryDiscussion.Visibility = Wpf.Visibility.Collapsed;
        if (discussions.TryGetValue(clip.Id, out var cached)) ShowDiscussion(cached);
        else LikedBy.Text = "Loading discussion…";
        SetPosting(pendingWrites.Contains(clip.Id));
        if (!pendingWrites.Contains(clip.Id)) _ = UpdateDiscussion(clip);
    }

    private void SetPosting(bool pending)
    {
        ViewerLike.IsEnabled = !pending;
        CommentInput.IsReadOnly = pending;
        PostComment.Content = pending ? "Sending…" : "Post";
        PostComment.IsEnabled = !pending && !string.IsNullOrWhiteSpace(CommentInput.Text);
    }

    private void ShowDiscussion(ClipDiscussion result)
    {
        LikedBy.Text = "Liked by: " + (result.LikedBy.Length == 0 ? "No one yet" : string.Join(", ", result.LikedBy));
        Comments.ItemsSource = result.Comments;
    }

    private async void DeleteComment_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (viewedClip is { } clip && sender is C.MenuItem { DataContext: ClipComment { DeleteId: Guid id } })
            await UpdateDiscussion(clip, deleteId: id);
    }

    private async Task<bool> UpdateDiscussion(SharedClip clip, ClipLike? like = null, NewComment? comment = null,
        Guid? deleteId = null)
    {
        if (current == null || disposed) return false;
        var group = current;
        bool write = like != null || comment != null || deleteId != null;
        if (write && !pendingWrites.Add(clip.Id)) return false;
        using var request = new CancellationTokenSource();
        if (viewedClip?.Id == clip.Id)
        {
            discussionRead?.Cancel();
            discussionRead = write ? null : request;
            RetryDiscussion.Visibility = Wpf.Visibility.Collapsed;
            if (write) SetPosting(true);
        }
        try
        {
            var result = await ReadDiscussion(group, clip.Id, like, comment, deleteId, request.Token);
            if (disposed || current?.Group != group.Group || request.IsCancellationRequested) return false;
            int index = Array.FindIndex(feed, item => item.Id == clip.Id);
            if (index < 0) return false;
            discussions[clip.Id] = result;
            var updated = feed[index] with
            {
                LikeCount = result.LikedBy.Length,
                Liked = result.Liked,
                LikeLocked = result.LikeLocked,
                CommentCount = result.Comments.Length
            };
            int visible = visibleClips.IndexOf(feed[index]);
            feed[index] = updated;
            if (visible >= 0 && !Equals(visibleClips[visible], updated)) visibleClips[visible] = updated;
            if (viewedClip?.Id == clip.Id)
            {
                viewedClip = updated;
                Viewer.DataContext = updated;
                ShowDiscussion(result);
                if (comment != null) CommentScroll.ScrollToEnd();
            }
            return true;
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested || disposed || current?.Group != group.Group) return false;
            string error = ex is OperationCanceledException
                ? comment != null ? "Post unconfirmed. Refresh before posting again." : "Discussion timed out."
                : ex.Message;
            if (viewedClip?.Id == clip.Id)
            {
                LikedBy.Text = error;
                RetryDiscussion.Visibility = Wpf.Visibility.Visible;
            }
            else if (write) Status.Text = error;
            return false;
        }
        finally
        {
            if (discussionRead == request) discussionRead = null;
            if (write)
            {
                pendingWrites.Remove(clip.Id);
                if (viewedClip?.Id == clip.Id) SetPosting(false);
            }
        }
    }

    private static async Task<ClipDiscussion> ReadDiscussion(Membership group, Guid clip, ClipLike? like,
        NewComment? comment, Guid? deleteId, CancellationToken token)
    {
        string url = $"{group.Address}/groups/{group.Group}/{clip}/discussion";
        if (deleteId != null)
            return await Read<ClipDiscussion>($"{url}/{deleteId}", group.Token, token, method: HttpMethod.Delete);
        if (like != null)
            return await Read<ClipDiscussion>(url, group.Token, token, () => JsonContent.Create(like), HttpMethod.Put);
        if (comment != null)
            return await Read<ClipDiscussion>(url, group.Token, token, () => JsonContent.Create(comment));
        return await Read<ClipDiscussion>(url, group.Token, token);
    }

    private void Player_Opened(object sender, Wpf.RoutedEventArgs e)
    {
        if (playback == null) return;
        ready = true;
        Progress.Maximum = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (!buffering) startupDelay.Start();
    }

    private void FinishStartup()
    {
        startupDelay.Stop();
        if (!opening || !ready || buffering || playback == null) return;
        // A stream can report MediaOpened before decoding starts. Let Windows
        // prime the decoder silently, then restart from the beginning.
        if (!primed)
        {
            if (Player.Position < TimeSpan.FromMilliseconds(80))
            {
                startupDelay.Start();
                return;
            }
            primed = true;
            Player.Pause();
            Player.Position = retryPosition ?? TimeSpan.Zero;
            retryPosition = null;
            startupDelay.Start();
            return;
        }
        opening = false;
        playbackDeadline.Stop();
        Player.Opacity = 1;
        PlayerPlaceholder.Visibility = Wpf.Visibility.Collapsed;
        Status.Text = "";
        Progress.IsEnabled = PlayButton.IsEnabled = FullscreenButton.IsEnabled = true;
        UpdatePosition();
        if (resumeAfterRetry && IsVisible && Wpf.Window.GetWindow(this)?.WindowState != Wpf.WindowState.Minimized) StartPlayback();
        else PlayButton.Content = "Play";
    }

    private void StartPlayback()
    {
        Player.IsMuted = false;
        Player.Play();
        playing = true;
        PlayButton.Content = "Pause";
        clock.Start();
    }

    internal void PausePlayback()
    {
        if (playback == null || !playing) return;
        playing = false;
        PlayButton.Content = "Play";
        // Windows Media Player can fail if Pause interrupts a network seek.
        // Silence the player immediately and finish pausing once buffering ends.
        if (seekTarget != null || buffering || seekDelay.IsEnabled)
        {
            Player.IsMuted = true;
            return;
        }
        FinishPause();
    }

    private void FinishPause()
    {
        Player.Pause();
        clock.Stop();
        Player.IsMuted = false;
    }

    private void Play_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (playback == null && viewedClip != null) OpenPlayer(viewedClip, retryPosition);
        else if (playing) PausePlayback();
        else if (playback != null) StartPlayback();
    }

    private void Player_BufferingStarted(object sender, Wpf.RoutedEventArgs e)
    {
        if (playback == null) return;
        buffering = true;
        playbackDeadline.Start();
        startupDelay.Stop();
        Status.Text = "Buffering…";
    }

    private void Player_BufferingEnded(object sender, Wpf.RoutedEventArgs e)
    {
        if (playback == null) return;
        buffering = false;
        if (!opening) playbackDeadline.Stop();
        if (opening && ready) startupDelay.Start();
        else Status.Text = "";
    }

    private void Player_Ended(object sender, Wpf.RoutedEventArgs e)
    {
        if (playback == null) return;
        if (opening)
        {
            primed = true;
            Player.Position = TimeSpan.Zero;
            startupDelay.Start();
            return;
        }
        seekDelay.Stop();
        seekTarget = null;
        buffering = playing = false;
        PlayButton.Content = "Play";
        FinishPause();
        Player.Position = TimeSpan.Zero;
        UpdatePosition();
    }

    private void Player_Failed(object sender, Wpf.ExceptionRoutedEventArgs e)
    {
        if (playback != null) ShowPlaybackFailure(e.ErrorException);
    }

    private void ShowPlaybackFailure(Exception error)
    {
        Log.Write("Group playback failed: " + error.Message);
        retryPosition ??= TimeSpan.FromSeconds(Progress.Value);
        StopStream();
        PlayerPlaceholder.Text = "Playback interrupted";
        PlayerPlaceholder.Visibility = Wpf.Visibility.Visible;
        PlayButton.IsEnabled = true;
        PlayButton.Content = "Retry";
        ShowOverlay();
        Progress.IsEnabled = false;
        Status.Text = "Playback was interrupted. Select Retry to resume from this position.";
    }

    private void UpdatePosition()
    {
        if (playback == null || dragging || buffering) return;
        var position = Player.Position;
        if (seekTarget is { } target)
        {
            // Position can report the requested time before the new frame is ready.
            if (clock.IsEnabled && position == target) return;
            seekTarget = null;
            Status.Text = "";
        }
        if (seekDelay.IsEnabled) return;
        if (!playing && clock.IsEnabled) FinishPause();
        updatingPosition = true;
        Progress.Value = position.TotalSeconds;
        updatingPosition = false;
        ShowTime(position);
    }

    private void ShowTime(TimeSpan position)
    {
        TimeLabel.Text = $"{position:m\\:ss} / {TimeSpan.FromSeconds(Progress.Maximum):m\\:ss}";
    }

    private void Progress_Down(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        Progress.Focus();
        if (!Progress.CaptureMouse()) return;
        e.Handled = true;
        dragging = true;
        SetProgress(e);
        seekDelay.Stop();
    }

    private void SetProgress(System.Windows.Input.MouseEventArgs e)
    {
        if (Progress.ActualWidth > 0)
            Progress.Value = Progress.Maximum * Math.Clamp(e.GetPosition(Progress).X / Progress.ActualWidth, 0, 1);
    }

    private void Progress_Move(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (dragging && e.LeftButton == MouseButtonState.Pressed) SetProgress(e);
    }

    private void Progress_Up(object sender, MouseButtonEventArgs e)
    {
        if (!dragging) return;
        SetProgress(e);
        e.Handled = true;
        Progress.ReleaseMouseCapture();
        EndDrag();
    }

    private void Progress_LostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!Progress.IsMouseCaptureWithin) EndDrag();
    }

    private void EndDrag()
    {
        if (!dragging) return;
        dragging = false;
        ApplySeek();
    }

    private void Progress_Changed(object sender, Wpf.RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingPosition || playback == null) return;
        ShowTime(TimeSpan.FromSeconds(e.NewValue));
        if (dragging) return;
        // Coalesce keyboard repeats and clicks on the track.
        seekDelay.Stop();
        seekDelay.Start();
    }

    private void ApplySeek()
    {
        seekDelay.Stop();
        if (playback == null || !Progress.IsEnabled) return;
        // Keep only the latest requested position while Windows is still seeking.
        if (seekTarget != null || (buffering && clock.IsEnabled))
        {
            seekDelay.Start();
            return;
        }
        var target = TimeSpan.FromSeconds(Progress.Value);
        seekTarget = target;
        Status.Text = "Seeking…";
        Player.Position = target;
        if (!clock.IsEnabled)
        {
            seekTarget = null;
            Status.Text = "";
        }
    }

    private void StopStream()
    {
        playbackDeadline.Stop();
        clock.Stop();
        seekDelay.Stop();
        startupDelay.Stop();
        opening = ready = primed = false;
        dragging = buffering = playing = false;
        seekTarget = null;
        var stream = playback;
        playback = null;
        Player.Close();
        Player.Source = null;
        Player.Opacity = 1;
        Player.IsMuted = false;
        stream?.Dispose();
    }

    private void ClosePlayer()
    {
        if (viewedClip == null) return;
        ExitFullscreen();
        HideOverlay();
        StopStream();
        discussionRead?.Cancel();
        discussionRead = null;
        viewedClip = null;
        retryPosition = null;
        Viewer.Visibility = Wpf.Visibility.Collapsed;
        Clips.Visibility = FolderActions.Visibility = FolderBar.Visibility = Wpf.Visibility.Visible;
        Status.Text = TimeLabel.Text = "";
        BackButton.ToolTip = openFolder == null ? "All groups" : "Back to group";
        Viewer.DataContext = null;
        Comments.ItemsSource = null;
        CommentInput.Clear();
        Progress.Value = 0;
    }

    private void Speed_Changed(object sender, C.SelectionChangedEventArgs e)
    {
        if (Player != null && PlaybackSpeed.SelectedIndex >= 0)
            Player.SpeedRatio = (PlaybackSpeed.SelectedIndex + 1) * .25;
    }

    private void ShowOverlay()
    {
        PlaybackOverlay.Opacity = 1;
        PlaybackOverlay.IsHitTestVisible = true;
        overlayTimer.Stop();
        overlayTimer.Start();
    }

    private void HideOverlay()
    {
        overlayTimer.Stop();
        PlaybackOverlay.Opacity = 0;
        PlaybackOverlay.IsHitTestVisible = false;
    }

    private void Video_Enter(object sender, System.Windows.Input.MouseEventArgs e) => ShowOverlay();
    private void Video_Move(object sender, System.Windows.Input.MouseEventArgs e) => ShowOverlay();

    private void Video_Leave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (fullscreen == null && !dragging && !Volume.IsMouseCaptureWithin && !PlaybackSpeed.IsDropDownOpen)
            HideOverlay();
    }

    private void Video_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        PreviewSurface.Focus();
        if (PlayButton.IsEnabled) Play_Click(sender, e);
        e.Handled = true;
    }

    private void Fullscreen_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (fullscreen != null)
        {
            ExitFullscreen();
            return;
        }
        if (!FullscreenButton.IsEnabled || playback == null) return;
        var window = new Wpf.Window
        {
            Title = "ClipIt · Fullscreen", Background = Wpf.Media.Brushes.Black, WindowStyle = Wpf.WindowStyle.None,
            ResizeMode = Wpf.ResizeMode.NoResize, ShowInTaskbar = true, Owner = Wpf.Window.GetWindow(this),
            WindowStartupLocation = Wpf.WindowStartupLocation.CenterOwner, Width = 640, Height = 360
        };
        fullscreen = window;
        window.SourceInitialized += (_, _) =>
            System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).Handle).AddHook(Win32.FitMaximizedWindow);
        window.PreviewKeyDown += Page_KeyDown;
        window.Closing += (_, args) =>
        {
            if (fullscreen == null) return;
            args.Cancel = true;
            ExitFullscreen();
        };
        Viewer.Children.Remove(PreviewSurface);
        window.Content = PreviewSurface;
        window.Show();
        window.WindowState = Wpf.WindowState.Maximized;
        window.Activate();
        PreviewSurface.Focus();
        ShowOverlay();
    }

    private void ExitFullscreen()
    {
        if (fullscreen == null) return;
        var window = fullscreen;
        fullscreen = null;
        window.Content = null;
        Viewer.Children.Add(PreviewSurface);
        window.Close();
        if (VideoArea.IsMouseOver) ShowOverlay();
        else HideOverlay();
    }

    private void Back_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (viewedClip != null) ClosePlayer();
        else if (openFolder != null)
        {
            openFolder = null;
            ResetFiltersToDefault();
        }
        else ShowGroups();
    }

    private void Page_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (viewedClip != null && Overlay.Visibility != Wpf.Visibility.Visible)
        {
            if (CommentInput.IsKeyboardFocusWithin && e.Key != Key.Escape) return;
            if (e.Key == Key.F && FullscreenButton.IsEnabled) Fullscreen_Click(sender, e);
            else if (e.Key == Key.Space && PlayButton.IsEnabled && e.OriginalSource is not (C.Button or C.ComboBox)) Play_Click(sender, e);
            else if (e.Key == Key.Escape && fullscreen != null) ExitFullscreen();
            else if (e.Key != Key.Escape) return;
            else Back_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (operation != null) operation.Cancel();
        else if (Overlay.Visibility == Wpf.Visibility.Visible) CloseDialog();
        else if (current != null) Back_Click(sender, e);
        else return;
        e.Handled = true;
    }

    public void Dispose()
    {
        disposed = true;
        StopThumbnails();
        operation?.Cancel();
        ClosePlayer();
    }
}
