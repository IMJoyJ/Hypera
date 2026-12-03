using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    public long GetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{variableExpression}' is not a numeric variable.");
        }

        long raw;
        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarInt:
                    raw = fastVars.GetInt0D(cached.SlotId);
                    return cached.ValueKind == VariableValueKind.Real
                        ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                        : raw;

                case DynamicVarFastKind.Global1DConstInt:
                    raw = fastVars.GetInt1D(cached.SlotId, cached.ConstIndex0);
                    return cached.ValueKind == VariableValueKind.Real
                        ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                        : raw;

                case DynamicVarFastKind.Global1DLocalIntSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        raw = fastVars.GetInt1D(cached.SlotId, arr[0]);
                        return cached.ValueKind == VariableValueKind.Real
                            ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                            : raw;
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticIntSub:
                    raw = fastVars.GetInt1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex));
                    return cached.ValueKind == VariableValueKind.Real
                        ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                        : raw;
            }
        }

        raw = ReadVariableInt(cached.Ast, engine, activeFrame);
        return cached.ValueKind == VariableValueKind.Real
            ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
            : raw;
    }

    public string GetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{variableExpression}' is not a string variable.");
        }

        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarStr:
                    return fastVars.GetStr0D(cached.SlotId);

                case DynamicVarFastKind.Global1DConstStr:
                    return fastVars.GetStr1D(cached.SlotId, cached.ConstIndex0);

                case DynamicVarFastKind.Global1DLocalStrSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        return fastVars.GetStr1D(cached.SlotId, arr[0]);
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticStrSub:
                    return fastVars.GetStr1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex));
            }
        }

        return ReadVariableStr(cached.Ast, engine, activeFrame);
    }

    public void SetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, long value)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.IsReadOnly)
        {
            throw new InvalidOperationException($"Variable '{cached.Ast.Variable.Name}' is read-only/constant and cannot be modified.");
        }

        if (cached.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{variableExpression}' is not a numeric variable.");
        }

        long stored = cached.ValueKind == VariableValueKind.Real
            ? BitConverter.DoubleToInt64Bits((double)value)
            : value;
        WriteCachedNumericVariable(cached, stored, engine, activeFrame);
    }

    public void SetVariableReal(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, double value)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.IsReadOnly)
        {
            throw new InvalidOperationException($"Variable '{cached.Ast.Variable.Name}' is read-only/constant and cannot be modified.");
        }

        if (cached.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{variableExpression}' is not a numeric variable.");
        }

        long stored = cached.ValueKind == VariableValueKind.Real
            ? BitConverter.DoubleToInt64Bits(value)
            : ExpressionParser.TruncateDoubleToInt64(value);
        WriteCachedNumericVariable(cached, stored, engine, activeFrame);
    }

    private void WriteCachedNumericVariable(CachedDynamicVarAccess cached, long rawBits, EmueraEngine engine, CallFrame? activeFrame)
    {
        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarInt:
                    fastVars.SetInt0D(cached.SlotId, rawBits);
                    return;

                case DynamicVarFastKind.Global1DConstInt:
                    fastVars.SetInt1D(cached.SlotId, cached.ConstIndex0, rawBits);
                    return;

                case DynamicVarFastKind.Global1DLocalIntSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        fastVars.SetInt1D(cached.SlotId, arr[0], rawBits);
                        return;
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticIntSub:
                    fastVars.SetInt1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex), rawBits);
                    return;
            }
        }

        WriteVariableInt(cached.Ast, rawBits, engine, activeFrame);
    }

    public void SetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, string value)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.IsReadOnly)
        {
            throw new InvalidOperationException($"Variable '{cached.Ast.Variable.Name}' is read-only/constant and cannot be modified.");
        }

        if (cached.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException($"Variable '{variableExpression}' is not a string variable.");
        }

        string safeValue = value ?? string.Empty;
        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarStr:
                    fastVars.SetStr0D(cached.SlotId, safeValue);
                    return;

                case DynamicVarFastKind.Global1DConstStr:
                    fastVars.SetStr1D(cached.SlotId, cached.ConstIndex0, safeValue);
                    return;

                case DynamicVarFastKind.Global1DLocalStrSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        fastVars.SetStr1D(cached.SlotId, arr[0], safeValue);
                        return;
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticStrSub:
                    fastVars.SetStr1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex), safeValue);
                    return;
            }
        }

        WriteVariableStr(cached.Ast, safeValue, engine, activeFrame);
    }

    public long VariableExists(EmueraEngine engine, CallFrame? activeFrame, string variableName)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return 0L;
        }

        string trimmed = variableName.Trim();
        if (trimmed.Contains(':'))
        {
            return 0L;
        }

        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        string? explicitFunc = null;
        int atIdx = trimmed.IndexOf('@');
        if (atIdx > 0)
        {
            explicitFunc = trimmed[(atIdx + 1)..].Trim();
            trimmed = trimmed[..atIdx].Trim();
        }

        if (_symbols.TryResolveVariable(trimmed, explicitFunc, fnSym, out ResolvedVariable? resolved) && resolved is not null)
        {
            return resolved.ValueKind == VariableValueKind.Str ? 2L : 1L;
        }

        return DefaultRuntimeDynamicEvaluator.Instance.VariableExists(engine, activeFrame, variableName);
    }

    public long VariableCellExists(EmueraEngine engine, CallFrame? activeFrame, string variableCellExpression, long flag)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (flag == 0L)
        {
            return VariableExists(engine, activeFrame, variableCellExpression);
        }

        if (string.IsNullOrWhiteSpace(variableCellExpression))
        {
            return 0L;
        }

        try
        {
            UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
            var diagnostics = new DiagnosticBag();
            var span = new SourceSpan(0, 1, 1, 1, variableCellExpression.Length);
            ImmutableArray<ErbToken> tokens = _lexer.Tokenize(variableCellExpression, 0, "<existvar>", 1, 1, diagnostics, LexModeFlags.None);
            if (diagnostics.HasErrors)
            {
                return 0L;
            }

            var stream = new TokenStream(tokens, span);
            VariableAccessExpr? va = _exprParser.ParseVariableLValue(stream, fnSym, "<existvar>", diagnostics, requireWritable: false);
            if (diagnostics.HasErrors || va is null || !stream.IsAtEnd)
            {
                return 0L;
            }

            Span<long> subs = stackalloc long[3];
            int subCount = EvalSubscripts(va.Subscripts, subs, engine, activeFrame);
            ResolvedVariable v = va.Variable;

            if (v.Scope == VariableScopeKind.Constant)
            {
                int d0 = v.Dimensions.Length >= 1 ? Math.Max(1, v.Dimensions[0]) : 1;
                int d1 = v.Dimensions.Length >= 2 ? Math.Max(1, v.Dimensions[1]) : 1;
                int d2 = v.Dimensions.Length >= 3 ? Math.Max(1, v.Dimensions[2]) : 1;
                return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                    v.ArrayRank, d0, d1, d2, subCount,
                    subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
            }

            if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference)
            {
                if (activeFrame is null
                    || !activeFrame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
                    || local is null)
                {
                    return 0L;
                }

                if (v.Scope == VariableScopeKind.Reference && !local.IsBoundRef)
                {
                    return 0L;
                }

                return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                    local.Rank, local.Dim0, local.Dim1, local.Dim2, subCount,
                    subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
            }

            VariableStore store = engine.RequireVariableStore();
            if (v.IsCharaData)
            {
                CharacterStore chars = store.Characters;
                if (!chars.TryGetSchema(v.SlotId, out CharacterSlotSchema? schema) || schema is null)
                {
                    return 0L;
                }

                long charaIdx = subCount >= 1 ? subs[0] : store.Target;
                if ((ulong)charaIdx >= (ulong)chars.Count)
                {
                    return 0L;
                }

                int remCount = Math.Max(0, subCount - 1);
                return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                    schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2, remCount,
                    remCount >= 1 ? subs[1] : 0, remCount >= 2 ? subs[2] : 0, 0) ? 1L : 0L;
            }

            VariableSlotStorage? slot = store.TryGetSlot(v.SlotId);
            if (slot is null)
            {
                return 0L;
            }

            return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                slot.Rank, slot.Dim0, slot.Dim1, slot.Dim2, subCount,
                subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private CachedDynamicVarAccess GetOrParseDynamicVariableAccess(string variableExpression, CallFrame? activeFrame)
    {
        var key = new DynamicVarCacheKey(activeFrame?.FunctionId ?? -1, variableExpression);
        if (_dynamicVarCache.TryGetValue(key, out CachedDynamicVarAccess? cached))
        {
            return cached;
        }

        VariableAccessExpr va = ParseDynamicVariableAccess(variableExpression, activeFrame, requireWritable: false);
        CachedDynamicVarAccess entry = BuildCachedDynamicVarAccess(va, activeFrame);

        if (_dynamicVarCache.Count >= MaxDynamicVarCacheEntries)
        {
            _dynamicVarCache.Clear();
        }

        _dynamicVarCache[key] = entry;
        return entry;
    }

    private CachedDynamicVarAccess BuildCachedDynamicVarAccess(VariableAccessExpr va, CallFrame? activeFrame)
    {
        ResolvedVariable v = va.Variable;
        bool isReadOnly = v.IsConst || v.IsReadOnly;
        DynamicVarFastKind fastKind = DynamicVarFastKind.GeneralAst;
        long constIndex0 = 0;
        int subSlotIndex = -1;

        bool isDirectGlobalOrFuncStatic =
            !v.IsCharaData
            && v.SlotId >= 0
            && v.ArrayRank <= 1
            && v.Scope is VariableScopeKind.BuiltinStatic or VariableScopeKind.GlobalDim or VariableScopeKind.GlobalDimSavedata or VariableScopeKind.FunctionStatic;

        if (isDirectGlobalOrFuncStatic)
        {
            bool isStr = v.ValueKind == VariableValueKind.Str;
            if (va.Subscripts.Length == 0)
            {
                fastKind = isStr ? DynamicVarFastKind.GlobalScalarStr : DynamicVarFastKind.GlobalScalarInt;
            }
            else if (va.Subscripts.Length == 1)
            {
                ExprNode sub = va.Subscripts[0];
                if (sub is IntLiteralExpr lit)
                {
                    fastKind = isStr ? DynamicVarFastKind.Global1DConstStr : DynamicVarFastKind.Global1DConstInt;
                    constIndex0 = lit.Value;
                }
                else if (sub is VariableAccessExpr subVa && subVa.Subscripts.Length == 0 && subVa.ValueKind == VariableValueKind.Int)
                {
                    ResolvedVariable sv = subVa.Variable;
                    if (sv.Scope == VariableScopeKind.FunctionDynamic && activeFrame is not null)
                    {
                        StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        FrameLocalStorage[] locals = activeFrame.LocalSlots;
                        for (int i = 0; i < locals.Length; i++)
                        {
                            FrameLocalStorage loc = locals[i];
                            if (loc.Scope == VariableScopeKind.FunctionDynamic
                                && loc.ValueKind == VariableValueKind.Int
                                && loc.Offset == 0
                                && loc.IntArray is { Length: > 0 }
                                && string.Equals(loc.Name, sv.Name, cmp))
                            {
                                fastKind = isStr ? DynamicVarFastKind.Global1DLocalStrSub : DynamicVarFastKind.Global1DLocalIntSub;
                                subSlotIndex = i;
                                break;
                            }
                        }
                    }
                    else if (!sv.IsCharaData
                             && sv.SlotId >= 0
                             && sv.ArrayRank <= 1
                             && sv.Scope is VariableScopeKind.BuiltinStatic or VariableScopeKind.GlobalDim or VariableScopeKind.GlobalDimSavedata or VariableScopeKind.FunctionStatic)
                    {
                        fastKind = isStr ? DynamicVarFastKind.Global1DStaticStrSub : DynamicVarFastKind.Global1DStaticIntSub;
                        subSlotIndex = sv.SlotId;
                    }
                }
            }
        }

        return new CachedDynamicVarAccess
        {
            Ast = va,
            FastKind = fastKind,
            ValueKind = va.ValueKind,
            IsReadOnly = isReadOnly,
            SlotId = v.SlotId,
            ConstIndex0 = constIndex0,
            SubscriptSlotIndex = subSlotIndex,
        };
    }

    private VariableAccessExpr ParseDynamicVariableAccess(string variableExpression, CallFrame? activeFrame, bool requireWritable)
    {
        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        var diagnostics = new DiagnosticBag();
        var span = new SourceSpan(0, 1, 1, 1, Math.Max(1, variableExpression.Length));
        ImmutableArray<ErbToken> tokens = _lexer.Tokenize(variableExpression, 0, "<dynamic-var>", 1, 1, diagnostics, LexModeFlags.None);
        var stream = new TokenStream(tokens, span);

        VariableAccessExpr? va = _exprParser.ParseVariableLValue(stream, fnSym, "<dynamic-var>", diagnostics, requireWritable: requireWritable);
        if (!stream.IsAtEnd)
        {
            string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
            diagnostics.ReportError("ERA1903", $"Unexpected token '{tok}' in variable designator '{variableExpression}'.", stream.Current.Span, "<dynamic-var>", null, [tok, variableExpression]);
        }

        diagnostics.ThrowIfErrors();
        return va ?? throw new KeyNotFoundException($"Unknown variable '{variableExpression}'.");
    }
}
