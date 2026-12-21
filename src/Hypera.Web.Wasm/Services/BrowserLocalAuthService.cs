using Hypera.Input.Models;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

public sealed class BrowserLocalAuthService(BrowserLocalStateStore stateStore) : IAuthService
{
    public Task<bool> HasAnyUsersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public async Task<AuthResult> RegisterAsync(
        string username,
        string password,
        string? uiLanguage = null,
        CancellationToken cancellationToken = default)
    {
        AppUser admin = await GetOrEnsureLocalAdminAsync(cancellationToken);
        return new AuthResult(true, admin);
    }

    public async Task<AuthResult> AuthenticateAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        AppUser admin = await GetOrEnsureLocalAdminAsync(cancellationToken);
        return new AuthResult(true, admin);
    }

    public Task<AppUser> GetOrEnsureLocalAdminAsync(CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync(static doc => BrowserLocalStateStore.CloneUser(doc.LocalAdmin), cancellationToken);

    public Task<AppUser?> GetUserByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<AppUser?>(doc =>
            doc.LocalAdmin.Id == userId ? BrowserLocalStateStore.CloneUser(doc.LocalAdmin) : null,
            cancellationToken);

    public Task<IReadOnlyList<AppUser>> ListUsersAsync(CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync<IReadOnlyList<AppUser>>(
            static doc => [BrowserLocalStateStore.CloneUser(doc.LocalAdmin)],
            cancellationToken);

    public Task<AppUser> UpdateUserPreferencesAsync(
        Guid userId,
        UserPreferencesUpdate preferences,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return stateStore.MutateAsync(doc =>
        {
            AppUser temp = BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
            temp.UiLanguage = string.IsNullOrWhiteSpace(preferences.UiLanguage)
                ? AppUser.DefaultLanguageCode
                : preferences.UiLanguage.Trim();
            temp.VersionStrategy = preferences.VersionStrategy;
            temp.SetKnownLanguages(preferences.KnownLanguages);

            doc.LocalAdmin.UiLanguage = temp.UiLanguage;
            doc.LocalAdmin.VersionStrategy = temp.VersionStrategy;
            doc.LocalAdmin.KnownLanguagesJson = temp.KnownLanguagesJson;
            return BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
        }, cancellationToken);
    }

    public Task<InputPreferences> GetInputPreferencesAsync(Guid userId, CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync(
            static doc => InputPreferencesSerializer.DeserializeOrDefault(doc.LocalAdmin.InputPreferencesJson),
            cancellationToken);

    public Task<InputPreferences> UpdateInputPreferencesAsync(
        Guid userId,
        InputPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return stateStore.MutateAsync(doc =>
        {
            AppUser temp = BrowserLocalStateStore.CloneUser(doc.LocalAdmin);
            temp.SetInputPreferences(preferences);
            doc.LocalAdmin.InputPreferencesJson = temp.InputPreferencesJson;
            return temp.GetInputPreferences();
        }, cancellationToken);
    }

    public Task SetUserRoleAsync(Guid adminUserId, Guid targetUserId, UserRole role, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SetUserDisabledAsync(Guid adminUserId, Guid targetUserId, bool isDisabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<PlatformSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        stateStore.ReadAsync(static doc => BrowserLocalStateStore.CloneSettings(doc.Settings), cancellationToken);

    public Task<PlatformSettings> UpdateSettingsAsync(
        Guid adminUserId,
        PlatformSettings updatedSettings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatedSettings);
        return stateStore.MutateAsync(doc =>
        {
            doc.Settings.AllowOpenRegistration = updatedSettings.AllowOpenRegistration;
            doc.Settings.MaxUploadBytes = Math.Max(1024 * 1024, updatedSettings.MaxUploadBytes);
            doc.Settings.MaxStepInstructionsPerTurn = Math.Clamp(updatedSettings.MaxStepInstructionsPerTurn, 10_000, 10_000_000);
            doc.Settings.SessionIdleTimeoutMinutes = Math.Clamp(updatedSettings.SessionIdleTimeoutMinutes, 1, 1440);
            doc.Settings.MaxSaveQuotaBytesPerApp = Math.Max(1024 * 1024, updatedSettings.MaxSaveQuotaBytesPerApp);
            doc.Settings.DefaultCompilerOptionsJson = updatedSettings.DefaultCompilerOptionsJson;
            doc.Settings.MaxUndoSteps = updatedSettings.MaxUndoSteps;
            doc.Settings.AutoRollbackOnError = updatedSettings.AutoRollbackOnError;
            doc.Settings.UpdatedAtUtc = DateTime.UtcNow;
            return BrowserLocalStateStore.CloneSettings(doc.Settings);
        }, cancellationToken);
    }
}
