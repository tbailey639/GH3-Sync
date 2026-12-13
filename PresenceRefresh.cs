using System.Net.Http;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GH3_Sync;

// Used only by the background loop. Explicit search, invites and ready-up stay independent.
internal sealed class PresenceRefresh(HttpClient client)
{
    private const int BatchSize = 24;
    private DateTimeOffset legacyUntil, next;
    private int cursor;

    public async Task RunAsync(string origin, IEnumerable<string> friends, DateTimeOffset now,
        Action<string, JsonElement> receive, CancellationToken ct)
    {
        if (now < next) return;
        var codes = friends.Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (codes.Length == 0) return;
        next = now.AddSeconds(100);
        try
        {
            if (now >= legacyUntil && codes.Length > 1)
            {
                foreach (var group in codes.Chunk(BatchSize))
                {
                    using var resp = await client.PostAsJsonAsync(origin + "/api/presence", new { codes = group }, ct);
                    if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                    {
                        legacyUntil = now.AddHours(1);
                        break;
                    }
                    if (!Accept(resp, now)) return;
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    var expected = group.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in doc.RootElement.GetProperty("friends").EnumerateArray())
                    {
                        var code = row.GetProperty("friendCode").GetString();
                        if (code != null && expected.Remove(code)) receive(code, row);
                    }
                }
                if (now >= legacyUntil) return;
            }

            // Older relays support single lookups only. Spread one pass over three cycles.
            next = now.AddSeconds(codes.Length == 1 ? 100 : 50);
            for (int i = 0; i < (codes.Length + 2) / 3; i++)
            {
                cursor %= codes.Length;
                var code = codes[cursor++];
                using var resp = await client.GetAsync(origin + "/api/resolve?code=" + Uri.EscapeDataString(code), ct);
                if (!Accept(resp, now)) return;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.GetProperty("found").GetBoolean()) receive(code, doc.RootElement);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Keep the last good snapshot. A timeout must not fan out to other services.
            next = now.AddMinutes(2);
        }
    }

    private bool Accept(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.IsSuccessStatusCode) return true;
        var retry = response.Headers.RetryAfter;
        var until = retry?.Date ?? now.Add(retry?.Delta ?? TimeSpan.Zero);
        next = now.AddMinutes(response.StatusCode == HttpStatusCode.TooManyRequests ? 5 : 2);
        if (until > next) next = until;
        return false;
    }
}
