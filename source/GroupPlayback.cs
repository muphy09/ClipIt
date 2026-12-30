using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace ClipIt;

// WPF MediaElement accepts a URL but cannot attach the group's Authorization header.
// Give it a private, playback-only URL and forward ranges to exactly one NAS clip.
internal sealed class GroupPlayback : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient client;
    private readonly string clipUrl;
    private readonly string credential;
    private readonly string path = "/" + Guid.NewGuid().ToString("N") + ".mp4";

    internal Uri Source { get; }

    internal GroupPlayback(HttpClient client, string clipUrl, string credential)
    {
        this.client = client;
        this.clipUrl = clipUrl;
        this.credential = credential;
        listener.Start();
        Source = new Uri($"http://{listener.LocalEndpoint}{path}");
        _ = Listen(lifetime.Token);
    }

    private async Task Listen(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var connection = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Serve(connection, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
    }

    private async Task Serve(TcpClient connection, CancellationToken token)
    {
        using (connection)
        {
            try
            {
                var stream = connection.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                string[] headers = await ReadHeaders(stream, timeout.Token).ConfigureAwait(false);
                string[] first = headers[0].Split(' ');
                if (first.Length != 3 || first[1] != path || first[0] is not ("GET" or "HEAD"))
                {
                    await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
                    return;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, clipUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                foreach (string line in headers)
                {
                    if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!RangeHeaderValue.TryParse(line[6..].Trim(), out var range) ||
                            range.Unit != "bytes" || range.Ranges.Count != 1)
                            return;
                        request.Headers.Range = range;
                    }
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                var content = response.Content.Headers;
                var reply = new StringBuilder($"HTTP/1.1 {(int)response.StatusCode} {response.StatusCode}\r\n")
                    .Append("Connection: close\r\nCache-Control: private, no-store\r\nAccept-Ranges: bytes\r\n")
                    .Append("Content-Type: video/mp4\r\n");
                if (!response.IsSuccessStatusCode) reply.Append("Content-Length: 0\r\n");
                else if (content.ContentLength is long size) reply.Append($"Content-Length: {size}\r\n");
                if (content.ContentRange != null) reply.Append($"Content-Range: {content.ContentRange}\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.Append("\r\n").ToString()), token).ConfigureAwait(false);
                if (first[0] == "GET" && response.IsSuccessStatusCode)
                    await response.Content.CopyToAsync(stream, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { } // Seeking or closing the player can interrupt a transfer.
            catch (HttpRequestException ex) { Log.Write("Group playback failed: " + ex.Message); }
            catch (SocketException) { }
        }
    }

    private static async Task<string[]> ReadHeaders(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[8192];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
            int end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        }
        throw new IOException("Incomplete playback request.");
    }

    public void Dispose()
    {
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        listener.Stop();
        lifetime.Dispose();
    }
}
