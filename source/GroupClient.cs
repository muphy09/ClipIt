using ClipIt.Groups;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ClipIt;

internal static class GroupClient
{
    private static string file => Path.Combine(Settings.DataDirectory, "groups.json");

    internal static Membership[] Memberships() => File.Exists(file)
        ? JsonSerializer.Deserialize<Membership[]>(File.ReadAllText(file)) ?? []
        : [];

    internal static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromMinutes(15) };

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
        HttpContent? body = null, HttpMethod? method = null, string? creatorProof = null)
    {
        using var request = new HttpRequestMessage(method ?? (body == null ? HttpMethod.Get : HttpMethod.Post), url)
        {
            Content = body
        };
        if (credential.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (creatorProof != null) request.Headers.Add("X-ClipIt-Creator", creatorProof);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new IOException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Check your Group Code or group membership.",
            HttpStatusCode.Forbidden when creatorProof != null || url.EndsWith("/creator/challenge", StringComparison.Ordinal)
                => "This PC is not authorized to create groups on the NAS.",
            HttpStatusCode.Forbidden => "Only the uploader or group owner can manage this clip.",
            HttpStatusCode.Conflict => "This group already has an owner.",
            HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound => "Check the server address and install the latest ClipIt server on the host.",
            HttpStatusCode.RequestEntityTooLarge => "This server accepts clips up to 512 MB.",
            HttpStatusCode.InsufficientStorage => "The server storage limit has been reached.",
            _ => $"Server returned HTTP {(int)response.StatusCode}."
        });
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

        using var response = await Send($"{group.Address}/groups/{group.Group}/{clip.Id}", group.Token, token);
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
            using var response = await Send(url, group.Token, token, body);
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
