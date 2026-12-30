using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Wpf = System.Windows;
using Media = System.Windows.Media;
using Forms = System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Text.Json;

namespace ClipIt;

public partial class ClipWindow : Wpf.Window
{
    private Settings settings;
    private readonly Supervisor recorder;
    private readonly Forms.NotifyIcon tray;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Forms.ToolStripMenuItem trayPause;
    private HwndSource? source;
    private RegisteredWaitHandle? showRequestWait;
    private nint handle;
    private uint modifiers, key;
    private int hotkeyId = 1;
    private int libraryHotkeyId = 3;
    private bool libraryRegistered;
    private bool registered, quitting, restartRequested, dirty, populating = true;
    private bool capturingShortcut;
    private string lastPath = "";
    private ClipLibrary? library;
    private GroupsPage? groups;
    private readonly GroupNotifications groupNotifications;
    private readonly AppUpdates updates = new();
    private readonly RecordingOverlay recordingOverlay = new();
    private readonly RecordingOverlay separateRecordingOverlay = new();
    private readonly CaptureChime captureChime = new();
    private int driveCheckGeneration;
    private string captureBaseline = "";
    private enum NoticeArea { Capture, Quality, Location, Application, Audio }
    private static readonly Media.Brush Blue = Brush("#72AAFF"), Green = Brush("#55D9AB"), Amber = Brush("#F2BC66"), Gray = Brush("#7D91AF");

    public ClipWindow()
    {
        ControlInput.Install();
        InitializeComponent();
        Title = "ClipIt " + AppUpdates.Version;
        VersionLabel.Text = "ClipIt " + AppUpdates.Version;
        HeaderVersion.Text = " /  INSTANT REPLAY · " + AppUpdates.Version;
        updates.Changed += UpdateStatus;
        Dispatcher.BeginInvoke(new Action(async () => { UpdateStatus(); await updates.Check(); }));
        Height = Math.Max(MinHeight, Math.Min(Height, Wpf.SystemParameters.WorkArea.Height - 40));
        settings = Settings.Load(); modifiers = settings.Modifiers; key = settings.Key;
        if (StartupRegistration.Available)
        {
            try { settings = settings with { StartWithWindows = StartupRegistration.Enabled }; }
            catch (Exception ex) { Log.Write("Could not read Windows startup: " + ex.Message); }
        }
        StartWindowsToggle.IsChecked = settings.StartWithWindows;
        StartMinimizedToggle.IsChecked = settings.StartMinimized;
        StartMinimizedRow.Visibility = settings.StartWithWindows ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        StartWindowsToggle.IsEnabled = StartupRegistration.Available;
        StartupHint.Text = StartupRegistration.Available ? "Open ClipIt automatically when you sign in." : "Available in the installed app. Development instances stay separate.";
        OverlayToggle.IsChecked = settings.Overlay;
        CaptureOverlayCorner.SelectedCorner = settings.OverlayCorner;
        RamBufferToggle.IsChecked = settings.BufferInMemory;
        StartWindowsToggle.Checked += GeneralSetting_Changed; StartWindowsToggle.Unchecked += GeneralSetting_Changed;
        StartMinimizedToggle.Checked += GeneralSetting_Changed; StartMinimizedToggle.Unchecked += GeneralSetting_Changed;
        OverlayToggle.Checked += (_, _) => SaveCaptureOverlay();
        OverlayToggle.Unchecked += (_, _) => SaveCaptureOverlay();
        CaptureOverlayCorner.CornerChanged += (_, _) => SaveCaptureOverlay();
        RamBufferToggle.Checked += GeneralSetting_Changed; RamBufferToggle.Unchecked += GeneralSetting_Changed;
        recorder = new(settings);
        MicrophoneBoost.Maximum = RecordingMicBoost.Maximum = Settings.MaximumMicrophoneBoostDb;
        InitializeRecording();
        FolderBox.Text = settings.Folder;
        PortalFolderBox.Text = settings.PortalFolder;
        ClearPortalButton.IsEnabled = PortalFolderBox.Text.Length > 0;
        ShortcutBox.Text = settings.Shortcut.Replace("+", " + ");
        LibraryShortcutBox.Text = settings.LibraryShortcut.Replace("+", " + ");
        var screens = Forms.Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var screen = screens[i];
            string name = DisplayNames.Get(screen.DeviceName);
            MonitorBox.Items.Add(new DisplayChoice(screen.DeviceName,
                name.Length > 0 ? $"{name} · {i + 1}" : $"Display {i + 1}", screen.Bounds.Height));
        }
        MonitorBox.SelectedIndex = Math.Max(0, MonitorBox.Items.Cast<DisplayChoice>().ToList().FindIndex(s => s.Id == settings.Monitor));
        RefreshResolutions(settings.Height);
        FpsBox.Items.Add("30 FPS"); FpsBox.Items.Add("60 FPS"); FpsBox.SelectedIndex = settings.Fps == 30 ? 0 : 1;
        for (int seconds = 30; seconds <= 600; seconds += 30) ReplayLengthBox.Items.Add(ReplayTime(seconds));
        ReplayLengthBox.SelectedIndex = settings.ReplaySeconds / 30 - 1;
        ReplayLengthLabel.Text = "Replay Length: " + ReplayTime(settings.ReplaySeconds);
        BufferTime.Text = $"00:00 / {settings.ReplaySeconds / 60:00}:{settings.ReplaySeconds % 60:00}";
        BitrateBox.Text = (settings.Bitrate / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        UpdateEstimatedSize();
        MicToggle.IsChecked = settings.Microphone; CursorToggle.IsChecked = settings.Cursor;
        MicrophoneBox.Items.Add(new AudioDevice(settings.MicrophoneDevice, settings.MicrophoneDevice == "default" ? "System default microphone" : "Saved microphone · checking devices…"));
        MicrophoneBox.SelectedIndex = 0;
        NoiseSuppressionToggle.IsChecked = settings.NoiseSuppression;
        MicrophoneBoost.Value = settings.MicrophoneBoostDb;
        RefreshGameApps();

        FolderBox.TextChanged += (_, _) => MarkDirty(NoticeArea.Location);
        BitrateBox.TextChanged += (_, _) => { MarkDirty(); UpdateEstimatedSize(); };
        ReplayLengthBox.SelectionChanged += (_, _) => { MarkDirty(); UpdateEstimatedSize(); };
        MonitorBox.SelectionChanged += (_, _) => { if (populating) return; RefreshResolutions(SelectedHeight); SuggestBitrate(); MarkDirty(); };
        QualityBox.SelectionChanged += (_, _) => { SuggestBitrate(); MarkDirty(); };
        FpsBox.SelectionChanged += (_, _) => { SuggestBitrate(); MarkDirty(); };
        MicToggle.Checked += (_, _) => MarkDirty(NoticeArea.Audio);
        MicToggle.Unchecked += (_, _) => MarkDirty(NoticeArea.Audio);
        NoiseSuppressionToggle.Checked += NoiseSuppression_Changed;
        NoiseSuppressionToggle.Unchecked += NoiseSuppression_Changed;
        MicrophoneBox.SelectionChanged += (_, _) =>
        {
            if (populating) return;
            MarkDirty(NoticeArea.Audio);
            if (micTest?.ForRecording == false) StartMicTest(forRecording: false);
        };
        MicrophoneBox.DropDownOpened += (_, _) => recorder.RefreshMicrophones();
        MicrophoneBoost.ValueChanged += (_, _) => { MarkDirty(NoticeArea.Audio); UpdateMicTestMeter(); };
        GameAppBox.SelectionChanged += (_, _) => MarkDirty(NoticeArea.Application);
        CursorToggle.Checked += (_, _) => MarkDirty(NoticeArea.Audio); CursorToggle.Unchecked += (_, _) => MarkDirty(NoticeArea.Audio);
        populating = false;
        captureBaseline = CaptureSelection();
        ApplyButton.IsEnabled = false;
        _ = UpdateBufferDriveWarning();

        var menu = new Forms.ContextMenuStrip
        {
            BackColor = System.Drawing.Color.FromArgb(17, 26, 41), ForeColor = System.Drawing.Color.FromArgb(224, 234, 249),
            Font = new System.Drawing.Font("Segoe UI", 10), ShowImageMargin = false,
            Renderer = new TrayRenderer(), Padding = new Forms.Padding(5)
        };
        menu.Items.Add("Open ClipIt", null, (_, _) => ShowSettings());
        menu.Items.Add("Save clip", null, (_, _) => recorder.Save());
        menu.Items.Add("Your Clips", null, (_, _) => ShowLibrary());
        menu.Items.Add("Open clips folder", null, (_, _) => OpenFolder());
        menu.Items.Add("Start / stop recording", null, (_, _) => ToggleRecording());
        trayPause = new Forms.ToolStripMenuItem("Pause Instant Replay", null, (_, _) => recorder.Toggle());
        menu.Items.Add(trayPause);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit ClipIt", null, (_, _) => Quit());
        foreach (Forms.ToolStripItem item in menu.Items) item.Padding = new Forms.Padding(10, 6, 10, 6);
        var resource = Wpf.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/ClipIt.ico"));
        using var iconStream = resource.Stream;
        var appIcon = new System.Drawing.Icon(iconStream);
        tray = new Forms.NotifyIcon { Text = "ClipIt · starting", Icon = appIcon, Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => ShowSettings();
        recorder.Message += OnRecorderMessage;
        timer.Tick += (_, _) => Tick();
        groupNotifications = new GroupNotifications(UpdateGroupsBadge);
        SourceInitialized += (_, _) =>
        {
            handle = new WindowInteropHelper(this).Handle;
            source = HwndSource.FromHwnd(handle); source.AddHook(WindowMessage); source.AddHook(Win32.FitMaximizedWindow);
            if (Program.ShowRequested is { } request)
            {
                showRequestWait = ThreadPool.RegisterWaitForSingleObject(request, (_, _) =>
                    Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                    {
                        if (!cleaned && !quitting) ShowSettings();
                    }), null, Timeout.Infinite, false);
            }
            int enabled = 1, corners = 2;
            DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
            DwmSetWindowAttribute(handle, 33, ref corners, sizeof(int));
            registered = Win32.RegisterHotKey(handle, hotkeyId, settings.Modifiers | 0x4000, settings.Key);
            if (!registered) Notice($"{settings.Shortcut} is already in use. Choose a different capture shortcut.", true, NoticeArea.Location);
            libraryRegistered = Win32.RegisterHotKey(handle, libraryHotkeyId, settings.LibraryModifiers | 0x4000, settings.LibraryKey);
            if (!libraryRegistered) Notice($"Your Clips shortcut {settings.LibraryShortcut} is already in use. Choose a different Your Clips shortcut.", true, NoticeArea.Location);
            recordingRegistered = Win32.RegisterHotKey(handle, recordingHotkeyId, settings.Recording.Modifiers | 0x4000, settings.Recording.Key);
            if (!recordingRegistered) RecordingStatus.Text = "The recording shortcut is already in use. Choose another shortcut.";
            timer.Start();
            groupNotifications.Start();
        };
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        Closing += OnClosing;
        Closed += (_, _) => Cleanup();
        SizeChanged += (_, _) => UpdateBuffer();
        NotesOverlay.SizeChanged += (_, _) => SizePatchNotes();
        NotesPopup.CloseRequested += (_, _) =>
        {
            NotesOverlay.Visibility = Wpf.Visibility.Collapsed;
            MainContent.IsEnabled = true;
            if (PatchNotesButton.IsVisible) PatchNotesButton.Focus();
        };
        Wpf.Application.Current.SessionEnding += (_, _) => { quitting = true; Cleanup(); };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) library?.PausePlayback();
            else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowPendingPatchNotes);
        };
        CapturePanel.IsVisibleChanged += (_, _) => { if (!CapturePanel.IsVisible) StopMicTest(); };
        RecordingPanel.IsVisibleChanged += (_, _) => { if (!RecordingPanel.IsVisible) StopMicTest(); };
        StateChanged += (_, _) =>
        {
            if (WindowState == Wpf.WindowState.Minimized)
            {
                StopMicTest();
                groups?.PausePlayback();
            }
            else ShowPendingPatchNotes();
        };
    }

    private void Tick()
    {
        if (restartRequested) { restartRequested = false; recorder.Restart(); }
        recorder.Tick();
        bool active = recorder.Recording;
        var color = active ? Green : recorder.Enabled ? Amber : Gray;
        LiveDot.Fill = SideDot.Fill = color;
        LiveLabel.Foreground = color;
        LiveLabel.Text = active ? "RECORDING" : recorder.Enabled ? "RECONNECTING" : "PAUSED";
        SideStatus.Text = active ? "Recording is active" : recorder.Enabled ? "Restoring capture" : "Recording paused";
        StatusTitle.Text = RecordingMessage(recorder.Enabled, active, recorder.Seconds, settings.ReplaySeconds);
        ReplayLengthLabel.Text = "Replay Length: " + ReplayTime(settings.ReplaySeconds);
        StatusTitle.ToolTip = recorder.Status;
        TickRecording();
        SaveClipButton.IsEnabled = active && !recorder.Saving;
        SaveButtonText.Text = recorder.Saving ? "Saving…" : "Save clip";
        PauseButton.Content = recorder.Enabled ? "Pause Instant Replay" : "Resume Instant Replay";
        trayPause.Text = recorder.Enabled ? "Pause Instant Replay" : "Resume Instant Replay";
        BufferDescription.Text = active ? (recorder.Seconds >= settings.ReplaySeconds ? "Full replay buffer  ·  " + settings.Shortcut.Replace("+", " + ") : "Building your replay buffer") : recorder.Enabled ? "Waiting for capture" : "Replay buffer paused";
        BufferTime.Text = $"{recorder.Seconds / 60:00}:{recorder.Seconds % 60:00} / {settings.ReplaySeconds / 60:00}:{settings.ReplaySeconds % 60:00}";
        UpdateBuffer();
        string tooltip = $"ClipIt - {(active ? "Active" : "Inactive")} - {settings.Shortcut.Replace("+", " + ")}";
        tray.Text = tooltip.Length <= 63 ? tooltip : tooltip[..63];
    }

    private void UpdateBuffer()
    {
        if (BufferFill.Parent is Wpf.FrameworkElement p) BufferFill.Width = p.ActualWidth * Math.Clamp((double)recorder.Seconds / settings.ReplaySeconds, 0, 1);
    }

    private static string ReplayTime(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
    internal static string RecordingMessage(bool enabled, bool active, int buffered, int length)
    {
        if (!enabled) return "Recording has been paused.";
        if (!active || buffered < length) return "Replay buffer is building";
        int minutes = length / 60, seconds = length % 60;
        string duration = minutes > 0 ? $"{minutes} {(minutes == 1 ? "minute" : "minutes")}" : "";
        if (seconds > 0) duration += (minutes > 0 ? " " : "") + $"{seconds} {(seconds == 1 ? "second" : "seconds")}";
        return $"Recording is active. Last {duration} ready for capture.";
    }
    private int SelectedHeight => QualityBox.SelectedItem is int height ? height : settings.Height;
    private void RefreshResolutions(int preferred)
    {
        if (MonitorBox.SelectedItem is not DisplayChoice display) return;
        bool previous = populating; populating = true;
        int[] choices = CaptureQuality.Resolutions(display.Height);
        QualityBox.Items.Clear();
        foreach (int height in choices) QualityBox.Items.Add(height);
        QualityBox.SelectedItem = choices.LastOrDefault(h => h <= preferred, choices[0]);
        populating = previous;
    }
    private void SuggestBitrate()
    {
        if (populating || FpsBox.SelectedIndex < 0) return;
        BitrateBox.Text = (CaptureQuality.RecommendedBitrate(SelectedHeight, FpsBox.SelectedIndex == 0 ? 30 : 60) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
    }
    private void UpdateEstimatedSize()
    {
        if (!double.TryParse(BitrateBox.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out double mbps) || !double.IsFinite(mbps) || mbps < 5 || mbps > 100 || ReplayLengthBox.SelectedIndex < 0)
        { EstimatedSizeLabel.Text = "Enter a bitrate from 5 to 100 Mbps to estimate file size."; return; }
        double bytes = Settings.EstimateClipBytes(mbps, (ReplayLengthBox.SelectedIndex + 1) * 30);
        EstimatedSizeLabel.Text = bytes >= 1_000_000_000 ? $"Estimated file size: ~{bytes / 1_000_000_000:0.00} GB per full clip" : $"Estimated file size: ~{bytes / 1_000_000:0} MB per full clip";
    }

    private void OnRecorderMessage(WorkerMessage message)
    {
        switch (message.Type)
        {
            case "application": GameCaptureStatus.Text = message.Text; break;
            case "microphones":
                UpdateMicrophoneDevices(JsonSerializer.Deserialize<List<AudioDevice>>(message.Text) ?? []);
                break;
            case "started":
                MonitorBox.ToolTip = message.Text;
                break;
            case "capture-requested":
                captureChime.Play();
                SaveClipButton.IsEnabled = false;
                SaveButtonText.Text = "Saving…";
                break;
            case "saved":
                library?.Refresh();
                lastPath = message.Path;
                LastClipLabel.Text = "Last saved  ·  " + Path.GetFileName(lastPath);
                LastClipLabel.ToolTip = lastPath;
                Notice("Clip saved. " + Path.GetFileName(lastPath));
                Log.Write("Saved clip: " + lastPath);
                recordingOverlay.FlashSaved();
                break;
            case "error": case "notice":
                Notice(message.Text, message.Type == "error");
                break;
            case "recovering":
                Notice(message.Text + " The replay buffer will refill after recovery.", true);
                break;
        }
    }

    private void UpdateMicrophoneDevices(List<AudioDevice> devices)
    {
        if (!recordingDevices.SequenceEqual(devices)) UpdateRecordingDevices(devices);
        string selected = (MicrophoneBox.SelectedItem as AudioDevice)?.Id ?? settings.MicrophoneDevice;
        var available = devices.ToList();
        if (available.All(d => d.Id != selected)) available.Add(new(selected, "Unavailable microphone · saved selection"));
        if (MicrophoneBox.Items.Cast<AudioDevice>().SequenceEqual(available)) return;
        bool wasPopulating = populating; populating = true;
        MicrophoneBox.Items.Clear();
        foreach (var device in available) MicrophoneBox.Items.Add(device);
        MicrophoneBox.SelectedItem = available.First(d => d.Id == selected);
        populating = wasPopulating;
    }

    private string CaptureSelection() => JsonSerializer.Serialize(new
    {
        Folder = FolderBox.Text.Trim().TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant(),
        Monitor = (MonitorBox.SelectedItem as DisplayChoice)?.Id, Height = SelectedHeight,
        Fps = FpsBox.SelectedIndex, Replay = ReplayLengthBox.SelectedIndex,
        Bitrate = double.TryParse(BitrateBox.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out double mbps) && double.IsFinite(mbps) ? mbps.ToString("0.###", CultureInfo.InvariantCulture) : BitrateBox.Text.Trim(),
        Microphone = MicToggle.IsChecked, Cursor = CursorToggle.IsChecked,
        Device = (MicrophoneBox.SelectedItem as AudioDevice)?.Id,
        NoiseSuppression = NoiseSuppressionToggle.IsChecked,
        Boost = (int)MicrophoneBoost.Value,
        Game = (GameAppBox.SelectedItem as CaptureApp)?.Token
    });
    private void MarkDirty(NoticeArea area = NoticeArea.Quality)
    {
        if (populating) return;
        ClearNotice(area);
        dirty = CaptureSelection() != captureBaseline;
        ApplyButton.IsEnabled = dirty;
        PendingSettingsBar.Visibility = dirty ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        SettingsHint.Text = "Changes have been made";
        SettingsSubtext.Text = "Apply when you're ready. Your current capture continues until then.";
    }

    private void GeneralSetting_Changed(object sender, Wpf.RoutedEventArgs e)
    {
        if (populating) return;
        var previous = settings;
        bool startupChanged = (StartWindowsToggle.IsChecked == true) != settings.StartWithWindows;
        bool storageChanged = (RamBufferToggle.IsChecked == true) != settings.BufferInMemory;
        try
        {
            if (storageChanged && (recorder.Saving || library?.Busy == true)) throw new InvalidOperationException("Wait for your clip to finish saving before changing replay storage.");
            var updated = settings with { StartWithWindows = StartWindowsToggle.IsChecked == true,
                StartMinimized = StartMinimizedToggle.IsChecked == true, BufferInMemory = RamBufferToggle.IsChecked == true };
            if (startupChanged) StartupRegistration.Apply(updated.StartWithWindows);
            try { updated.Save(); }
            catch { if (startupChanged) StartupRegistration.Apply(previous.StartWithWindows); throw; }
            settings = updated; recorder.Settings = updated;
            if (storageChanged) recorder.Restart();
            GeneralSettingsStatus.Text = storageChanged ? "Replay storage saved. A fresh buffer starts when recording is active." : "Settings saved.";
        }
        catch (Exception ex)
        {
            populating = true;
            StartWindowsToggle.IsChecked = previous.StartWithWindows;
            StartMinimizedToggle.IsChecked = previous.StartMinimized;
            RamBufferToggle.IsChecked = previous.BufferInMemory;
            populating = false;
            GeneralSettingsStatus.Text = "Could not save settings: " + ex.Message;
        }
        StartMinimizedRow.Visibility = settings.StartWithWindows ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        _ = UpdateBufferDriveWarning();
    }

    private void SaveCaptureOverlay()
    {
        if (populating) return;
        var updated = settings with { Overlay = OverlayToggle.IsChecked == true, OverlayCorner = CaptureOverlayCorner.SelectedCorner };
        if (updated == settings) return;
        try
        {
            updated.Save();
            settings = updated;
            recorder.Settings = updated;
            CaptureOverlayError.Visibility = Wpf.Visibility.Collapsed;
            UpdateOverlays();
        }
        catch (Exception ex)
        {
            populating = true;
            OverlayToggle.IsChecked = settings.Overlay;
            CaptureOverlayCorner.SelectedCorner = settings.OverlayCorner;
            populating = false;
            CaptureOverlayError.Text = "Could not save overlay settings. " + ex.Message;
            CaptureOverlayError.Visibility = Wpf.Visibility.Visible;
        }
    }

    private async Task UpdateBufferDriveWarning()
    {
        int generation = ++driveCheckGeneration;
        BufferDriveWarning.Visibility = Wpf.Visibility.Collapsed;
        if (settings.BufferInMemory) return;
        string folder = settings.Folder;
        var kind = await Task.Run(() => BufferDrive.Detect(folder));
        if (cleaned || generation != driveCheckGeneration) return;
        string warning = BufferDrive.Warning(kind);
        BufferDriveWarningText.Text = warning;
        BufferDriveWarning.Visibility = warning.Length > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        if (kind == BufferDriveKind.HardDisk) Notice(warning, true, NoticeArea.Location);
    }

    private void Apply_Click(object sender, Wpf.RoutedEventArgs e)
    {
        NoticeArea area = NoticeArea.Location;
        try
        {
            if (string.IsNullOrWhiteSpace(FolderBox.Text)) throw new ArgumentException("Choose a save folder for your clips.");
            string saveFolder = Path.GetFullPath(FolderBox.Text.Trim());
            area = NoticeArea.Quality;
            if (!double.TryParse(BitrateBox.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out double mbps) || !double.IsFinite(mbps) || mbps < 5 || mbps > 100)
                throw new ArgumentException("Enter a video bitrate between 5 and 100 Mbps.");
            var updated = (settings with
            {
                Folder = saveFolder, Monitor = ((DisplayChoice)MonitorBox.SelectedItem!).Id,
                Height = SelectedHeight, Fps = FpsBox.SelectedIndex == 0 ? 30 : 60,
                Bitrate = (int)Math.Round(mbps * 1000), Microphone = MicToggle.IsChecked == true, Cursor = CursorToggle.IsChecked == true,
                ReplaySeconds = (ReplayLengthBox.SelectedIndex + 1) * 30,
                MicrophoneDevice = (MicrophoneBox.SelectedItem as AudioDevice)?.Id ?? "default",
                NoiseSuppression = NoiseSuppressionToggle.IsChecked == true,
                MicrophoneBoostDb = (int)MicrophoneBoost.Value,
                GameWindow = (GameAppBox.SelectedItem as CaptureApp)?.Token ?? "auto",
                Modifiers = modifiers, Key = key
            }).Validated();
            area = NoticeArea.Location;
            Directory.CreateDirectory(updated.Folder);
            string probe = Path.Combine(updated.Folder, ".clipit-check-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe)) { } File.Delete(probe);
            bool changedKey = updated.Key != settings.Key || updated.Modifiers != settings.Modifiers || !registered;
            int newId = hotkeyId == 1 ? 2 : 1;
            if (changedKey && !Win32.RegisterHotKey(handle, newId, updated.Modifiers | 0x4000, updated.Key))
                throw new InvalidOperationException("That shortcut is already in use by another app. Choose a different combination.");
            try { updated.Save(); }
            catch { if (changedKey) Win32.UnregisterHotKey(handle, newId); throw; }
            if (changedKey) { if (registered) Win32.UnregisterHotKey(handle, hotkeyId); hotkeyId = newId; registered = true; }
            settings = updated; recorder.Settings = updated; recorder.Restart();
            _ = UpdateBufferDriveWarning();
            UpdateLibraryFolder();
            RefreshRecordingCaptureDefaults();
            populating = true; FolderBox.Text = settings.Folder; populating = false;
            captureBaseline = CaptureSelection(); MarkDirty(); ClearNotices();
        }
        catch (Exception ex) { Notice(ex.Message, true, area); }
    }

    private void Shortcut_KeyDown(object sender, Wpf.Input.KeyEventArgs e)
    {
        e.Handled = true;
        var pressed = e.Key == Key.System ? e.SystemKey : e.Key;
        if (pressed == Key.Tab) { e.Handled = false; return; }
        if (pressed == Key.Escape) { ShowShortcut(); ClearNotice(NoticeArea.Location); Keyboard.ClearFocus(); return; }
        if (pressed is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        var mods = Keyboard.Modifiers;
        bool forRecording = ReferenceEquals(sender, RecordingShortcutBox);
        if (!mods.HasFlag(ModifierKeys.Control) && !mods.HasFlag(ModifierKeys.Alt))
        {
            if (forRecording) RecordingStatus.Text = "Include Ctrl or Alt in your shortcut.";
            else Notice("Include Ctrl or Alt in your shortcut.", true, NoticeArea.Location);
            return;
        }
        uint enteredModifiers = (mods.HasFlag(ModifierKeys.Control) ? 2u : 0) | (mods.HasFlag(ModifierKeys.Alt) ? 1u : 0) | (mods.HasFlag(ModifierKeys.Shift) ? 4u : 0) | (mods.HasFlag(ModifierKeys.Windows) ? 8u : 0);
        SaveShortcutCore(enteredModifiers, (uint)KeyInterop.VirtualKeyFromKey(pressed), ReferenceEquals(sender, LibraryShortcutBox), forRecording);
    }
    internal bool SaveShortcut(uint enteredModifiers, uint enteredKey) => SaveShortcutCore(enteredModifiers, enteredKey, false);
    internal bool SaveLibraryShortcut(uint enteredModifiers, uint enteredKey) => SaveShortcutCore(enteredModifiers, enteredKey, true);
    private bool SaveShortcutCore(uint enteredModifiers, uint enteredKey, bool forLibrary, bool forRecording = false)
    {
        int previousId = forRecording ? recordingHotkeyId : forLibrary ? libraryHotkeyId : hotkeyId;
        bool wasRegistered = forRecording ? recordingRegistered : forLibrary ? libraryRegistered : registered;
        int newId = previousId % 2 == 0 ? previousId - 1 : previousId + 1;
        bool changed = enteredModifiers != (forRecording ? settings.Recording.Modifiers : forLibrary ? settings.LibraryModifiers : settings.Modifiers)
            || enteredKey != (forRecording ? settings.Recording.Key : forLibrary ? settings.LibraryKey : settings.Key) || !wasRegistered;
        try
        {
            var updated = (forRecording ? settings with { Recording = settings.Recording with { Modifiers = enteredModifiers, Key = enteredKey } }
                : forLibrary ? settings with { LibraryModifiers = enteredModifiers, LibraryKey = enteredKey }
                : settings with { Modifiers = enteredModifiers, Key = enteredKey }).Validated();
            if (updated.Key == updated.LibraryKey && updated.Modifiers == updated.LibraryModifiers)
                throw new InvalidOperationException("Capture and Your Clips must use different shortcuts.");
            if ((updated.Recording.Key, updated.Recording.Modifiers) == (updated.Key, updated.Modifiers)
                || (updated.Recording.Key, updated.Recording.Modifiers) == (updated.LibraryKey, updated.LibraryModifiers))
            {
                if (forRecording || recordingRegistered)
                    throw new InvalidOperationException("Recording must use a different shortcut from Capture and Your Clips.");
            }
            if (changed && !Win32.RegisterHotKey(handle, newId, enteredModifiers | 0x4000, enteredKey))
                throw new InvalidOperationException("That shortcut is already in use. Your previous shortcut is still active.");
            try { updated.Save(); }
            catch { if (changed) Win32.UnregisterHotKey(handle, newId); throw; }
            if (changed)
            {
                if (wasRegistered) Win32.UnregisterHotKey(handle, previousId);
                if (forRecording) { recordingHotkeyId = newId; recordingRegistered = true; }
                else if (forLibrary) { libraryHotkeyId = newId; libraryRegistered = true; }
                else { hotkeyId = newId; registered = true; }
            }
            settings = updated; recorder.Settings = updated; modifiers = updated.Modifiers; key = updated.Key;
            ShowShortcut();
            if (forRecording && !session.Busy) RecordingStatus.Text = "Recording shortcut saved.";
            ClearNotice(NoticeArea.Location);
            return true;
        }
        catch (Exception ex)
        {
            if (forRecording) RecordingStatus.Text = ex.Message;
            else Notice(ex.Message, true, NoticeArea.Location);
            ShowShortcut();
            return false;
        }
    }
    private void ShowShortcut()
    {
        ShortcutBox.FontStyle = Wpf.FontStyles.Normal;
        ShortcutBox.Text = settings.Shortcut.Replace("+", " + ");
        LibraryShortcutBox.FontStyle = Wpf.FontStyles.Normal;
        LibraryShortcutBox.Text = settings.LibraryShortcut.Replace("+", " + ");
        RecordingShortcutBox.FontStyle = Wpf.FontStyles.Normal;
        RecordingShortcutBox.Text = settings.RecordingShortcut.Replace("+", " + ");
    }
    private void BeginShortcutInput(System.Windows.Controls.TextBox box)
    {
        ClearNotice(NoticeArea.Location);
        capturingShortcut = true;
        box.Text = "Input keybind";
        box.FontStyle = Wpf.FontStyles.Italic;
    }
    private void Shortcut_Click(object sender, MouseButtonEventArgs e)
    {
        var box = (System.Windows.Controls.TextBox)sender;
        box.Focus(); BeginShortcutInput(box); e.Handled = true;
    }
    private void Shortcut_Focused(object sender, KeyboardFocusChangedEventArgs e)
    {
        BeginShortcutInput((System.Windows.Controls.TextBox)sender);
    }
    private void Shortcut_Blurred(object sender, KeyboardFocusChangedEventArgs e)
    {
        capturingShortcut = false;
        ShowShortcut();
        ClearNotice(NoticeArea.Location);
    }
    private void Browse_Click(object sender, Wpf.RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog { Description = "Choose where ClipIt saves your clips", UseDescriptionForTitle = true, SelectedPath = FolderBox.Text };
        if (dialog.ShowDialog(new OwnerWindow(handle)) == Forms.DialogResult.OK) FolderBox.Text = dialog.SelectedPath;
    }
    private void OpenFolder_Click(object sender, Wpf.RoutedEventArgs e) => OpenFolder();
    private void BrowsePortal_Click(object sender, Wpf.RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Choose a Portal Clips folder", UseDescriptionForTitle = true,
            SelectedPath = PortalFolderBox.Text, ShowNewFolderButton = false
        };
        if (dialog.ShowDialog(new OwnerWindow(handle)) == Forms.DialogResult.OK) SavePortalFolder(dialog.SelectedPath);
    }
    private void ClearPortal_Click(object sender, Wpf.RoutedEventArgs e) => SavePortalFolder("");
    private void SavePortalFolder(string path)
    {
        var updated = settings with { PortalFolder = path };
        try { updated.Save(); }
        catch (Exception ex) { GeneralSettingsStatus.Text = "Could not save Portal Clips: " + ex.Message; return; }
        settings = updated; recorder.Settings = updated;
        PortalFolderBox.Text = path;
        ClearPortalButton.IsEnabled = path.Length > 0;
        UpdateLibraryFolder();
        GeneralSettingsStatus.Text = path.Length > 0 ? "Portal Clips folder linked." : "Portal Clips folder link cleared.";
    }
    private void Library_Click(object sender, Wpf.RoutedEventArgs e) => ShowLibrary();
    private void Favorites_Click(object sender, Wpf.RoutedEventArgs e) => ShowLibrary(favorites: true);
    private void UpdateLibraryFolder() => library?.SetFolder(settings.Folder, settings.PortalFolder, settings.RecordingsPath);
    private void ShowLibrary(bool favorites = false)
    {
        ClearNotices();
        ShowSettings();
        if (library == null)
        {
            library = new ClipLibrary();
            library.RestoreGameView(settings.GameTileView);
            library.GameViewPreferenceChanged += SaveGameView;

            LibraryHost.Child = library;
        }
        UpdateLibraryFolder();
        if (favorites) library.ShowFavorites();
        else if (library.ShowingFavorites) library.ShowRecent();
        else library.ShowDashboard();
        SelectPage(LibraryHost, favorites ? FavoritesNav : LibraryNav);
    }
    private void UpdateGroupsBadge(int count)
    {
        groups?.UpdateBadges();
        GroupsBadge.Visibility = count > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        GroupsCount.Text = count.ToString(CultureInfo.CurrentCulture);
        Wpf.Automation.AutomationProperties.SetName(GroupsNav, count > 0 ? $"Groups, {count} unseen clips" : "Groups");
    }

    private void Groups_Click(object sender, Wpf.RoutedEventArgs e)
    {

        ShowGroups();
    }

    private void ShowGroups()
    {
        if (groups == null)
        {
            groups = new GroupsPage(groupNotifications);
            GroupsHost.Child = groups;
        }
        SelectPage(GroupsHost, GroupsNav);
        groups.ShowGroups();
    }

    private void SaveGameView(bool tiles)
    {
        var updated = settings with { GameTileView = tiles };
        updated.Save();
        settings = updated; recorder.Settings = updated;
    }
    private void Capture_Click(object sender, Wpf.RoutedEventArgs e) => SelectPage(CapturePanel, CaptureNav);

    private void SelectPage(Wpf.FrameworkElement page, System.Windows.Controls.Button navigation)
    {
        if (page != LibraryHost) library?.PausePlayback();
        foreach (var panel in new Wpf.FrameworkElement[] { CapturePanel, RecordingPanel, LibraryHost, GroupsHost, GeneralSettingsPanel })
            panel.Visibility = panel == page ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        foreach (var button in new[] { CaptureNav, RecordingNav, LibraryNav, GroupsNav, FavoritesNav, SettingsNav })
        {
            button.Background = button == navigation ? Brush("#14294A") : Media.Brushes.Transparent;
            button.BorderBrush = button == navigation ? Brush("#244876") : Media.Brushes.Transparent;
        }
    }
    private void ShowPendingPatchNotes()
    {
        if (IsVisible && WindowState != Wpf.WindowState.Minimized && !cleaned && !quitting)
            AppUpdates.ShowPendingPatchNotes(ShowPatchNotes);
    }
    private void PatchNotes_Click(object sender, Wpf.RoutedEventArgs e) => ShowPatchNotes();
    private void ShowPatchNotes()
    {
        if (NotesOverlay.Visibility == Wpf.Visibility.Visible) return;
        NotesPopup.LoadNotes();
        MainContent.IsEnabled = false;
        NotesOverlay.Visibility = Wpf.Visibility.Visible;
        SizePatchNotes();
        NotesPopup.CloseButton.Focus();
    }
    private void SizePatchNotes()
    {
        double scale = Math.Sqrt(.6);
        NotesPopup.Width = ActualWidth * scale;
        NotesPopup.Height = ActualHeight * scale;
    }

    private void Settings_Click(object sender, Wpf.RoutedEventArgs e)
    {
        ClearNotices();
        SelectPage(GeneralSettingsPanel, SettingsNav);
    }
    private void RefreshApps_Click(object sender, Wpf.RoutedEventArgs e) => RefreshGameApps();
    private void RefreshGameApps()
    {
        string selected = (GameAppBox.SelectedItem as CaptureApp)?.Token ?? settings.GameWindow;
        var apps = AppTargets.List(); apps.Insert(0, CaptureApp.Auto);
        var choice = apps.FirstOrDefault(a => a.Token == selected || (selected != "auto" && a.Executable.Equals(AppTargets.Executable(selected), StringComparison.OrdinalIgnoreCase)));
        if (choice == null) { choice = AppTargets.FromToken(selected); apps.Add(choice); }
        bool previous = populating; populating = true;
        GameAppBox.Items.Clear(); foreach (var app in apps) GameAppBox.Items.Add(app);
        GameAppBox.SelectedItem = choice; populating = previous;
    }
    private void OpenFolder() => TryOpen(() => { Directory.CreateDirectory(settings.Folder); Process.Start(new ProcessStartInfo(settings.Folder) { UseShellExecute = true }); });
    private void TryOpen(Action action) { try { action(); } catch (Exception ex) { Notice(ex.Message, true); } }
    private void SaveClip_Click(object sender, Wpf.RoutedEventArgs e) => recorder.Save();
    private void Pause_Click(object sender, Wpf.RoutedEventArgs e) => recorder.Toggle();
    private void Minimize_Click(object sender, Wpf.RoutedEventArgs e) => WindowState = Wpf.WindowState.Minimized;
    private void Maximize_Click(object sender, Wpf.RoutedEventArgs e) => WindowState = WindowState == Wpf.WindowState.Maximized ? Wpf.WindowState.Normal : Wpf.WindowState.Maximized;
    private void Hide_Click(object sender, Wpf.RoutedEventArgs e) => Hide();
    private (System.Windows.Controls.Border Border, System.Windows.Controls.TextBlock Text) NoticeControls(NoticeArea area) => area switch
    {
        NoticeArea.Quality => (QualityNotice, QualityNoticeText),
        NoticeArea.Location => (LocationNotice, LocationNoticeText),
        NoticeArea.Application => (ApplicationNotice, ApplicationNoticeText),
        NoticeArea.Audio => (AudioNotice, AudioNoticeText),
        _ => (NoticeBorder, NoticeText)
    };
    private void ClearNotice(NoticeArea area)
    {
        var notice = NoticeControls(area); notice.Border.Visibility = Wpf.Visibility.Collapsed; notice.Text.Text = "";
    }
    private void ClearNotices() { foreach (var area in Enum.GetValues<NoticeArea>()) ClearNotice(area); }
    private void Notice(string text, bool error = false, NoticeArea area = NoticeArea.Capture)
    {
        var notice = NoticeControls(area);
        notice.Text.Text = text; notice.Text.Foreground = error ? Brush("#F5CCA0") : Brush("#B5D3FC");
        notice.Border.Background = error ? Brush("#30251E") : Brush("#142942");
        notice.Border.BorderBrush = error ? Brush("#624931") : Brush("#2B4D76");
        notice.Border.Visibility = Wpf.Visibility.Visible;
        if (error && CapturePanel.IsVisible) notice.Border.BringIntoView();
    }
    private void ShowSettings()
    {
        if (!ShowInTaskbar) ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == Wpf.WindowState.Minimized) WindowState = Wpf.WindowState.Normal;
        Activate();
    }
    private void UpdateStatus()
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(UpdateStatus); return; }
        if (cleaned) return;
        UpdateButton.Content = "- " + updates.Text;
        bool clickable = updates.CanApply || updates.CanRetry;
        UpdateButton.Visibility = clickable ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        UpdateLabel.Visibility = clickable ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        UpdateLabel.Text = "- " + updates.Text;
        CheckUpdateButton.Visibility = updates.CanCheck ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        UpdateButton.Foreground = updates.CanApply ? Blue : updates.CanRetry ? Amber : Brush("#7890B0");
    }
    private async void CheckUpdate_Click(object sender, Wpf.RoutedEventArgs e) => await updates.Check();
    private async void Update_Click(object sender, Wpf.RoutedEventArgs e)
    {
        if (updates.CanRetry) { await updates.Check(); return; }
        if (!updates.CanApply) return;
        if (recorder.Saving || library?.Busy == true) { Notice("Wait for your clip to finish saving, then apply the update."); return; }
        try { updates.ScheduleApply(); Quit(); }
        catch (Exception ex) { Notice("The update couldn't start: " + ex.Message, true); }
    }
    private void Quit() { quitting = true; Close(); Wpf.Application.Current.Shutdown(); }
    private void OnClosing(object? sender, CancelEventArgs e) { if (!quitting) { e.Cancel = true; Hide(); } }
    private void PowerChanged(object sender, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Resume) restartRequested = true; }
    private void DisplayChanged(object? sender, EventArgs e) { restartRequested = true; }
    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && (int)wParam == hotkeyId)
        {
            if (!capturingShortcut) recorder.Save();
            handled = true;
        }
        else if (message == 0x0312 && (int)wParam == libraryHotkeyId)
        {
            if (!capturingShortcut) { ShowLibrary(); library!.ShowRecent(); }
            handled = true;
        }
        else if (message == 0x0312 && (int)wParam == recordingHotkeyId)
        {
            if (!capturingShortcut) ToggleRecording();
            handled = true;
        }
        return 0;
    }
    private bool cleaned;
    private void Cleanup()
    {
        if (cleaned) return; cleaned = true;
        showRequestWait?.Unregister(null);
        StopMicTest();
        updates.Changed -= UpdateStatus; updates.Dispose();
        timer.Stop(); if (registered) Win32.UnregisterHotKey(handle, hotkeyId);
        if (libraryRegistered) Win32.UnregisterHotKey(handle, libraryHotkeyId);
        if (recordingRegistered) Win32.UnregisterHotKey(handle, recordingHotkeyId);
        source?.RemoveHook(WindowMessage);
        source?.RemoveHook(Win32.FitMaximizedWindow);
        SystemEvents.PowerModeChanged -= PowerChanged; SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        session.Dispose(); recorder.Dispose(); tray.Visible = false; var icon = tray.Icon; var menu = tray.ContextMenuStrip; tray.Dispose(); icon?.Dispose(); menu?.Dispose();
        groupNotifications.Dispose();
        groups?.Dispose();
        library?.Dispose();
        recordingOverlay.Close(); separateRecordingOverlay.Close(); captureChime.Dispose();
    }
    private static Media.Brush Brush(string hex) => (Media.Brush)new Media.BrushConverter().ConvertFromString(hex)!;
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    private sealed record DisplayChoice(string Id, string Label, int Height) { public override string ToString() => Label; }
    private sealed record OwnerWindow(nint Handle) : Forms.IWin32Window;
    private sealed class TrayRenderer : Forms.ToolStripProfessionalRenderer
    {
        public TrayRenderer() : base(new TrayColors { UseSystemColors = false }) { }
        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            var color = !e.Item.Enabled ? System.Drawing.Color.FromArgb(125, 145, 175)
                : e.Item.Selected || e.Item.Pressed ? System.Drawing.Color.White : System.Drawing.Color.FromArgb(224, 234, 249);
            Forms.TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, color, e.TextFormat);
        }
    }
    private sealed class TrayColors : Forms.ProfessionalColorTable
    {
        public override System.Drawing.Color ToolStripDropDownBackground => System.Drawing.Color.FromArgb(17, 26, 41);
        public override System.Drawing.Color ImageMarginGradientBegin => ToolStripDropDownBackground;
        public override System.Drawing.Color ImageMarginGradientMiddle => ToolStripDropDownBackground;
        public override System.Drawing.Color ImageMarginGradientEnd => ToolStripDropDownBackground;
        public override System.Drawing.Color MenuItemSelected => System.Drawing.Color.FromArgb(31, 57, 94);
        public override System.Drawing.Color MenuItemSelectedGradientBegin => MenuItemSelected;
        public override System.Drawing.Color MenuItemSelectedGradientEnd => MenuItemSelected;
        public override System.Drawing.Color MenuItemPressedGradientBegin => MenuItemSelected;
        public override System.Drawing.Color MenuItemPressedGradientMiddle => MenuItemSelected;
        public override System.Drawing.Color MenuItemPressedGradientEnd => MenuItemSelected;
        public override System.Drawing.Color MenuItemBorder => System.Drawing.Color.FromArgb(53, 94, 150);
        public override System.Drawing.Color MenuBorder => System.Drawing.Color.FromArgb(41, 59, 85);
        public override System.Drawing.Color SeparatorDark => System.Drawing.Color.FromArgb(41, 59, 85);
        public override System.Drawing.Color SeparatorLight => ToolStripDropDownBackground;
    }
}
