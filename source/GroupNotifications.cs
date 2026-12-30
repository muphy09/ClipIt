using ClipIt.Groups;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows.Threading;

namespace ClipIt;

internal sealed class GroupNotifications : IDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Action<int> update;
    private readonly Dictionary<Guid, int> counts = [];
    private CancellationTokenSource? request;
    private readonly HashSet<Guid> marking = [];
    private readonly CancellationTokenSource lifetime = new();

    internal GroupNotifications(Action<int> update)
    {
        this.update = update;
        timer.Tick += (_, _) => Check();
    }

    internal void Start()
    {
        timer.Start();
        Check();
    }

    internal int Count(Guid group) => counts.GetValueOrDefault(group);

    internal async Task MarkSeen(Membership group)
    {
        if (!marking.Add(group.Group)) return;
        request?.Cancel();
        counts.Remove(group.Group, out int previous);
        update(counts.Values.Sum());
        try
        {
            if (await Read(group, true, lifetime.Token) == null && !lifetime.IsCancellationRequested)
            {
                counts[group.Group] = previous;
                update(counts.Values.Sum());
            }
        }
        finally
        {
            marking.Remove(group.Group);
            if (!lifetime.IsCancellationRequested)
            {
                request?.Cancel();
                Check();
            }
        }
    }

    private void Check()
    {
        if (request == null || request.IsCancellationRequested) _ = Sync();
    }

    private async Task Sync()
    {
        using var source = new CancellationTokenSource();
        request = source;
        try
        {
            var groups = GroupClient.Memberships();
            var results = await Task.WhenAll(groups.Select(group => Read(group, false, source.Token)));
            if (source.IsCancellationRequested) return;
            var previous = new Dictionary<Guid, int>(counts);
            counts.Clear();
            for (int i = 0; i < groups.Length; i++)
                if (!marking.Contains(groups[i].Group))
                    counts[groups[i].Group] = results[i] ?? previous.GetValueOrDefault(groups[i].Group);
            update(counts.Values.Sum());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Write("Could not read group notifications: " + ex.Message);
        }
        finally
        {
            if (request == source) request = null;
        }
    }

    private static async Task<int?> Read(Membership group, bool markSeen, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            string url = $"{group.Address}/groups/{group.Group}/{(markSeen ? "seen" : "unseen")}";
            using var response = await GroupClient.Send(url, group.Token, timeout.Token,
                method: markSeen ? HttpMethod.Post : HttpMethod.Get);
            return markSeen ? 0 : await response.Content.ReadFromJsonAsync<int>(timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        timer.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
        request?.Cancel();
    }
}
