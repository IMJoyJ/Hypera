using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Hypera.Localization;
using Hypera.Platform.Plugins;
using Hypera.Platform.Services;
using Hypera.Plugins;
using Hypera.Wasm.Session;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

internal sealed record BrowserAppPluginPolicy(
    bool AllowPlugins = true,
    bool AllowShipped = true,
    bool AutoEnableNewPlugins = true,
    bool StrictConflicts = false,
    bool RequireVerified = false);

internal sealed record BrowserInstalledPluginRecord(
    string PluginId,
    string StorageKey,
    string FileName);

internal sealed record BrowserAppPluginLaunchData(
    BrowserAppPluginPolicy Policy,
    PluginSettings Settings,
    IReadOnlyList<(string Location, byte[] HpxBytes)> ExternalArchives,
    PluginConfigValues ConfigValues,
    IReadOnlyDictionary<string, Dictionary<string, string>> Secrets,
    IReadOnlyDictionary<string, bool> NetworkConsent);

/// <summary>
/// Offline browser-local <see cref="IPluginManagementService"/> persisting user-installed <c>.hpx</c>
/// plugin archives, <c>plugins.json</c> load order, and per-app plugin policy in IndexedDB/OPFS.
/// </summary>
public sealed class BrowserLocalPluginManagementService(
    BrowserStorageBridge bridge,
    HyperaLocalizer localizer,
    IServiceProvider services) : IPluginManagementService
{
    private const int MaxUploadedHpxBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public bool IsSupported => true;

    internal async Task<BrowserAppPluginLaunchData> LoadLaunchDataAsync(
        Guid appId,
        CancellationToken cancellationToken = default)
    {
        BrowserAppPluginPolicy policy = await LoadPolicyAsync(appId, cancellationToken);
        PluginSettings settings = await LoadSettingsAsync(appId, cancellationToken);
        List<BrowserInstalledPluginRecord> installed = await LoadInstalledRecordsAsync(appId, cancellationToken);
        PluginConfigValues configValues = await LoadConfigValuesAsync(appId, cancellationToken);
        Dictionary<string, Dictionary<string, string>> secrets = await LoadSecretsAsync(appId, cancellationToken);
        Dictionary<string, bool> consent = await LoadConsentAsync(appId, cancellationToken);

        var archives = new List<(string Location, byte[] HpxBytes)>(installed.Count);
        foreach (BrowserInstalledPluginRecord rec in installed)
        {
            byte[]? bytes = await bridge.GetPackageBytesAsync(rec.StorageKey, cancellationToken);
            if (bytes is { Length: > 0 })
            {
                archives.Add(($"browser://{rec.FileName}", bytes));
            }
        }

        return new BrowserAppPluginLaunchData(policy, settings, archives, configValues, secrets, consent);
    }

    internal async Task SaveDiscoveredSettingsAsync(
        Guid appId,
        PluginSettings settings,
        CancellationToken cancellationToken = default)
    {
        string json = Encoding.UTF8.GetString(settings.ToUtf8Json());
        await bridge.KvSetAsync(SettingsKey(appId), json, cancellationToken);
    }

    public async Task<PluginOverviewDto> GetOverviewAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        string? languageCode = null,
        CancellationToken cancellationToken = default)
    {
        BrowserLocalRuntimeSessionManager? sessionMgr =
            services.GetService(typeof(IRuntimeSessionManager)) as BrowserLocalRuntimeSessionManager;
        WasmRuntimeSession? active = sessionId != Guid.Empty && sessionMgr is not null
            ? sessionMgr.TryGetRuntimeSession(sessionId)
            : null;

        BrowserAppPluginPolicy policy = await LoadPolicyAsync(appId, cancellationToken);
        PluginSettings settings = active?.PluginResolution.Settings ?? await LoadSettingsAsync(appId, cancellationToken);

        PluginCatalog catalog;
        PluginResolution resolution;
        BindingReport binding;
        string? warning;

        if (active is not null)
        {
            catalog = active.PluginCatalog;
            resolution = active.PluginResolution;
            binding = active.Host.Binding;
            warning = active.PluginWarning;
        }
        else
        {
            BrowserAppPluginLaunchData launch = await LoadLaunchDataAsync(appId, cancellationToken);
            var loaded = new List<PluginCandidate>();
            var broken = ImmutableArray.CreateBuilder<PluginLoadResult>();
            foreach ((string loc, byte[] bytes) in launch.ExternalArchives)
            {
                using var ms = new MemoryStream(bytes, writable: false);
                PluginLoadResult res = PluginPackage.Open(ms, loc);
                if (res.Package is { } pkg)
                {
                    loaded.Add(new PluginCandidate(pkg, IsShipped: false));
                }
                else
                {
                    broken.Add(res);
                }
            }

            catalog = new PluginCatalog([.. loaded], broken.ToImmutable());
            var effPolicy = new PluginPolicy
            {
                AllowPlugins = policy.AllowPlugins,
                AllowShipped = policy.AllowShipped,
                AutoEnableNewPlugins = policy.AutoEnableNewPlugins,
                Conflicts = policy.StrictConflicts ? PluginConflictPolicy.Refuse : PluginConflictPolicy.Override,
                Trust = OfficialPluginTrustDefaults.OpenBundledFloorBundle().Bundle,
                RequireVerified = policy.RequireVerified,
            };
            resolution = PluginSelection.Resolve(catalog.Plugins, settings, effPolicy);
            binding = BindingReport.Empty;
            warning = null;
        }

        Dictionary<string, PluginCandidate> byId = catalog.Plugins.ToDictionary(static c => c.Package.Id, StringComparer.Ordinal);
        Dictionary<string, PluginBindingState> bindingById = binding.Plugins.ToDictionary(static b => b.Id, static b => b.State, StringComparer.Ordinal);
        Dictionary<string, LeftOutPlugin> leftOutById = resolution.LeftOut.ToDictionary(static l => l.Candidate.Package.Id, StringComparer.Ordinal);

        var entries = new List<PluginEntryDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        PluginConfigValues configValues = await LoadConfigValuesAsync(appId, cancellationToken);
        Dictionary<string, Dictionary<string, string>> secrets = await LoadSecretsAsync(appId, cancellationToken);
        Dictionary<string, bool> consent = await LoadConsentAsync(appId, cancellationToken);
        bool HasSecret(string pid, string key) =>
            secrets.TryGetValue(pid, out Dictionary<string, string>? own)
            && own.TryGetValue(key, out string? v)
            && !string.IsNullOrEmpty(v);

        void Append(PluginCandidate candidate, bool enabled)
        {
            PluginPackage pkg = candidate.Package;
            string id = pkg.Id;
            PluginTrust trust = resolution.Trust.TryGetValue(id, out PluginTrust? t)
                ? t
                : PluginTrust.WithoutTrustData(pkg);
            string? leftOutReason = leftOutById.TryGetValue(id, out LeftOutPlugin? lo)
                ? $"{lo.Reason.Code}: {lo.Reason.FormatMessage(localizer, languageCode)}"
                : null;
            string state = !enabled
                ? "Disabled"
                : leftOutReason is not null
                    ? "LeftOut"
                    : bindingById.TryGetValue(id, out PluginBindingState bs)
                        ? bs.ToString()
                        : active is not null ? "NotNeeded" : "Enabled";

            entries.Add(new PluginEntryDto(
                Id: id,
                Name: pkg.Manifest.Name,
                Version: pkg.Version.ToString(),
                Author: pkg.Manifest.Author,
                Enabled: enabled,
                IsShipped: candidate.IsShipped,
                BindingState: state,
                Trust: new PluginTrustSummaryDto(
                    State: trust.State.ToString(),
                    AuthorId: trust.Author?.Id,
                    AuthorName: trust.Author?.Name,
                    ForeignIds: trust.ForeignIds.IsDefault ? [] : [.. trust.ForeignIds],
                    Reason: trust.Reason is { } r ? $"{r.Code}: {r.FormatMessage(localizer, languageCode)}" : null,
                    MustNotRun: trust.MustNotRun),
                LeftOutReason: leftOutReason,
                Location: pkg.Location,
                InstructionCount: pkg.Manifest.Instructions.Length,
                WrapCount: pkg.Manifest.Wraps.Length,
                CanRemove: !candidate.IsShipped,
                Needs: PluginSecretStore.DescribeNeeds(pkg.Manifest),
                ConfigFields: PluginSecretStore.DescribeConfigFields(pkg.Manifest, configValues, HasSecret, languageCode),
                NetworkAllowed: consent.TryGetValue(id, out bool allowed) && allowed));
        }

        foreach (PluginSettingsEntry entry in resolution.Settings.Entries)
        {
            if (seen.Add(entry.Id) && byId.TryGetValue(entry.Id, out PluginCandidate? c))
            {
                Append(c, entry.Enabled);
            }
        }

        foreach (PluginCandidate c in catalog.Plugins)
        {
            if (seen.Add(c.Package.Id))
            {
                Append(c, enabled: false);
            }
        }

        return new PluginOverviewDto(
            IsSupported: true,
            Policy: new PluginPolicyDto(
                AllowPlugins: policy.AllowPlugins,
                AllowShipped: policy.AllowShipped,
                AutoEnableNewPlugins: policy.AutoEnableNewPlugins,
                StrictConflicts: policy.StrictConflicts,
                RequireVerified: policy.RequireVerified,
                CanEditPolicy: true,
                CanInstallPackages: true,
                IsMultiUserServer: false),
            Plugins: entries,
            Broken:
            [
                .. catalog.Broken.Select(b => new PluginBrokenEntryDto(
                    b.Location,
                    b.Id,
                    [.. b.Problems.Select(p => $"{b.PlaceOf(p)}: {p.Code}: {p.FormatMessage(localizer, languageCode)}")])),
            ],
            Notes: [.. resolution.Notes.Select(n => $"{n.Code}: {n.FormatMessage(localizer, languageCode)}")],
            BindingReportText: active is not null ? binding.ToText(localizer, languageCode) : string.Empty,
            Conflicts: [.. binding.Conflicts.Select(static c => $"{c.Target}: {c.Winner} > {c.Loser} (declared={c.IsDeclared})")],
            CrossStateAccesses: [.. binding.CrossStateAccess.Select(static a => $"{a.PluginId} -> {a.State}: {string.Join(", ", a.Variables)}")],
            Warning: warning);
    }

    public async Task SaveOrderAsync(
        Guid userId,
        Guid appId,
        IReadOnlyList<PluginOrderItemUpdate> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        PluginSettings existing = await LoadSettingsAsync(appId, cancellationToken);
        Dictionary<string, PluginSettingsEntry> byId = existing.Entries
            .ToDictionary(static e => e.Id, StringComparer.Ordinal);

        var updated = ImmutableArray.CreateBuilder<PluginSettingsEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (PluginOrderItemUpdate item in entries)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !seen.Add(item.Id))
            {
                continue;
            }

            string? unknown = byId.TryGetValue(item.Id, out PluginSettingsEntry? prev) ? prev.UnknownFields : null;
            updated.Add(new PluginSettingsEntry(item.Id, item.Enabled) { UnknownFields = unknown });
        }

        foreach (PluginSettingsEntry prev in existing.Entries)
        {
            if (seen.Add(prev.Id))
            {
                updated.Add(prev);
            }
        }

        PluginSettings next = existing with { Entries = updated.ToImmutable() };
        await SaveDiscoveredSettingsAsync(appId, next, cancellationToken);
    }

    public async Task SavePolicyAsync(
        Guid userId,
        Guid appId,
        PluginPolicyUpdateDto policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var stored = new BrowserAppPluginPolicy(
            AllowPlugins: policy.AllowPlugins,
            AllowShipped: policy.AllowShipped,
            AutoEnableNewPlugins: policy.AutoEnableNewPlugins,
            StrictConflicts: policy.StrictConflicts,
            RequireVerified: policy.RequireVerified);
        string json = JsonSerializer.Serialize(stored, JsonOptions);
        await bridge.KvSetAsync(PolicyKey(appId), json, cancellationToken);
    }

    public async Task<PluginInstallResultDto> InstallPluginArchiveAsync(
        Guid userId,
        Guid appId,
        string fileName,
        byte[] hpxBytes,
        CancellationToken cancellationToken = default)
    {
        if (hpxBytes is null || hpxBytes.Length == 0)
        {
            return new PluginInstallResultDto(false, ErrorMessage: "Plugin archive is empty.");
        }

        if (hpxBytes.Length > MaxUploadedHpxBytes)
        {
            return new PluginInstallResultDto(false, ErrorMessage: "Plugin archive exceeds 16 MiB limit.");
        }

        string safeName = string.IsNullOrWhiteSpace(fileName) ? "upload.hpx" : Path.GetFileName(fileName);
        using var ms = new MemoryStream(hpxBytes, writable: false);
        PluginLoadResult opened = PluginPackage.Open(ms, safeName);
        if (opened.Package is not { } pkg)
        {
            string reason = string.Join("; ", opened.Problems.Select(p => $"{p.Code}: {p.FormatMessage(localizer)}"));
            return new PluginInstallResultDto(false, ErrorMessage: reason);
        }

        string storageKey = $"plugins/{appId:N}/{pkg.Id}{PluginPackage.Extension}";
        await bridge.PutPackageBytesAsync(storageKey, $"{pkg.Id}{PluginPackage.Extension}", hpxBytes, cancellationToken);

        List<BrowserInstalledPluginRecord> installed = await LoadInstalledRecordsAsync(appId, cancellationToken);
        installed.RemoveAll(r => string.Equals(r.PluginId, pkg.Id, StringComparison.Ordinal));
        installed.Add(new BrowserInstalledPluginRecord(pkg.Id, storageKey, $"{pkg.Id}{PluginPackage.Extension}"));
        await bridge.KvSetAsync(InstalledIndexKey(appId), JsonSerializer.Serialize(installed, JsonOptions), cancellationToken);

        return new PluginInstallResultDto(true, pkg.Id, pkg.Version.ToString());
    }

    public async Task<bool> RemoveInstalledPluginAsync(
        Guid userId,
        Guid appId,
        string pluginId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return false;
        }

        List<BrowserInstalledPluginRecord> installed = await LoadInstalledRecordsAsync(appId, cancellationToken);
        BrowserInstalledPluginRecord? match = installed.FirstOrDefault(r => string.Equals(r.PluginId, pluginId, StringComparison.Ordinal));
        if (match is null)
        {
            return false;
        }

        await bridge.DeletePackageBytesAsync(match.StorageKey, cancellationToken);
        installed.Remove(match);
        await bridge.KvSetAsync(InstalledIndexKey(appId), JsonSerializer.Serialize(installed, JsonOptions), cancellationToken);
        return true;
    }

    private async Task<BrowserAppPluginPolicy> LoadPolicyAsync(Guid appId, CancellationToken cancellationToken)
    {
        string? raw = await bridge.KvGetAsync(PolicyKey(appId), cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new BrowserAppPluginPolicy();
        }

        try
        {
            return JsonSerializer.Deserialize<BrowserAppPluginPolicy>(raw, JsonOptions) ?? new BrowserAppPluginPolicy();
        }
        catch
        {
            return new BrowserAppPluginPolicy();
        }
    }

    private async Task<PluginSettings> LoadSettingsAsync(Guid appId, CancellationToken cancellationToken)
    {
        string? raw = await bridge.KvGetAsync(SettingsKey(appId), cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PluginSettings.Empty;
        }

        return PluginSettings.TryParse(Encoding.UTF8.GetBytes(raw), "plugins.json", out PluginSettings parsed, out _)
            ? parsed
            : PluginSettings.Empty;
    }

    private async Task<List<BrowserInstalledPluginRecord>> LoadInstalledRecordsAsync(Guid appId, CancellationToken cancellationToken)
    {
        string? raw = await bridge.KvGetAsync(InstalledIndexKey(appId), cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<BrowserInstalledPluginRecord>>(raw, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task SavePluginConfigAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        string pluginId,
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyDictionary<string, string?> secrets,
        bool? allowNetwork,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        BrowserLocalRuntimeSessionManager? sessionMgr =
            services.GetService(typeof(IRuntimeSessionManager)) as BrowserLocalRuntimeSessionManager;
        WasmRuntimeSession? active = sessionId != Guid.Empty && sessionMgr is not null
            ? sessionMgr.TryGetRuntimeSession(sessionId)
            : null;

        PluginManifest? manifest = active?.PluginCatalog.Plugins
            .FirstOrDefault(c => string.Equals(c.Package.Id, pluginId, StringComparison.Ordinal))?.Package.Manifest;
        if (manifest is null)
        {
            BrowserAppPluginLaunchData launch = await LoadLaunchDataAsync(appId, cancellationToken);
            foreach ((string loc, byte[] bytes) in launch.ExternalArchives)
            {
                using var ms = new MemoryStream(bytes, writable: false);
                PluginLoadResult res = PluginPackage.Open(ms, loc);
                if (res.Package is { } p && string.Equals(p.Id, pluginId, StringComparison.Ordinal))
                {
                    manifest = p.Manifest;
                    break;
                }
            }
        }

        PluginConfigValues updatedCfg = await LoadConfigValuesAsync(appId, cancellationToken);
        if (manifest is not null && values.Count > 0)
        {
            foreach ((string key, string? val) in values)
            {
                if (manifest.Config.Any(f => f.Key == key && f.Kind != PluginConfigKind.Secret))
                {
                    updatedCfg = updatedCfg.With(manifest, key, val);
                }
            }

            await bridge.KvSetAsync(ConfigKey(appId), Encoding.UTF8.GetString(updatedCfg.ToUtf8Json()), cancellationToken);
        }

        if (secrets.Count > 0)
        {
            Dictionary<string, Dictionary<string, string>> allSecrets = await LoadSecretsAsync(appId, cancellationToken);
            if (!allSecrets.TryGetValue(pluginId, out Dictionary<string, string>? own))
            {
                own = new Dictionary<string, string>(StringComparer.Ordinal);
                allSecrets[pluginId] = own;
            }

            foreach ((string k, string? v) in secrets)
            {
                if (string.IsNullOrEmpty(v))
                {
                    own.Remove(k);
                }
                else
                {
                    own[k] = v;
                }
            }

            await bridge.KvSetAsync(SecretsKey(appId), JsonSerializer.Serialize(allSecrets, JsonOptions), cancellationToken);
            sessionMgr?.UpdateSessionSecrets(sessionId, allSecrets);
        }

        if (allowNetwork.HasValue)
        {
            Dictionary<string, bool> allConsent = await LoadConsentAsync(appId, cancellationToken);
            allConsent[pluginId] = allowNetwork.Value;
            await bridge.KvSetAsync(ConsentKey(appId), JsonSerializer.Serialize(allConsent, JsonOptions), cancellationToken);
            sessionMgr?.UpdateSessionConsent(sessionId, allConsent);
        }

        active?.UpdatePluginConfig(updatedCfg);
    }

    private async Task<PluginConfigValues> LoadConfigValuesAsync(Guid appId, CancellationToken cancellationToken)
    {
        string? raw = await bridge.KvGetAsync(ConfigKey(appId), cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PluginConfigValues.Empty;
        }

        return PluginConfigValues.TryParse(Encoding.UTF8.GetBytes(raw), "plugin-settings.json", out PluginConfigValues parsed, out _)
            ? parsed
            : PluginConfigValues.Empty;
    }

    private async Task<Dictionary<string, Dictionary<string, string>>> LoadSecretsAsync(Guid appId, CancellationToken cancellationToken)
    {
        string? raw = await bridge.KvGetAsync(SecretsKey(appId), cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        }

        try
        {
            Dictionary<string, Dictionary<string, string>>? parsed =
                JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(raw, JsonOptions);
            return parsed is null
                ? new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
                : new Dictionary<string, Dictionary<string, string>>(parsed, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        }
    }

    private async Task<Dictionary<string, bool>> LoadConsentAsync(Guid appId, CancellationToken cancellationToken)
    {
        string? raw = await bridge.KvGetAsync(ConsentKey(appId), cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        try
        {
            Dictionary<string, bool>? parsed = JsonSerializer.Deserialize<Dictionary<string, bool>>(raw, JsonOptions);
            return parsed is null
                ? new Dictionary<string, bool>(StringComparer.Ordinal)
                : new Dictionary<string, bool>(parsed, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal);
        }
    }

    private static string PolicyKey(Guid appId) => $"plugins.policy.{appId:N}";
    private static string SettingsKey(Guid appId) => $"plugins.settings.{appId:N}";
    private static string ConfigKey(Guid appId) => $"plugins.config.{appId:N}";
    private static string SecretsKey(Guid appId) => $"plugins.secrets.{appId:N}";
    private static string ConsentKey(Guid appId) => $"plugins.consent.{appId:N}";
    private static string InstalledIndexKey(Guid appId) => $"plugins.installed.{appId:N}";
}
