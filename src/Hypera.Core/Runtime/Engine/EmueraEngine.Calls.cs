using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Data;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    // -------------------------------------------------------------------------
    // Internal Call, Event & Stack Unwinding Machinery
    // -------------------------------------------------------------------------

    internal VariableStore RequireVariableStore() =>
        FastVariables ?? throw new InvalidOperationException("Operation requires a concrete Hypera VariableStore.");

    internal IVariableStore RequireVariablesInterface() =>
        Variables ?? throw new InvalidOperationException("No IVariableStore is attached to this EmueraEngine.");

    internal ICharacterStore RequireCharactersInterface() =>
        Characters ?? throw new InvalidOperationException("No ICharacterStore is attached to this EmueraEngine.");

    internal bool FunctionExists(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (_functionsByName.ContainsKey(name.Trim()) || _eventGroupsByName.ContainsKey(name.Trim()));

    internal bool IsInsideMethodFunction()
    {
        for (int i = _callStack.Count - 1; i >= 0; i--)
        {
            if (_callStack[i].IsMethodFunction)
            {
                return true;
            }
        }

        return false;
    }

    internal void UnwindAllFramesForBegin()
    {
        _callStack.Clear();
        _eventStack.Clear();
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
        if (Status == EngineStepStatus.WaitingInput)
        {
            Status = EngineStepStatus.Running;
        }
    }

    internal void ClearEventStack() => _eventStack.Clear();

    internal void HaltFromSystemQuit(bool restartRequested)
    {
        RestartRequested = restartRequested;
        UnwindAllFramesForBegin();
        Status = EngineStepStatus.Completed;
    }

    internal SuspendedSystemSnapshot CaptureSuspendedSystemSnapshot(SystemFlowState flowState, SystemPhaseKind currentPhase)
    {
        var savedFrames = new List<CallFrame>(_callStack.Count);
        for (int i = 0; i < _callStack.Count; i++)
        {
            savedFrames.Add(_callStack[i].CloneSnapshot());
        }

        return new SuspendedSystemSnapshot(flowState, currentPhase, savedFrames, [.. _eventStack]);
    }

    internal void RestoreSuspendedSystemSnapshot(SuspendedSystemSnapshot snapshot)
    {
        _callStack.Clear();
        _callStack.AddRange(snapshot.SavedCallStack);
        _eventStack.Clear();
        _eventStack.AddRange(snapshot.SavedEventStack);
        PendingInputRequest = null;
        _pendingScriptInputMeta = null;
    }

    internal bool TryPushNamedFunction(string functionName)
    {
        if (!_functionsByName.TryGetValue(functionName, out int fnId))
        {
            return false;
        }

        FunctionDescriptor desc = Module.Functions[fnId];
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(desc);
        ResetFunctionArgStatics(plan);
        _callStack.Add(AcquireActivationFrame(plan, 0, expectsStrReturn: false, discardReturnReg: true));
        return true;
    }

    internal bool TryPushEventGroup(string eventName)
    {
        if (!_eventGroupsByName.TryGetValue(eventName, out EventFunctionGroup? grp) || grp.OrderedHandlers.IsEmpty)
        {
            return false;
        }

        var cursor = new EventDispatchCursor(eventName, grp.OrderedHandlers, _callStack.Count);
        if (!cursor.TryAdvance(0L, isFirstAdvance: true, out EventHandlerEntry first))
        {
            return false;
        }

        _eventStack.Add(cursor);
        PushEventHandlerFrame(first);
        return true;
    }

    internal void InvokeScriptCallEvent(string eventName, bool isJump = false)
    {
        if (_eventGroupsByName.ContainsKey(eventName))
        {
            if (_callStack.Count > 0)
            {
                _callStack[^1].ActiveCatchTargetPc = null;
                if (isJump)
                {
                    CallFrame popped = _callStack[^1];
                    _callStack.RemoveAt(_callStack.Count - 1);
                    ReturnFrameToPool(popped);
                }
            }

            TryPushEventGroup(eventName);
            return;
        }

        if (_functionsByName.ContainsKey(eventName))
        {
            throw new InvalidOperationException($"CALLEVENT cannot target non-event function '@{eventName}'.");
        }
    }

    internal void InvokeStaticCall(CallFrame caller, Instruction insn, bool isTry, bool isJump)
    {
        int fnId = insn.Immediate;
        if ((uint)fnId >= (uint)Module.Functions.Length)
        {
            HandleMissingCallTarget(caller, $"#<invalid:{fnId}>", isTry);
            return;
        }

        FunctionDescriptor target = Module.Functions[fnId];
        InvokeResolvedTarget(caller, insn, target, isJump);
    }

    internal void InvokeDynamicCall(CallFrame caller, Instruction insn, bool isJump)
    {
        ushort nameStrReg = (ushort)(insn.Immediate & 0xFFFF);
        bool isTry = (insn.Immediate & (1 << 16)) != 0;
        bool isMethodCall = (insn.Aux & BytecodeAbi.CallIsMethodBit) != 0;

        string rawName = nameStrReg < caller.StrRegisters.Length ? caller.StrRegisters[nameStrReg] : string.Empty;
        string targetName = rawName.Length > 0 && (char.IsWhiteSpace(rawName[0]) || char.IsWhiteSpace(rawName[^1]))
            ? rawName.Trim()
            : rawName;
        if (targetName.Length > 0 && targetName[0] == '@')
        {
            targetName = targetName[1..];
        }

        // Fast path: check normal functions FIRST (99.9%+ of CALLFORM/TRYCALLFORM calls),
        // only touching _eventGroupsByName if not found in _functionsByName.
        if (_functionsByName.TryGetValue(targetName, out int fnId))
        {
            FunctionDescriptor target = Module.Functions[fnId];
            if (target.IsMethodFunction != isMethodCall)
            {
                if (isTry)
                {
                    HandleMissingCallTarget(caller, targetName, isTry: true);
                    return;
                }

                throw new InvalidOperationException($"Function kind mismatch calling '@{targetName}'.");
            }

            caller.ActiveCatchTargetPc = null;
            InvokeResolvedTarget(caller, insn, target, isJump);
            return;
        }

        if (_eventGroupsByName.ContainsKey(targetName))
        {
            if (!Module.CompilerOptions.CompatiCallEvent)
            {
                if (isTry)
                {
                    HandleMissingCallTarget(caller, targetName, isTry: true);
                    return;
                }

                throw new InvalidOperationException($"Cannot CALL event function '@{targetName}' unless CompatiCallEvent is enabled.");
            }

            if (!isMethodCall)
            {
                caller.ActiveCatchTargetPc = null;
                if (isJump)
                {
                    CallFrame popped = _callStack[^1];
                    _callStack.RemoveAt(_callStack.Count - 1);
                    ReturnFrameToPool(popped);
                }

                TryPushEventGroup(targetName);
                return;
            }
        }

        HandleMissingCallTarget(caller, targetName, isTry);
    }

    private void HandleMissingCallTarget(CallFrame caller, string targetName, bool isTry)
    {
        if (!isTry)
        {
            throw new KeyNotFoundException($"Target function '@{targetName}' was not found.");
        }

        if (caller.ActiveCatchTargetPc is int catchPc)
        {
            caller.ProgramCounter = catchPc;
            caller.ActiveCatchTargetPc = null;
        }
    }

    private void InvokeResolvedTarget(CallFrame caller, Instruction insn, FunctionDescriptor target, bool isJump)
    {
        caller.ActiveCatchTargetPc = null;
        bool expectsStr = (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) != 0;
        ushort returnReg = isJump ? caller.CallerReturnRegister : insn.A;
        bool discardRegWrite = isJump ? caller.DiscardCallerRegisterWrite : false;

        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(target);
        CallFrame callee = AcquireActivationFrame(plan, returnReg, expectsStr, discardRegWrite);
        BindCallArguments(caller, callee, plan, insn);

        if (isJump)
        {
            _callStack[^1] = callee;
            ReturnFrameToPool(caller);
        }
        else
        {
            _callStack.Add(callee);
        }
    }

    internal void CompleteCurrentFrameVoid()
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool isMethod = finished.IsMethodFunction;
        ReturnFrameToPool(finished);

        if (!isMethod && FastVariables is not null)
        {
            FastVariables.Result = 0L;
        }

        AdvanceEventStackIfMatchingDepth(0L);
    }

    internal void CompleteCurrentFrameInt(long returnValue, bool syncResultArray)
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool discardRegWrite = finished.DiscardCallerRegisterWrite;
        bool expectsStr = finished.ExpectsStringReturn;
        ushort callerRetReg = finished.CallerReturnRegister;
        ReturnFrameToPool(finished);

        if (syncResultArray && FastVariables is not null)
        {
            FastVariables.Result = returnValue;
        }

        if (_callStack.Count > 0 && !discardRegWrite && !expectsStr)
        {
            CallFrame caller = _callStack[^1];
            if (callerRetReg < caller.IntRegisters.Length)
            {
                caller.IntRegisters[callerRetReg] = returnValue;
            }
        }

        AdvanceEventStackIfMatchingDepth(returnValue);
    }

    internal void CompleteCurrentFrameStr(string returnValue, bool syncResultsArray)
    {
        CallFrame finished = _callStack[^1];
        _callStack.RemoveAt(_callStack.Count - 1);
        bool discardRegWrite = finished.DiscardCallerRegisterWrite;
        bool expectsStr = finished.ExpectsStringReturn;
        ushort callerRetReg = finished.CallerReturnRegister;
        ReturnFrameToPool(finished);

        if (syncResultsArray && FastVariables is not null)
        {
            FastVariables.Results = returnValue;
        }

        if (_callStack.Count > 0 && !discardRegWrite && expectsStr)
        {
            CallFrame caller = _callStack[^1];
            if (callerRetReg < caller.StrRegisters.Length)
            {
                caller.StrRegisters[callerRetReg] = returnValue;
            }
        }

        AdvanceEventStackIfMatchingDepth(0L);
    }

    private void AdvanceEventStackIfMatchingDepth(long lastResult)
    {
        while (_eventStack.Count > 0 && _eventStack[^1].CallerStackDepth == _callStack.Count)
        {
            EventDispatchCursor cursor = _eventStack[^1];
            if (cursor.TryAdvance(lastResult, isFirstAdvance: false, out EventHandlerEntry nextHandler))
            {
                PushEventHandlerFrame(nextHandler);
                return;
            }

            _eventStack.RemoveAt(_eventStack.Count - 1);
        }
    }

    private void PushEventHandlerFrame(EventHandlerEntry entry)
    {
        FunctionDescriptor desc = Module.Functions[entry.FunctionId];
        FunctionRuntimePlan plan = GetOrCreateFunctionPlan(desc);
        ResetFunctionArgStatics(plan);
        _callStack.Add(AcquireActivationFrame(plan, 0, expectsStrReturn: false, discardReturnReg: true));
    }

    internal bool TryAdvanceEventsOrSystemFlow()
    {
        if (_eventStack.Count > 0)
        {
            AdvanceEventStackIfMatchingDepth(FastVariables?.Result ?? 0L);
            if (_callStack.Count > 0)
            {
                return true;
            }
        }

        if (SystemFlow.IsActive)
        {
            return SystemFlow.AdvanceWhenCallStackEmpty();
        }

        return false;
    }

    internal void InvokeSharpPlugin(CallFrame caller, Instruction insn)
    {
        string methodName = (uint)insn.Immediate < (uint)Module.StringConstants.Length
            ? Module.StringConstants[insn.Immediate]
            : caller.StrRegisters[insn.A];

        if (SharpPluginHost is null)
        {
            throw new NotSupportedException($"No external CALLSHARP plugin host registered for method '{methodName}'.");
        }

        var w = new VmBuiltinExecutor.CallWindow(this, caller, insn);
        var args = new SharpPluginArgument[w.Count];
        for (int i = 0; i < w.Count; i++)
        {
            CallArgTag tag = w.GetTag(i);
            args[i] = tag == CallArgTag.Str
                ? new SharpPluginArgument(IsString: true, IntValue: 0L, StrValue: w.GetStr(i))
                : new SharpPluginArgument(IsString: false, IntValue: w.GetInt(i), StrValue: string.Empty);
        }

        SharpPluginHost.Invoke(methodName, args);
    }
}
