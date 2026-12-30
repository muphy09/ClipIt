using System.IO.MemoryMappedFiles;

namespace ClipIt;

internal static class Program
{
    internal static EventWaitHandle? ShowRequested;
    [STAThread]
    private static int Main(string[] args)
    {
        // Explicit startup application happens only after the frontend's single-instance gate.
        // Recording workers and second launches must never apply a downloaded update.
        Velopack.VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterUpdateFastCallback(_ => AppUpdates.QueuePatchNotes())
            .Run();
        ApplicationConfiguration.Initialize();
        if (args.Length == 3 && args[0] == "--worker") return Recorder.RunWorker(args[1], args[2]);
        if (args.Length is 2 or 3 && args[0] == "--mic-test")
            return Recorder.RunMicrophoneTest(args[1], args.Length == 3 && args[2] == "--noise-suppression");
        if (args.Length == 2 && args[0] == "--recording-worker") return RecordingSession.RunWorker(args[1]);
        if (args.Length > 0 && args[0] == "--smoke") return Smoke.Run(args);
        if (args.Length == 2 && args[0] == "--media-checks") return MediaChecks.Run(args[1]).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--buffer-checks") return BufferChecks.Run(args[1]).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--desktop-checks") return DesktopChecks.Run(args[1]);
        if (args.Length == 2 && args[0] == "--recording-checks") return DesktopChecks.Run(args[1], recordingOnly: true);
        if (args.Length == 2 && args[0] == "--capture-ui-checks") return DesktopChecks.Run(args[1], recordingChecks: false);
        if (args.Length == 2 && args[0] == "--library-checks") return LibraryChecks.Run(args[1]);
        if (args.Length == 2 && args[0] == "--list-apps") { File.WriteAllText(args[1], System.Text.Json.JsonSerializer.Serialize(AppTargets.List())); return 0; }
        string instance = Environment.UserName;
        if (Environment.GetEnvironmentVariable("CLIPIT_DATA") is { Length: > 0 } isolated)
            instance += "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(isolated))))[..12];
        using var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\ClipIt.Show-" + instance);
        ShowRequested = showRequested;
        using var mutex = new Mutex(true, "Local\\ClipIt-" + instance, out bool first);
        // The launcher can transfer its foreground permission to this profile's UI process.
        using var owner = MemoryMappedFile.CreateOrOpen("Local\\ClipIt.Owner-" + instance, sizeof(int));
        using var processId = owner.CreateViewAccessor(0, sizeof(int));
        if (!first)
        {
            if (args.Contains("--windows-startup")) return 0;
            if (Environment.GetEnvironmentVariable("CLIPIT_DATA") == null)
            {
                string current = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductVersion ?? "0.4.0";
                foreach (var process in System.Diagnostics.Process.GetProcessesByName("ClipIt"))
                {
                    try
                    {
                        if (process.Id == Environment.ProcessId) continue;
                        string existing = System.Diagnostics.FileVersionInfo.GetVersionInfo(process.MainModule!.FileName).ProductVersion ?? "unknown";
                        if (existing == current) continue;
                        MessageBox.Show($"ClipIt {existing} is already running. Quit that version from its system tray menu, then launch ClipIt {current}. This prevents the older app from intercepting the new launch.", "Start the new ClipIt version", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return 0;
                    }
                    catch { }
                    finally { process.Dispose(); }
                }
            }
            int target = processId.ReadInt32(0);
            if (target > 0) Win32.AllowSetForegroundWindow(target);
            showRequested.Set();
            return 0;
        }
        processId.Write(0, Environment.ProcessId);
        bool windowsStartup = args.Contains("--windows-startup");
        if (AppUpdates.ApplyPendingOnStartup(windowsStartup)) return 0;
        Application.ThreadException += (_, e) => Log.Write("UI error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Unhandled: " + e.ExceptionObject);
        try
        {
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (_, e) => { Log.Write("UI error: " + e.Exception); e.Handled = true; };
            var window = new ClipWindow();
            app.MainWindow = window;
            if (windowsStartup && Settings.Load().StartMinimized)
            {
                // Create the hotkey/message handle without ever showing a desktop window.
                window.ShowInTaskbar = false;
                new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            }
            else window.Show();
            app.Run();
            return 0;
        }
        catch (Exception ex) { Log.Write(ex.ToString()); MessageBox.Show(ex.Message, "ClipIt could not start"); return 1; }
    }
}
