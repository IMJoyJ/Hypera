using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

/// <summary>
/// Fine-grained internal state of the Era game system lifecycle controller.
/// </summary>
public enum SystemFlowState : byte
{
    Inactive = 0,
    NormalScript = 1,

    TitleBegin,
    OpeningWaitInput,
    OpeningTitleLoadGame,

    FirstBegin,

    ShopBegin,
    ShopAfterEventShop,
    AutoSaveAfterSaveInfo,
    AutoSaveAfterCustom,
    ShopAfterShowShop,
    ShopWaitInput,
    ShopAfterEventBuy,

    TrainBegin,
    TrainAfterEventTrain,
    TrainAfterShowStatus,
    TrainComAbleLoop,
    TrainAfterShowUserCom,
    TrainWaitInput,
    TrainAfterEventCom,
    TrainAfterComXX,
    TrainAfterSourceCheck,
    TrainAfterEventComEnd,
    TrainComEndWaitAnyKey,
    TrainDoTrain,

    AfterTrainBegin,

    AblUpBegin,
    AblUpAfterShowJuel,
    AblUpAfterShowSelect,
    AblUpWaitInput,
    AblUpAfterAblUpXX,

    TurnEndBegin,

    SaveGameBegin,
    SaveGameWaitInput,
    SaveGameWaitOverwrite,
    SaveGameAfterSaveInfo,

    LoadGameBegin,
    LoadGameWaitInput,
    LoadGameOpeningBegin,
    LoadGameOpeningWaitInput,

    LoadDataAfterLoaded,
    LoadDataAfterSystemLoadEnd,
    LoadDataAfterEventLoad,
}

/// <summary>
/// Stackless priority-grouped event invocation cursor supporting <c>#ONLY</c>, <c>#PRI</c>, normal, <c>#LATER</c>,
/// and <c>#SINGLE</c> group-local interruption (<c>RESULT == 1</c> skips only the remaining handlers in the current priority group).
/// </summary>
public sealed class EventDispatchCursor
{
    private readonly List<EventHandlerEntry>[] _priorityTiers; // [0]=Only, [1]=Pri, [2]=Normal, [3]=Later
    private readonly bool _hasOnly;
    private int _currentTier;
    private int _indexInTier = -1;

    public EventDispatchCursor(string eventName, ImmutableArray<EventHandlerEntry> handlers, int callerDepth)
    {
        EventName = eventName;
        CallerStackDepth = callerDepth;
        _priorityTiers = [[], [], [], []];

        foreach (EventHandlerEntry h in handlers)
        {
            if ((h.Flags & EventDirectiveFlags.Only) != 0)
            {
                if (_priorityTiers[0].Count == 0)
                {
                    _priorityTiers[0].Add(h);
                }

                _hasOnly = true;
            }
        }

        if (_hasOnly)
        {
            _currentTier = 0;
            return;
        }

        // Partition into #PRI (1), Normal (2), #LATER (3), handling dual #PRI+#LATER entries cleanly
        bool hasSeparateLaterDuplicates = false;
        var seenFuncLater = new HashSet<int>();
        foreach (EventHandlerEntry h in handlers)
        {
            if ((h.Flags & EventDirectiveFlags.Later) != 0 && (h.Flags & EventDirectiveFlags.Pri) == 0)
            {
                seenFuncLater.Add(h.FunctionId);
            }
        }

        foreach (EventHandlerEntry h in handlers)
        {
            bool isPri = (h.Flags & EventDirectiveFlags.Pri) != 0;
            bool isLater = (h.Flags & EventDirectiveFlags.Later) != 0;

            if (isPri)
            {
                _priorityTiers[1].Add(h);
                if (isLater && !seenFuncLater.Contains(h.FunctionId) && !hasSeparateLaterDuplicates)
                {
                    _priorityTiers[3].Add(new EventHandlerEntry(h.FunctionId, h.Flags & ~EventDirectiveFlags.Pri, h.DefinitionOrder));
                }
            }
            else if (isLater)
            {
                _priorityTiers[3].Add(h);
            }
            else
            {
                _priorityTiers[2].Add(h);
            }
        }

        _currentTier = 1;
    }

    private EventDispatchCursor(
        string eventName,
        int callerStackDepth,
        List<EventHandlerEntry>[] priorityTiers,
        bool hasOnly,
        int currentTier,
        int indexInTier,
        EventHandlerEntry? activeHandler)
    {
        EventName = eventName;
        CallerStackDepth = callerStackDepth;
        _priorityTiers = priorityTiers;
        _hasOnly = hasOnly;
        _currentTier = currentTier;
        _indexInTier = indexInTier;
        ActiveHandler = activeHandler;
    }

    internal EventDispatchCursor CloneSnapshot()
    {
        var tiersCopy = new List<EventHandlerEntry>[_priorityTiers.Length];
        for (int i = 0; i < _priorityTiers.Length; i++)
        {
            tiersCopy[i] = [.. _priorityTiers[i]];
        }

        return new EventDispatchCursor(
            EventName,
            CallerStackDepth,
            tiersCopy,
            _hasOnly,
            _currentTier,
            _indexInTier,
            ActiveHandler);
    }

    public string EventName { get; }
    public int CallerStackDepth { get; }
    public EventHandlerEntry? ActiveHandler { get; private set; }

    public bool TryAdvance(long lastResultValue, bool isFirstAdvance, out EventHandlerEntry nextHandler)
    {
        if (!isFirstAdvance && ActiveHandler is EventHandlerEntry prev)
        {
            if (_hasOnly || (prev.Flags & EventDirectiveFlags.Only) != 0)
            {
                ActiveHandler = null;
                nextHandler = default;
                return false;
            }

            // Upstream Emuera 1752+1756: #SINGLE returning strictly 1 aborts current priority tier ONLY!
            if ((prev.Flags & EventDirectiveFlags.Single) != 0 && lastResultValue == 1L)
            {
                _currentTier++;
                _indexInTier = -1;
            }
        }

        while (_currentTier < _priorityTiers.Length)
        {
            _indexInTier++;
            List<EventHandlerEntry> tierList = _priorityTiers[_currentTier];
            if (_indexInTier < tierList.Count)
            {
                nextHandler = tierList[_indexInTier];
                ActiveHandler = nextHandler;
                return true;
            }

            if (_hasOnly)
            {
                break;
            }

            _currentTier++;
            _indexInTier = -1;
        }

        ActiveHandler = null;
        nextHandler = default;
        return false;
    }
}

/// <summary>
/// Saved execution snapshot captured when entering modal <c>SAVEGAME</c> / <c>LOADGAME</c> system screens,
/// restored if the user selects <c>[100] Cancel</c> or completes saving.
/// </summary>
internal sealed record SuspendedSystemSnapshot(
    SystemFlowState FlowState,
    SystemPhaseKind CurrentPhase,
    List<CallFrame> SavedCallStack,
    List<EventDispatchCursor> SavedEventStack);
