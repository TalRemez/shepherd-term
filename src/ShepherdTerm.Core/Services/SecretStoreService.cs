using System.Security.Cryptography;
using System.Text.Json;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Stores secrets in <c>secrets.json</c> in the data folder (<see cref="ShepherdTerm.Core.Config.ShepherdPaths.Home"/>).
/// On Windows the values are encrypted with DPAPI (current user). On macOS/Linux there is no DPAPI:
/// values are stored base64-encoded with a <see cref="UnixPlainPrefix"/> marker in a file only the
/// user can read (mode 0600). TODO: use the macOS Keychain / libsecret (Secret Service) instead.
/// A DPAPI value is never read as plain text and a plain value is never accepted on Windows.
/// </summary>
public static class SecretStoreService
{
    private static readonly string SecretsDir = ShepherdTerm.Core.Config.ShepherdPaths.Home;

    private static readonly string SecretsPath =
        Path.Combine(SecretsDir, "secrets.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string? GetSecret(string secretName)
    {
        if (string.IsNullOrWhiteSpace(secretName))
            return null;

        try
        {
            var map = LoadRawSecrets();
            if (!map.TryGetValue(secretName, out var encoded) || string.IsNullOrWhiteSpace(encoded))
                return null;

            if (!OperatingSystem.IsWindows())
                return DecodeUnixValue(encoded);

            var encrypted = Convert.FromBase64String(encoded);
            var plain = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return System.Text.Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public static void SetSecret(string secretName, string? value)
    {
        if (string.IsNullOrWhiteSpace(secretName))
            return;

        try
        {
            var map = LoadRawSecrets();

            if (string.IsNullOrWhiteSpace(value))
            {
                map.Remove(secretName);
            }
            else
            {
                if (OperatingSystem.IsWindows())
                {
                    var plain = System.Text.Encoding.UTF8.GetBytes(value);
                    var encrypted = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
                    map[secretName] = Convert.ToBase64String(encrypted);
                }
                else
                {
                    map[secretName] = EncodeUnixValue(value);
                }
            }

            SaveRawSecrets(map);
        }
        catch
        {
            // Ignore secret persistence errors to avoid crashing the app.
        }
    }

    public static void RemoveSecret(string secretName)
    {
        SetSecret(secretName, null);
    }

    /// <summary>Marks a value stored without encryption (macOS/Linux), so it is never mistaken for a DPAPI blob.</summary>
    public const string UnixPlainPrefix = "unix-plain:";

    /// <summary>The stored form of a secret on macOS/Linux: <see cref="UnixPlainPrefix"/> + base64(UTF-8).</summary>
    public static string EncodeUnixValue(string value) =>
        UnixPlainPrefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));

    /// <summary>Reads a value written by <see cref="EncodeUnixValue"/>; null for anything else (e.g. a DPAPI blob from Windows).</summary>
    public static string? DecodeUnixValue(string stored)
    {
        if (!stored.StartsWith(UnixPlainPrefix, StringComparison.Ordinal))
            return null;
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stored[UnixPlainPrefix.Length..]));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> LoadRawSecrets()
    {
        try
        {
            if (!File.Exists(SecretsPath))
                return [];

            var json = File.ReadAllText(SecretsPath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveRawSecrets(Dictionary<string, string> map)
    {
        Directory.CreateDirectory(SecretsDir);

        var tmp = SecretsPath + ".tmp";
        var json = JsonSerializer.Serialize(map, JsonOptions);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(tmp, json);
        }
        else
        {
            // The values aren't encrypted here: only the user may read the file (0600 from creation on).
            File.Delete(tmp);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var writer = new StreamWriter(tmp, new System.Text.UTF8Encoding(false), options))
                writer.Write(json);
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(tmp, SecretsPath, overwrite: true);
    }
}
