using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aether;

public sealed class UsernamesCfg
{
    [JsonPropertyName("custom")] public bool Custom { get; set; }
    [JsonPropertyName("amount")] public int Amount { get; set; } = 1000;
    [JsonPropertyName("length")] public int Length { get; set; } = 3;
    [JsonPropertyName("pattern")] public string Pattern { get; set; } = Patterns.Default;
}

public sealed class RetryCfg
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("max_attempts")] public int MaxAttempts { get; set; } = 5;
}

// throwaway ubisoft login, needed because ubisoft only answers name lookups for logged in accounts
public sealed class UbisoftCfg
{
    [JsonPropertyName("email")] public string Email { get; set; } = "";
    [JsonPropertyName("password")] public string Password { get; set; } = "";

    [JsonIgnore] public bool HasLogin => Email.Length > 0 && Password.Length > 0;
}

public sealed class AppConfig
{
    [JsonPropertyName("platform")] public string PlatformKey { get; set; } = "discord";
    [JsonPropertyName("ubisoft")] public UbisoftCfg Ubisoft { get; set; } = new();
    [JsonPropertyName("usernames")] public UsernamesCfg Usernames { get; set; } = new();
    [JsonPropertyName("retry")] public RetryCfg Retry { get; set; } = new();
    [JsonPropertyName("threads")] public int Threads { get; set; } = 20;
    [JsonPropertyName("timeout")] public int Timeout { get; set; } = 15;
    [JsonPropertyName("webhook")] public string Webhook { get; set; } = "";
    [JsonPropertyName("ping")] public string Ping { get; set; } = "";
    [JsonPropertyName("verbose")] public bool Verbose { get; set; } = true;
    [JsonPropertyName("beep")] public bool Beep { get; set; }

    [JsonIgnore]
    public Platform Platform
    {
        get => Platforms.Parse(PlatformKey);
        set => PlatformKey = value.Key();
    }

    public void Normalize()
    {
        PlatformKey = Platform.Key();
        Ubisoft ??= new UbisoftCfg();
        Ubisoft.Email = (Ubisoft.Email ?? "").Trim();
        Ubisoft.Password ??= "";
        Usernames ??= new UsernamesCfg();
        Retry ??= new RetryCfg();
        Webhook ??= "";
        Ping = Aether.Webhook.NormalizePing(Ping);
        Threads = Math.Clamp(Threads, 1, 1000);
        Timeout = Math.Clamp(Timeout, 1, 120);
        Retry.MaxAttempts = Math.Clamp(Retry.MaxAttempts, 1, 20);
        Usernames.Amount = Math.Clamp(Usernames.Amount, 1, 1_000_000);
        var pattern = Patterns.Find(Usernames.Pattern);
        Usernames.Pattern = pattern.Key;
        Usernames.Length = Math.Clamp(Usernames.Length, Math.Max(pattern.MinLength, Platform.MinLength()), Platform.MaxLength());
    }
}

public static class ConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AppConfig Load(out string? warning)
    {
        warning = null;
        try
        {
            if (!File.Exists(Paths.Config))
            {
                var fresh = new AppConfig();
                Save(fresh);
                return fresh;
            }
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(Paths.Config), Options) ?? new AppConfig();
            cfg.Normalize();
            return cfg;
        }
        catch (Exception ex)
        {
            warning = "Config could not be read (" + ex.Message + "). Defaults loaded.";
            return new AppConfig();
        }
    }

    public static void Save(AppConfig cfg)
    {
        try { File.WriteAllText(Paths.Config, JsonSerializer.Serialize(cfg, Options)); }
        catch { }
    }
}
