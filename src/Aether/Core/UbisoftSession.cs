using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aether;

// logs into ubisoft once and hands out the ticket. ubisoft throttles logins hard,
// so the ticket gets cached on disk and reused until it's close to expiring
public sealed class UbisoftSession
{
    public const string AppId = "3587dcbb-7f81-457c-9781-0e3f29f6f56a";
    private const string LoginUrl = "https://public-ubiservices.ubi.com/v3/profiles/sessions";

    private sealed class Saved
    {
        [JsonPropertyName("email")] public string Email { get; set; } = "";
        [JsonPropertyName("ticket")] public string Ticket { get; set; } = "";
        [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
        [JsonPropertyName("expiration")] public DateTimeOffset Expiration { get; set; }
    }

    private readonly UbisoftCfg _cfg;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Saved? _current;
    private int _generation;
    private long _lastLogin; // 0 = never logged in
    private string? _lastError;

    public UbisoftSession(UbisoftCfg cfg, HttpClient client)
    {
        _cfg = cfg;
        _client = client;
    }

    public readonly record struct Ticket(string Value, string SessionId, int Generation);

    // returns a ticket, or an error message that's safe to show the user
    public async Task<(Ticket? Ticket, string? Error)> GetAsync(CancellationToken ct)
    {
        var cur = _current;
        if (Fresh(cur)) return (new Ticket(cur!.Ticket, cur.SessionId, _generation), null);

        await _gate.WaitAsync(ct);
        try
        {
            // someone else may have logged in while we waited
            cur = _current;
            if (Fresh(cur)) return (new Ticket(cur!.Ticket, cur.SessionId, _generation), null);

            if (!_cfg.HasLogin) return (null, "no ubisoft login set. Add one under Switch platform");

            var disk = LoadDisk();
            if (Fresh(disk))
            {
                _current = disk;
                _generation++;
                return (new Ticket(disk!.Ticket, disk.SessionId, _generation), null);
            }

            // don't hammer the login if ubisoft keeps killing our tickets
            if (_lastLogin != 0 && Environment.TickCount64 - _lastLogin < 30_000)
                return (null, _lastError ?? "ubisoft keeps rejecting the session, try again in a minute");
            _lastLogin = Environment.TickCount64;

            var (fresh, error) = await LoginAsync(ct);
            _lastError = error;
            if (fresh == null) return (null, error);
            _current = fresh;
            _generation++;
            SaveDisk(fresh);
            return (new Ticket(fresh.Ticket, fresh.SessionId, _generation), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    // called when ubisoft says 401. only drops the ticket if nobody refreshed it already
    public void Invalidate(int generation)
    {
        if (generation != _generation) return;
        _current = null;
        try { if (File.Exists(Paths.UbisoftSession)) File.Delete(Paths.UbisoftSession); } catch { }
    }

    public static void Forget()
    {
        try { if (File.Exists(Paths.UbisoftSession)) File.Delete(Paths.UbisoftSession); } catch { }
    }

    public static void AddHeaders(HttpRequestMessage req, Ticket t)
    {
        req.Headers.TryAddWithoutValidation("Ubi-AppId", AppId);
        req.Headers.TryAddWithoutValidation("Ubi-SessionId", t.SessionId);
        req.Headers.TryAddWithoutValidation("Authorization", "Ubi_v1 t=" + t.Value);
    }

    private bool Fresh(Saved? s) =>
        s != null && s.Ticket.Length > 0 &&
        s.Email.Equals(_cfg.Email, StringComparison.OrdinalIgnoreCase) &&
        s.Expiration > DateTimeOffset.UtcNow.AddMinutes(5);

    private async Task<(Saved?, string?)> LoginAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, LoginUrl)
            {
                Content = new StringContent("{\"rememberMe\":true}", Encoding.UTF8, "application/json")
            };
            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(_cfg.Email + ":" + _cfg.Password));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            req.Headers.TryAddWithoutValidation("Ubi-AppId", AppId);
            req.Headers.TryAddWithoutValidation("User-Agent", Checker.UserAgent);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            using var res = await _client.SendAsync(req, limit.Token);
            string text = await res.Content.ReadAsStringAsync(limit.Token);

            if (res.StatusCode == HttpStatusCode.Unauthorized)
                return (null, "ubisoft rejected the email or password");
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
                return (null, "ubisoft is rate limiting logins, wait a few minutes");
            // ubisoft's bot protection answers with a captcha page instead of json
            if (res.Content.Headers.ContentType?.MediaType?.Contains("html") == true ||
                text.Contains("captcha-delivery.com", StringComparison.OrdinalIgnoreCase))
                return (null, "ubisoft's bot protection blocked the login (captcha). Try again later");
            if (!res.IsSuccessStatusCode)
            {
                // ubisoft usually says why in a json "message"
                string why = "";
                try
                {
                    using var err = JsonDocument.Parse(text);
                    if (err.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                        why = ": " + m.GetString();
                }
                catch (JsonException) { }
                return (null, $"ubisoft login failed (http {(int)res.StatusCode}{why})");
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            // 2fa accounts get a half session we can't use
            if (root.TryGetProperty("twoFactorAuthenticationTicket", out var tfa) && tfa.ValueKind == JsonValueKind.String)
                return (null, "that account has 2-step verification on. Use a throwaway account without it");

            string ticket = root.TryGetProperty("ticket", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            string sid = root.TryGetProperty("sessionId", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
            if (ticket.Length == 0) return (null, "ubisoft login gave no ticket");

            var exp = DateTimeOffset.UtcNow.AddHours(2);
            if (root.TryGetProperty("expiration", out var e) && e.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(e.GetString(), out var parsed))
                exp = parsed;

            return (new Saved { Email = _cfg.Email, Ticket = ticket, SessionId = sid, Expiration = exp }, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, "ubisoft login timed out");
        }
        catch (JsonException)
        {
            return (null, "ubisoft login sent back something weird");
        }
        catch (HttpRequestException)
        {
            return (null, "could not reach ubisoft");
        }
    }

    private static Saved? LoadDisk()
    {
        try
        {
            if (!File.Exists(Paths.UbisoftSession)) return null;
            return JsonSerializer.Deserialize<Saved>(File.ReadAllText(Paths.UbisoftSession));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveDisk(Saved s)
    {
        try { File.WriteAllText(Paths.UbisoftSession, JsonSerializer.Serialize(s)); } catch { }
    }
}
