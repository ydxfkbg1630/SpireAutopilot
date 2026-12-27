using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpireAutopilot;

internal static class StrategySearch
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
    }) { BaseAddress = new Uri("https://spire-codex.com/api/runs/stats/"), MaxResponseContentBufferSize = 512 * 1024 };
    private static readonly SemaphoreSlim Slots = new(4, 4);
    private static readonly Queue<long> Recent = new();
    private sealed class Lookup
    {
        internal readonly CancellationTokenSource Deadline = new(2500);
        internal Task<string?> Result = null!;
        internal int Readers;
    }
    private static readonly Dictionary<string, Lookup> Pending = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> RetryAfter = new(StringComparer.Ordinal);
    private static long cooldown;
    private static readonly Regex Entity = new(@"\A(?:CARD|RELIC)\.[A-Z0-9_]{1,64}\z", RegexOptions.CultureInvariant);

    internal static async Task<string> LookupAsync(string[] ids, string cacheDir, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var keys = ids.Where(id => id is { Length: <= 70 } && Entity.IsMatch(id)).Distinct().Take(4).ToArray();
        if (keys.Length == 0) return "";
        var results = await Task.WhenAll(keys.Select(id => ReadAsync(id, cacheDir, token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var lines = results.Where(x => x.Length > 0).ToArray();
        return lines.Length == 0 ? "" : "Spire Codex 单人跨版，按玩家胜率WR或难度A10分组。持有胜率/样本量/lift(百分点)，同组优先大样本。\n" + string.Join("\n", lines);
    }

    private static bool Permit()
    {
        lock (Recent)
        {
            long now = Environment.TickCount64;
            while (Recent.Count > 0 && now - Recent.Peek() >= 60_000) Recent.Dequeue();
            if (now < cooldown || Recent.Count >= 18) return false;
            Recent.Enqueue(now);
            return true;
        }
    }

    private static async Task<string> ReadAsync(string id, string dir, CancellationToken token)
    {
        string fallback = "";
        try
        {
            var path = Path.Combine(dir, $"spirecodex-{id}.json");
            var file = new FileInfo(path);
            var type = id.StartsWith("CARD.", StringComparison.Ordinal) ? "cards" : "relics";
            var name = id[(id.IndexOf('.') + 1)..];
            if (file.Exists && file.Length <= 512 * 1024)
            {
                var age = DateTime.UtcNow - file.LastWriteTimeUtc;
                if (age >= TimeSpan.Zero && age < TimeSpan.FromDays(7))
                {
                    try
                    {
                        var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                        if (bytes.Length == 0 && age < TimeSpan.FromHours(12)) return "";
                        string cached = Describe(bytes, type, name, id);
                        if (age < TimeSpan.FromHours(36)) return cached;
                        if (cached.Length > 0) fallback = cached + "（近期缓存）";
                    }
                    catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { }
                }
            }
            // Recent validated statistics are useful immediately. Refresh them independently
            // of the UI, while a first lookup still waits for the requested item.
            var refresh = RefreshAsync(id, path, type, name, token);
            if (fallback.Length != 0 && !refresh.IsCompleted) return fallback;
            return await refresh.ConfigureAwait(false) ?? fallback;
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or JsonException
            or InvalidOperationException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return fallback; }
    }

    private static async Task<string?> RefreshAsync(string id, string path, string type, string name, CancellationToken token)
    {
        Lookup lookup;
        lock (Pending)
        {
            if (token.IsCancellationRequested) return null;
            if (!Pending.TryGetValue(path, out lookup!))
            {
                long now = Environment.TickCount64;
                foreach (string expired in RetryAfter.Where(x => x.Value <= now).Select(x => x.Key).ToArray())
                    RetryAfter.Remove(expired);
                if (RetryAfter.ContainsKey(path) || !Slots.Wait(0)) return null;
                if (!Permit()) { Slots.Release(); return null; }
                lookup = new Lookup();
                lookup.Result = FetchAsync(id, path, type, name, lookup.Deadline.Token);
                Pending.Add(path, lookup);
            }
            lookup.Readers++;
        }
        try { return await lookup.Result.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        finally
        {
            // One canceled scene must not abort an overlapping lookup in another scene.
            bool last;
            lock (Pending)
            {
                last = --lookup.Readers == 0;
                if (last)
                {
                    Pending.Remove(path);
                    if (lookup.Result.IsCompletedSuccessfully && lookup.Result.Result == null)
                        RetryAfter[path] = Environment.TickCount64 + 30_000;
                }
            }
            if (last)
            {
                if (!lookup.Result.IsCompleted) lookup.Deadline.Cancel();
                lookup.Deadline.Dispose();
            }
        }
    }

    private static async Task<string?> FetchAsync(string id, string path, string type, string name, CancellationToken token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{type}/{name}");
            req.Headers.UserAgent.ParseAdd("SpireAutopilot/1.0");
            using var response = await Client.SendAsync(req, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMinutes(2);
                lock (Recent) cooldown = Math.Max(cooldown, Environment.TickCount64 + (long)Math.Clamp(delay.TotalMilliseconds, 60_000, 86_400_000));
                return null;
            }
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) return null;
            byte[] data = response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false) : [];
            string result = data.Length == 0 ? "" : Describe(data, type, name, id);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, data, token).ConfigureAwait(false);
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return result;
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or JsonException
            or InvalidOperationException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
        finally { Slots.Release(); }
    }

    private static string Describe(byte[] data, string type, string name, string id)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (!root.TryGetProperty("entity_type", out var t) || t.GetString() != type ||
            !root.TryGetProperty("entity_id", out var key) || key.GetString() != name ||
            !root.TryGetProperty("brackets", out var brackets)) throw new JsonException();
        var groups = new List<string>();
        foreach (string group in new[] { "a10", "wr50", "wr75", "wr30" })
        {
            if (group == "wr30" && groups.Any(x => x.StartsWith("WR", StringComparison.Ordinal))) break;
            if (!brackets.TryGetProperty("solo:" + group, out var stats) || stats.ValueKind != JsonValueKind.Object ||
                !stats.TryGetProperty("picks", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out int n) || n < 100 || !stats.TryGetProperty("win_rate", out var rate) ||
                rate.ValueKind != JsonValueKind.Number || !rate.TryGetDouble(out double wr) || wr is not (>= 0 and <= 100)) continue;
            string s = FormattableString.Invariant($"{group.ToUpperInvariant()} {wr:0.#}%/{n}");
            if (n < 300) s += "（小样本低权重）";
            else if (stats.TryGetProperty("lift_n", out var liftN) && liftN.ValueKind == JsonValueKind.Number &&
                liftN.TryGetInt32(out int ln) && ln >= 300 && stats.TryGetProperty("lift", out var lift) &&
                lift.ValueKind == JsonValueKind.Number && lift.TryGetDouble(out double value) && value is >= -100 and <= 100)
                s += FormattableString.Invariant($"/{value:+0.#;-0.#;0}");
            groups.Add(s);
        }
        return groups.Count == 0 ? "" : id + " " + string.Join("，", groups);
    }
}
