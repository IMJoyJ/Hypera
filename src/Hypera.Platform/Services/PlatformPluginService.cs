using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Platform.Domain;
using Hypera.Platform.Plugins;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Microsoft.Extensions.DependencyInjection;

namespace Hypera.Platform.Services;

internal sealed record PlatformPluginResolutionSnapshot(
    PluginPolicy Policy,
    PluginCatalog Catalog,
    PluginResolution Resolution,
    string? Warning,
    string UserAppPluginsDirectory);

/// <summary>
/// Manages native <c>.hpx</c> plugin discovery, tenant-safe server policies, trust bundle verification,
/// and per-app <c>plugins.json</c> persistence for <c>Hypera.Platform</c> (<c>Hypera.Server</c> and <c>Hypera.Maui</c>).
/// </summary>
public sealed class PlatformPluginService : IPluginManagementService
{
    private const int MaxUploadedHpxBytes = 16 * 1024 * 1024;

    private sealed record StoredLocalPolicy(
        bool AllowPlugins = true,
        bool AllowShipped = true,
        bool AutoEnableNewPlugins = true,
        bool StrictConflicts = false,
        bool RequireVerified = false);

    private static readonly JsonSerializerOptions PolicyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly PlatformHostOptions _hostOptions;
    private readonly IServiceProvider? _services;

    public PlatformPluginService(PlatformHostOptions hostOptions, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(hostOptions);
        _hostOptions = hostOptions;
        _services = services;
    }

    public bool IsSupported => true;

    private bool IsMultiUserServer => _hostOptions.HostMode == PlatformHostMode.MultiUserServer;

    internal PlatformPluginResolutionSnapshot ResolveForSession(
        Guid userId,
        Guid appId,
        IVirtualFileSystem gameVfs)
    {
        ArgumentNullException.ThrowIfNull(gameVfs);

        string userAppPluginsDir = _hostOptions.GetUserAppPluginsDirectory(userId, appId);
        string settingsPath = _hostOptions.GetUserAppPluginSettingsPath(userId, appId);
        PluginPolicy policy = BuildEffectivePolicy(userId, appId, out string? policyWarning);
        PluginSettings settings = LoadSettings(settingsPath, out string? settingsWarning, out bool loadedExisting);

        string? combinedWarning = CombineWarnings(policyWarning, settingsWarning);

        if (!policy.AllowPlugins)
        {
            return new PlatformPluginResolutionSnapshot(
                policy,
                new PluginCatalog([], []),
                new PluginResolution([], [], settings),
                combinedWarning,
                userAppPluginsDir);
        }

        var sources = new List<PluginSource>();
        if (!IsMultiUserServer)
        {
            sources.Add(PluginSource.FromDirectory(userAppPluginsDir));
        }

        sources.Add(PluginSource.FromDirectory(_hostOptions.GetPluginsDirectory()));

        if (policy.AllowShipped)
        {
            sources.Add(PluginSource.FromPackage(gameVfs, "plugins"));
        }

        PluginCatalog catalog = PluginCatalog.Scan(sources);
        PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, settings, policy);

        if (settingsWarning is null &&
            !resolution.Settings.Equals(settings) &&
            (loadedExisting || !catalog.Plugins.IsEmpty))
        {
            TryWriteAtomic(settingsPath, resolution.Settings.ToUtf8Json());
        }

        return new PlatformPluginResolutionSnapshot(
            policy,
            catalog,
            resolution,
            combinedWarning,
            userAppPluginsDir);
    }

    public Task<PluginOverviewDto> GetOverviewAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        string? languageCode = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        HyperaLocalizer localizer = _services?.GetService<HyperaLocalizer>() ?? HyperaLocalizer.Default;
        RuntimeSessionManager? sessionManager = _services?.GetService<RuntimeSessionManager>();

        HyperaGameHost? activeHost = null;
        PlatformPluginResolutionSnapshot? snapshot = null;
        if (sessionId != Guid.Empty && sessionManager is not null)
        {
            sessionManager.TryGetSessionPluginState(sessionId, userId, out activeHost, out snapshot);
        }

        PluginPolicy effectivePolicy;
        PluginCatalog catalog;
        PluginResolution resolution;
        string? warning;
        string userAppPluginsDir = _hostOptions.GetUserAppPluginsDirectory(userId, appId);

        if (snapshot is not null)
        {
            effectivePolicy = snapshot.Policy;
            catalog = snapshot.Catalog;
            resolution = snapshot.Resolution;
            warning = snapshot.Warning;
        }
        else
        {
            effectivePolicy = BuildEffectivePolicy(userId, appId, out string? policyWarning);
            PluginSettings settings = LoadSettings(
                _hostOptions.GetUserAppPluginSettingsPath(userId, appId),
                out string? settingsWarning,
                out _);
            warning = CombineWarnings(policyWarning, settingsWarning);

            var sources = new List<PluginSource>();
            if (!IsMultiUserServer)
            {
                sources.Add(PluginSource.FromDirectory(userAppPluginsDir));
            }

            sources.Add(PluginSource.FromDirectory(_hostOptions.GetPluginsDirectory()));
            catalog = effectivePolicy.AllowPlugins ? PluginCatalog.Scan(sources) : new PluginCatalog([], []);
            resolution = PluginSelection.Resolve(catalog.Plugins, settings, effectivePolicy);
        }

        BindingReport binding = activeHost?.Binding ?? BindingReport.Empty;
        Dictionary<string, PluginCandidate> byId = catalog.Plugins.ToDictionary(static c => c.Package.Id, StringComparer.Ordinal);
        Dictionary<string, PluginBindingState> bindingById = binding.Plugins.ToDictionary(static b => b.Id, static b => b.State, StringComparer.Ordinal);
        Dictionary<string, LeftOutPlugin> leftOutById = resolution.LeftOut.ToDictionary(static l => l.Candidate.Package.Id, StringComparer.Ordinal);

        string normalizedUserAppPluginsDir = Path.GetFullPath(userAppPluginsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var entries = new List<PluginEntryDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        PluginConfigValues configValues = LoadPluginConfigValues(userId, appId);
        PluginSecretStore secretStore = GetSecretStore(userId, appId);

        void AppendEntry(PluginCandidate candidate, bool enabled)
        {
            PluginPackage pkg = candidate.Package;
            string id = pkg.Id;
            PluginTrust trust = resolution.Trust.TryGetValue(id, out PluginTrust? t)
                ? t
                : PluginTrust.WithoutTrustData(pkg);
            string? leftOutReason = leftOutById.TryGetValue(id, out LeftOutPlugin? lo)
                ? $"{lo.Reason.Code}: {lo.Reason.FormatMessage(localizer, languageCode)}"
                : null;

            string bindingState;
            if (!enabled)
            {
                bindingState = "Disabled";
            }
            else if (leftOutReason is not null)
            {
                bindingState = "LeftOut";
            }
            else if (bindingById.TryGetValue(id, out PluginBindingState bs))
            {
                bindingState = bs.ToString();
            }
            else
            {
                bindingState = activeHost is not null ? "NotNeeded" : "Enabled";
            }

            bool canRemove = !IsMultiUserServer &&
                !candidate.IsShipped &&
                Path.IsPathRooted(pkg.Location) &&
                Path.GetFullPath(pkg.Location).StartsWith(normalizedUserAppPluginsDir, StringComparison.OrdinalIgnoreCase);

            entries.Add(new PluginEntryDto(
                Id: id,
                Name: pkg.Manifest.Name,
                Version: pkg.Version.ToString(),
                Author: pkg.Manifest.Author,
                Enabled: enabled,
                IsShipped: candidate.IsShipped,
                BindingState: bindingState,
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
                CanRemove: canRemove,
                Needs: PluginSecretStore.DescribeNeeds(pkg.Manifest),
                ConfigFields: PluginSecretStore.DescribeConfigFields(pkg.Manifest, configValues, secretStore.HasSecret, languageCode),
                NetworkAllowed: secretStore.IsNetworkAllowed(id)));
        }

        foreach (PluginSettingsEntry setting in resolution.Settings.Entries)
        {
            if (seen.Add(setting.Id) && byId.TryGetValue(setting.Id, out PluginCandidate? candidate))
            {
                AppendEntry(candidate, setting.Enabled);
            }
        }

        foreach (PluginCandidate candidate in catalog.Plugins)
        {
            if (seen.Add(candidate.Package.Id))
            {
                AppendEntry(candidate, enabled: false);
            }
        }

        List<PluginBrokenEntryDto> broken =
        [
            .. catalog.Broken.Select(b => new PluginBrokenEntryDto(
                b.Location,
                b.Id,
                [.. b.Problems.Select(p => $"{b.PlaceOf(p)}: {p.Code}: {p.FormatMessage(localizer, languageCode)}")])),
        ];

        List<string> notes = [.. resolution.Notes.Select(n => $"{n.Code}: {n.FormatMessage(localizer, languageCode)}")];
        List<string> conflicts = [.. binding.Conflicts.Select(static c => $"{c.Target}: {c.Winner} > {c.Loser} (declared={c.IsDeclared})")];
        List<string> crossStates = [.. binding.CrossStateAccess.Select(static a => $"{a.PluginId} -> {a.State}: {string.Join(", ", a.Variables)}")];
        string reportText = activeHost is not null ? binding.ToText(localizer, languageCode) : string.Empty;

        var policyDto = new PluginPolicyDto(
            AllowPlugins: effectivePolicy.AllowPlugins,
            AllowShipped: effectivePolicy.AllowShipped,
            AutoEnableNewPlugins: effectivePolicy.AutoEnableNewPlugins,
            StrictConflicts: effectivePolicy.Conflicts == PluginConflictPolicy.Refuse,
            RequireVerified: effectivePolicy.RequireVerified,
            CanEditPolicy: !IsMultiUserServer,
            CanInstallPackages: !IsMultiUserServer,
            IsMultiUserServer: IsMultiUserServer);

        return Task.FromResult(new PluginOverviewDto(
            IsSupported: true,
            Policy: policyDto,
            Plugins: entries,
            Broken: broken,
            Notes: notes,
            BindingReportText: reportText,
            Conflicts: conflicts,
            CrossStateAccesses: crossStates,
            Warning: warning));
    }

    public Task SaveOrderAsync(
        Guid userId,
        Guid appId,
        IReadOnlyList<PluginOrderItemUpdate> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        cancellationToken.ThrowIfCancellationRequested();

        string settingsPath = _hostOptions.GetUserAppPluginSettingsPath(userId, appId);
        PluginSettings existing = LoadSettings(settingsPath, out _, out _);
        Dictionary<string, PluginSettingsEntry> existingById = existing.Entries
            .ToDictionary(static e => e.Id, StringComparer.Ordinal);

        var updated = ImmutableArray.CreateBuilder<PluginSettingsEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (PluginOrderItemUpdate item in entries)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !seen.Add(item.Id))
            {
                continue;
            }

            string? unknown = existingById.TryGetValue(item.Id, out PluginSettingsEntry? prev)
                ? prev.UnknownFields
                : null;
            updated.Add(new PluginSettingsEntry(item.Id, item.Enabled) { UnknownFields = unknown });
        }

        // Preserve entries for plugins currently not installed so they return to their place.
        foreach (PluginSettingsEntry prev in existing.Entries)
        {
            if (seen.Add(prev.Id))
            {
                updated.Add(prev);
            }
        }

        PluginSettings nextSettings = existing with { Entries = updated.ToImmutable() };
        TryWriteAtomic(settingsPath, nextSettings.ToUtf8Json());
        return Task.CompletedTask;
    }

    public Task SavePolicyAsync(
        Guid userId,
        Guid appId,
        PluginPolicyUpdateDto policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();

        if (IsMultiUserServer)
        {
            throw new UnauthorizedAccessException("Native plugin host policy is controlled by the server operator.");
        }

        string policyPath = _hostOptions.GetUserAppPluginPolicyPath(userId, appId);
        var stored = new StoredLocalPolicy(
            AllowPlugins: policy.AllowPlugins,
            AllowShipped: policy.AllowShipped,
            AutoEnableNewPlugins: policy.AutoEnableNewPlugins,
            StrictConflicts: policy.StrictConflicts,
            RequireVerified: policy.RequireVerified);
        string json = JsonSerializer.Serialize(stored, PolicyJsonOptions);
        TryWriteAtomic(policyPath, Encoding.UTF8.GetBytes(json));
        return Task.CompletedTask;
    }

    public Task<PluginInstallResultDto> InstallPluginArchiveAsync(
        Guid userId,
        Guid appId,
        string fileName,
        byte[] hpxBytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (IsMultiUserServer)
        {
            return Task.FromResult(new PluginInstallResultDto(
                false,
                ErrorMessage: "Installing custom .hpx plugin archives is disabled in multi-user server mode."));
        }

        if (hpxBytes is null || hpxBytes.Length == 0)
        {
            return Task.FromResult(new PluginInstallResultDto(false, ErrorMessage: "Plugin file is empty."));
        }

        if (hpxBytes.Length > MaxUploadedHpxBytes)
        {
            return Task.FromResult(new PluginInstallResultDto(false, ErrorMessage: "Plugin file exceeds maximum allowed size (16 MiB)."));
        }

        string displayName = string.IsNullOrWhiteSpace(fileName) ? "upload.hpx" : Path.GetFileName(fileName);
        using var ms = new MemoryStream(hpxBytes, writable: false);
        PluginLoadResult opened = PluginPackage.Open(ms, displayName);
        if (opened.Package is not { } pkg)
        {
            HyperaLocalizer localizer = _services?.GetService<HyperaLocalizer>() ?? HyperaLocalizer.Default;
            string reason = string.Join("; ", opened.Problems.Select(p => $"{p.Code}: {p.FormatMessage(localizer)}"));
            return Task.FromResult(new PluginInstallResultDto(false, ErrorMessage: reason));
        }

        string destDir = _hostOptions.GetUserAppPluginsDirectory(userId, appId);
        Directory.CreateDirectory(destDir);
        string destPath = Path.Combine(destDir, $"{pkg.Id}{PluginPackage.Extension}");
        TryWriteAtomic(destPath, hpxBytes);

        return Task.FromResult(new PluginInstallResultDto(true, pkg.Id, pkg.Version.ToString()));
    }

    public Task<bool> RemoveInstalledPluginAsync(
        Guid userId,
        Guid appId,
        string pluginId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (IsMultiUserServer || string.IsNullOrWhiteSpace(pluginId))
        {
            return Task.FromResult(false);
        }

        string destDir = _hostOptions.GetUserAppPluginsDirectory(userId, appId);
        if (!Directory.Exists(destDir))
        {
            return Task.FromResult(false);
        }

        bool removed = false;
        string directFile = Path.Combine(destDir, $"{pluginId}{PluginPackage.Extension}");
        if (File.Exists(directFile))
        {
            File.Delete(directFile);
            removed = true;
        }

        string directFolder = Path.Combine(destDir, pluginId);
        if (Directory.Exists(directFolder) && File.Exists(Path.Combine(directFolder, PluginManifest.FileName)))
        {
            Directory.Delete(directFolder, recursive: true);
            removed = true;
        }

        if (!removed)
        {
            // Fallback scan for files whose filename differs from manifest id.
            PluginCatalog local = PluginCatalog.Scan([PluginSource.FromDirectory(destDir)]);
            foreach (PluginCandidate c in local.Plugins)
            {
                if (!string.Equals(c.Package.Id, pluginId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (File.Exists(c.Package.Location))
                {
                    File.Delete(c.Package.Location);
                    removed = true;
                }
                else if (Directory.Exists(c.Package.Location))
                {
                    Directory.Delete(c.Package.Location, recursive: true);
                    removed = true;
                }
            }
        }

        return Task.FromResult(removed);
    }

    internal PluginConfigValues LoadPluginConfigValues(Guid userId, Guid appId)
    {
        string path = _hostOptions.GetUserAppPluginConfigPath(userId, appId);
        if (!File.Exists(path))
        {
            return PluginConfigValues.Empty;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(path);
            return PluginConfigValues.TryParse(raw, path, out PluginConfigValues parsed, out _)
                ? parsed
                : PluginConfigValues.Empty;
        }
        catch
        {
            return PluginConfigValues.Empty;
        }
    }

    internal PluginSecretStore GetSecretStore(Guid userId, Guid appId) =>
        new(_hostOptions.GetUserAppPluginSecretsPath(userId, appId), _hostOptions.GetUserAppPluginConsentPath(userId, appId));

    public Task SavePluginConfigAsync(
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
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(secrets);
        cancellationToken.ThrowIfCancellationRequested();

        RuntimeSessionManager? sessionManager = _services?.GetService<RuntimeSessionManager>();
        HyperaGameHost? activeHost = null;
        PlatformPluginResolutionSnapshot? snapshot = null;
        if (sessionId != Guid.Empty && sessionManager is not null)
        {
            sessionManager.TryGetSessionPluginState(sessionId, userId, out activeHost, out snapshot);
        }

        PluginManifest? manifest = snapshot?.Catalog.Plugins
            .FirstOrDefault(c => string.Equals(c.Package.Id, pluginId, StringComparison.Ordinal))?.Package.Manifest;
        if (manifest is null)
        {
            var sources = new List<PluginSource>();
            if (!IsMultiUserServer)
            {
                sources.Add(PluginSource.FromDirectory(_hostOptions.GetUserAppPluginsDirectory(userId, appId)));
            }

            sources.Add(PluginSource.FromDirectory(_hostOptions.GetPluginsDirectory()));
            PluginCatalog scan = PluginCatalog.Scan(sources);
            manifest = scan.Plugins.FirstOrDefault(c => string.Equals(c.Package.Id, pluginId, StringComparison.Ordinal))?.Package.Manifest;
        }

        PluginConfigValues updatedConfig = LoadPluginConfigValues(userId, appId);
        if (manifest is not null && values.Count > 0)
        {
            foreach ((string key, string? val) in values)
            {
                if (manifest.Config.Any(f => f.Key == key && f.Kind != PluginConfigKind.Secret))
                {
                    updatedConfig = updatedConfig.With(manifest, key, val);
                }
            }

            TryWriteAtomic(_hostOptions.GetUserAppPluginConfigPath(userId, appId), updatedConfig.ToUtf8Json());
        }

        PluginSecretStore secretStore = GetSecretStore(userId, appId);
        if (secrets.Count > 0)
        {
            secretStore.SetSecrets(pluginId, secrets);
        }

        if (allowNetwork.HasValue && (!IsMultiUserServer || _hostOptions.AllowPluginNetworkOnServer))
        {
            secretStore.SetNetworkAllowed(pluginId, allowNetwork.Value);
        }

        if (activeHost is not null)
        {
            activeHost.Engine.PluginConfig = updatedConfig;
        }

        return Task.CompletedTask;
    }

    private PluginPolicy BuildEffectivePolicy(Guid userId, Guid appId, out string? warning)
    {
        IPluginTrustProvider? trustProvider = TryLoadHostTrustProvider(out warning);

        if (IsMultiUserServer)
        {
            return new PluginPolicy
            {
                AllowPlugins = _hostOptions.AllowNativePlugins,
                AllowShipped = _hostOptions.AllowShippedPluginsOnServer,
                AutoEnableNewPlugins = _hostOptions.AutoEnableNewPlugins,
                Conflicts = _hostOptions.StrictPluginConflicts ? PluginConflictPolicy.Refuse : PluginConflictPolicy.Override,
                Trust = trustProvider,
                RequireVerified = _hostOptions.RequireVerifiedPlugins,
            };
        }

        StoredLocalPolicy local = LoadLocalPolicy(_hostOptions.GetUserAppPluginPolicyPath(userId, appId));
        return new PluginPolicy
        {
            AllowPlugins = _hostOptions.AllowNativePlugins && local.AllowPlugins,
            AllowShipped = local.AllowShipped,
            AutoEnableNewPlugins = local.AutoEnableNewPlugins,
            Conflicts = (local.StrictConflicts || _hostOptions.StrictPluginConflicts)
                ? PluginConflictPolicy.Refuse
                : PluginConflictPolicy.Override,
            Trust = trustProvider,
            RequireVerified = local.RequireVerified || _hostOptions.RequireVerifiedPlugins,
        };
    }

    private StoredLocalPolicy LoadLocalPolicy(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new StoredLocalPolicy(
                AllowPlugins: _hostOptions.AllowNativePlugins,
                AllowShipped: true,
                AutoEnableNewPlugins: _hostOptions.AutoEnableNewPlugins,
                StrictConflicts: _hostOptions.StrictPluginConflicts,
                RequireVerified: _hostOptions.RequireVerifiedPlugins);
        }

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<StoredLocalPolicy>(json, PolicyJsonOptions) ?? new StoredLocalPolicy();
        }
        catch
        {
            return new StoredLocalPolicy();
        }
    }

    private IPluginTrustProvider? TryLoadHostTrustProvider(out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(_hostOptions.PluginTrustBundlePath))
        {
            if (!_hostOptions.UseOfficialTrustDefaults)
            {
                return null;
            }

            PluginTrustClient? trustClient = _services?.GetService<PluginTrustClient>();
            if (trustClient is not null)
            {
                PluginTrustLocalSnapshot snapshot = trustClient.LoadLocal();
                warning = snapshot.Warning;
                return snapshot.Bundle;
            }

            PluginTrustLoadResult floor = OfficialPluginTrustDefaults.OpenBundledFloorBundle();
            if (floor.Bundle is null)
            {
                warning = floor.Problem is { } fp
                    ? $"{fp.Code}: {fp.FormatMessage(HyperaLocalizer.Default)}"
                    : "Failed to open bundled floor trust document.";
                return null;
            }

            PluginTrustBundle floorBundle = floor.Bundle;
            foreach (string authorPath in _hostOptions.PluginAuthorKeyPaths)
            {
                if (!string.IsNullOrWhiteSpace(authorPath) && File.Exists(authorPath))
                {
                    try
                    {
                        floorBundle = floorBundle.WithPublicKey(File.ReadAllBytes(authorPath));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            return floorBundle;
        }

        if (!File.Exists(_hostOptions.PluginTrustBundlePath))
        {
            warning = $"Configured plugin trust bundle not found: '{_hostOptions.PluginTrustBundlePath}'.";
            return null;
        }

        if (_hostOptions.PluginTrustRootKeyPaths is not { Count: > 0 })
        {
            warning = "PluginTrustBundlePath is set without any PluginTrustRootKeyPaths.";
            return null;
        }

        try
        {
            byte[] bundleBytes = File.ReadAllBytes(_hostOptions.PluginTrustBundlePath);
            var roots = new List<ReadOnlyMemory<byte>>(_hostOptions.PluginTrustRootKeyPaths.Count);
            foreach (string rootPath in _hostOptions.PluginTrustRootKeyPaths)
            {
                if (!File.Exists(rootPath))
                {
                    warning = $"Plugin trust root key not found: '{rootPath}'.";
                    return null;
                }

                roots.Add(File.ReadAllBytes(rootPath));
            }

            PluginTrustLoadResult loaded = PluginTrustBundle.Open(bundleBytes, roots);
            if (loaded.Bundle is null)
            {
                warning = loaded.Problem is { } diag
                    ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                    : "Failed to verify plugin trust bundle.";
                return null;
            }

            PluginTrustBundle bundle = loaded.Bundle;
            if (_hostOptions.PluginAuthorKeyPaths is { Count: > 0 })
            {
                foreach (string authorPath in _hostOptions.PluginAuthorKeyPaths)
                {
                    if (File.Exists(authorPath))
                    {
                        bundle = bundle.WithPublicKey(File.ReadAllBytes(authorPath));
                    }
                }
            }

            return bundle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException or ArgumentException or InvalidDataException)
        {
            warning = $"Failed to load plugin trust bundle: {ex.Message}";
            return null;
        }
    }

    private static PluginSettings LoadSettings(string path, out string? warning, out bool loadedExisting)
    {
        warning = null;
        loadedExisting = false;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return PluginSettings.Empty;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(path);
            if (PluginSettings.TryParse(raw, path, out PluginSettings parsed, out Diagnostic? problem))
            {
                loadedExisting = true;
                return parsed;
            }

            warning = problem is { } diag
                ? $"{diag.Code}: {diag.FormatMessage(HyperaLocalizer.Default)}"
                : "Failed to parse plugins.json.";
            return PluginSettings.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warning = ex.Message;
            return PluginSettings.Empty;
        }
    }

    private static string? CombineWarnings(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first)
            ? second
            : string.IsNullOrWhiteSpace(second)
                ? first
                : $"{first} | {second}";

    private static void TryWriteAtomic(string path, byte[] bytes)
    {
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }
        }
    }
}
