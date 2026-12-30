using ClipIt.Groups;
using System.Windows.Input;
using Wpf = System.Windows;
using C = System.Windows.Controls;

namespace ClipIt;

public partial class GroupUpload : C.UserControl
{
    private string path = "";
    private string game = "";
    private Membership? target;
    private CancellationTokenSource? operation;
    internal bool Busy => operation != null;
    internal event Action<string>? Finished;

    public GroupUpload() => InitializeComponent();

    internal void Open(string clip, string gameName, Membership[] groups)
    {
        path = clip;
        game = gameName;
        Destinations.ItemsSource = groups;
        Visibility = Wpf.Visibility.Visible;
        ShowPicker();
    }

    private void ShowPicker()
    {
        target = null;
        Heading.Text = "Upload to Group";
        Details.Visibility = Upload.Visibility = Back.Visibility = Wpf.Visibility.Collapsed;
        Destinations.Visibility = Wpf.Visibility.Visible;
        Destinations.SelectedIndex = 0;
        Feedback.Text = "";
        Destinations.Focus();
    }

    private void Choose(Membership group)
    {
        target = group;
        Heading.Text = "Name your clip";
        Destination.Text = group.Name;
        Destinations.Visibility = Wpf.Visibility.Collapsed;
        Details.Visibility = Upload.Visibility = Back.Visibility = Wpf.Visibility.Visible;
        TitleInput.Clear();
        Upload.IsEnabled = false;
        Feedback.Text = "";
        TitleInput.Focus();
    }

    private void Group_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Wpf.DependencyObject source &&
            C.ItemsControl.ContainerFromElement(Destinations, source) is C.ListBoxItem { DataContext: Membership group })
        {
            e.Handled = true;
            Choose(group);
        }
    }

    private void Group_Key(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Destinations.SelectedItem is Membership group)
        {
            e.Handled = true;
            Choose(group);
        }
    }

    private void Name_Changed(object sender, C.TextChangedEventArgs e)
    {
        if (Upload != null) Upload.IsEnabled = !Busy && !string.IsNullOrWhiteSpace(TitleInput.Text);
    }

    private void Back_Click(object sender, Wpf.RoutedEventArgs e) => ShowPicker();
    private void Cancel_Click(object sender, Wpf.RoutedEventArgs e) => Cancel();

    internal void Cancel()
    {
        if (operation != null) operation.Cancel();
        else Close("");
    }

    private void Close(string message)
    {
        Visibility = Wpf.Visibility.Collapsed;
        Destinations.ItemsSource = null;
        target = null;
        Finished?.Invoke(message);
    }

    private void Upload_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Cancel();
        else if (e.Key == Key.Enter && TitleInput.IsKeyboardFocusWithin && Upload.IsEnabled) Upload_Click(sender, e);
        else return;
        e.Handled = true;
    }

    private async void Upload_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (Busy || target == null || string.IsNullOrWhiteSpace(TitleInput.Text)) return;
        using var source = new CancellationTokenSource();
        operation = source;
        Back.IsEnabled = TitleInput.IsEnabled = Upload.IsEnabled = false;
        Feedback.Text = "Preparing the streaming copy…";
        Transfer.Value = 0;
        Transfer.IsIndeterminate = true;
        Transfer.Visibility = Wpf.Visibility.Visible;
        var progress = new Progress<double>(fraction =>
        {
            if (operation != source) return;
            Transfer.IsIndeterminate = false;
            Transfer.Value = fraction;
            Feedback.Text = fraction < 1 ? $"Uploading {(int)(fraction * 100)}%" : "Waiting for the server…";
        });
        try
        {
            await GroupClient.Upload(target, path, TitleInput.Text.Trim(), game, progress, source.Token);
            Close($"Uploaded to {target.Name}.");
        }
        catch (OperationCanceledException)
        {
            if (source.IsCancellationRequested) Close("Upload canceled.");
            else Feedback.Text = "Upload timed out. Try again.";
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        finally
        {
            operation = null;
            Back.IsEnabled = TitleInput.IsEnabled = Upload.IsEnabled = true;
            Transfer.Visibility = Wpf.Visibility.Collapsed;
        }
    }
}
