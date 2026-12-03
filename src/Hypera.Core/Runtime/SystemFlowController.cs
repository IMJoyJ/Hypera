using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Runtime;

/// <summary>
/// Stackless Era system flow state machine driving <c>Title</c> -&gt; <c>EventFirst</c> -&gt; <c>Shop</c> / <c>@EVENTBUY</c> / <c>@USERSHOP</c>
/// -&gt; <c>Train</c> / <c>@COM_ABLE</c> / <c>@COM</c> / <c>@SOURCE_CHECK</c> / <c>@EVENTCOMEND</c> / <c>DOTRAIN</c> / <c>CALLTRAIN</c>
/// -&gt; <c>AfterTrain</c> -&gt; <c>AblUp</c> -&gt; <c>TurnEnd</c> -&gt; <c>Save</c>/<c>Load</c> and <c>BEGIN</c>/<c>FORCE_BEGIN</c>.
/// </summary>
public sealed partial class SystemFlowController
{
    public const int AutoSaveSlotIndex = 99;
    private readonly EmueraEngine _engine;

    // Train command state
    private int[] _comAbleMap = [];
    private int _lastCheckedComCode = -1;
    private int _lastAddedDisplayCom = -1;
    private int _printedComColumns;
    private long _doTrainCom = -1;
    private bool _needWaitAfterEventComEnd;

    // CALLTRAIN batch command queue
    private readonly Queue<long> _callTrainCommands = [];
    private bool _isCallTrainActive;

    // SAVEGAME / LOADGAME dialog state
    private SuspendedSystemSnapshot? _suspendedModalState;
    private int _saveDialogPage;
    private int _pendingSaveTargetSlot = -1;
    private bool[] _slotAvailableFlags = new bool[21];

    public SystemFlowController(EmueraEngine engine)
    {
        _engine = engine;
    }

    public bool IsActive => State != SystemFlowState.Inactive;
    public SystemFlowState State { get; private set; } = SystemFlowState.Inactive;
    public SystemPhaseKind CurrentPhase { get; private set; } = SystemPhaseKind.Unknown;
    public bool IsAwaitingSystemInput { get; private set; }
    public bool IsCallTrainActive => _isCallTrainActive;

    /// <summary>
    /// Starts or transitions the Era system state machine via <c>BEGIN</c> or <c>FORCE_BEGIN</c>,
    /// unwinding the entire call stack and event stack.
    /// </summary>
    public void BeginPhase(SystemPhaseKind phase, bool isForceBegin = false)
    {
        if (phase == SystemPhaseKind.Unknown)
        {
            throw new InvalidOperationException("Unknown BEGIN system phase.");
        }

        if (!isForceBegin && _engine.IsInsideMethodFunction())
        {
            throw new InvalidOperationException($"Cannot execute BEGIN {phase} inside a #FUNCTION/#FUNCTIONS method (use FORCE_BEGIN if intended).");
        }

        if (phase is SystemPhaseKind.Quit or SystemPhaseKind.QuitAndRestart or SystemPhaseKind.ForceQuit or SystemPhaseKind.ForceQuitAndRestart)
        {
            _engine.HaltFromSystemQuit(restartRequested: phase is SystemPhaseKind.QuitAndRestart or SystemPhaseKind.ForceQuitAndRestart);
            State = SystemFlowState.Inactive;
            return;
        }

        if (phase is SystemPhaseKind.SaveGame or SystemPhaseKind.LoadGame)
        {
            EnterSaveOrLoadDialog(isSave: phase == SystemPhaseKind.SaveGame, fromOpening: false);
            return;
        }

        SystemFlowState nextState = phase switch
        {
            SystemPhaseKind.Title => SystemFlowState.TitleBegin,
            SystemPhaseKind.First => SystemFlowState.FirstBegin,
            SystemPhaseKind.Shop => SystemFlowState.ShopBegin,
            SystemPhaseKind.Train => SystemFlowState.TrainBegin,
            SystemPhaseKind.AfterTrain => SystemFlowState.AfterTrainBegin,
            SystemPhaseKind.AblUp => SystemFlowState.AblUpBegin,
            SystemPhaseKind.TurnEnd => SystemFlowState.TurnEndBegin,
            _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, $"Unsupported BEGIN phase '{phase}'."),
        };

        _suspendedModalState = null;
        IsAwaitingSystemInput = false;
        _engine.UnwindAllFramesForBegin();
        CurrentPhase = phase;
        State = nextState;
    }

    public void BeginPhaseByName(string phaseKeyword, bool isForceBegin = false)
    {
        SystemPhaseKind kind = (phaseKeyword ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "TITLE" => SystemPhaseKind.Title,
            "FIRST" => SystemPhaseKind.First,
            "SHOP" => SystemPhaseKind.Shop,
            "TRAIN" => SystemPhaseKind.Train,
            "AFTERTRAIN" => SystemPhaseKind.AfterTrain,
            "ABLUP" => SystemPhaseKind.AblUp,
            "TURNEND" => SystemPhaseKind.TurnEnd,
            _ => throw new InvalidOperationException($"Unknown BEGIN system phase keyword '{phaseKeyword}'."),
        };

        BeginPhase(kind, isForceBegin);
    }

    /// <summary>
    /// <c>DOTRAIN comId</c>: unwinds active script frames and immediately executes training command <paramref name="comId"/>.
    /// </summary>
    public void StartDoTrain(long comId)
    {
        _doTrainCom = comId;
        IsAwaitingSystemInput = false;
        _engine.UnwindAllFramesForBegin();
        CurrentPhase = SystemPhaseKind.Train;
        State = SystemFlowState.TrainDoTrain;
    }

    /// <summary>
    /// <c>CALLTRAIN count</c>: queues <c>SELECTCOM:1 .. SELECTCOM:count</c> for non-interactive batch training execution.
    /// </summary>
    public void StartCallTrain(long count)
    {
        _callTrainCommands.Clear();
        VariableStore vars = _engine.RequireVariableStore();
        ReadOnlySpan<long> selectComArr = vars.GetIntSpan(vars.SelectComSlotId);
        int limit = (int)Math.Clamp(count, 0, selectComArr.Length - 1);
        for (int i = 1; i <= limit; i++)
        {
            _callTrainCommands.Enqueue(selectComArr[i]);
        }

        _isCallTrainActive = _callTrainCommands.Count > 0;
        if (_isCallTrainActive)
        {
            IsAwaitingSystemInput = false;
            _engine.UnwindAllFramesForBegin();
            CurrentPhase = SystemPhaseKind.Train;
            State = SystemFlowState.TrainAfterEventTrain;
        }
    }

    /// <summary>
    /// <c>STOPCALLTRAIN</c>: cancels active <c>CALLTRAIN</c> batch execution.
    /// </summary>
    public void StopCallTrain()
    {
        _callTrainCommands.Clear();
        _isCallTrainActive = false;
        _engine.IsSkipDisplay = false;
    }

    /// <summary>
    /// Enters interactive <c>SAVEGAME</c> or <c>LOADGAME</c> modal screen, preserving current call stack for <c>[100] Cancel</c>.
    /// </summary>
    public void EnterSaveOrLoadDialog(bool isSave, bool fromOpening)
    {
        if (!fromOpening)
        {
            _suspendedModalState = _engine.CaptureSuspendedSystemSnapshot(State, CurrentPhase);
            _engine.UnwindAllFramesForBegin();
        }

        CurrentPhase = isSave ? SystemPhaseKind.SaveGame : SystemPhaseKind.LoadGame;
        State = isSave
            ? SystemFlowState.SaveGameBegin
            : fromOpening
                ? SystemFlowState.LoadGameOpeningBegin
                : SystemFlowState.LoadGameBegin;
    }

    /// <summary>
    /// Executes <c>LOADDATA slot</c>: wipes the entire call stack &amp; modal snapshots, loads the slot,
    /// and transitions to <c>@SYSTEM_LOADEND</c> -&gt; <c>@EVENTLOAD</c> -&gt; <c>Shop</c>.
    /// </summary>
    public void ExecuteLoadData(int saveSlot)
    {
        if (!_engine.LoadFromSlot(saveSlot))
        {
            throw new InvalidOperationException($"Failed to load save slot {saveSlot}.");
        }

        _suspendedModalState = null;
        IsAwaitingSystemInput = false;
        _callTrainCommands.Clear();
        _isCallTrainActive = false;
        _engine.IsSkipDisplay = false;
        _engine.UnwindAllFramesForBegin();

        CurrentPhase = SystemPhaseKind.Shop;
        State = SystemFlowState.LoadDataAfterLoaded;
    }

    public void NotifyWaitOccurredInScript() => _needWaitAfterEventComEnd = false;

    public void DeliverSystemInput(InputResponse response)
    {
        IsAwaitingSystemInput = false;
        long inputVal = response.IntValue ?? EastAsianStringOps.ParseEmueraInt(response.StringValue, _engine.Options.LanguageCodePage);

        switch (State)
        {
            case SystemFlowState.OpeningWaitInput:
                HandleOpeningInput(inputVal);
                break;

            case SystemFlowState.ShopWaitInput:
                HandleShopInput(inputVal);
                break;

            case SystemFlowState.TrainWaitInput:
                HandleTrainInput(inputVal);
                break;

            case SystemFlowState.TrainComEndWaitAnyKey:
                State = SystemFlowState.TrainAfterEventTrain;
                break;

            case SystemFlowState.AblUpWaitInput:
                HandleAblUpInput(inputVal);
                break;

            case SystemFlowState.SaveGameWaitInput:
                HandleSaveGameInput(inputVal);
                break;

            case SystemFlowState.SaveGameWaitOverwrite:
                HandleSaveOverwriteInput(inputVal);
                break;

            case SystemFlowState.LoadGameWaitInput:
            case SystemFlowState.LoadGameOpeningWaitInput:
                HandleLoadGameInput(inputVal, fromOpening: State == SystemFlowState.LoadGameOpeningWaitInput);
                break;
        }
    }

    /// <summary>
    /// Advances the Era system state machine whenever the script call stack becomes empty.
    /// Returns <c>true</c> if new frames were pushed or a system input wait was issued;
    /// returns <c>false</c> when system flow has ended cleanly.
    /// </summary>
    public bool AdvanceWhenCallStackEmpty()
    {
        int safetyGuard = 0;
        while (State != SystemFlowState.Inactive && !_engine.HasActiveFrames && !IsAwaitingSystemInput)
        {
            if (++safetyGuard > 4096)
            {
                throw new InvalidOperationException("SystemFlowController exceeded transition safety limit without yielding or pushing a script frame.");
            }

            switch (State)
            {
                case SystemFlowState.NormalScript:
                    // Reached end of phase script (e.g. @EVENTFIRST / @EVENTEND / @EVENTTURNEND without an explicit BEGIN) -> complete cleanly
                    State = SystemFlowState.Inactive;
                    return false;

                case SystemFlowState.TitleBegin:
                    StepTitleBegin();
                    break;

                case SystemFlowState.OpeningTitleLoadGame:
                    State = SystemFlowState.TitleBegin;
                    break;

                case SystemFlowState.FirstBegin:
                    StepFirstBegin();
                    break;

                case SystemFlowState.ShopBegin:
                    StepShopBegin();
                    break;

                case SystemFlowState.ShopAfterEventShop:
                    StepShopAfterEventShop();
                    break;

                case SystemFlowState.AutoSaveAfterSaveInfo:
                    _engine.SaveToSlot(AutoSaveSlotIndex, _engine.RequireVariableStore().SaveDataText);
                    State = SystemFlowState.AutoSaveAfterCustom;
                    break;

                case SystemFlowState.AutoSaveAfterCustom:
                    State = SystemFlowState.ShopAfterShowShop;
                    if (!_engine.TryPushNamedFunction("SHOW_SHOP"))
                    {
                        throw new InvalidOperationException("Required Era system function '@SHOW_SHOP' was not found.");
                    }

                    break;

                case SystemFlowState.ShopAfterShowShop:
                    RequestSystemInput(InputRequestKind.IntValue);
                    State = SystemFlowState.ShopWaitInput;
                    return true;

                case SystemFlowState.ShopAfterEventBuy:
                    State = SystemFlowState.AutoSaveAfterCustom;
                    break;

                case SystemFlowState.TrainBegin:
                    StepTrainBegin();
                    break;

                case SystemFlowState.TrainAfterEventTrain:
                    StepTrainAfterEventTrain();
                    break;

                case SystemFlowState.TrainAfterShowStatus:
                    InitComAbleScan();
                    State = SystemFlowState.TrainComAbleLoop;
                    break;

                case SystemFlowState.TrainComAbleLoop:
                    StepTrainComAbleLoop();
                    break;

                case SystemFlowState.TrainAfterShowUserCom:
                    StepTrainAfterShowUserCom();
                    if (IsAwaitingSystemInput)
                    {
                        return true;
                    }

                    break;

                case SystemFlowState.TrainDoTrain:
                    StepTrainDoTrain();
                    break;

                case SystemFlowState.TrainAfterEventCom:
                    StepTrainAfterEventCom();
                    break;

                case SystemFlowState.TrainAfterComXX:
                    StepTrainAfterComXX();
                    break;

                case SystemFlowState.TrainAfterSourceCheck:
                    StepTrainAfterSourceCheck();
                    break;

                case SystemFlowState.TrainAfterEventComEnd:
                    StepTrainAfterEventComEnd();
                    if (IsAwaitingSystemInput)
                    {
                        return true;
                    }

                    break;

                case SystemFlowState.AfterTrainBegin:
                    StopCallTrain();
                    State = SystemFlowState.NormalScript;
                    if (!_engine.TryPushEventGroup("EVENTEND"))
                    {
                        throw new InvalidOperationException("Required Era event function '@EVENTEND' was not found.");
                    }

                    break;

                case SystemFlowState.AblUpBegin:
                    StopCallTrain();
                    State = SystemFlowState.AblUpAfterShowJuel;
                    if (!_engine.TryPushNamedFunction("SHOW_JUEL"))
                    {
                        throw new InvalidOperationException("Required Era system function '@SHOW_JUEL' was not found.");
                    }

                    break;

                case SystemFlowState.AblUpAfterShowJuel:
                    State = SystemFlowState.AblUpAfterShowSelect;
                    if (!_engine.TryPushNamedFunction("SHOW_ABLUP_SELECT"))
                    {
                        throw new InvalidOperationException("Required Era system function '@SHOW_ABLUP_SELECT' was not found.");
                    }

                    break;

                case SystemFlowState.AblUpAfterShowSelect:
                    RequestSystemInput(InputRequestKind.IntValue);
                    State = SystemFlowState.AblUpWaitInput;
                    return true;

                case SystemFlowState.AblUpAfterAblUpXX:
                    State = SystemFlowState.AblUpBegin;
                    break;

                case SystemFlowState.TurnEndBegin:
                    StopCallTrain();
                    State = SystemFlowState.NormalScript;
                    if (!_engine.TryPushEventGroup("EVENTTURNEND"))
                    {
                        throw new InvalidOperationException("Required Era event function '@EVENTTURNEND' was not found.");
                    }

                    break;

                case SystemFlowState.SaveGameBegin:
                    RenderSaveLoadMenu(isSave: true, fromOpening: false);
                    return true;

                case SystemFlowState.SaveGameAfterSaveInfo:
                    _engine.SaveToSlot(_pendingSaveTargetSlot, _engine.RequireVariableStore().SaveDataText);
                    RestoreSuspendedModalState();
                    break;

                case SystemFlowState.LoadGameBegin:
                    RenderSaveLoadMenu(isSave: false, fromOpening: false);
                    return true;

                case SystemFlowState.LoadGameOpeningBegin:
                    RenderSaveLoadMenu(isSave: false, fromOpening: true);
                    return true;

                case SystemFlowState.LoadDataAfterLoaded:
                    State = SystemFlowState.LoadDataAfterSystemLoadEnd;
                    _engine.TryPushNamedFunction("SYSTEM_LOADEND");
                    break;

                case SystemFlowState.LoadDataAfterSystemLoadEnd:
                    State = SystemFlowState.LoadDataAfterEventLoad;
                    _engine.TryPushEventGroup("EVENTLOAD");
                    break;

                case SystemFlowState.LoadDataAfterEventLoad:
                    // Default post-load fallback in Era is @SHOW_SHOP (without re-running AutoSave)
                    CurrentPhase = SystemPhaseKind.Shop;
                    State = SystemFlowState.AutoSaveAfterCustom;
                    break;

                default:
                    return false;
            }
        }

        return _engine.HasActiveFrames || IsAwaitingSystemInput;
    }
}
