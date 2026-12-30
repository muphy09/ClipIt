using System.Diagnostics;

// Generate once on the host, including for clips uploaded before thumbnails existed.
internal sealed class ClipThumbnails(string root)
{
    private readonly SemaphoreSlim encoder = new(1);

    public async Task Remove(Guid clip)
    {
        await encoder.WaitAsync();
        try { File.Delete(Path.Combine(root, clip + ".jpg")); }
        finally { encoder.Release(); }
    }

    public async Task<string?> Get(Guid id, string video, CancellationToken token)
    {
        string path = Path.Combine(root, id + ".jpg");
        if (File.Exists(path)) return path;
        await encoder.WaitAsync(token);
        string temp = path + ".part";
        try
        {
            if (File.Exists(path)) return path;
            if (!File.Exists(video)) return null;
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("CLIPIT_FFMPEG") ?? "ffmpeg")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            string[] args = ["-nostdin", "-loglevel", "error", "-protocol_whitelist", "file", "-threads", "1",
                "-f", "mov", "-i", video, "-map", "0:v:0", "-frames:v", "1", "-vf", "scale=480:-2",
                "-q:v", "4", "-f", "image2", "-update", "1", "-y", temp];
            foreach (string arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync();
                token.ThrowIfCancellationRequested();
                return null;
            }
            if (process.ExitCode != 0 || !File.Exists(temp)) return null;
            File.Move(temp, path);
            return path;
        }
        finally
        {
            try { File.Delete(temp); }
            finally { encoder.Release(); }
        }
    }
}
