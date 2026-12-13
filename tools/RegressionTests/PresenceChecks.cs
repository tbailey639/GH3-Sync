using GH3_Sync;
using System.Net;
using System.Net.Http.Json;

internal sealed class PresenceChecks : HttpMessageHandler
{
    private int calls;
    private HttpStatusCode status = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        calls++;
        if (request.Method == HttpMethod.Get)
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { found = true }) };
        if (status != HttpStatusCode.OK)
        {
            var failure = new HttpResponseMessage(status);
            failure.Headers.RetryAfter = new(TimeSpan.FromMinutes(10));
            return failure;
        }
        var body = await request.Content!.ReadFromJsonAsync<Dictionary<string, string[]>>(ct);
        var codes = body!["codes"];
        var friends = codes.Reverse().Append("stranger").Append(codes[0]).Select(friendCode => new { friendCode });
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { friends }) };
    }

    public static async Task Run(Action<bool, string> check)
    {
        var handler = new PresenceChecks();
        using var client = new HttpClient(handler);
        var refresh = new PresenceRefresh(client);
        List<string> received = [];
        var codes = Enumerable.Range(1, 25).Select(i => $"friend{i}").ToArray();
        Task Tick(int seconds) => refresh.RunAsync("https://fixture.invalid", codes.Append(codes[0]),
            DateTimeOffset.UnixEpoch.AddSeconds(seconds), (code, _) => received.Add(code), default);
        await Tick(0);
        await Tick(50);
        check(handler.calls == 2 && received.Count == 25 && codes.All(received.Contains),
            "25 friends use two bounded batches, ignoring duplicate and unrelated results");
        handler.status = HttpStatusCode.TooManyRequests;
        await Tick(100);
        await Tick(699);
        check(handler.calls == 3, "429 respects Retry-After without per-friend retries");
        handler.status = HttpStatusCode.NotFound;
        received.Clear();
        await Tick(700);
        await Tick(750);
        await Tick(800);
        check(handler.calls == 31 && codes.All(received.Contains), "legacy relay rotates through all friends with one capability probe");
    }
}
