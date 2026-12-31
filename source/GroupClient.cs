using ClipIt.Groups;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;

namespace ClipIt;

internal static class GroupClient
{
    private static string file => Path.Combine(Settings.DataDirectory, "groups.json");

    internal static Membership[] Memberships() => File.Exists(file)
        ? JsonSerializer.Deserialize<Membership[]>(File.ReadAllText(file)) ?? []
        : [];

    // The public proxy advertises a five-second idle timeout. Retire idle sockets
    // sooner and keep slow media transfers out of the interactive request pool.
    private static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = TimeSpan.FromMinutes(15) };

    private static readonly HttpClient Client = CreateClient();
    internal static readonly HttpClient MediaClient = CreateClient();

    internal static async Task<T> Read<T>(string url, string credential, CancellationToken token,
        Func<HttpContent>? body = null, HttpMethod? method = null, bool allowGone = false)
    {
        // Only GET and the explicit like state can safely be repeated.
        bool repeatable = body == null || method == HttpMethod.Put;
        string route = url[(url.LastIndexOf('/') + 1)..];
        if (Guid.TryParse(route, out _)) route = "clips";
        for (int attempt = 1; ; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            // A fresh connection to the public endpoint can stall before response headers.
            // Retry the first stalled read quickly, but allow slow response bodies to finish.
            var headerTimeout = repeatable && attempt == 1 ? 1.25 : 3;
            deadline.CancelAfter(TimeSpan.FromSeconds(repeatable ? headerTimeout : 6));
            var elapsed = Stopwatch.StartNew();
            string phase = "headers";
            try
            {
                using var response = await Send(url, credential, deadline.Token, body?.Invoke(), method, allowGone: allowGone);
                if (response.StatusCode == HttpStatusCode.Gone) return default!;
                phase = "body";
                deadline.CancelAfter(TimeSpan.FromSeconds(6));
                var result = await response.Content.ReadFromJsonAsync<T>(deadline.Token);
                if (elapsed.ElapsedMilliseconds > 1000 || attempt > 1)
                    Log.Write($"Group {route} attempt {attempt} completed in {elapsed.ElapsedMilliseconds} ms.");
                return result ?? throw new IOException("The group server returned an empty response.");
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException or HttpIOException)
            {
                Log.Write($"Group {route} attempt {attempt} failed waiting for {phase} after {elapsed.ElapsedMilliseconds} ms ({ex.GetType().Name}).");
                if (repeatable && attempt == 1) continue;
                throw;
            }
        }
    }

    internal static void SaveMemberships(IEnumerable<Membership> updated)
    {
        Directory.CreateDirectory(Settings.DataDirectory);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(updated));
        File.Move(file + ".tmp", file, true);
    }

    internal static string Server(string address)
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

    internal static async Task<HttpResponseMessage> Send(string url, string credential, CancellationToken token,
        HttpContent? body = null, HttpMethod? method = null, string? creatorProof = null, bool media = false,
        bool allowGone = false, Guid? removalRequest = null)
    {
        using var request = new HttpRequestMessage(method ?? (body == null ? HttpMethod.Get : HttpMethod.Post), url)
        {
            Content = body
        };
        if (credential.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (creatorProof != null) request.Headers.Add("X-ClipIt-Creator", creatorProof);
        if (removalRequest is Guid id) request.Headers.Add("X-ClipIt-Removal", id.ToString("N"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!media) deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var response = await (media ? MediaClient : Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.IsSuccessStatusCode || (allowGone && response.StatusCode == HttpStatusCode.Gone) ||
            (removalRequest != null && (response.StatusCode == HttpStatusCode.NotFound || (int)response.StatusCode >= 500)))
            return response;
        response.Dispose();
        throw new IOException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Check your Group Code or group membership.",
            HttpStatusCode.Forbidden when creatorProof != null || url.EndsWith("/creator/challenge", StringComparison.Ordinal)
                => "This PC is not authorized to create groups on the NAS.",
            HttpStatusCode.Forbidden when url.Contains("/folders/") => "Only the folder creator or group owner can delete this folder.",
            HttpStatusCode.Forbidden => "Only the uploader or group owner can manage this clip.",
            HttpStatusCode.Conflict when url.EndsWith("/folders", StringComparison.Ordinal) => "A folder with that name already exists.",
            HttpStatusCode.NotFound when url.Contains("/folders/") => "Refresh the group to check whether the folder or clip still exists.",
            HttpStatusCode.Conflict when url.EndsWith("/groups", StringComparison.Ordinal) ||
                url.EndsWith("/members/me", StringComparison.Ordinal) => "That name is already in use in this group. Choose another name.",
            HttpStatusCode.Conflict => "This group already has an owner.",
            HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound => "Check the server address and install the latest ClipIt server on the host.",
            HttpStatusCode.RequestEntityTooLarge => "This server accepts clips up to 512 MB.",
            HttpStatusCode.InsufficientStorage => "The server storage limit has been reached.",
            _ => $"Server returned HTTP {(int)response.StatusCode}."
        });
    }

    internal static async Task RemoveClip(Membership group, SharedClip clip, CancellationToken token)
    {
        string url = $"{group.Address}/groups/{group.Group}";
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(attempt == 1 ? 2 : 4));
            var requestId = Guid.NewGuid();
            var elapsed = Stopwatch.StartNew();
            try
            {
                using var response = await Send($"{url}/{clip.Id}", group.Token, deadline.Token,
                    method: HttpMethod.Delete, removalRequest: requestId);
                Log.Write($"Group clip removal {requestId:N} attempt {attempt} returned {(int)response.StatusCode} in {elapsed.ElapsedMilliseconds} ms.");
                if (response.IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException)
            {
                Log.Write($"Group clip removal {requestId:N} attempt {attempt} lost its response after {elapsed.ElapsedMilliseconds} ms ({ex.GetType().Name}).");
            }

            // A lost response can mean the server already committed the deletion.
            // Check the same clip before sending another destructive request.
            SharedClip[] remaining;
            try { remaining = await Read<SharedClip[]>(url, group.Token, token); }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is OperationCanceledException or IOException or HttpRequestException or JsonException)
            {
                throw new IOException("Couldn’t confirm removal. Close this dialog and refresh the group before trying again.", ex);
            }
            var match = remaining.FirstOrDefault(item => item.Id == clip.Id);
            if (match == null) return;
            if (!match.CanManage || match.Shared != clip.Shared)
                throw new IOException("The clip changed. Close this dialog and refresh the group.");
        }
        throw new IOException("The clip is still in the group. Try removing it again.");
    }

    internal static async Task<string> Download(Membership group, SharedClip clip, string library, CancellationToken token)
    {
        string game = string.IsNullOrWhiteSpace(clip.Game) ? "Unsorted" : clip.Game.Trim();
        string folderName = AppTargets.FolderName(game).TrimEnd(' ', '.');
        if (folderName.StartsWith(".clipit-", StringComparison.OrdinalIgnoreCase)) folderName = "_" + folderName;
        string folder = Directory.EnumerateDirectories(Directory.CreateDirectory(library).FullName)
            .Where(path => !Path.GetFileName(path).StartsWith(".clipit-", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(path => ClipFiles.DisplayApplication(Path.GetFileName(path))
                .Equals(game, StringComparison.OrdinalIgnoreCase))
            ?? Path.Combine(library, folderName);
        Directory.CreateDirectory(folder);
        string title = AppTargets.FolderName(clip.Title).TrimEnd(' ', '.');
        if (title.StartsWith(".clipit-", StringComparison.OrdinalIgnoreCase)) title = "_" + title;
        string destination = Path.Combine(folder, title + ".mp4");
        for (int number = 2; File.Exists(destination); number++)
            destination = Path.Combine(folder, $"{title} ({number}).mp4");

        using var response = await Send($"{group.Address}/groups/{group.Group}/{clip.Id}", group.Token, token, media: true);
        string temporary = Path.Combine(folder, $".clipit-{Guid.NewGuid():N}.part");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        try
        {
            await using (output)
            {
                await response.Content.CopyToAsync(output, token);
                if (output.Length != clip.Size) throw new IOException("The downloaded clip is incomplete.");
            }

            token.ThrowIfCancellationRequested();
            ClipFiles.SaveGroupClip(temporary, destination);
            return destination;
        }
        finally
        {

            File.Delete(temporary);
        }
    }

    internal static async Task Upload(Membership group, string path, string title, string game, IProgress<double> progress, CancellationToken token)
    {
        string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        try
        {
            await MediaTools.PrepareShare(path, temp, token);
            using var stream = File.OpenRead(temp);
            if (stream.Length > 512L * 1024 * 1024) throw new IOException("The clip exceeds 512 MB.");
            using var body = new UploadContent(stream, progress);
            string url = $"{group.Address}/groups/{group.Group}/{Guid.NewGuid()}?title={Uri.EscapeDataString(title)}";
            if (!string.IsNullOrWhiteSpace(game)) url += "&game=" + Uri.EscapeDataString(game);
            using var response = await Send(url, group.Token, token, body, media: true);
        }
        finally { File.Delete(temp); }
    }

    private sealed class UploadContent(FileStream source, IProgress<double> progress) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = source.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            var buffer = new byte[128 * 1024];
            progress.Report(0);
            int read, lastPercent = 0;
            while ((read = await source.ReadAsync(buffer, token)) != 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), token);
                double fraction = (double)source.Position / source.Length;
                int percent = (int)(fraction * 100);
                if (percent <= lastPercent) continue;
                lastPercent = percent;
                progress.Report(fraction);
            }
        }
    }
}
