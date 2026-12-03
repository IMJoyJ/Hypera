using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        // --- TIMES, POWER, SWAP, BIT, REF, VARSET, ARRAY, CHARA, SAVE ---

        private void CompileScopedVarRuntimeInit(bool isString, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            ReadOnlySpan<char> cleanArg = StripComment(argSpan);
            int eqIdx = FindTopLevelEquals(cleanArg);
            ReadOnlySpan<char> lhs = eqIdx >= 0 ? cleanArg[..eqIdx].Trim() : cleanArg.Trim();
            List<string> lhsParts = SplitTopLevelCommas(lhs);
            string varName = lhsParts.Count > 0 ? lhsParts[0].Trim() : string.Empty;
            if (!_fn.PrivateVariables.TryGetValue(varName, out ResolvedVariable? priv))
            {
                return;
            }

            int dim0 = priv.Dimensions.Length > 0 ? priv.Dimensions[0] : 1;
            bool isArray = priv.Dimensions.Length > 1 || dim0 > 1;

            if (eqIdx < 0)
            {
                if (!isArray)
                {
                    var targetVa = new VariableAccessExpr(priv, [new IntLiteralExpr(0, lineSpan)], IsBareArrayReference: false, lineSpan);
                    var mark = _emitter.MarkTempRegs();
                    if (isString)
                    {
                        ushort sr = _emitter.AllocateStrReg();
                        _emitter.EmitLoadStrLiteral(sr, string.Empty);
                        _emitter.EmitVariableStoreStr(targetVa, sr);
                    }
                    else
                    {
                        ushort ir = _emitter.AllocateIntReg();
                        _emitter.EmitLoadIntLiteral(ir, 0L);
                        _emitter.EmitVariableStoreInt(targetVa, ir);
                    }

                    _emitter.ReleaseTempRegs(mark);
                }
                else
                {
                    var bareArr = new VariableAccessExpr(priv, [], IsBareArrayReference: true, lineSpan);
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.VARSET, [bareArr], static idx => idx == 0);
                }

                return;
            }

            ReadOnlySpan<char> afterEq = cleanArg[(eqIdx + 1)..];
            ReadOnlySpan<char> rhsSpan = afterEq.Trim();
            int leadRhsWs = afterEq.Length - afterEq.TrimStart().Length;
            int rhsCol = argCol + eqIdx + 1 + leadRhsWs;
            string kind = isString ? "VARS" : "VARI";

            if (rhsSpan.IsEmpty)
            {
                _diagnostics.ReportError("ERA1558", $"Missing initializer expression in '{kind} {varName}'.", lineSpan, _fn.FilePath, null, [varName]);
                return;
            }

            if (priv.ArrayRank > 1)
            {
                _diagnostics.ReportError("ERA1522", $"Multi-dimensional {kind} variable '{varName}' does not support initializer lists.", lineSpan, _fn.FilePath, null, [varName, kind]);
                return;
            }

            TokenStream ts = MakeStream(rhsSpan.ToString(), line, rhsCol, lineSpan);
            VariableValueKind expectedKind = isString ? VariableValueKind.Str : VariableValueKind.Int;
            ImmutableArray<ExprNode?> items = _exprParser.ParseArgumentList(
                ts,
                closingDelimiter: null,
                _fn,
                _fn.FilePath,
                _diagnostics,
                expectedValueKind: expectedKind);

            if (items.Length == 0)
            {
                _diagnostics.ReportError("ERA1558", $"Missing initializer expression in '{kind} {varName}'.", lineSpan, _fn.FilePath, null, [varName]);
                return;
            }

            if (items.Length > dim0)
            {
                _diagnostics.ReportError(
                    "ERA1522",
                    $"Initializer list for {kind} '{varName}' has {items.Length} elements, exceeding array size {dim0}.",
                    lineSpan,
                    _fn.FilePath,
                    null,
                    [items.Length.ToString(CultureInfo.InvariantCulture), kind]);
                return;
            }

            var coercedItems = new ExprNode[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                ExprNode? item = items[i];
                if (item is null)
                {
                    _diagnostics.ReportError("ERA1520", $"Cannot omit initializer element #{i + 1} in {kind} '{varName}'.", lineSpan, _fn.FilePath, null, [varName, kind]);
                    return;
                }

                ExpressionParser.EnsureValueExpression(item, _fn.FilePath, _diagnostics);
                if (!isString && item.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
                {
                    item = ExpressionParser.TruncateToInt(item);
                }

                if (item.ValueKind != expectedKind)
                {
                    if (isString)
                    {
                        _diagnostics.ReportError("ERA1402", "Expected a string expression, but got an integer expression.", item.Span, _fn.FilePath);
                    }
                    else
                    {
                        _diagnostics.ReportError("ERA1401", "Expected an integer expression, but got a string expression.", item.Span, _fn.FilePath);
                    }

                    return;
                }

                coercedItems[i] = item;
            }

            var m = _emitter.MarkTempRegs();
            if (isString)
            {
                ushort baseReg = _emitter.AllocateContiguousStrRegs(coercedItems.Length);
                for (int i = 0; i < coercedItems.Length; i++)
                {
                    _emitter.EmitStrExprInto(coercedItems[i], (ushort)(baseReg + i));
                }

                for (int i = 0; i < coercedItems.Length; i++)
                {
                    var elemVa = new VariableAccessExpr(priv, [new IntLiteralExpr(i, lineSpan)], IsBareArrayReference: false, lineSpan);
                    _emitter.EmitVariableStoreStr(elemVa, (ushort)(baseReg + i));
                }
            }
            else
            {
                ushort baseReg = _emitter.AllocateContiguousIntRegs(coercedItems.Length);
                for (int i = 0; i < coercedItems.Length; i++)
                {
                    _emitter.EmitIntExprInto(coercedItems[i], (ushort)(baseReg + i));
                }

                for (int i = 0; i < coercedItems.Length; i++)
                {
                    var elemVa = new VariableAccessExpr(priv, [new IntLiteralExpr(i, lineSpan)], IsBareArrayReference: false, lineSpan);
                    _emitter.EmitVariableStoreInt(elemVa, (ushort)(baseReg + i));
                }
            }

            _emitter.ReleaseTempRegs(m);

            if (items.Length < dim0)
            {
                var bareArr = new VariableAccessExpr(priv, [], IsBareArrayReference: true, lineSpan);
                ExprNode fillDefault = isString ? new StrLiteralExpr(string.Empty, lineSpan) : new IntLiteralExpr(0L, lineSpan);
                _emitter.EmitBuiltinInstruction(
                    BuiltinInstructionKind.VARSET,
                    [bareArr, fillDefault, new IntLiteralExpr(items.Length, lineSpan), new IntLiteralExpr(dim0, lineSpan)],
                    static idx => idx == 0);
            }
        }

        private void CompileTimes(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            ReadOnlySpan<char> cleanArg = StripComment(argSpan);
            int commaIdx = FindTopLevelComma(cleanArg);
            if (commaIdx < 0)
            {
                _diagnostics.ReportError("ERA1580", "'TIMES' expects 'variable, floatLiteral'.", lineSpan, _fn.FilePath);
                return;
            }

            ReadOnlySpan<char> varPart = cleanArg[..commaIdx].Trim();
            ReadOnlySpan<char> floatPart = cleanArg[(commaIdx + 1)..].Trim();

            TokenStream ts = MakeStream(varPart.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? dst = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (dst is null) return;

            if (dst.ValueKind == VariableValueKind.Str
                || (dst.ValueKind == VariableValueKind.Real && !_options.SkiaRealNumericProfile))
            {
                _diagnostics.ReportError("ERA1581", $"'TIMES' target '{dst.Variable.Name}' must be an integer variable.", dst.Span, _fn.FilePath, null, [dst.Variable.Name]);
                return;
            }

            if (!double.TryParse(floatPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double factor))
            {
                string floatStr = floatPart.ToString();
                _diagnostics.ReportError("ERA1582", $"Invalid floating-point literal '{floatStr}' in 'TIMES'.", lineSpan, _fn.FilePath, null, [floatStr]);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            _emitter.EmitSubscriptRegs(dst.Subscripts, out ushort s0, out ushort s1, out ushort s2);
            ushort valReg = _emitter.AllocateIntReg();
            _emitter.EmitResolvedLoadInt(dst.Variable, valReg, dst.Subscripts.Length, s0, s1, s2);
            if (dst.ValueKind == VariableValueKind.Real)
            {
                ushort factorReg = _emitter.AllocateIntReg();
                _emitter.EmitLoadRealLiteral(factorReg, factor);
                _module.Emit(Instruction.Reg3(OpCode.MulReal, valReg, valReg, factorReg));
            }
            else
            {
                int constIdx = _module.InternInt(BitConverter.DoubleToInt64Bits(factor));
                _module.Emit(Instruction.Reg2(OpCode.TimesFloat, valReg, valReg, constIdx, aux: 0));
            }

            _emitter.EmitResolvedStoreInt(dst.Variable, valReg, dst.Subscripts.Length, s0, s1, s2);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompilePower(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? dst = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (dst is null) return;
            if (dst.ValueKind == VariableValueKind.Str
                || (dst.ValueKind == VariableValueKind.Real && !_options.SkiaRealNumericProfile))
            {
                _diagnostics.ReportError("ERA1583", $"'POWER' destination '{dst.Variable.Name}' must be an integer variable.", dst.Span, _fn.FilePath, null, [dst.Variable.Name]);
                return;
            }

            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1584", "Expected ',' after destination variable in 'POWER'.", ts.Current.Span, _fn.FilePath);
                return;
            }

            ExprNode xExpr = _options.SkiaRealNumericProfile
                ? ParseCommaItemRawNumeric(ts, dst.ValueKind)
                : ParseCommaItemInt(ts);
            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1584", "Expected ',' before exponent in 'POWER'.", ts.Current.Span, _fn.FilePath);
                return;
            }

            ExprNode yExpr;
            if (_options.SkiaRealNumericProfile)
            {
                yExpr = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, expectedValueKind: dst.ValueKind);
                ExpressionParser.EnsureValueExpression(yExpr, _fn.FilePath, _diagnostics);
                if (yExpr.ValueKind == VariableValueKind.Str)
                {
                    _diagnostics.ReportError("ERA1401", "Expected a numeric expression.", yExpr.Span, _fn.FilePath);
                    yExpr = new IntLiteralExpr(0, yExpr.Span);
                }
            }
            else
            {
                yExpr = _exprParser.ParseIntExpression(ts, _fn, _fn.FilePath, _diagnostics);
            }

            var mark = _emitter.MarkTempRegs();
            ushort outReg = _emitter.AllocateIntReg();
            if (dst.ValueKind == VariableValueKind.Real || xExpr.ValueKind == VariableValueKind.Real || yExpr.ValueKind == VariableValueKind.Real)
            {
                ushort xReg = _emitter.EmitExprToIntReg(ExpressionParser.PromoteToReal(xExpr));
                ushort yReg = _emitter.EmitExprToIntReg(ExpressionParser.PromoteToReal(yExpr));
                _module.Emit(Instruction.Reg3(OpCode.PowerReal, outReg, xReg, yReg));
                if (dst.ValueKind == VariableValueKind.Int)
                {
                    _module.Emit(Instruction.Reg2(OpCode.RealToInt, outReg, outReg));
                }
            }
            else
            {
                ushort xReg = _emitter.EmitExprToIntReg(xExpr);
                ushort yReg = _emitter.EmitExprToIntReg(yExpr);
                _module.Emit(Instruction.Reg3(OpCode.PowerInt, outReg, xReg, yReg));
            }

            _emitter.EmitVariableStoreInt(dst, outReg);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileSwapVar(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? v1 = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (v1 is null || !ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1585", "'SWAP' expects two writable variables separated by ','.", lineSpan, _fn.FilePath);
                return;
            }

            VariableAccessExpr? v2 = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (v2 is null) return;

            if (v1.ValueKind != v2.ValueKind)
            {
                _diagnostics.ReportError("ERA1586", $"'SWAP' variables '{v1.Variable.Name}' and '{v2.Variable.Name}' must have matching types.", lineSpan, _fn.FilePath, null, [v1.Variable.Name, v2.Variable.Name]);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            _emitter.EmitSubscriptRegs(v1.Subscripts, out ushort a0, out ushort a1, out ushort a2);
            _emitter.EmitSubscriptRegs(v2.Subscripts, out ushort b0, out ushort b1, out ushort b2);

            if (v1.ValueKind == VariableValueKind.Str)
            {
                ushort t1 = _emitter.AllocateStrReg();
                ushort t2 = _emitter.AllocateStrReg();
                _emitter.EmitResolvedLoadStr(v1.Variable, t1, v1.Subscripts.Length, a0, a1, a2);
                _emitter.EmitResolvedLoadStr(v2.Variable, t2, v2.Subscripts.Length, b0, b1, b2);
                _emitter.EmitResolvedStoreStr(v1.Variable, t2, v1.Subscripts.Length, a0, a1, a2);
                _emitter.EmitResolvedStoreStr(v2.Variable, t1, v2.Subscripts.Length, b0, b1, b2);
            }
            else
            {
                ushort t1 = _emitter.AllocateIntReg();
                ushort t2 = _emitter.AllocateIntReg();
                _emitter.EmitResolvedLoadInt(v1.Variable, t1, v1.Subscripts.Length, a0, a1, a2);
                _emitter.EmitResolvedLoadInt(v2.Variable, t2, v2.Subscripts.Length, b0, b1, b2);
                _emitter.EmitResolvedStoreInt(v1.Variable, t2, v1.Subscripts.Length, a0, a1, a2);
                _emitter.EmitResolvedStoreInt(v2.Variable, t1, v2.Subscripts.Length, b0, b1, b2);
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileBitInstruction(BuiltinInstructionKind kind, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? dst = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (dst is null) return;
            if (dst.ValueKind != VariableValueKind.Int)
            {
                _diagnostics.ReportError("ERA1587", $"'{kind}' target '{dst.Variable.Name}' must be an integer variable.", dst.Span, _fn.FilePath, null, [kind.ToString(), dst.Variable.Name]);
                return;
            }

            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1588", $"Expected ',' and bit index after '{dst.Variable.Name}' in '{kind}'.", ts.Current.Span, _fn.FilePath, null, [kind.ToString(), dst.Variable.Name]);
                return;
            }

            var bitExprs = new List<ExprNode>();
            do
            {
                bitExprs.Add(ParseCommaItemInt(ts));
            }
            while (ts.Match(ErbTokenKind.Comma));

            var mark = _emitter.MarkTempRegs();
            _emitter.EmitSubscriptRegs(dst.Subscripts, out ushort s0, out ushort s1, out ushort s2);
            ushort valReg = _emitter.AllocateIntReg();
            ushort oneReg = _emitter.AllocateIntReg();
            ushort maskReg = _emitter.AllocateIntReg();
            _emitter.EmitLoadIntLiteral(oneReg, 1L);

            foreach (ExprNode bExpr in bitExprs)
            {
                ushort bitReg = _emitter.EmitExprToIntReg(bExpr);
                _emitter.EmitResolvedLoadInt(dst.Variable, valReg, dst.Subscripts.Length, s0, s1, s2);
                _module.Emit(Instruction.Reg3(OpCode.ShiftLeft, maskReg, oneReg, bitReg));
                if (kind == BuiltinInstructionKind.SETBIT)
                {
                    _module.Emit(Instruction.Reg3(OpCode.BitOr, valReg, valReg, maskReg));
                }
                else if (kind == BuiltinInstructionKind.CLEARBIT)
                {
                    _module.Emit(Instruction.Reg2(OpCode.BitNot, maskReg, maskReg));
                    _module.Emit(Instruction.Reg3(OpCode.BitAnd, valReg, valReg, maskReg));
                }
                else
                {
                    _module.Emit(Instruction.Reg3(OpCode.BitXor, valReg, valReg, maskReg));
                }

                _emitter.EmitResolvedStoreInt(dst.Variable, valReg, dst.Subscripts.Length, s0, s1, s2);
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileRefInstruction(bool byName, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? refTarget = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics, requireWritable: false);
            if (refTarget is null) return;

            if (!refTarget.Variable.IsByRef || !_emitter.LocalSlotMap.TryGetValue(refTarget.Variable, out int refSlotIdx))
            {
                string refKw = byName ? "REFBYNAME" : "REF";
                _diagnostics.ReportError("ERA1589", $"First argument '{refTarget.Variable.Name}' of '{refKw}' must be a '#DIM(S) REF' variable.", refTarget.Span, _fn.FilePath, null, [refKw, refTarget.Variable.Name]);
                return;
            }

            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1590", $"Expected ',' after '{refTarget.Variable.Name}'.", ts.Current.Span, _fn.FilePath, null, [refTarget.Variable.Name]);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            if (byName)
            {
                ExprNode nameExpr = _exprParser.ParseStrExpression(ts, _fn, _fn.FilePath, _diagnostics);
                ushort nameReg = _emitter.EmitExprToStrReg(nameExpr);
                _module.Emit(Instruction.Reg2(OpCode.BindRefSlot, (ushort)refSlotIdx, nameReg, aux: (ushort)VariableSlotOrigin.DynamicByName));
            }
            else
            {
                VariableAccessExpr? srcVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                if (srcVar is null)
                {
                    _emitter.ReleaseTempRegs(mark);
                    return;
                }

                if (srcVar.ValueKind != refTarget.ValueKind)
                {
                    _diagnostics.ReportError("ERA1591", $"Cannot bind '{refTarget.Variable.Name}' ({refTarget.ValueKind}) to '{srcVar.Variable.Name}' ({srcVar.ValueKind}).", srcVar.Span, _fn.FilePath, null, [refTarget.Variable.Name, refTarget.ValueKind.ToString(), srcVar.Variable.Name, srcVar.ValueKind.ToString()]);
                    _emitter.ReleaseTempRegs(mark);
                    return;
                }

                if (_emitter.LocalSlotMap.TryGetValue(srcVar.Variable, out int srcLocalIdx))
                {
                    VariableSlotOrigin origin = srcVar.Variable.IsByRef ? VariableSlotOrigin.RefPassthrough : VariableSlotOrigin.FrameLocal;
                    _module.Emit(Instruction.Reg1(OpCode.BindRefSlot, (ushort)refSlotIdx, immediate: srcLocalIdx, aux: (ushort)origin));
                }
                else if (srcVar.Variable.IsCharaData && srcVar.Subscripts.Length >= 1)
                {
                    ushort charaReg = _emitter.EmitExprToIntReg(srcVar.Subscripts[0]);
                    _module.Emit(Instruction.Reg2(
                        OpCode.BindRefSlot,
                        (ushort)refSlotIdx,
                        charaReg,
                        immediate: srcVar.Variable.SlotId,
                        aux: (ushort)((ushort)VariableSlotOrigin.ModuleStatic | 0x100)));
                }
                else
                {
                    _module.Emit(Instruction.Reg1(
                        OpCode.BindRefSlot,
                        (ushort)refSlotIdx,
                        immediate: srcVar.Variable.SlotId,
                        aux: (ushort)VariableSlotOrigin.ModuleStatic));
                }
            }

            ushort oneReg = _emitter.AllocateIntReg();
            _emitter.EmitLoadIntLiteral(oneReg, 1L);
            StoreIntoResult0(oneReg);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileVarSet(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? dst = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (dst is null) return;

            var args = new List<ExprNode?> { dst };
            if (ts.Match(ErbTokenKind.Comma))
            {
                if (ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd)
                {
                    args.Add(null);
                }
                else
                {
                    int errBeforeVal = _diagnostics.ErrorCount;
                    ExprNode valExpr = _exprParser.ParseExpression(
                        ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, expectedValueKind: dst.ValueKind);
                    ExpressionParser.EnsureValueExpression(valExpr, _fn.FilePath, _diagnostics);
                    if (_diagnostics.ErrorCount == errBeforeVal && _options.SkiaRealNumericProfile)
                    {
                        if (dst.ValueKind == VariableValueKind.Real && valExpr.ValueKind == VariableValueKind.Int)
                        {
                            valExpr = ExpressionParser.PromoteToReal(valExpr);
                        }
                        else if (dst.ValueKind == VariableValueKind.Int && valExpr.ValueKind == VariableValueKind.Real)
                        {
                            valExpr = ExpressionParser.TruncateToInt(valExpr);
                        }
                    }

                    if (_diagnostics.ErrorCount == errBeforeVal && valExpr.ValueKind != dst.ValueKind)
                    {
                        string msg = $"VARSET value expression type ({valExpr.ValueKind}) does not match variable '{dst.Variable.Name}' ({dst.ValueKind}); matching upstream Emuera, this statement will fail at runtime if executed.";
                        string code = dst.ValueKind == VariableValueKind.Str ? "ERA1402" : "ERA1401";
                        _diagnostics.ReportWarning(code, msg, valExpr.Span, _fn.FilePath);
                        _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.THROW, [new StrLiteralExpr(msg, lineSpan)]);
                        return;
                    }

                    args.Add(valExpr);
                }

                if (ts.Match(ErbTokenKind.Comma))
                {
                    args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd ? null : ParseCommaItemInt(ts));
                    if (ts.Match(ErbTokenKind.Comma))
                    {
                        args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd ? null : ParseCommaItemInt(ts));
                    }
                }
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.VARSET, args, static idx => idx == 0);
        }
    }
}
