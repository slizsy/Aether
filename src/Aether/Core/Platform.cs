namespace Aether;

public enum Platform { Discord, Siege }

// everything that changes per site lives here so the rest of the app stays dumb
public static class Platforms
{
    public static readonly Platform[] All = { Platform.Discord, Platform.Siege };

    public static Platform Parse(string? key) =>
        (key ?? "").Trim().ToLowerInvariant() switch
        {
            "siege" or "r6" or "ubisoft" => Platform.Siege,
            _ => Platform.Discord
        };

    public static string Key(this Platform p) => p == Platform.Siege ? "siege" : "discord";

    public static string Name(this Platform p) => p == Platform.Siege ? "Rainbow Six Siege" : "Discord";

    // short name for status lines and logs
    public static string Short(this Platform p) => p == Platform.Siege ? "R6 Siege" : "Discord";

    public static string Site(this Platform p) => p == Platform.Siege ? "Ubisoft" : "Discord";

    public static string Host(this Platform p) => p == Platform.Siege ? "public-ubiservices.ubi.com" : "discord.com";

    public static int MinLength(this Platform p) => p == Platform.Siege ? 3 : 2;

    public static int MaxLength(this Platform p) => p == Platform.Siege ? 15 : 32;

    public static string RulesText(this Platform p) => p == Platform.Siege
        ? "3-15 chars, starts with a letter: letters, digits, _ - and ."
        : "2-32 chars: lowercase letters, digits, _ and .";

    public static string ClaimHint(this Platform p) => p == Platform.Siege
        ? "Claim it at **account.ubisoft.com > Account information > Username**."
        : "Claim it in **User Settings > My Account > Username**.";

    // discord keeps the old file names so existing skip lists still work
    public static string Suffix(this Platform p) => p == Platform.Siege ? "-siege" : "";
}
