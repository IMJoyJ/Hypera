using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        // --- Unstructured $Label Jumps (GOTO / TRYGOTO / TRYCGOTO / GOTOFORM* / TRYGOTOLIST) ---

        private void CompileStaticGoto(BuiltinInstructionSpec spec, ReadOnlySpan<char> argSpan, SourceSpan lineSpan)
        {
            string labelName = ExtractTargetIdentifier(
                StripComment(argSpan),
                stripDollarOrAt: '$');
            if (string.IsNullOrEmpty(labelName))
            {
                _diagnostics.ReportError("ERA1604", $"Missing target label name after '{spec.Name}'.", lineSpan, _fn.FilePath, null, [spec.Name]);
                return;
            }

            bool isTry = (spec.Traits & InstructionTraitFlags.IsTry) != 0;
            bool isTryC = (spec.Traits & InstructionTraitFlags.IsTryC) != 0;
            int catchGroup = 0;
            if (isTryC)
            {
                catchGroup = _nextCatchGroupId++;
                _catchStack.Push(new CatchFrame(spec.Name, lineSpan, catchGroup, catchEnterInsnIndex: -1));
            }

            _emitter.EmitLabelJump(labelName, isTry, isTryC, catchGroup, lineSpan);
        }

        private void CompileDynamicGoto(BuiltinInstructionSpec spec, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            ReadOnlySpan<char> cleanArg = StripTrailingFormComment(
                argSpan,
                _options.EnableSpecialCommentPrefixes,
                _isDebugMode,
                _options.SystemAllowFullSpace);
            if (cleanArg.IsEmpty)
            {
                _diagnostics.ReportError("ERA1604", $"Missing FORM label expression after '{spec.Name}'.", lineSpan, _fn.FilePath, null, [spec.Name]);
                return;
            }

            ReadOnlySpan<char> formSpan = cleanArg[0] == '$' ? cleanArg[1..] : cleanArg;
            int formCol = cleanArg[0] == '$' ? argCol + 1 : argCol;
            StrFormExpr form = ParseFormString(formSpan.ToString(), line, formCol, lineSpan);

            bool isTry = (spec.Traits & InstructionTraitFlags.IsTry) != 0;
            bool isTryC = (spec.Traits & InstructionTraitFlags.IsTryC) != 0;
            int catchGroup = 0;
            if (isTryC)
            {
                catchGroup = _nextCatchGroupId++;
                _catchStack.Push(new CatchFrame(spec.Name, lineSpan, catchGroup, catchEnterInsnIndex: -1));
            }

            EmitDynamicLabelDispatch([form], isTry, isTryC, catchGroup, lineSpan);
        }

        private void CompileTryGotoList(SourceSpan openSpan, ref int index)
        {
            List<(ExprNode NameExpr, ImmutableArray<ExprNode?> Args, SourceSpan Span)> funcItems =
                ParseFuncEndFuncBlock("TRYGOTOLIST", isGoto: true, openSpan, ref index);
            if (funcItems.Count == 0)
            {
                return;
            }

            var forms = new List<ExprNode>(funcItems.Count);
            foreach (var item in funcItems)
            {
                forms.Add(item.NameExpr);
            }

            EmitDynamicLabelDispatch(forms, isTry: true, isTryC: false, catchGroup: 0, openSpan);
        }

        private void EmitDynamicLabelDispatch(
            IReadOnlyList<ExprNode> candidateExprs,
            bool isTry,
            bool isTryC,
            int catchGroup,
            SourceSpan span)
        {
            var mark = _emitter.MarkTempRegs();
            ushort candReg = _emitter.AllocateStrReg();
            ushort lblConstReg = _emitter.AllocateStrReg();
            ushort eqReg = _emitter.AllocateIntReg();
            BuiltinMethodSpec toUpperSpec = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.TOUPPER];

            foreach (ExprNode candExpr in candidateExprs)
            {
                _emitter.EmitStrExprInto(candExpr, candReg);
                if (_options.IgnoreCase)
                {
                    ushort intBase = _emitter.AllocateContiguousIntRegs(1);
                    ushort strBase = _emitter.AllocateContiguousStrRegs(1);
                    _module.Emit(Instruction.Reg2(OpCode.MoveStr, strBase, candReg));
                    ushort aux = BytecodeAbi.PackBuiltinArgTags([CallArgTag.Str]);
                    _module.Emit(Instruction.Reg4(OpCode.BuiltinCallStr, candReg, intBase, strBase, 1, (int)toUpperSpec.Kind, aux));
                }

                foreach (string declaredLabel in _fn.DollarLabels.Keys)
                {
                    string cmpLabel = _options.IgnoreCase ? declaredLabel.ToUpperInvariant() : declaredLabel;
                    _emitter.EmitLoadStrLiteral(lblConstReg, cmpLabel);
                    _module.Emit(Instruction.Reg3(OpCode.CmpEqStr, eqReg, candReg, lblConstReg));
                    int jmpNextCheck = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, eqReg, immediate: 0));
                    _emitter.EmitLabelJump(declaredLabel, isTry: true, isTryC: false, catchTargetPatchGroup: 0, span);
                    _module.PatchImmediate(jmpNextCheck, _module.CurrentPc);
                }
            }

            if (!isTry)
            {
                _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.THROW, [new StrLiteralExpr("Undefined dynamic GOTOFORM target label.", span)]);
            }
            else if (isTryC)
            {
                _emitter.EmitLabelJump("__missing_trycgotoform__", isTry: true, isTryC: true, catchTargetPatchGroup: catchGroup, span);
            }

            _emitter.ReleaseTempRegs(mark);
        }

        // --- Function Calls, Jumps, TRYCCALL / CATCH / ENDCATCH, TRYCALLLIST ---

        private void CompileStaticCallOrJump(
            BuiltinInstructionSpec spec,
            PreprocessedLine line,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan lineSpan)
        {
            bool isJump = (spec.Traits & InstructionTraitFlags.IsJump) != 0;
            bool isTry = (spec.Traits & InstructionTraitFlags.IsTry) != 0;
            bool isTryC = (spec.Traits & InstructionTraitFlags.IsTryC) != 0;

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
                _diagnostics.ReportError("ERA1610", $"Missing target function name in '{spec.Name}'.", lineSpan, _fn.FilePath, null, [spec.Name]);
                return;
            }

            if (_symbols.TryGetFunctionsByName(rawName, out IReadOnlyList<UserFunctionSymbol> defs) && defs.Count > 0 && defs[0].IsEvent)
            {
                if (!_options.CompatiCallEvent)
                {
                    if (!isTry)
                    {
                        _diagnostics.ReportError(
                            "ERA1611",
                            $"Cannot '{spec.Name}' event function '@{rawName}' unless CompatiCallEvent is enabled.",
                            lineSpan,
                            _fn.FilePath,
                            null,
                            [spec.Name, rawName]);
                        return;
                    }

                    EmitMissingStaticTryCall(isTryC, spec.Name, lineSpan);
                    return;
                }

                if (isTryC)
                {
                    int catchGroup = _nextCatchGroupId++;
                    int ce = _module.Emit(Instruction.Simple(OpCode.CatchEnter, immediate: 0));
                    _catchStack.Push(new CatchFrame(spec.Name, lineSpan, catchGroup, ce));
                }

                int evStrIdx = _module.InternString(rawName);
                _module.Emit(Instruction.Simple(OpCode.CallEventGroup, immediate: evStrIdx, aux: isJump ? (ushort)1 : (ushort)0));

                return;
            }

            UserFunctionSymbol? targetFn = _symbols.TryResolveCallableFunction(rawName);
            if (targetFn is null)
            {
                if (!isTry)
                {
                    ReportMissingFunctionWarning(
                        "ERA1612",
                        $"Undefined function '@{rawName}' in '{spec.Name}'.",
                        lineSpan,
                        [spec.Name, rawName]);

                    ImmutableArray<ExprNode?> lateArgs = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn: null, lineSpan);
                    _emitter.EmitDynamicUserCall(
                        new StrLiteralExpr(rawName, lineSpan),
                        lateArgs,
                        dstReturnReg: 0,
                        expectsStr: false,
                        isMethodCall: false,
                        isTry: false,
                        isJump: isJump);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(rawArgs))
                {
                    ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn: null, lineSpan);
                }

                EmitMissingStaticTryCall(isTryC, spec.Name, lineSpan);
                return;
            }

            if (targetFn.IsMethod)
            {
                if (!isTry)
                {
                    _diagnostics.ReportError(
                        "ERA1613",
                        $"Cannot '{spec.Name}' expression method '@{targetFn.Name}'; use 'CALLF' or an expression instead.",
                        lineSpan,
                        _fn.FilePath,
                        null,
                        [spec.Name, targetFn.Name]);
                    return;
                }

                EmitMissingStaticTryCall(isTryC, spec.Name, lineSpan);
                return;
            }

            ImmutableArray<ExprNode?> callArgs = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn, lineSpan);

            if (isTryC)
            {
                int catchGroup = _nextCatchGroupId++;
                int ce = _module.Emit(Instruction.Simple(OpCode.CatchEnter, immediate: 0));
                _catchStack.Push(new CatchFrame(spec.Name, lineSpan, catchGroup, ce));
            }

            _emitter.EmitUserCall(
                targetFn.FunctionId,
                callArgs,
                dstReturnReg: 0,
                expectsStr: false,
                isMethodCall: false,
                isTry: isTry,
                isJump: isJump);
        }

        private void EmitMissingStaticTryCall(bool isTryC, string kwName, SourceSpan span)
        {
            if (!isTryC)
            {
                return;
            }

            int catchGroup = _nextCatchGroupId++;
            int ce = _module.Emit(Instruction.Simple(OpCode.CatchEnter, immediate: 0));
            _catchStack.Push(new CatchFrame(kwName, span, catchGroup, ce));
            _module.Emit(Instruction.Simple(OpCode.TryCall, immediate: -1));
        }

        private void CompileDynamicCallOrJump(
            BuiltinInstructionSpec spec,
            PreprocessedLine line,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan lineSpan)
        {
            bool isJump = (spec.Traits & InstructionTraitFlags.IsJump) != 0;
            bool isTry = (spec.Traits & InstructionTraitFlags.IsTry) != 0;
            bool isTryC = (spec.Traits & InstructionTraitFlags.IsTryC) != 0;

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
                _diagnostics.ReportError("ERA1610", $"Missing FORM target in '{spec.Name}'.", lineSpan, _fn.FilePath, null, [spec.Name]);
                return;
            }

            StrFormExpr nameForm = ParseFormString(rawFormTarget, line, argCol, lineSpan, trimOuterSpaces: true);
            ImmutableArray<ExprNode?> callArgs = ParseCallRawArgsList(line, rawArgs, argCol + argsOffset, targetFn: null, lineSpan);

            if (isTryC)
            {
                int catchGroup = _nextCatchGroupId++;
                int ce = _module.Emit(Instruction.Simple(OpCode.CatchEnter, immediate: 0));
                _catchStack.Push(new CatchFrame(spec.Name, lineSpan, catchGroup, ce));
            }

            _emitter.EmitDynamicUserCall(
                nameForm,
                callArgs,
                dstReturnReg: 0,
                expectsStr: false,
                isMethodCall: false,
                isTry: isTry,
                isJump: isJump);
        }

        private void CompileCatch(SourceSpan lineSpan)
        {
            if (_catchStack.Count == 0 || _catchStack.Peek().HasSeenCatch)
            {
                _diagnostics.ReportError("ERA1760", "Unmatched 'CATCH' without preceding 'TRYCCALL*'/'TRYCJUMP*'/'TRYCGOTO*'.", lineSpan, _fn.FilePath);
                return;
            }

            CatchFrame frame = _catchStack.Peek();
            frame.HasSeenCatch = true;

            _module.Emit(Instruction.Simple(OpCode.CatchLeave));
            frame.SkipCatchJumpIndex = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

            int catchBodyPc = _module.CurrentPc;
            _catchGroupTargetPcs[frame.CatchGroupId] = catchBodyPc;
            if (frame.CatchEnterInsnIndex >= 0)
            {
                _module.PatchImmediate(frame.CatchEnterInsnIndex, catchBodyPc);
            }
        }

        private void CompileEndCatch(SourceSpan lineSpan)
        {
            if (_catchStack.Count == 0 || !_catchStack.Peek().HasSeenCatch)
            {
                _diagnostics.ReportError("ERA1761", "Unmatched 'ENDCATCH' without preceding 'CATCH'.", lineSpan, _fn.FilePath);
                return;
            }

            CatchFrame frame = _catchStack.Pop();
            _module.Emit(Instruction.Simple(OpCode.CatchLeave));
            if (frame.SkipCatchJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.SkipCatchJumpIndex, _module.CurrentPc);
            }
        }

        private void CompileTryCallOrJumpList(bool isJump, SourceSpan openSpan, ref int index)
        {
            List<(ExprNode NameExpr, ImmutableArray<ExprNode?> Args, SourceSpan Span)> items =
                ParseFuncEndFuncBlock(isJump ? "TRYJUMPLIST" : "TRYCALLLIST", isGoto: false, openSpan, ref index);

            if (items.Count == 0)
            {
                return;
            }

            var doneJumps = new List<int>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var (nameExpr, args, _) = items[i];
                int ce = _module.Emit(Instruction.Simple(OpCode.CatchEnter, immediate: 0));
                _emitter.EmitDynamicUserCall(
                    nameExpr,
                    args,
                    dstReturnReg: 0,
                    expectsStr: false,
                    isMethodCall: false,
                    isTry: true,
                    isJump: isJump);

                _module.Emit(Instruction.Simple(OpCode.CatchLeave));
                doneJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));

                _module.PatchImmediate(ce, _module.CurrentPc);
            }

            int afterListPc = _module.CurrentPc;
            foreach (int dj in doneJumps)
            {
                _module.PatchImmediate(dj, afterListPc);
            }
        }

        private List<(ExprNode NameExpr, ImmutableArray<ExprNode?> Args, SourceSpan Span)> ParseFuncEndFuncBlock(
            string blockName,
            bool isGoto,
            SourceSpan openSpan,
            ref int index)
        {
            var items = new List<(ExprNode, ImmutableArray<ExprNode?>, SourceSpan)>();
            bool closed = false;
            StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            while (index < _lines.Count)
            {
                PreprocessedLine fl = _lines[index++];
                ReadOnlySpan<char> ft = TrimLeadingSpaces(fl.Text.AsSpan());
                if (ft.IsEmpty || ft[0] == '$') continue;
                int fLead = fl.Text.Length - ft.Length;
                SourceSpan fSpan = fl.CreateSpan(fLead, ft.Length);

                ReadFirstKeyword(ft, out ReadOnlySpan<char> fKw, out ReadOnlySpan<char> fRest);
                if (fKw.Equals("ENDFUNC", cmp))
                {
                    closed = true;
                    break;
                }

                if (!fKw.Equals("FUNC", cmp))
                {
                    string kwStr = fKw.ToString();
                    _diagnostics.ReportError("ERA1762", $"Expected 'FUNC' or 'ENDFUNC' inside '{blockName}', found '{kwStr}'.", fSpan, _fn.FilePath, null, [blockName, kwStr]);
                    continue;
                }

                ReadOnlySpan<char> fArg = TrimSpaces(fRest);
                int fArgCol = fl.StartColumn + (fl.Text.Length - fArg.Length);
                if (isGoto)
                {
                    ReadOnlySpan<char> cleanGoto = StripTrailingFormComment(
                        fArg,
                        _options.EnableSpecialCommentPrefixes,
                        _isDebugMode,
                        _options.SystemAllowFullSpace);
                    ReadOnlySpan<char> gSpan = !cleanGoto.IsEmpty && cleanGoto[0] == '$' ? cleanGoto[1..] : cleanGoto;
                    StrFormExpr form = ParseFormString(gSpan.ToString(), fl, fArgCol, fSpan, trimOuterSpaces: true);
                    items.Add((form, [], fSpan));
                }
                else if (TrySplitCallTargetAndArgs(
                    fArg,
                    isForm: true,
                    _options.EnableSpecialCommentPrefixes,
                    _isDebugMode,
                    _options.SystemAllowFullSpace,
                    out string rawFormTarget,
                    out string rawArgs,
                    out int argsOff))
                {
                    StrFormExpr form = ParseFormString(rawFormTarget, fl, fArgCol, fSpan, trimOuterSpaces: true);
                    ImmutableArray<ExprNode?> callArgs = ParseCallRawArgsList(fl, rawArgs, fArgCol + argsOff, targetFn: null, fSpan);
                    items.Add((form, callArgs, fSpan));
                }
            }

            if (!closed)
            {
                _diagnostics.ReportError("ERA1763", $"Unclosed '{blockName}' block in function '@{_fn.Name}' (missing 'ENDFUNC').", openSpan, _fn.FilePath, null, [_fn.Name, blockName]);
            }

            return items;
        }
    }
}
