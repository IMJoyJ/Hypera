using Hypera.Bytecode;
using Hypera.Platform;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Hypera.VirtualFs;
using Hypera.Web.Wasm.Storage;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser-backed <see cref="ISoftLimitApprovalStore"/> persisting soft-limit approvals in IndexedDB
/// via <see cref="BrowserLocalStateStore"/> instead of local POSIX files.
/// </summary>
public sealed class BrowserSoftLimitApprovalStore : ISoftLimitApprovalStore
{
    private readonly PlatformHostOptions _hostOptions;
    private readonly BrowserLocalStateStore _stateStore;
    private readonly Dictionary<string, Dictionary<ResourceLimitKind, long>> _oneTimeApprovals = new(StringComparer.Ordinal);

    public BrowserSoftLimitApprovalStore(
        PlatformHostOptions hostOptions,
        BrowserLocalStateStore stateStore)
    {
        _hostOptions = hostOptions;
        _stateStore = stateStore;
    }

    public HepReadOptions CreateHepReadOptions(Action? onOneTimeApprovalUsed = null)
    {
        HepReadOptions defaults = HepReadOptions.Default;
        long maxSingle = _hostOptions.MaxHepSingleEntryUncompressedBytes is { } configured && configured > 0
            ? configured
            : defaults.MaxSingleEntryUncompressedBytes;

        return new HepReadOptions
        {
            MaxSingleEntryUncompressedBytes = maxSingle,
            SoftLimitApprovalCallback = CreateCallback(onOneTimeApprovalUsed),
        };
    }

    public BytecodeReadOptions CreateBytecodeReadOptions(bool verifyBytecode = false, Action? onOneTimeApprovalUsed = null)
    {
        BytecodeReadOptions defaults = BytecodeReadOptions.Default;
        int maxInsns = _hostOptions.MaxBytecodeInstructionCount is { } configuredInsns && configuredInsns > 0
            ? configuredInsns
            : defaults.MaxInstructionCount;
        int maxStatics = _hostOptions.MaxBytecodeStaticVariableCount is { } configuredStatics && configuredStatics > 0
            ? configuredStatics
            : defaults.MaxStaticVariableCount;

        return new BytecodeReadOptions
        {
            MaxInstructionCount = maxInsns,
            MaxStaticVariableCount = maxStatics,
            MaxDecodeParallelism = 1,
            VerifyBytecode = verifyBytecode,
            SoftLimitApprovalCallback = CreateCallback(onOneTimeApprovalUsed),
        };
    }

    public bool IsApproved(ResourceLimitPromptContext context) => IsApproved(context, out _);

    public bool IsApproved(ResourceLimitPromptContext context, out bool usedOneTimeApproval)
    {
        ArgumentNullException.ThrowIfNull(context);
        usedOneTimeApproval = false;

        if (_hostOptions.AllowSoftLimitOverride)
        {
            return true;
        }

        if (_hostOptions.HostMode != PlatformHostMode.SingleUserLocalAdmin || context.ActualBytesOrCount < 0)
        {
            return false;
        }

        string? persistentKey = ApprovedResourceLimitStore.ResolvePackageKey(context, allowEntryFallback: false);
        if (persistentKey is not null)
        {
            Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted = _stateStore.SnapshotForSyncRead().ApprovedLimits;
            if (persisted.TryGetValue(persistentKey, out Dictionary<ResourceLimitKind, long>? limits) &&
                limits.TryGetValue(context.Kind, out long approvedMax) &&
                context.ActualBytesOrCount <= approvedMax)
            {
                return true;
            }
        }

        string? oneTimeKey = ApprovedResourceLimitStore.ResolvePackageKey(context, allowEntryFallback: true);
        if (oneTimeKey is not null &&
            _oneTimeApprovals.TryGetValue(oneTimeKey, out Dictionary<ResourceLimitKind, long>? onceLimits) &&
            onceLimits.TryGetValue(context.Kind, out long onceMax) &&
            context.ActualBytesOrCount <= onceMax)
        {
            usedOneTimeApproval = true;
            return true;
        }

        return false;
    }

    public void ApproveOnce(ResourceLimitPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? key = ApprovedResourceLimitStore.ResolvePackageKey(context, allowEntryFallback: true);
        if (key is null || context.ActualBytesOrCount < 0)
        {
            return;
        }

        if (!_oneTimeApprovals.TryGetValue(key, out Dictionary<ResourceLimitKind, long>? map))
        {
            map = [];
            _oneTimeApprovals[key] = map;
        }

        if (!map.TryGetValue(context.Kind, out long current) || context.ActualBytesOrCount > current)
        {
            map[context.Kind] = context.ActualBytesOrCount;
        }
    }

    public void ClearOneTimeApprovals(string? packageKey = null)
    {
        if (string.IsNullOrWhiteSpace(packageKey))
        {
            _oneTimeApprovals.Clear();
        }
        else
        {
            _oneTimeApprovals.Remove(packageKey);
        }
    }

    public void RememberApproval(ResourceLimitPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? key = ApprovedResourceLimitStore.ResolvePackageKey(context, allowEntryFallback: false);
        if (key is null || context.ActualBytesOrCount < 0)
        {
            return;
        }

        Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted = _stateStore.SnapshotForSyncRead().ApprovedLimits;
        if (!persisted.TryGetValue(key, out Dictionary<ResourceLimitKind, long>? map))
        {
            map = [];
            persisted[key] = map;
        }

        if (!map.TryGetValue(context.Kind, out long current) || context.ActualBytesOrCount > current)
        {
            map[context.Kind] = context.ActualBytesOrCount;
            _stateStore.QueueBackgroundPersist();
        }
    }

    public void ClearPersistedApprovals()
    {
        _stateStore.SnapshotForSyncRead().ApprovedLimits.Clear();
        _stateStore.QueueBackgroundPersist();
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<ResourceLimitKind, long>> GetPersistedApprovals()
    {
        Dictionary<string, Dictionary<ResourceLimitKind, long>> persisted = _stateStore.SnapshotForSyncRead().ApprovedLimits;
        var copy = new Dictionary<string, IReadOnlyDictionary<ResourceLimitKind, long>>(persisted.Count, StringComparer.Ordinal);
        foreach ((string k, Dictionary<ResourceLimitKind, long> v) in persisted)
        {
            copy[k] = new Dictionary<ResourceLimitKind, long>(v);
        }

        return copy;
    }

    private Func<ResourceLimitPromptContext, bool> CreateCallback(Action? onOneTimeApprovalUsed) =>
        ctx =>
        {
            if (IsApproved(ctx, out bool usedOnce))
            {
                if (usedOnce)
                {
                    onOneTimeApprovalUsed?.Invoke();
                }

                return true;
            }

            return false;
        };
}
