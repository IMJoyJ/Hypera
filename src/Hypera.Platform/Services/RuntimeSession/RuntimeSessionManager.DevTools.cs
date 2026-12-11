using Hypera.Platform.Data;
using Hypera.Platform.Domain;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Microsoft.EntityFrameworkCore;

namespace Hypera.Platform.Services;

public sealed partial class RuntimeSessionManager
{
    public async Task<IReadOnlyList<CharacterRosterEntry>> GetSessionCharactersAsync(
        Guid sessionId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureDevToolsAuthorizedAsync(userId, cancellationToken).ConfigureAwait(false);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            return EngineVariableInspector.GetCharacters(session.Host.Engine);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<VariableSummaryEntry>> ListSessionVariablesAsync(
        Guid sessionId,
        Guid userId,
        VariableInspectorScope? scopeFilter = null,
        string? search = null,
        int? characterIndex = null,
        bool includeReadOnly = false,
        bool nonDefaultOnly = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureDevToolsAuthorizedAsync(userId, cancellationToken).ConfigureAwait(false);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            return EngineVariableInspector.ListVariables(
                session.Host.Engine,
                scopeFilter,
                search,
                characterIndex,
                includeReadOnly,
                nonDefaultOnly);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<VariableElementsPage?> InspectSessionVariableAsync(
        Guid sessionId,
        Guid userId,
        string variableName,
        VariableInspectorScope scope = VariableInspectorScope.Global,
        int? characterIndex = null,
        string? functionName = null,
        bool nonDefaultOnly = false,
        string? filter = null,
        int offset = 0,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureDevToolsAuthorizedAsync(userId, cancellationToken).ConfigureAwait(false);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            return EngineVariableInspector.InspectVariable(
                session.Host.Engine,
                variableName,
                scope,
                characterIndex,
                functionName,
                nonDefaultOnly,
                filter,
                offset,
                limit);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<VariableMutationResult> SetSessionVariableAsync(
        Guid sessionId,
        Guid userId,
        VariableInspectorScope scope,
        string variableName,
        int[] indices,
        string rawValue,
        int? characterIndex = null,
        string? functionName = null,
        bool captureUndoCheckpoint = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureDevToolsAuthorizedAsync(userId, cancellationToken).ConfigureAwait(false);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            VariableMutationResult res = EngineVariableInspector.TrySetValue(
                session.Host.Engine,
                scope,
                variableName,
                indices ?? [],
                rawValue,
                characterIndex,
                functionName,
                captureUndoCheckpoint);
            if (res.Success)
            {
                session.InvalidateFocusableTargetsCache();
                session.BumpPumpEpochAndEnsurePump();
            }

            return res;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<VariableScanResult> ScanSessionVariablesAsync(
        Guid sessionId,
        Guid userId,
        SessionVariableScanAction action,
        VariableScanQuery? query = null,
        int maxResults = 500,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureDevToolsAuthorizedAsync(userId, cancellationToken).ConfigureAwait(false);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            EmueraEngine engine = session.Host.Engine;

            return action switch
            {
                SessionVariableScanAction.Reset => ResetScanner(session.Scanner),
                SessionVariableScanAction.Refresh => session.Scanner.Refresh(engine),
                SessionVariableScanAction.CaptureBaseline => session.Scanner.CaptureBaseline(
                    engine,
                    includeGlobals: query?.IncludeGlobals ?? true,
                    includeCharacters: query?.IncludeCharacters ?? true,
                    includeLocals: query?.IncludeLocals ?? true,
                    onlyCharacterIndex: query?.OnlyCharacterIndex,
                    maxResults: Math.Clamp(maxResults, 1, 20_000)),
                SessionVariableScanAction.NextScan => session.Scanner.NextScan(
                    engine,
                    query ?? new VariableScanQuery(VariableScanMode.Changed),
                    maxResults),
                _ => session.Scanner.FirstScan(
                    engine,
                    query ?? new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 0),
                    maxResults),
            };
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SideConsoleExecutionResult> ExecuteSessionSideConsoleAsync(
        Guid sessionId,
        Guid userId,
        string code,
        int maxInstructions = 200_000,
        bool captureUndoCheckpoint = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureDevToolsAuthorizedAsync(userId, cancellationToken).ConfigureAwait(false);
        ManagedSession session = RequireActiveSession(sessionId, userId);

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            session.Touch();
            int clampedBudget = Math.Clamp(maxInstructions, 1_000, 1_000_000);
            SideConsoleExecutionResult result = session.Host.Engine.ExecuteSideConsole(
                code,
                maxInstructions: clampedBudget,
                captureUndoCheckpoint: captureUndoCheckpoint);
            session.InvalidateFocusableTargetsCache();
            session.BumpPumpEpochAndEnsurePump();
            return result;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private static VariableScanResult ResetScanner(VariableScanSession scanner)
    {
        scanner.Reset();
        return new VariableScanResult(0, false, []);
    }

    private async Task EnsureDevToolsAuthorizedAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (_hostOptions.HostMode == PlatformHostMode.SingleUserLocalAdmin)
        {
            return;
        }

        await using HyperaDbContext db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        bool isAdmin = await db.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id == userId && u.Role == UserRole.Admin && !u.IsDisabled, cancellationToken)
            .ConfigureAwait(false);

        if (!isAdmin)
        {
            throw new UnauthorizedAccessException("Live variable editor and Side Console require administrator privileges on multi-user servers.");
        }
    }
}
