namespace Hypera.Platform.Services;

public sealed record PluginTrustSummaryDto(
    string State,
    string? AuthorId,
    string? AuthorName,
    IReadOnlyList<string> ForeignIds,
    string? Reason,
    bool MustNotRun);

public sealed record PluginEnumChoiceDto(string Value, string Label);

public sealed record PluginConfigFieldDto(
    string Key,
    string Kind,
    string Label,
    string? Description,
    string Value,
    string DefaultValue,
    bool IsSecretSet,
    long? Min,
    long? Max,
    long? Step,
    int? MaxLength,
    IReadOnlyList<PluginEnumChoiceDto> EnumValues,
    IReadOnlyList<string> SecretHosts);

public sealed record PluginNeedsDto(
    IReadOnlyList<string> NetworkHosts,
    bool Storage);

public sealed record PluginEntryDto(
    string Id,
    string Name,
    string Version,
    string? Author,
    bool Enabled,
    bool IsShipped,
    string BindingState,
    PluginTrustSummaryDto Trust,
    string? LeftOutReason,
    string Location,
    int InstructionCount,
    int WrapCount,
    bool CanRemove,
    PluginNeedsDto? Needs = null,
    IReadOnlyList<PluginConfigFieldDto>? ConfigFields = null,
    bool NetworkAllowed = false);

public sealed record PluginBrokenEntryDto(
    string Location,
    string? Id,
    IReadOnlyList<string> Problems);

public sealed record PluginPolicyDto(
    bool AllowPlugins,
    bool AllowShipped,
    bool AutoEnableNewPlugins,
    bool StrictConflicts,
    bool RequireVerified,
    bool CanEditPolicy,
    bool CanInstallPackages,
    bool IsMultiUserServer);

public sealed record PluginOverviewDto(
    bool IsSupported,
    PluginPolicyDto Policy,
    IReadOnlyList<PluginEntryDto> Plugins,
    IReadOnlyList<PluginBrokenEntryDto> Broken,
    IReadOnlyList<string> Notes,
    string BindingReportText,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> CrossStateAccesses,
    string? Warning = null);

public sealed record PluginOrderItemUpdate(string Id, bool Enabled);

public sealed record PluginPolicyUpdateDto(
    bool AllowPlugins,
    bool AllowShipped,
    bool AutoEnableNewPlugins,
    bool StrictConflicts,
    bool RequireVerified);

public sealed record PluginInstallResultDto(
    bool Succeeded,
    string? PluginId = null,
    string? Version = null,
    string? ErrorMessage = null);

/// <summary>
/// Neutral cross-host contract for inspecting, ordering, installing, and configuring native <c>.hpx</c> plugins
/// across <c>Hypera.Server</c>, <c>Hypera.Maui</c>, and <c>Hypera.Web.Wasm</c>.
/// </summary>
public interface IPluginManagementService
{
    bool IsSupported { get; }

    Task<PluginOverviewDto> GetOverviewAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        string? languageCode = null,
        CancellationToken cancellationToken = default);

    Task SaveOrderAsync(
        Guid userId,
        Guid appId,
        IReadOnlyList<PluginOrderItemUpdate> entries,
        CancellationToken cancellationToken = default);

    Task SavePolicyAsync(
        Guid userId,
        Guid appId,
        PluginPolicyUpdateDto policy,
        CancellationToken cancellationToken = default);

    Task<PluginInstallResultDto> InstallPluginArchiveAsync(
        Guid userId,
        Guid appId,
        string fileName,
        byte[] hpxBytes,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveInstalledPluginAsync(
        Guid userId,
        Guid appId,
        string pluginId,
        CancellationToken cancellationToken = default);

    Task SavePluginConfigAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        string pluginId,
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyDictionary<string, string?> secrets,
        bool? allowNetwork,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

public sealed class NoOpPluginManagementService : IPluginManagementService
{
    public bool IsSupported => false;

    public Task<PluginOverviewDto> GetOverviewAsync(
        Guid sessionId,
        Guid userId,
        Guid appId,
        string? languageCode = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PluginOverviewDto(
            IsSupported: false,
            Policy: new PluginPolicyDto(
                AllowPlugins: false,
                AllowShipped: false,
                AutoEnableNewPlugins: false,
                StrictConflicts: false,
                RequireVerified: false,
                CanEditPolicy: false,
                CanInstallPackages: false,
                IsMultiUserServer: false),
            Plugins: [],
            Broken: [],
            Notes: [],
            BindingReportText: string.Empty,
            Conflicts: [],
            CrossStateAccesses: []));

    public Task SaveOrderAsync(
        Guid userId,
        Guid appId,
        IReadOnlyList<PluginOrderItemUpdate> entries,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SavePolicyAsync(
        Guid userId,
        Guid appId,
        PluginPolicyUpdateDto policy,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<PluginInstallResultDto> InstallPluginArchiveAsync(
        Guid userId,
        Guid appId,
        string fileName,
        byte[] hpxBytes,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PluginInstallResultDto(false, ErrorMessage: "Native plugin installation is not supported on this host."));

    public Task<bool> RemoveInstalledPluginAsync(
        Guid userId,
        Guid appId,
        string pluginId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
