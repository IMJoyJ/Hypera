using System.Text;
using System.Text.Json;
using Hypera.Platform.Services;
using Hypera.Plugins;

namespace Hypera.Platform.Plugins;

/// <summary>
/// Isolated per-app store for plugin <c>secret</c> settings and per-plugin network consent.
/// Stored in dedicated files strictly separate from <c>plugin-settings.json</c> and game saves so secrets
/// never leak into save files, replays, or shareable configuration exports.
/// </summary>
public sealed class PluginSecretStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _secretsPath;
    private readonly string _consentPath;
    private readonly Lock _gate = new();

    public PluginSecretStore(string secretsPath, string consentPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretsPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(consentPath);
        _secretsPath = secretsPath;
        _consentPath = consentPath;
    }

    public string? GetSecret(string pluginId, string key)
    {
        lock (_gate)
        {
            Dictionary<string, Dictionary<string, string>> data = ReadSecretsLocked();
            return data.TryGetValue(pluginId, out Dictionary<string, string>? own)
                && own.TryGetValue(key, out string? value)
                && !string.IsNullOrEmpty(value)
                ? value
                : null;
        }
    }

    public bool HasSecret(string pluginId, string key) => GetSecret(pluginId, key) is not null;

    public void SetSecrets(string pluginId, IReadOnlyDictionary<string, string?> updates)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            Dictionary<string, Dictionary<string, string>> data = ReadSecretsLocked();
            if (!data.TryGetValue(pluginId, out Dictionary<string, string>? own))
            {
                own = new Dictionary<string, string>(StringComparer.Ordinal);
                data[pluginId] = own;
            }

            foreach ((string key, string? val) in updates)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(val))
                {
                    own.Remove(key);
                }
                else
                {
                    own[key] = val;
                }
            }

            if (own.Count == 0)
            {
                data.Remove(pluginId);
            }

            WriteJsonAtomic(_secretsPath, data, restrictPermissions: true);
        }
    }

    public bool IsNetworkAllowed(string pluginId)
    {
        lock (_gate)
        {
            Dictionary<string, bool> map = ReadConsentLocked();
            return map.TryGetValue(pluginId, out bool allowed) && allowed;
        }
    }

    public void SetNetworkAllowed(string pluginId, bool allowed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        lock (_gate)
        {
            Dictionary<string, bool> map = ReadConsentLocked();
            map[pluginId] = allowed;
            WriteJsonAtomic(_consentPath, map, restrictPermissions: false);
        }
    }

    public static PluginNeedsDto DescribeNeeds(PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var hosts = new List<string>();
        foreach (NetworkPattern pattern in manifest.Needs.Network.Listed)
        {
            hosts.Add(pattern.ToString());
        }

        foreach (string configKey in manifest.Needs.Network.FromConfig)
        {
            hosts.Add($"config:{configKey}");
        }

        return new PluginNeedsDto(hosts, manifest.Needs.Storage);
    }

    public static IReadOnlyList<PluginConfigFieldDto> DescribeConfigFields(
        PluginManifest manifest,
        PluginConfigValues values,
        Func<string, string, bool> hasSecret,
        string? languageCode = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(hasSecret);

        if (manifest.Config.IsEmpty)
        {
            return [];
        }

        string lang = string.IsNullOrWhiteSpace(languageCode) ? "en" : languageCode;
        var list = new List<PluginConfigFieldDto>(manifest.Config.Length);
        foreach (PluginConfigField field in manifest.Config)
        {
            bool isSecret = field.Kind == PluginConfigKind.Secret;
            string currentValue = isSecret ? string.Empty : values.Read(manifest, field);
            bool secretSet = isSecret && hasSecret(manifest.Id, field.Key);
            IReadOnlyList<PluginEnumChoiceDto> enumChoices = field.Choices.IsDefaultOrEmpty
                ? []
                : [.. field.Choices.Select(v => new PluginEnumChoiceDto(v.Value, v.Label?.For(lang) ?? v.Value))];

            var secretHosts = new List<string>();
            if (isSecret && !field.Hosts.IsEmpty)
            {
                foreach (NetworkPattern p in field.Hosts.Listed)
                {
                    secretHosts.Add(p.ToString());
                }

                foreach (string cfg in field.Hosts.FromConfig)
                {
                    secretHosts.Add($"config:{cfg}");
                }
            }

            list.Add(new PluginConfigFieldDto(
                Key: field.Key,
                Kind: field.Kind.ToString().ToLowerInvariant(),
                Label: field.Label?.For(lang) ?? field.Key,
                Description: field.Description?.For(lang),
                Value: currentValue,
                DefaultValue: isSecret ? string.Empty : field.Default,
                IsSecretSet: secretSet,
                Min: field.Minimum,
                Max: field.Maximum,
                Step: field.Step,
                MaxLength: field.MaxLength,
                EnumValues: enumChoices,
                SecretHosts: secretHosts));
        }

        return list;
    }

    private Dictionary<string, Dictionary<string, string>> ReadSecretsLocked()
    {
        if (!File.Exists(_secretsPath))
        {
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        }

        try
        {
            string json = File.ReadAllText(_secretsPath, Encoding.UTF8);
            Dictionary<string, Dictionary<string, string>>? parsed =
                JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json, JsonOptions);
            return parsed is null
                ? new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
                : new Dictionary<string, Dictionary<string, string>>(parsed, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        }
    }

    private Dictionary<string, bool> ReadConsentLocked()
    {
        if (!File.Exists(_consentPath))
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        try
        {
            string json = File.ReadAllText(_consentPath, Encoding.UTF8);
            Dictionary<string, bool>? parsed = JsonSerializer.Deserialize<Dictionary<string, bool>>(json, JsonOptions);
            return parsed is null
                ? new Dictionary<string, bool>(StringComparer.Ordinal)
                : new Dictionary<string, bool>(parsed, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal);
        }
    }

    private static void WriteJsonAtomic<T>(string path, T value, bool restrictPermissions)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            if (restrictPermissions && !OperatingSystem.IsWindows())
            {
                var opts = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using var fs = new FileStream(tmp, opts);
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            else
            {
                File.WriteAllBytes(tmp, data);
            }

            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }
}
