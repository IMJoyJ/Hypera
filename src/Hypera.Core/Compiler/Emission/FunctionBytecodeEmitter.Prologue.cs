using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    public void EmitPrologueInitializers()
    {
        _module.MarkSourceLocation(_fn.HeaderSpan.FileId, _fn.HeaderSpan.StartLine);

        foreach (ResolvedVariable priv in _fn.PrivateVariables.Values)
        {
            if (priv.Scope != VariableScopeKind.FunctionDynamic)
            {
                continue;
            }

            bool hasRuntimeInits = !priv.RuntimeInitExprs.IsDefaultOrEmpty;
            bool hasDeferredInits = !priv.DeferredRuntimeInits.IsDefaultOrEmpty;
            if (priv.ValueKind is VariableValueKind.Int or VariableValueKind.Real && (priv.DefaultIntValues.Length > 0 || hasRuntimeInits || hasDeferredInits))
            {
                var mark = MarkTempRegs();
                ushort valReg = AllocateIntReg();
                ushort idxReg = AllocateIntReg();
                int localSlot = _localSlotMap[priv];
                int count = Math.Max(
                    priv.DefaultIntValues.Length,
                    Math.Max(
                        hasRuntimeInits ? priv.RuntimeInitExprs.Length : 0,
                        hasDeferredInits ? priv.DeferredRuntimeInits.Length : 0));
                for (int i = 0; i < count; i++)
                {
                    if (IsDynamicElementBoundByFormalParam(priv, i))
                    {
                        continue;
                    }

                    ExprNode? runtimeExpr = ResolveDynamicInitExpr(priv, i, hasRuntimeInits, hasDeferredInits);
                    if (runtimeExpr is not null)
                    {
                        if (runtimeExpr.Span.FileId >= 0 && runtimeExpr.Span.StartLine > 0)
                        {
                            _module.MarkSourceLocation(runtimeExpr.Span.FileId, runtimeExpr.Span.StartLine);
                        }

                        EmitIntExprInto(runtimeExpr, valReg);
                        EmitLoadIntLiteral(idxReg, i);
                        _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, valReg, idxReg, localSlot, aux: (ushort)VariableSlotOrigin.FrameLocal));
                    }
                    else if (i < priv.DefaultIntValues.Length && priv.DefaultIntValues[i] != 0)
                    {
                        EmitLoadIntLiteral(valReg, priv.DefaultIntValues[i]);
                        EmitLoadIntLiteral(idxReg, i);
                        _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, valReg, idxReg, localSlot, aux: (ushort)VariableSlotOrigin.FrameLocal));
                    }
                }

                ReleaseTempRegs(mark);
            }
            else if (priv.ValueKind == VariableValueKind.Str && (priv.DefaultStrValues.Length > 0 || hasRuntimeInits || hasDeferredInits))
            {
                var mark = MarkTempRegs();
                ushort valReg = AllocateStrReg();
                ushort idxReg = AllocateIntReg();
                int localSlot = _localSlotMap[priv];
                int count = Math.Max(
                    priv.DefaultStrValues.Length,
                    Math.Max(
                        hasRuntimeInits ? priv.RuntimeInitExprs.Length : 0,
                        hasDeferredInits ? priv.DeferredRuntimeInits.Length : 0));
                for (int i = 0; i < count; i++)
                {
                    if (IsDynamicElementBoundByFormalParam(priv, i))
                    {
                        continue;
                    }

                    ExprNode? runtimeExpr = ResolveDynamicInitExpr(priv, i, hasRuntimeInits, hasDeferredInits);
                    if (runtimeExpr is not null)
                    {
                        if (runtimeExpr.Span.FileId >= 0 && runtimeExpr.Span.StartLine > 0)
                        {
                            _module.MarkSourceLocation(runtimeExpr.Span.FileId, runtimeExpr.Span.StartLine);
                        }

                        EmitStrExprInto(runtimeExpr, valReg);
                        EmitLoadIntLiteral(idxReg, i);
                        _module.Emit(Instruction.Reg2(OpCode.StoreStaticStr1D, valReg, idxReg, localSlot, aux: (ushort)VariableSlotOrigin.FrameLocal));
                    }
                    else if (i < priv.DefaultStrValues.Length && !string.IsNullOrEmpty(priv.DefaultStrValues[i]))
                    {
                        EmitLoadStrLiteral(valReg, priv.DefaultStrValues[i]);
                        EmitLoadIntLiteral(idxReg, i);
                        _module.Emit(Instruction.Reg2(OpCode.StoreStaticStr1D, valReg, idxReg, localSlot, aux: (ushort)VariableSlotOrigin.FrameLocal));
                    }
                }

                ReleaseTempRegs(mark);
            }
        }
    }

    private bool IsDynamicElementBoundByFormalParam(ResolvedVariable priv, int flatIndex)
    {
        for (int i = 0; i < _fn.Parameters.Count; i++)
        {
            ParsedFunctionParameter p = _fn.Parameters[i];
            if (!ReferenceEquals(p.TargetVariable.Variable, priv) || p.TargetVariable.Variable.IsByRef)
            {
                continue;
            }

            long boundFlat = p.TargetVariable.Subscripts switch
            {
                [] => 0L,
                [IntLiteralExpr s0] => s0.Value,
                _ => -1L,
            };

            if (boundFlat == flatIndex)
            {
                return true;
            }
        }

        return false;
    }

    private ExprNode? ResolveDynamicInitExpr(
        ResolvedVariable priv,
        int index,
        bool hasRuntimeInits,
        bool hasDeferredInits)
    {
        if (hasRuntimeInits && index < priv.RuntimeInitExprs.Length && priv.RuntimeInitExprs[index] is { } parsed)
        {
            return parsed;
        }

        if (!hasDeferredInits || index >= priv.DeferredRuntimeInits.Length || priv.DeferredRuntimeInits[index] is not { } deferred)
        {
            return null;
        }

        int preErrors = _diagnostics.ErrorCount;
        var ts = new TokenStream(deferred.Tokens, deferred.FallbackSpan);
        ExprNode expr = _exprParser.ParseExpression(
            ts,
            _fn,
            deferred.FilePath,
            _diagnostics,
            stopAtComma: true,
            onUserFunctionReferenced: _onUserFuncReferenced,
            expectedValueKind: priv.ValueKind);

        if (!ts.IsAtEnd)
        {
            string tokText = ts.Current.Text ?? ts.Current.Kind.ToString();
            _diagnostics.ReportError("ERA1405", $"Unexpected token '{tokText}' after initializer expression.", ts.Current.Span, deferred.FilePath, deferred.RawLineText, [tokText]);
        }

        if (expr.ValueKind != priv.ValueKind)
        {
            if (_module.Symbols.Options.SkiaRealNumericProfile)
            {
                if (priv.ValueKind == VariableValueKind.Real && expr.ValueKind == VariableValueKind.Int)
                {
                    return ExpressionParser.PromoteToReal(expr);
                }

                if (priv.ValueKind == VariableValueKind.Int && expr.ValueKind == VariableValueKind.Real)
                {
                    return ExpressionParser.TruncateToInt(expr);
                }
            }

            if (_diagnostics.ErrorCount == preErrors)
            {
                bool isStr = priv.ValueKind == VariableValueKind.Str;
                _diagnostics.ReportError(
                    "ERA1521",
                    isStr
                        ? $"#DIMS initializer must be a string expression (got {expr.ValueKind})."
                        : priv.ValueKind == VariableValueKind.Real
                            ? $"#DIMF initializer must be a numeric expression (got {expr.ValueKind})."
                            : $"#DIM initializer must be an integer expression (got {expr.ValueKind}).",
                    expr.Span == default ? deferred.FallbackSpan : expr.Span,
                    deferred.FilePath,
                    deferred.RawLineText,
                    [],
                    isStr ? "diag.erh.ERA1521.str" : "diag.erh.ERA1521.int");
            }

            return null;
        }

        return expr;
    }
}
