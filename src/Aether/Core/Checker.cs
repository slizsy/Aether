using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Aether;

public enum Verdict { Available, Taken, Invalid, Error }

public readonly record struct Outcome(Verdict Verdict, string? Reason);

public readonly record struct Probe(bool Ok, string Detail, long Ms);

// base checker: proxies, retries, rate limits. each site just says how to ask and how to read the answer
public abstract class Checker : IDisposable
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/138.0.0.0 Safari/537.36";

    protected readonly record struct Built(HttpRequestMessage? Request, string? Error, int Tag);

    protected readonly AppConfig _cfg;
    private readonly ProxyPool _pool;
    protected readonly HttpClient _direct;
    private long _directUntil;

    protected Checker(AppConfig cfg, ProxyPool pool)
    {
        _cfg = cfg;
        _pool = pool;
        _direct = new HttpClient { Timeout = TimeSpan.FromSeconds(cfg.Timeout) };
    }

    public static Checker Create(AppConfig cfg, ProxyPool pool) =>
        cfg.Platform == Platform.Siege ? new SiegeChecker(cfg, pool) : new DiscordChecker(cfg, pool);

    public abstract Platform Platform { get; }

    // anything that has to happen before checking (like logging in). null means good to go
    public virtual Task<string?> PrepareAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    protected abstract Task<Built> BuildAsync(string username, CancellationToken ct);

    // null = couldn't make sense of the response
    protected abstract bool? ReadTaken(JsonElement root);

    // return true if a 401 was handled (like a stale login) and the request should just be retried
    protected virtual bool OnUnauthorized(int tag) => false;

    // a name that fits the site's rules, used to test connections
    protected abstract string ProbeName();

    public async Task<Outcome> CheckAsync(string username, CancellationToken ct)
    {
        int attempts = _cfg.Retry.Enabled ? Math.Max(1, _cfg.Retry.MaxAttempts) : 1;
        string? reason = null;
        string site = Platform.Site().ToLowerInvariant();

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var node = _pool.Pick();
            if (node == null) await WaitDirect(ct);
            var client = node?.GetClient(_cfg.Timeout) ?? _direct;

            var built = await BuildAsync(username, ct);
            // no request means login is busted, retrying won't fix that
            if (built.Request == null) return new Outcome(Verdict.Error, built.Error ?? "not ready");

            try
            {
                using var req = built.Request;
                using var res = await client.SendAsync(req, ct);
                int code = (int)res.StatusCode;

                if (code == 429)
                {
                    reason = "rate limited";
                    var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Min(2 * attempt, 10));
                    if (wait > TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
                    if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
                    if (node != null) _pool.Cool(node, (int)wait.TotalMilliseconds);
                    else Interlocked.Exchange(ref _directUntil, Environment.TickCount64 + (long)wait.TotalMilliseconds);
                    continue;
                }

                if (code == 401 && OnUnauthorized(built.Tag))
                {
                    reason = "login expired";
                    continue;
                }

                if (code == 400) return new Outcome(Verdict.Invalid, null);

                if (code == 407 || code >= 500 || !res.IsSuccessStatusCode)
                {
                    reason = code == 407 ? "proxy login rejected" : code >= 500 ? site + " server error" : "http " + code;
                    if (node != null) _pool.Fail(node);
                    await Backoff(attempt, attempts, ct);
                    continue;
                }

                string text = await res.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(text);
                var taken = ReadTaken(doc.RootElement);
                if (taken != null)
                {
                    if (node != null) _pool.Ok(node);
                    return new Outcome(taken.Value ? Verdict.Taken : Verdict.Available, null);
                }

                reason = "bad response";
                if (node != null) _pool.Fail(node);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                reason = Describe(ex);
                if (node != null) _pool.Fail(node);
                await Backoff(attempt, attempts, ct);
            }
        }

        return new Outcome(Verdict.Error, reason ?? "no response");
    }

    public async Task<Probe> ProbeNodeAsync(ProxyNode? node, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var prep = await PrepareAsync(ct);
        if (prep != null) return new Probe(false, prep, watch.ElapsedMilliseconds);

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var built = await BuildAsync(ProbeName(), limit.Token);
            if (built.Request == null) return new Probe(false, built.Error ?? "not ready", watch.ElapsedMilliseconds);

            // time just the request, not the login
            watch.Restart();
            using var req = built.Request;
            using var res = await (node?.GetClient(_cfg.Timeout) ?? _direct).SendAsync(req, limit.Token);
            int code = (int)res.StatusCode;
            if (code == 200 || code == 400) return new Probe(true, "ok", watch.ElapsedMilliseconds);
            if (code == 429) return new Probe(true, "ok (rate limited)", watch.ElapsedMilliseconds);
            if (code == 401) return new Probe(false, "login rejected, log in again", watch.ElapsedMilliseconds);
            if (code == 407) return new Probe(false, "proxy login rejected", watch.ElapsedMilliseconds);
            return new Probe(false, "http " + code, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new Probe(false, Describe(ex), watch.ElapsedMilliseconds);
        }
    }

    protected static void AddAgent(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    private static string Describe(Exception ex)
    {
        if (ex is OperationCanceledException) return "timeout";
        if (ex is HttpRequestException http)
        {
            if (http.StatusCode == HttpStatusCode.ProxyAuthenticationRequired) return "proxy login rejected";
            return http.HttpRequestError switch
            {
                HttpRequestError.ProxyTunnelError => "proxy refused the site",
                HttpRequestError.NameResolutionError => "dns error",
                HttpRequestError.ConnectionError => "connection failed",
                HttpRequestError.SecureConnectionError => "tls error",
                _ => "network error"
            };
        }
        if (ex is JsonException) return "bad response";
        return "error";
    }

    private static Task Backoff(int attempt, int attempts, CancellationToken ct)
    {
        return attempt < attempts ? Task.Delay(200 * attempt, ct) : Task.CompletedTask;
    }

    private async Task WaitDirect(CancellationToken ct)
    {
        long until = Interlocked.Read(ref _directUntil);
        long now = Environment.TickCount64;
        if (until > now)
            await Task.Delay((int)Math.Min(until - now, 30_000), ct);
    }

    public virtual void Dispose() => _direct.Dispose();
}

public sealed class DiscordChecker : Checker
{
    private const string Endpoint = "https://discord.com/api/v9/unique-username/username-attempt-unauthed";

    public DiscordChecker(AppConfig cfg, ProxyPool pool) : base(cfg, pool) { }

    public override Platform Platform => Platform.Discord;

    protected override Task<Built> BuildAsync(string username, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { username }), Encoding.UTF8, "application/json")
        };
        AddAgent(req);
        return Task.FromResult(new Built(req, null, 0));
    }

    protected override bool? ReadTaken(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("taken", out var taken) &&
            (taken.ValueKind == JsonValueKind.True || taken.ValueKind == JsonValueKind.False))
            return taken.GetBoolean();
        return null;
    }

    protected override string ProbeName() => "probe" + Random.Shared.Next(100000, 999999);
}

// r6 names are just ubisoft account names, so this looks them up on ubisoft's profile api.
// no profile back = nobody owns that name
public sealed class SiegeChecker : Checker
{
    private const string Endpoint = "https://public-ubiservices.ubi.com/v3/profiles?platformType=uplay&nameOnPlatform=";

    private readonly UbisoftSession _session;

    public SiegeChecker(AppConfig cfg, ProxyPool pool) : base(cfg, pool)
    {
        // login always goes out on your own ip, proxies only carry the lookups
        _session = new UbisoftSession(cfg.Ubisoft, _direct);
    }

    public override Platform Platform => Platform.Siege;

    public override async Task<string?> PrepareAsync(CancellationToken ct)
    {
        var (_, error) = await _session.GetAsync(ct);
        return error;
    }

    protected override async Task<Built> BuildAsync(string username, CancellationToken ct)
    {
        var (ticket, error) = await _session.GetAsync(ct);
        if (ticket == null) return new Built(null, error, 0);

        var req = new HttpRequestMessage(HttpMethod.Get, Endpoint + Uri.EscapeDataString(username));
        AddAgent(req);
        UbisoftSession.AddHeaders(req, ticket.Value);
        return new Built(req, null, ticket.Value.Generation);
    }

    protected override bool OnUnauthorized(int tag)
    {
        _session.Invalidate(tag);
        return true;
    }

    protected override bool? ReadTaken(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("profiles", out var profiles) &&
            profiles.ValueKind == JsonValueKind.Array)
            return profiles.GetArrayLength() > 0;
        return null;
    }

    protected override string ProbeName() => "probe" + Random.Shared.Next(100000, 999999);
}
