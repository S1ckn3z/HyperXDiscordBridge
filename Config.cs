using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperXDiscordBridge;

public class AppConfig
{
    /// <summary>Client ID der eigenen Discord-Application (Developer Portal).</summary>
    public string ClientId { get; set; } = "";

    /// <summary>Client Secret der eigenen Discord-Application.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>Muss als Redirect-URI in der Discord-Application hinterlegt sein.</summary>
    public string RedirectUri { get; set; } = "http://127.0.0.1";

    /// <summary>Teilstring, über den das Mikrofon gefunden wird (Gerätename in Windows).</summary>
    public string MicrophoneNameMatch { get; set; } = "QuadCast";

    /// <summary>
    /// false = Mikrofon wird bei Discord-Mute wirklich stummgeschaltet (Licht folgt per Firmware).
    /// true  = nur das Licht wird umgeschaltet (per HID), das Mikrofon bleibt für andere Apps aktiv.
    /// </summary>
    public bool LightOnlyMode { get; set; } = false;

    /// <summary>Lichtfarbe im "Nur Licht"-Modus, wenn nicht gemutet (Hex, z. B. #FF0000).</summary>
    public string UnmutedColor { get; set; } = "#FF0000";

    /// <summary>Lichtfarbe im "Nur Licht"-Modus bei Discord-Mute. #000000 = Licht aus.</summary>
    public string MutedColor { get; set; } = "#000000";

    /// <summary>
    /// Beendet NGENUITY automatisch, solange der "Nur Licht"-Modus aktiv ist.
    /// NGENUITY sendet sonst laufend eigene Farbpakete und überschreibt unsere.
    /// </summary>
    public bool AutoCloseNgenuity { get; set; } = true;

    /// <summary>
    /// Überträgt ein manuelles Stummschalten am Touch-Knopf des Mikrofons
    /// zurück nach Discord (Self-Mute). Erfordert den OAuth-Scope rpc.voice.write.
    /// </summary>
    public bool SyncHardwareMuteToDiscord { get; set; } = true;

    /// <summary>
    /// Byte-Wert im Vendor-HID-Report des Touch-Knopfes, der "gemutet" bedeutet.
    /// Am QuadCast S ermittelt: 0x00 = gemutet (Licht aus), 0x01 = aktiv.
    /// Falls ein Gerät es umgekehrt meldet, hier auf 1 setzen.
    /// </summary>
    public byte HardwareMutedValue { get; set; } = 0;

    public static string ConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HyperXDiscordBridge");

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    [JsonIgnore]
    public bool IsComplete => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public Color GetUnmutedColor() => ParseColor(UnmutedColor, Color.Red);
    public Color GetMutedColor() => ParseColor(MutedColor, Color.Black);

    private static Color ParseColor(string hex, Color fallback)
    {
        try { return ColorTranslator.FromHtml(hex); }
        catch { return fallback; }
    }

    public static AppConfig Load()
    {
        Directory.CreateDirectory(ConfigDir);
        if (File.Exists(ConfigPath))
        {
            try
            {
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath)) ?? new AppConfig();
            }
            catch (Exception ex)
            {
                Log.Error("config.json konnte nicht gelesen werden", ex);
            }
        }
        var cfg = new AppConfig();
        cfg.Save();
        return cfg;
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOpts));
    }
}

public class TokenStore
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string Scope { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }

    public bool HasScope(string scope) => Scope
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Contains(scope, StringComparer.OrdinalIgnoreCase);

    public static string TokenPath => Path.Combine(AppConfig.ConfigDir, "tokens.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static TokenStore? Load()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            return JsonSerializer.Deserialize<TokenStore>(File.ReadAllText(TokenPath));
        }
        catch
        {
            return null;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(AppConfig.ConfigDir);
        File.WriteAllText(TokenPath, JsonSerializer.Serialize(this, JsonOpts));
    }

    public static void Delete()
    {
        try { File.Delete(TokenPath); } catch { }
    }
}
