using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private void CompileStaticCallF(bool isTry, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (!TrySplitCallTargetAndArgs(
                    argSpan,
                    isForm: false,
                    _options.EnableSpecialCommentPrefixes,
                    _isDebugMode,
                    _options.SystemAllowFullSpace,
                    out string rawName,
                    out string rawArgs,
                    out int argsOffset))
            {
                string kw = isTry ? "TRYCALLF" : "CALLF";
                _diagnostics.ReportError("ERA1614", $"Missing method name in '{kw}'.", lineSpan, _fn.FilePath, null, [kw]);
                return;
            }

            UserFunctionSymbol? targetFn = _symbols.TryResolveCallableFunction(rawName);
            if (targetFn is not null)
            {
                if (!targetFn.IsMethod)
                {
                    if (!isTry)
                    {
                        _diagnostics.ReportError("ERA1615", $"'CALLF' target '@{targetFn.Name}' is not declared with '#FUNCTION' or '#FUNCTIONS'.", lineSpan, _fn.FilePath, null, [targetFn.Name]);
                    }

                    return;
                }

                ImmutableArray<ExprNode?> callArgs = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn, lineSpan);
                EmitMethodCallAndStoreResult(targetFn, callArgs, isTry);
                return;
            }

            bool ignoreFuncCase = _options.IgnoreCase && !_options.CompatiFunctionNoIgnoreCase;
            if (BuiltinMethodCatalog.TryGet(rawName, ignoreFuncCase, _options.SkiaRealNumericProfile, out BuiltinMethodSpec? bm) && bm is not null)
            {
                CompileBareMethodCallStatement(rawName, argSpan[rawName.Length..], line, argCol, lineSpan);
                return;
            }

            if (!isTry)
            {
                ReportMissingFunctionWarning(
                    "ERA1616",
                    $"Undefined '#FUNCTION(S)' method '{rawName}' in 'CALLF'.",
                    lineSpan,
                    [rawName]);

                ImmutableArray<ExprNode?> lateArgs = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn: null, lineSpan);
                var mark = _emitter.MarkTempRegs();
                ushort dstInt = _emitter.AllocateIntReg();
                _emitter.EmitDynamicUserCall(
                    new StrLiteralExpr(rawName, lineSpan),
                    lateArgs,
                    dstReturnReg: dstInt,
                    expectsStr: false,
                    isMethodCall: true,
                    isTry: false,
                    isJump: false);
                StoreIntoResult0(dstInt);
                _emitter.ReleaseTempRegs(mark);
            }
        }

        public void ReportMissingFunctionWarning(
            string code,
            string message,
            SourceSpan span,
            ImmutableArray<string> arguments)
        {
            switch (_options.FunctionNotFoundWarning)
            {
                case DisplayWarningFlag.IGNORE:
                    return;

                case DisplayWarningFlag.ONCE:
                {
                    string fileKey = _fn.FilePath ?? string.Empty;
                    if (_missingFuncWarnedFiles is not null && !_missingFuncWarnedFiles.Add(fileKey))
                    {
                        return;
                    }

                    _diagnostics.ReportWarning(code, message, span, _fn.FilePath, null, arguments);
                    return;
                }

                case DisplayWarningFlag.LATER:
                    if (_deferredMissingFuncWarnings is not null)
                    {
                        _deferredMissingFuncWarnings.Add(new Diagnostic(
                            code,
                            DiagnosticSeverity.Warning,
                            message,
                            span,
                            _fn.FilePath,
                            null,
                            arguments));
                    }
                    else
                    {
                        _diagnostics.ReportWarning(code, message, span, _fn.FilePath, null, arguments);
                    }

                    return;

                case DisplayWarningFlag.DISPLAY:
                default:
                    _diagnostics.ReportWarning(code, message, span, _fn.FilePath, null, arguments);
                    return;
            }
        }

        private void CompileDynamicCallF(bool isTry, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (!TrySplitCallTargetAndArgs(
                    argSpan,
                    isForm: true,
                    _options.EnableSpecialCommentPrefixes,
                    _isDebugMode,
                    _options.SystemAllowFullSpace,
                    out string rawFormTarget,
                    out string rawArgs,
                    out int argsOffset))
            {
                string kw = isTry ? "TRYCALLFORMF" : "CALLFORMF";
                _diagnostics.ReportError("ERA1614", $"Missing FORM method name in '{kw}'.", lineSpan, _fn.FilePath, null, [kw]);
                return;
            }

            StrFormExpr nameForm = ParseFormString(rawFormTarget, line, argCol, lineSpan, trimOuterSpaces: true);
            ImmutableArray<ExprNode?> callArgs = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn: null, lineSpan);

            var mark = _emitter.MarkTempRegs();
            ushort dstInt = _emitter.AllocateIntReg();
            _emitter.EmitDynamicUserCall(
                nameForm,
                callArgs,
                dstReturnReg: dstInt,
                expectsStr: false,
                isMethodCall: true,
                isTry: isTry,
                isJump: false);
            StoreIntoResult0(dstInt);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileBareMethodCallStatement(
            string methodName,
            ReadOnlySpan<char> rawAfterName,
            PreprocessedLine line,
            int col1Based,
            SourceSpan lineSpan)
        {
            ReadOnlySpan<char> trimmedRest = TrimSpaces(StripComment(rawAfterName));
            string exprText;
            if (trimmedRest.IsEmpty)
            {
                exprText = $"{methodName}()";
            }
            else if (trimmedRest[0] == '(' && IsSingleGroupedParenthesizedExpression(trimmedRest))
            {
                exprText = $"{methodName}{trimmedRest.ToString()}";
            }
            else
            {
                exprText = $"{methodName}({trimmedRest.ToString()})";
            }

            TokenStream ts = MakeStream(exprText, line, col1Based, lineSpan);
            ExprNode callExpr = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1617", $"Unexpected token '{tok}' in method statement '{methodName}'.", ts.Current.Span, _fn.FilePath, null, [methodName, tok]);
            }

            var mark = _emitter.MarkTempRegs();
            if (callExpr.ValueKind == VariableValueKind.Str)
            {
                ushort sr = _emitter.EmitExprToStrReg(callExpr);
                StoreIntoResults0(sr);
            }
            else if (callExpr.ValueKind == VariableValueKind.Real)
            {
                ushort rr = _emitter.EmitExprToIntReg(callExpr);
                StoreIntoResultF0(rr);
            }
            else
            {
                ushort ir = _emitter.EmitExprToIntReg(callExpr);
                StoreIntoResult0(ir);
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void EmitMethodCallAndStoreResult(UserFunctionSymbol targetFn, ImmutableArray<ExprNode?> callArgs, bool isTry)
        {
            var mark = _emitter.MarkTempRegs();
            if (targetFn.MethodReturnKind == VariableValueKind.Str)
            {
                ushort sr = _emitter.AllocateStrReg();
                _emitter.EmitUserCall(targetFn.FunctionId, callArgs, sr, expectsStr: true, isMethodCall: true, isTry: isTry, isJump: false);
                StoreIntoResults0(sr);
            }
            else if (targetFn.MethodReturnKind == VariableValueKind.Real)
            {
                ushort rr = _emitter.AllocateIntReg();
                _emitter.EmitUserCall(targetFn.FunctionId, callArgs, rr, expectsStr: false, isMethodCall: true, isTry: isTry, isJump: false);
                StoreIntoResultF0(rr);
            }
            else
            {
                ushort ir = _emitter.AllocateIntReg();
                _emitter.EmitUserCall(targetFn.FunctionId, callArgs, ir, expectsStr: false, isMethodCall: true, isTry: isTry, isJump: false);
                StoreIntoResult0(ir);
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileCallEvent(ReadOnlySpan<char> argSpan, SourceSpan lineSpan)
        {
            if (_fn.IsEvent)
            {
                _diagnostics.ReportError("ERA1618", "'CALLEVENT' cannot be used inside an event function.", lineSpan, _fn.FilePath);
                return;
            }

            string evName = ExtractTargetIdentifier(StripComment(argSpan), stripDollarOrAt: '@');
            if (string.IsNullOrEmpty(evName))
            {
                _diagnostics.ReportError("ERA1619", "Missing event name after 'CALLEVENT'.", lineSpan, _fn.FilePath);
                return;
            }

            int poolIdx = _module.InternString(evName);
            _module.Emit(Instruction.Simple(OpCode.CallEventGroup, immediate: poolIdx));
        }

        private void CompileCallSharp(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (!TrySplitCallTargetAndArgs(
                    argSpan,
                    isForm: false,
                    _options.EnableSpecialCommentPrefixes,
                    _isDebugMode,
                    _options.SystemAllowFullSpace,
                    out string pluginName,
                    out string rawArgs,
                    out int argsOffset))
            {
                _diagnostics.ReportError("ERA1620", "Missing C# plugin method name in 'CALLSHARP'.", lineSpan, _fn.FilePath);
                return;
            }

            ImmutableArray<ExprNode?> args = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn: null, lineSpan);
            var mark = _emitter.MarkTempRegs();
            _emitter.PrepareCallArgumentWindow(
                args,
                static _ => false,
                BytecodeAbi.MaxInlineBuiltinArgs,
                out ushort intBase,
                out ushort strBase,
                out CallArgTag[] tags);

            int poolIdx = _module.InternString(pluginName);
            ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
            _module.Emit(Instruction.Reg4(OpCode.CallSharpPlugin, 0, intBase, strBase, (ushort)args.Length, poolIdx, aux));
            _emitter.ReleaseTempRegs(mark);
        }

        // --- RETURN / RETURNFORM / RETURNF / BEGIN ---

        private void CompileReturn(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            ReadOnlySpan<char> cleanArg = StripComment(argSpan);
            if (cleanArg.IsEmpty)
            {
                _module.Emit(Instruction.Simple(OpCode.ReturnVoid));
                return;
            }

            List<ExprNode?> vals = ParseCommaExprList(line, cleanArg, argCol, lineSpan, minCount: 1, maxCount: int.MaxValue, static _ => VariableValueKind.Int);
            var mark = _emitter.MarkTempRegs();

            bool allTailConstant = true;
            for (int i = 1; i < vals.Count; i++)
            {
                if (vals[i] is not (null or IntLiteralExpr))
                {
                    allTailConstant = false;
                    break;
                }
            }

            ushort retReg;
            if (allTailConstant)
            {
                retReg = _emitter.AllocateIntReg();
                _emitter.EmitIntExprInto(vals[0] ?? new IntLiteralExpr(0, lineSpan), retReg);

                if (vals.Count > 1 && _symbols.TryResolveVariable("RESULT", null, null, out ResolvedVariable? resVar) && resVar is not null)
                {
                    ushort valReg = _emitter.AllocateIntReg();
                    ushort idxReg = _emitter.AllocateIntReg();
                    for (int i = 1; i < vals.Count; i++)
                    {
                        long literalVal = vals[i] is IntLiteralExpr lit ? lit.Value : 0L;
                        _emitter.EmitLoadIntLiteral(valReg, literalVal);
                        _emitter.EmitLoadIntLiteral(idxReg, i);
                        _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, valReg, idxReg, resVar.SlotId));
                    }
                }
            }
            else
            {
                retReg = _emitter.AllocateContiguousIntRegs(vals.Count);
                for (int i = 0; i < vals.Count; i++)
                {
                    _emitter.EmitIntExprInto(vals[i] ?? new IntLiteralExpr(0, lineSpan), (ushort)(retReg + i));
                }

                if (vals.Count > 1 && _symbols.TryResolveVariable("RESULT", null, null, out ResolvedVariable? resVar) && resVar is not null)
                {
                    ushort idxReg = _emitter.AllocateIntReg();
                    for (int i = 1; i < vals.Count; i++)
                    {
                        _emitter.EmitLoadIntLiteral(idxReg, i);
                        _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, (ushort)(retReg + i), idxReg, resVar.SlotId));
                    }
                }
            }

            _module.Emit(Instruction.Reg1(OpCode.ReturnInt, retReg));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileReturnForm(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            var mark = _emitter.MarkTempRegs();
            StrFormExpr form = ParseFormString(argSpan.ToString(), line, argCol, lineSpan);
            ushort formStrReg = _emitter.EmitExprToStrReg(form);
            ushort evalIntReg = _emitter.AllocateIntReg();
            _module.Emit(Instruction.Reg2(OpCode.DynamicEvalExprInt, evalIntReg, formStrReg));
            _module.Emit(Instruction.Reg1(OpCode.ReturnInt, evalIntReg));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileReturnF(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (!_fn.IsMethod)
            {
                _diagnostics.ReportError("ERA1630", $"'RETURNF' can only be used inside a '#FUNCTION' or '#FUNCTIONS' method (in '@{_fn.Name}').", lineSpan, _fn.FilePath, null, [_fn.Name]);
                return;
            }

            ReadOnlySpan<char> cleanArg = StripComment(argSpan);
            var mark = _emitter.MarkTempRegs();
            if (cleanArg.IsEmpty)
            {
                if (_fn.MethodReturnKind == VariableValueKind.Str)
                {
                    ushort sr = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(sr, string.Empty);
                    _module.Emit(Instruction.Reg1(OpCode.ReturnStr, sr));
                }
                else if (_fn.MethodReturnKind == VariableValueKind.Real)
                {
                    ushort rr = _emitter.AllocateIntReg();
                    _emitter.EmitLoadRealLiteral(rr, 0.0);
                    _module.Emit(Instruction.Reg1(OpCode.ReturnInt, rr));
                }
                else
                {
                    ushort ir = _emitter.AllocateIntReg();
                    _emitter.EmitLoadIntLiteral(ir, 0L);
                    _module.Emit(Instruction.Reg1(OpCode.ReturnInt, ir));
                }

                _emitter.ReleaseTempRegs(mark);
                return;
            }

            TokenStream ts = MakeStream(cleanArg.ToString(), line, argCol, lineSpan);
            ExprNode retExpr = _exprParser.ParseExpression(
                ts,
                _fn,
                _fn.FilePath,
                _diagnostics,
                expectedValueKind: _fn.MethodReturnKind ?? VariableValueKind.Int);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1631", $"Unexpected token '{tok}' after 'RETURNF' expression.", ts.Current.Span, _fn.FilePath, null, [tok]);
            }

            if (_fn.MethodReturnKind == VariableValueKind.Str)
            {
                if (retExpr.ValueKind != VariableValueKind.Str)
                {
                    _diagnostics.ReportError("ERA1632", $"Cannot return integer expression from '#FUNCTIONS' string method '@{_fn.Name}'.", retExpr.Span, _fn.FilePath, null, [_fn.Name]);
                }
                else
                {
                    ushort sr = _emitter.EmitExprToStrReg(retExpr);
                    _module.Emit(Instruction.Reg1(OpCode.ReturnStr, sr));
                }
            }
            else if (_fn.MethodReturnKind == VariableValueKind.Real)
            {
                if (retExpr.ValueKind == VariableValueKind.Str)
                {
                    _diagnostics.ReportError("ERA1633", $"Cannot return string expression from '#FUNCTIONF' real method '@{_fn.Name}'.", retExpr.Span, _fn.FilePath, null, [_fn.Name]);
                }
                else
                {
                    ushort rr = _emitter.EmitExprToIntReg(ExpressionParser.PromoteToReal(retExpr));
                    _module.Emit(Instruction.Reg1(OpCode.ReturnInt, rr));
                }
            }
            else
            {
                if (retExpr.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
                {
                    retExpr = ExpressionParser.TruncateToInt(retExpr);
                }

                if (retExpr.ValueKind != VariableValueKind.Int)
                {
                    _diagnostics.ReportError("ERA1633", $"Cannot return string expression from '#FUNCTION' integer method '@{_fn.Name}'.", retExpr.Span, _fn.FilePath, null, [_fn.Name]);
                }
                else
                {
                    ushort ir = _emitter.EmitExprToIntReg(retExpr);
                    _module.Emit(Instruction.Reg1(OpCode.ReturnInt, ir));
                }
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileBeginPhase(bool isForce, ReadOnlySpan<char> argSpan, SourceSpan lineSpan)
        {
            bool ignoreFuncCase = _options.IgnoreCase && !_options.CompatiFunctionNoIgnoreCase;
            string phaseStr = StripComment(argSpan).Trim().ToString();
            string kw = ignoreFuncCase ? phaseStr.ToUpperInvariant() : phaseStr;
            SystemPhaseKind phase = kw switch
            {
                "TITLE" => SystemPhaseKind.Title,
                "FIRST" => SystemPhaseKind.First,
                "SHOP" => SystemPhaseKind.Shop,
                "TRAIN" => SystemPhaseKind.Train,
                "AFTERTRAIN" => SystemPhaseKind.AfterTrain,
                "ABLUP" => SystemPhaseKind.AblUp,
                "TURNEND" => SystemPhaseKind.TurnEnd,
                _ => SystemPhaseKind.Unknown,
            };

            if (phase == SystemPhaseKind.Unknown)
            {
                string beginKw = isForce ? "FORCE_BEGIN" : "BEGIN";
                _diagnostics.ReportWarning(
                    "ERA1635",
                    $"Unknown system phase '{phaseStr}' in '{beginKw}'; matching upstream Emuera, this statement will fail at runtime if executed.",
                    lineSpan,
                    _fn.FilePath,
                    null,
                    [beginKw, phaseStr]);
            }

            _module.Emit(Instruction.Simple(
                OpCode.BeginSystemPhase,
                immediate: (int)phase,
                aux: isForce ? (ushort)0x8000 : (ushort)0));
        }
    }
}
