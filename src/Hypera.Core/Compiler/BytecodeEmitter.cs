using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Emits flat 16-byte register VM instructions for a single <see cref="UserFunctionSymbol"/>,
/// lowering expressions, <c>StrForm</c> templates, control flow, superinstruction loops, and unstructured <c>$label</c> jumps.
/// </summary>
internal sealed partial class FunctionBytecodeEmitter
{
    private readonly ModuleEmitBuilder _module;
    private readonly UserFunctionSymbol _fn;
    private readonly ErbLexer _lexer;
    private readonly ExpressionParser _exprParser;
    private readonly DiagnosticBag _diagnostics;
    private readonly Action<UserFunctionSymbol>? _onUserFuncReferenced;

    private readonly Dictionary<ResolvedVariable, int> _localSlotMap = [];
    private readonly List<VariableSlotDescriptor> _localDescriptors = [];

    private ushort _nextIntReg;
    private ushort _maxIntReg;
    private ushort _nextStrReg;
    private ushort _maxStrReg;
    private ushort _strFormDepth;

    private readonly Dictionary<string, int> _resolvedLabelPcs;
    private readonly List<PendingLabelJump> _pendingLabelJumps = [];

    public FunctionBytecodeEmitter(
        ModuleEmitBuilder module,
        UserFunctionSymbol fn,
        ErbLexer lexer,
        ExpressionParser exprParser,
        DiagnosticBag diagnostics,
        Action<UserFunctionSymbol>? onUserFuncReferenced = null)
    {
        _module = module;
        _fn = fn;
        _lexer = lexer;
        _exprParser = exprParser;
        _diagnostics = diagnostics;
        _onUserFuncReferenced = onUserFuncReferenced;
        _resolvedLabelPcs = new Dictionary<string, int>(module.Symbols.IdentifierComparer);
    }

    public IReadOnlyList<VariableSlotDescriptor> LocalDescriptors => _localDescriptors;
    public IReadOnlyDictionary<ResolvedVariable, int> LocalSlotMap => _localSlotMap;

    public ushort AllocateIntReg()
    {
        ushort reg = _nextIntReg++;
        if (_nextIntReg > _maxIntReg)
        {
            _maxIntReg = _nextIntReg;
        }

        return reg;
    }

    public ushort AllocateContiguousIntRegs(int count)
    {
        ushort baseReg = _nextIntReg;
        _nextIntReg = checked((ushort)(_nextIntReg + count));
        if (_nextIntReg > _maxIntReg)
        {
            _maxIntReg = _nextIntReg;
        }

        return baseReg;
    }

    public ushort AllocateStrReg()
    {
        ushort reg = _nextStrReg++;
        if (_nextStrReg > _maxStrReg)
        {
            _maxStrReg = _nextStrReg;
        }

        return reg;
    }

    public ushort AllocateContiguousStrRegs(int count)
    {
        ushort baseReg = _nextStrReg;
        _nextStrReg = checked((ushort)(_nextStrReg + count));
        if (_nextStrReg > _maxStrReg)
        {
            _maxStrReg = _nextStrReg;
        }

        return baseReg;
    }

    public (ushort IntMark, ushort StrMark) MarkTempRegs() => (_nextIntReg, _nextStrReg);

    public void ReleaseTempRegs((ushort IntMark, ushort StrMark) mark)
    {
        _nextIntReg = mark.IntMark;
        _nextStrReg = mark.StrMark;
    }

    public void AssignFrameLocalSlots()
    {
        // Frame-scoped slots (FunctionDynamic + Reference) come first at indices 0..K-1 so LocalSlotIndex == descriptor index!
        foreach (ResolvedVariable priv in _fn.PrivateVariables.Values)
        {
            if (priv.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference)
            {
                int localIdx = _localDescriptors.Count;
                priv.SlotId = localIdx;
                _localSlotMap[priv] = localIdx;
                _localDescriptors.Add(new VariableSlotDescriptor(
                    SlotId: localIdx,
                    Name: priv.Name,
                    ValueKind: priv.ValueKind,
                    Scope: priv.Scope,
                    Dimensions: priv.Dimensions,
                    IsCharaData: false,
                    IsSavedata: false,
                    IsGlobal: false,
                    IsConst: false));
            }
        }

        // Also record FunctionStatic private variables in LocalVariables for debugger / dynamic introspection
        foreach (ResolvedVariable priv in _fn.PrivateVariables.Values)
        {
            if (priv.Scope is VariableScopeKind.FunctionStatic or VariableScopeKind.Constant)
            {
                _localDescriptors.Add(new VariableSlotDescriptor(
                    SlotId: priv.SlotId,
                    Name: priv.Name,
                    ValueKind: priv.ValueKind,
                    Scope: priv.Scope,
                    Dimensions: priv.Dimensions,
                    IsConst: priv.IsConst,
                    DefaultIntValues: priv.DefaultIntValues,
                    DefaultStrValues: priv.DefaultStrValues));
            }
        }
    }

    public void RecordLabelPc(string labelName)
    {
        _resolvedLabelPcs[labelName] = _module.CurrentPc;
    }

    public int PendingLabelJumpCount => _pendingLabelJumps.Count;

    public void TruncatePendingLabelJumps(int count)
    {
        if (count >= 0 && count < _pendingLabelJumps.Count)
        {
            _pendingLabelJumps.RemoveRange(count, _pendingLabelJumps.Count - count);
        }
    }

    public void EmitLabelJump(string labelName, bool isTry, bool isTryC, int catchTargetPatchGroup, SourceSpan span)
    {
        int jmpIdx = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
        _pendingLabelJumps.Add(new PendingLabelJump(jmpIdx, labelName, isTry, isTryC, catchTargetPatchGroup, span));
    }

    public void ResolvePendingLabelJumps(IReadOnlyDictionary<int, int> catchGroupTargetPcs)
    {
        int skipTrapsJump = -1;
        foreach (PendingLabelJump p in _pendingLabelJumps)
        {
            if (_resolvedLabelPcs.TryGetValue(p.LabelName, out int targetPc))
            {
                _module.PatchImmediate(p.InstructionIndex, targetPc);
                continue;
            }

            if (!p.IsTry)
            {
                string msg = $"Undefined label '${p.LabelName}' in function '@{_fn.Name}'.";
                if (_module.Symbols.Options.CompatiErrorLine)
                {
                    _diagnostics.ReportWarning(
                        "ERA1601",
                        msg,
                        p.Span,
                        _fn.FilePath,
                        null,
                        [p.LabelName, _fn.Name]);
                    if (skipTrapsJump < 0)
                    {
                        skipTrapsJump = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                    }

                    int trapPc = _module.CurrentPc;
                    EmitBuiltinInstruction(BuiltinInstructionKind.THROW, [new StrLiteralExpr(msg, p.Span)]);
                    _module.PatchImmediate(p.InstructionIndex, trapPc);
                    continue;
                }

                _diagnostics.ReportError(
                    "ERA1601",
                    msg,
                    p.Span,
                    _fn.FilePath,
                    null,
                    [p.LabelName, _fn.Name]);
                continue;
            }

            if (p.IsTryC && catchGroupTargetPcs.TryGetValue(p.CatchGroupId, out int catchPc))
            {
                _module.PatchImmediate(p.InstructionIndex, catchPc);
            }
            else
            {
                // TRYGOTO to missing label: jump to the very next instruction (acts as no-op)
                _module.PatchImmediate(p.InstructionIndex, p.InstructionIndex + 1);
            }
        }

        if (skipTrapsJump >= 0)
        {
            _module.PatchImmediate(skipTrapsJump, _module.CurrentPc);
        }
    }

    public FunctionDescriptor FinalizeFunctionDescriptor()
    {
        // Always emit a dedicated epilogue Return instruction at the end of the function.
        // Even when the physically last emitted instruction is Return* (e.g. a trailing
        // `SIF cond` / `IF` / `SELECTCASE` branch ending in `RETURN`/`RETURNF`, or a trailing `$LABEL`),
        // branch false/exit targets are patched to `_module.CurrentPc` and would otherwise
        // fall through into the next function's instructions in the flat bytecode array.
        if (_fn.IsMethod)
        {
            if (_fn.MethodReturnKind == VariableValueKind.Str)
            {
                ushort r = AllocateStrReg();
                EmitLoadStrLiteral(r, string.Empty);
                _module.Emit(Instruction.Reg1(OpCode.ReturnStr, r));
            }
            else
            {
                ushort r = AllocateIntReg();
                EmitLoadIntLiteral(r, 0);
                _module.Emit(Instruction.Reg1(OpCode.ReturnInt, r));
            }
        }
        else
        {
            _module.Emit(Instruction.Simple(OpCode.ReturnVoid));
        }

        _fn.InstructionCount = _module.CurrentPc - _fn.EntryPc;
        _fn.IntRegisterCount = Math.Max((ushort)1, _maxIntReg);
        _fn.StrRegisterCount = Math.Max((ushort)1, _maxStrReg);

        var paramDescriptors = new List<FunctionParameterDescriptor>(_fn.Parameters.Count);
        foreach (ParsedFunctionParameter p in _fn.Parameters)
        {
            ResolvedVariable v = p.TargetVariable.Variable;
            string paramName = v.Name;
            if (!v.IsByRef && p.TargetVariable.Subscripts.Length > 0)
            {
                bool isDynamicScalarZero = v.Scope == VariableScopeKind.FunctionDynamic
                    && v.Dimensions.Length <= 1
                    && (v.Dimensions.Length == 0 || v.Dimensions[0] <= 1)
                    && p.TargetVariable.Subscripts is [IntLiteralExpr { Value: 0 }];

                if (!isDynamicScalarZero)
                {
                    paramName = p.TargetVariable.Subscripts switch
                    {
                        [IntLiteralExpr s0] => $"{v.Name}:{s0.Value}",
                        [IntLiteralExpr s0, IntLiteralExpr s1] => $"{v.Name}:{s0.Value}:{s1.Value}",
                        [IntLiteralExpr s0, IntLiteralExpr s1, IntLiteralExpr s2] => $"{v.Name}:{s0.Value}:{s1.Value}:{s2.Value}",
                        _ => v.Name,
                    };
                }
            }

            int slotOrReg = _localSlotMap.TryGetValue(v, out int localIdx)
                ? localIdx
                : v.SlotId;

            paramDescriptors.Add(new FunctionParameterDescriptor(
                Name: paramName,
                ValueKind: v.ValueKind,
                IsByRef: v.IsByRef,
                RegisterOrSlotIndex: slotOrReg,
                HasDefaultValue: p.HasExplicitDefault,
                DefaultIntValue: p.DefaultIntValue,
                DefaultStrValue: v.ValueKind == VariableValueKind.Str ? p.DefaultStrValue : null));
        }

        return new FunctionDescriptor(
            FunctionId: _fn.FunctionId,
            Name: _fn.Name,
            EntryPc: _fn.EntryPc,
            InstructionCount: _fn.InstructionCount,
            IntRegisterCount: _fn.IntRegisterCount,
            StrRegisterCount: _fn.StrRegisterCount,
            IsMethodFunction: _fn.IsMethod,
            MethodReturnKind: _fn.MethodReturnKind,
            EventFlags: _fn.EventFlags,
            Parameters: [.. paramDescriptors],
            LocalVariables: [.. _localDescriptors]);
    }

    private readonly record struct PendingLabelJump(
        int InstructionIndex,
        string LabelName,
        bool IsTry,
        bool IsTryC,
        int CatchGroupId,
        SourceSpan Span);
}
