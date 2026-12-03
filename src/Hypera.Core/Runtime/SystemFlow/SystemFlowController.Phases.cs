using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;

namespace Hypera.Runtime;

public sealed partial class SystemFlowController
{
    // -------------------------------------------------------------------------
    // Phase Handlers
    // -------------------------------------------------------------------------

    private void StepTitleBegin()
    {
        StopCallTrain();
        _suspendedModalState = null;

        if (_engine.TryPushNamedFunction("SYSTEM_TITLE"))
        {
            State = SystemFlowState.NormalScript;
            return;
        }

        VariableStore vars = _engine.RequireVariableStore();
        ReplaceConfiguration rep = vars.ReplaceConfig;
        _engine.PrintDrawLine();
        if (!string.IsNullOrEmpty(vars.GameBase.Title))
        {
            _engine.PrintTextLine(vars.GameBase.Title);
        }

        if (!string.IsNullOrEmpty(vars.GameBase.Author))
        {
            _engine.PrintTextLine(vars.GameBase.Author);
        }

        _engine.PrintDrawLine();
        _engine.PrintButtonLine($"[0] {rep.TitleMenuString0}", 0);
        _engine.PrintButtonLine($"[1] {rep.TitleMenuString1}", 1);

        RequestSystemInput(InputRequestKind.IntValue);
        State = SystemFlowState.OpeningWaitInput;
    }

    private void HandleOpeningInput(long choice)
    {
        VariableStore vars = _engine.RequireVariableStore();
        if (choice == 0L)
        {
            vars.ResetNonGlobalVariables();
            vars.Characters.AddDefaultCharacters(vars.GameBase.DefaultChara);
            _engine.PrintDrawLine();
            CurrentPhase = SystemPhaseKind.First;
            State = SystemFlowState.FirstBegin;
        }
        else if (choice == 1L)
        {
            if (_engine.TryPushNamedFunction("TITLE_LOADGAME"))
            {
                State = SystemFlowState.OpeningTitleLoadGame;
            }
            else
            {
                State = SystemFlowState.LoadGameOpeningBegin;
            }
        }
        else
        {
            RequestSystemInput(InputRequestKind.IntValue);
            State = SystemFlowState.OpeningWaitInput;
        }
    }

    private void StepFirstBegin()
    {
        StopCallTrain();
        State = SystemFlowState.NormalScript;
        if (!_engine.TryPushEventGroup("EVENTFIRST"))
        {
            throw new InvalidOperationException("Required Era event function '@EVENTFIRST' was not found.");
        }
    }

    private void StepShopBegin()
    {
        StopCallTrain();
        State = SystemFlowState.ShopAfterEventShop;
        _engine.TryPushEventGroup("EVENTSHOP");
    }

    private void StepShopAfterEventShop()
    {
        if (_engine.Options.AutoSave)
        {
            if (_engine.TryPushNamedFunction("SYSTEM_AUTOSAVE"))
            {
                State = SystemFlowState.AutoSaveAfterCustom;
                return;
            }

            VariableStore vars = _engine.RequireVariableStore();
            vars.SaveDataText = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss ", CultureInfo.InvariantCulture);
            State = SystemFlowState.AutoSaveAfterSaveInfo;
            _engine.TryPushNamedFunction("SAVEINFO");
            return;
        }

        State = SystemFlowState.AutoSaveAfterCustom;
    }

    private void HandleShopInput(long choice)
    {
        VariableStore vars = _engine.RequireVariableStore();
        int maxShopItem = vars.ReplaceConfig.MaxShopItem;

        if (choice >= 0 && choice < maxShopItem)
        {
            ReadOnlySpan<long> sales = vars.GetIntSpan(vars.ItemSalesSlotId);
            ReadOnlySpan<long> prices = vars.GetIntSpan(vars.ItemPriceSlotId);
            Span<long> items = vars.GetIntSpan(vars.ItemSlotId);
            Span<long> money = vars.GetIntSpan(vars.MoneySlotId);

            bool onSale = (ulong)choice < (ulong)sales.Length && sales[(int)choice] != 0;
            long price = (ulong)choice < (ulong)prices.Length ? prices[(int)choice] : 0L;

            if (onSale && money.Length > 0 && money[0] >= price && (ulong)choice < (ulong)items.Length)
            {
                money[0] -= price;
                items[(int)choice] += 1L;
                vars.SetInt0D(vars.BoughtSlotId, choice);
                State = SystemFlowState.ShopAfterEventBuy;
                _engine.TryPushEventGroup("EVENTBUY");
                return;
            }

            // Out of stock or insufficient money -> re-wait in shop
            RequestSystemInput(InputRequestKind.IntValue);
            State = SystemFlowState.ShopWaitInput;
            return;
        }

        vars.Result = choice;
        State = SystemFlowState.ShopAfterEventBuy;
        if (!_engine.TryPushNamedFunction("USERSHOP"))
        {
            throw new InvalidOperationException("Required Era system function '@USERSHOP' was not found.");
        }
    }

    private void StepTrainBegin()
    {
        ResetVariablesOnTrainStart();
        State = SystemFlowState.TrainAfterEventTrain;
        _engine.TryPushEventGroup("EVENTTRAIN");
    }

    private void StepTrainAfterEventTrain()
    {
        VariableStore vars = _engine.RequireVariableStore();
        if (vars.NextCom >= 0)
        {
            vars.SelectCom = vars.NextCom;
            vars.NextCom = -1L;
            BeginExecuteSelectedCom();
            return;
        }

        if (_isCallTrainActive)
        {
            _engine.IsSkipDisplay = true;
        }

        State = SystemFlowState.TrainAfterShowStatus;
        _engine.TryPushNamedFunction("SHOW_STATUS");
    }

    private void InitComAbleScan()
    {
        VariableStore vars = _engine.RequireVariableStore();
        int trainLen = vars.TryGetSlot(vars.TrainNameSlotId)?.TotalLength ?? 0;
        if (_comAbleMap.Length != trainLen)
        {
            _comAbleMap = new int[trainLen];
        }

        _comAbleMap.AsSpan().Fill(-1);
        _lastCheckedComCode = -1;
        _lastAddedDisplayCom = -1;
        _printedComColumns = 0;
    }

    private void StepTrainComAbleLoop()
    {
        VariableStore vars = _engine.RequireVariableStore();
        ReadOnlySpan<string> trainNames = vars.TrainNameSlotId >= 0 ? vars.GetStrSpan(vars.TrainNameSlotId) : [];

        if (_lastCheckedComCode >= 0 && _lastCheckedComCode < trainNames.Length && !string.IsNullOrEmpty(trainNames[_lastCheckedComCode]))
        {
            _lastAddedDisplayCom++;
            if (vars.Result != 0)
            {
                RecordAvailableTrainCom(trainNames[_lastCheckedComCode], _lastCheckedComCode, _lastAddedDisplayCom);
            }
        }

        while (++_lastCheckedComCode < trainNames.Length)
        {
            string tName = trainNames[_lastCheckedComCode];
            if (string.IsNullOrEmpty(tName))
            {
                continue;
            }

            string funcName = $"COM_ABLE{_lastCheckedComCode}";
            if (_engine.TryPushNamedFunction(funcName))
            {
                return; // Suspend loop until @COM_ABLE{N} returns its RESULT!
            }

            _lastAddedDisplayCom++;
            if (vars.ReplaceConfig.ComAbleDefault != 0)
            {
                RecordAvailableTrainCom(tName, _lastCheckedComCode, _lastAddedDisplayCom);
            }
        }

        _engine.FlushPendingLine();

        State = SystemFlowState.TrainAfterShowUserCom;
        _engine.TryPushNamedFunction("SHOW_USERCOM");
    }

    private void RecordAvailableTrainCom(string trainName, int trainCode, int displayNo)
    {
        _comAbleMap[displayNo] = trainCode;
        if (!_isCallTrainActive)
        {
            _engine.PrintButtonColumn($"{trainName}[{displayNo,3}]", displayNo, rightAlign: true);
            _printedComColumns++;
            if (_engine.Options.PrintCPerLine > 0 && _printedComColumns % _engine.Options.PrintCPerLine == 0)
            {
                _engine.PrintNewLine();
            }
        }
    }

    private void StepTrainAfterShowUserCom()
    {
        _engine.IsSkipDisplay = false;
        ResetVariablesAfterShowUserCom();

        if (_isCallTrainActive && _callTrainCommands.Count > 0)
        {
            long nextCom = _callTrainCommands.Dequeue();
            HandleTrainInput(nextCom, isFromCallTrain: true);
            return;
        }

        RequestSystemInput(InputRequestKind.IntValue);
        State = SystemFlowState.TrainWaitInput;
    }

    private void HandleTrainInput(long inputVal, bool isFromCallTrain = false)
    {
        VariableStore vars = _engine.RequireVariableStore();
        int resolvedCom = -1;

        if (isFromCallTrain)
        {
            for (int i = 0; i < _comAbleMap.Length; i++)
            {
                if (_comAbleMap[i] == inputVal)
                {
                    resolvedCom = (int)inputVal;
                    break;
                }
            }
        }
        else if ((ulong)inputVal < (ulong)_comAbleMap.Length)
        {
            resolvedCom = _comAbleMap[(int)inputVal];
        }

        if (resolvedCom >= 0)
        {
            vars.SelectCom = resolvedCom;
            BeginExecuteSelectedCom();
        }
        else
        {
            vars.Result = inputVal;
            _needWaitAfterEventComEnd = false;
            State = SystemFlowState.TrainAfterEventComEnd;
            if (!_engine.TryPushNamedFunction("USERCOM"))
            {
                throw new InvalidOperationException("Required Era system function '@USERCOM' was not found.");
            }
        }
    }

    private void StepTrainDoTrain()
    {
        ResetVariablesAfterShowUserCom();
        _engine.RequireVariableStore().SelectCom = _doTrainCom;
        _doTrainCom = -1;
        BeginExecuteSelectedCom();
    }

    private void BeginExecuteSelectedCom()
    {
        ResetNowExBeforeCom();
        State = SystemFlowState.TrainAfterEventCom;
        _engine.TryPushEventGroup("EVENTCOM");
    }

    private void StepTrainAfterEventCom()
    {
        long selectCom = _engine.RequireVariableStore().SelectCom;
        State = SystemFlowState.TrainAfterComXX;
        if (!_engine.TryPushNamedFunction($"COM{selectCom}"))
        {
            throw new InvalidOperationException($"Required Era command function '@COM{selectCom}' was not found.");
        }
    }

    private void StepTrainAfterComXX()
    {
        VariableStore vars = _engine.RequireVariableStore();
        if (vars.Result == 0L)
        {
            _needWaitAfterEventComEnd = false;
            State = SystemFlowState.TrainAfterEventComEnd;
            return;
        }

        State = SystemFlowState.TrainAfterSourceCheck;
        if (!_engine.TryPushNamedFunction("SOURCE_CHECK"))
        {
            throw new InvalidOperationException("Required Era system function '@SOURCE_CHECK' was not found.");
        }
    }

    private void StepTrainAfterSourceCheck()
    {
        ClearSourceArraysAfterCheck();
        _needWaitAfterEventComEnd = true;
        State = SystemFlowState.TrainAfterEventComEnd;
        _engine.TryPushEventGroup("EVENTCOMEND");
    }

    private void StepTrainAfterEventComEnd()
    {
        if (_isCallTrainActive && _callTrainCommands.Count == 0)
        {
            _isCallTrainActive = false;
            _engine.IsSkipDisplay = false;
            _needWaitAfterEventComEnd = false;
            if (_engine.TryPushNamedFunction("CALLTRAINEND"))
            {
                return;
            }
        }

        if (_needWaitAfterEventComEnd && !_isCallTrainActive)
        {
            _needWaitAfterEventComEnd = false;
            RequestSystemInput(InputRequestKind.AnyKey);
            State = SystemFlowState.TrainComEndWaitAnyKey;
            return;
        }

        State = SystemFlowState.TrainAfterEventTrain;
    }

    private void HandleAblUpInput(long inputVal)
    {
        VariableStore vars = _engine.RequireVariableStore();
        if (inputVal is >= 0 and < 100)
        {
            if (_engine.TryPushNamedFunction($"ABLUP{inputVal}"))
            {
                State = SystemFlowState.AblUpAfterAblUpXX;
            }
            else
            {
                RequestSystemInput(InputRequestKind.IntValue);
                State = SystemFlowState.AblUpWaitInput;
            }
        }
        else
        {
            vars.Result = inputVal;
            State = SystemFlowState.AblUpAfterAblUpXX;
            if (!_engine.TryPushNamedFunction("USERABLUP"))
            {
                throw new InvalidOperationException("Required Era system function '@USERABLUP' was not found.");
            }
        }
    }
}
