using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private void CompileCVarSet(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? dst = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (dst is null) return;
            if (!dst.Variable.IsCharaData)
            {
                _diagnostics.ReportError("ERA1592", $"'CVARSET' variable '{dst.Variable.Name}' must be a character variable.", dst.Span, _fn.FilePath, null, [dst.Variable.Name]);
                return;
            }

            var args = new List<ExprNode?> { dst };
            if (ts.Match(ErbTokenKind.Comma))
            {
                args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd
                    ? null
                    : ParseCVarSetIndexArg(ts, dst.Variable));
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
                            string msg = $"CVARSET value expression type ({valExpr.ValueKind}) does not match variable '{dst.Variable.Name}' ({dst.ValueKind}); matching upstream Emuera, this statement will fail at runtime if executed.";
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
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.CVARSET, args, static idx => idx == 0);
        }

        private ExprNode ParseCVarSetIndexArg(TokenStream ts, ResolvedVariable dstVar)
        {
            ExprNode expr = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true);
            if (expr.ValueKind == VariableValueKind.Int)
            {
                return expr;
            }

            if (expr is StrLiteralExpr constKey)
            {
                if (_symbols.External.KeywordResolver is not null
                    && _symbols.External.KeywordResolver(dstVar.Name, 1, constKey.Value, out long resolvedIdx))
                {
                    return new IntLiteralExpr(resolvedIdx, expr.Span);
                }

                _diagnostics.ReportError(
                    "ERA1434",
                    $"Keyword '{constKey.Value}' is not defined for variable '{dstVar.Name}' dimension 1.",
                    expr.Span,
                    _fn.FilePath,
                    null,
                    [constKey.Value, dstVar.Name, "1"]);
                return new IntLiteralExpr(0, expr.Span);
            }

            return new KeywordSubscriptExpr(dstVar.Name, 1, expr, expr.Span);
        }

        private void CompileArrayShift(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? arr = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (arr is null || !ts.Match(ErbTokenKind.Comma)) return;
            ExprNode shift = ParseCommaItemInt(ts);
            if (!ts.Match(ErbTokenKind.Comma)) return;
            ExprNode def = arr.ValueKind == VariableValueKind.Str
                ? ParseCommaItemStr(ts)
                : ParseCommaItemNumeric(ts, arr.ValueKind);
            var args = new List<ExprNode?> { arr, shift, def };
            if (ts.Match(ErbTokenKind.Comma))
            {
                args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd ? null : ParseCommaItemInt(ts));
                if (ts.Match(ErbTokenKind.Comma))
                {
                    args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd ? null : ParseCommaItemInt(ts));
                }
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.ARRAYSHIFT, args, static idx => idx == 0);
        }

        private void CompileArrayRemove(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? arr = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (arr is null || !ts.Match(ErbTokenKind.Comma)) return;
            ExprNode start = ParseCommaItemInt(ts);
            if (!ts.Match(ErbTokenKind.Comma)) return;
            ExprNode count = ParseCommaItemInt(ts);
            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.ARRAYREMOVE, [arr, start, count], static idx => idx == 0);
        }

        private void CompileArraySort(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? arr = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (arr is null) return;

            long order = 1L;
            var args = new List<ExprNode?> { arr };
            if (ts.Match(ErbTokenKind.Comma))
            {
                if (ts.Current.Kind == ErbTokenKind.Identifier && ts.Current.Text is not null)
                {
                    string ordKw = ts.Advance().Text!.ToUpperInvariant();
                    order = ordKw == "BACK" ? -1L : 1L;
                }

                args.Add(new IntLiteralExpr(order, lineSpan));
                if (ts.Match(ErbTokenKind.Comma))
                {
                    args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd ? null : ParseCommaItemInt(ts));
                    if (ts.Match(ErbTokenKind.Comma))
                    {
                        args.Add(ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd ? null : ParseCommaItemInt(ts));
                    }
                }
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.ARRAYSORT, args, static idx => idx == 0);
        }

        private void CompileArrayCopy(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            List<ExprNode?> args = ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 2, maxCount: 2, static _ => VariableValueKind.Str);
            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.ARRAYCOPY, args);
        }

        private void CompileSplit(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode src = ParseCommaItemStr(ts);
            if (!ts.Match(ErbTokenKind.Comma)) return;
            ExprNode delim = ParseCommaItemStr(ts);
            var args = new List<ExprNode?> { src, delim };
            if (ts.Match(ErbTokenKind.Comma))
            {
                VariableAccessExpr? dstArr = ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd
                    ? null
                    : _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                args.Add(dstArr);
                if (ts.Match(ErbTokenKind.Comma))
                {
                    VariableAccessExpr? dstCnt = ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd
                        ? null
                        : _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                    args.Add(dstCnt);
                }
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.SPLIT, args, static idx => idx >= 2);
        }

        private void CompileVarSize(ReadOnlySpan<char> argSpan, SourceSpan lineSpan)
        {
            string rawName = StripComment(argSpan).Trim().ToString();
            var mark = _emitter.MarkTempRegs();
            BuiltinMethodSpec vsSpec = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.VARSIZE];
            if (_symbols.TryResolveVariable("RESULT", null, null, out ResolvedVariable? resVar) && resVar is not null)
            {
                ushort idxReg = _emitter.AllocateIntReg();
                for (int dim = 0; dim < 3; dim++)
                {
                    ushort r = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(vsSpec, [new StrLiteralExpr(rawName, lineSpan), new IntLiteralExpr(dim, lineSpan)], lineSpan));
                    _emitter.EmitLoadIntLiteral(idxReg, dim);
                    _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, r, idxReg, resVar.SlotId));
                }
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileGetConfigIntoVar(BuiltinMethodKind methodKind, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? dst;
            if (ts.IsAtEnd)
            {
                if (!_symbols.TryResolveVariable("RESULT", null, null, out ResolvedVariable? resVar) || resVar is null)
                {
                    return;
                }

                dst = new VariableAccessExpr(resVar, [new IntLiteralExpr(0, lineSpan)], IsBareArrayReference: false, lineSpan);
            }
            else
            {
                dst = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                if (dst is null) return;
                if (dst.ValueKind != VariableValueKind.Int)
                {
                    _diagnostics.ReportError("ERA1401", "Expected an integer expression.", dst.Span, _fn.FilePath);
                    return;
                }

                if (!ts.IsAtEnd)
                {
                    string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                    _diagnostics.ReportError("ERA1596", $"Unexpected token '{tok}' after '{methodKind}' expression.", ts.Current.Span, _fn.FilePath, null, [methodKind.ToString(), tok]);
                    return;
                }
            }

            var mark = _emitter.MarkTempRegs();
            BuiltinMethodSpec gcSpec = BuiltinMethodCatalog.ByKind[methodKind];
            ushort r = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(gcSpec, [], lineSpan));
            _emitter.EmitVariableStoreInt(dst, r);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileSortChara(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (argSpan.IsEmpty)
            {
                _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.SORTCHARA, []);
                return;
            }

            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            if (ts.Current.Kind == ErbTokenKind.Identifier
                && ts.Current.Text is not null
                && (ts.Current.Text.Equals("FORWARD", StringComparison.OrdinalIgnoreCase) || ts.Current.Text.Equals("BACK", StringComparison.OrdinalIgnoreCase)))
            {
                long ord = ts.Advance().Text!.Equals("BACK", StringComparison.OrdinalIgnoreCase) ? -1L : 1L;
                _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.SORTCHARA, [new IntLiteralExpr(ord, lineSpan)]);
                return;
            }

            VariableAccessExpr? keyVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics, requireWritable: false);
            if (keyVar is null) return;
            long order = 1L;
            if (ts.Match(ErbTokenKind.Comma) && ts.Current.Kind == ErbTokenKind.Identifier && ts.Current.Text is not null)
            {
                order = ts.Advance().Text!.Equals("BACK", StringComparison.OrdinalIgnoreCase) ? -1L : 1L;
            }

            VariableAccessExpr encodedRef = keyVar.Subscripts.Length >= 2
                ? new VariableAccessExpr(keyVar.Variable, [keyVar.Subscripts[1]], IsBareArrayReference: false, keyVar.Span)
                : new VariableAccessExpr(keyVar.Variable, [], IsBareArrayReference: true, keyVar.Span);

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.SORTCHARA, [encodedRef, new IntLiteralExpr(order, lineSpan)], static idx => idx == 0);
        }

        private void CompileDtColumnOptions(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode dtName = ParseCommaItemStr(ts);
            if (!ts.Match(ErbTokenKind.Comma)) return;
            ExprNode colName = ParseCommaItemStr(ts);
            ExprNode defVal = new IntLiteralExpr(0, lineSpan);
            while (ts.Match(ErbTokenKind.Comma))
            {
                if (ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd)
                {
                    continue;
                }

                if (ts.Current.Kind == ErbTokenKind.Identifier && ts.Current.Text is not null && ts.Current.Text.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase))
                {
                    ts.Advance();
                    if (ts.Match(ErbTokenKind.Comma) && ts.Current.Kind != ErbTokenKind.Comma && !ts.IsAtEnd)
                    {
                        defVal = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true);
                    }
                }
                else
                {
                    defVal = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true);
                }
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.DT_COLUMN_OPTIONS, [dtName, colName, defVal]);
        }

        private void CompileRemainingBuiltinInstruction(
            BuiltinInstructionSpec spec,
            PreprocessedLine line,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan lineSpan)
        {
            List<ExprNode?> args = [];
            switch (spec.ArgPattern)
            {
                case InstructionArgumentPattern.Void:
                    break;

                case InstructionArgumentPattern.RawString:
                case InstructionArgumentPattern.RawStringNullable:
                    if (!argSpan.IsEmpty) args.Add(new StrLiteralExpr(argSpan.ToString(), lineSpan));
                    break;

                case InstructionArgumentPattern.FormString:
                case InstructionArgumentPattern.FormStringNullable:
                    args.Add(ParseFormString(argSpan.ToString(), line, argCol, lineSpan));
                    break;

                case InstructionArgumentPattern.FormStringList:
                {
                    string[] parts = argSpan.ToString().Split(',');
                    foreach (string p in parts)
                    {
                        args.Add(ParseFormString(p.Trim(), line, argCol, lineSpan));
                    }

                    break;
                }

                case InstructionArgumentPattern.IntExpr:
                    args.Add(spec.Kind == BuiltinInstructionKind.ASSERT
                        ? ParseSingleConditionArg(spec.Name, line, argSpan, argCol, lineSpan)
                        : ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan));
                    break;

                case InstructionArgumentPattern.IntExprNullable:
                    if (!argSpan.IsEmpty) args.Add(ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan));
                    break;

                case InstructionArgumentPattern.IntExprList:
                    if (!argSpan.IsEmpty)
                    {
                        args = ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 1, maxCount: 64, static _ => VariableValueKind.Int);
                    }

                    break;

                case InstructionArgumentPattern.StrExpr:
                    args.Add(ParseSingleStrArg(spec.Name, line, argSpan, argCol, lineSpan));
                    break;

                case InstructionArgumentPattern.StrExprNullable:
                    if (!argSpan.IsEmpty) args.Add(ParseSingleStrArg(spec.Name, line, argSpan, argCol, lineSpan));
                    break;

                case InstructionArgumentPattern.SwapChara:
                    args = ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 2, maxCount: 2, static _ => VariableValueKind.Int);
                    break;

                case InstructionArgumentPattern.SaveData:
                    args = ParseCommaExprList(
                        line,
                        argSpan,
                        argCol,
                        lineSpan,
                        minCount: 2,
                        maxCount: 2,
                        static i => i == 0 ? VariableValueKind.Int : VariableValueKind.Str);
                    break;

                case InstructionArgumentPattern.SaveChara:
                    args = ParseCommaExprList(
                        line,
                        argSpan,
                        argCol,
                        lineSpan,
                        minCount: 3,
                        maxCount: 64,
                        static i => i < 2 ? VariableValueKind.Str : VariableValueKind.Int);
                    break;

                case InstructionArgumentPattern.SaveVar:
                {
                    TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
                    args.Add(ParseCommaItemStr(ts));
                    if (ts.Match(ErbTokenKind.Comma))
                    {
                        args.Add(ParseCommaItemStr(ts));
                        while (ts.Match(ErbTokenKind.Comma) && !ts.IsAtEnd)
                        {
                            if (ts.Current.Kind == ErbTokenKind.Identifier && ts.Current.Text is not null)
                            {
                                args.Add(new StrLiteralExpr(ts.Advance().Text!, lineSpan));
                            }
                            else
                            {
                                args.Add(ParseCommaItemStr(ts));
                            }
                        }
                    }

                    break;
                }
            }

            if (spec.Kind == BuiltinInstructionKind.ASSERT)
            {
                int guardPc = _module.Emit(Instruction.Simple(OpCode.BeginDebugGuard, immediate: 0, aux: 1));
                _emitter.EmitBuiltinInstruction(spec.Kind, args);
                _module.PatchImmediate(guardPc, _module.CurrentPc);
                return;
            }

            _emitter.EmitBuiltinInstruction(spec.Kind, args);
        }
    }
}
