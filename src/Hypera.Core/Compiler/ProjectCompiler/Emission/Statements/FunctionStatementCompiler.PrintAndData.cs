using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private void CompileStandardPrintInstruction(BuiltinInstructionSpec spec, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            var mark = _emitter.MarkTempRegs();
            ushort strReg;

            switch (spec.ArgPattern)
            {
                case InstructionArgumentPattern.RawStringNullable:
                    strReg = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(strReg, argSpan.ToString());
                    break;

                case InstructionArgumentPattern.FormStringNullable:
                {
                    StrFormExpr form = ParseFormString(argSpan.ToString(), line, argCol, lineSpan);
                    strReg = _emitter.EmitExprToStrReg(form);
                    break;
                }

                case InstructionArgumentPattern.StrExpr:
                {
                    ReadOnlySpan<char> strippedStrArg = StripComment(argSpan);
                    if (strippedStrArg.IsEmpty)
                    {
                        strReg = _emitter.AllocateStrReg();
                        _emitter.EmitLoadStrLiteral(strReg, string.Empty);
                    }
                    else
                    {
                        ExprNode expr = ParseSingleStrArg(spec.Name, line, strippedStrArg, argCol, lineSpan);
                        ushort rawReg = _emitter.EmitExprToStrReg(expr);
                        if (spec.Name.Contains("FORMS", StringComparison.OrdinalIgnoreCase))
                        {
                            strReg = _emitter.AllocateStrReg();
                            _module.Emit(Instruction.Reg2(OpCode.DynamicEvalStrForm, strReg, rawReg));
                        }
                        else
                        {
                            strReg = rawReg;
                        }
                    }

                    break;
                }

                case InstructionArgumentPattern.PrintV:
                {
                    strReg = _emitter.AllocateStrReg();
                    if (argSpan.IsEmpty)
                    {
                        _emitter.EmitLoadStrLiteral(strReg, string.Empty);
                    }
                    else
                    {
                        TokenStream stream = MakeStream(argSpan.ToString(), line, argCol, lineSpan, LexModeFlags.AnalyzePrintV);
                        _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, strReg));
                        while (!stream.IsAtEnd)
                        {
                            if (stream.Match(ErbTokenKind.Comma))
                            {
                                continue;
                            }

                            ExprNode item = _exprParser.ParseExpression(stream, _fn, _fn.FilePath, _diagnostics, stopAtComma: true);
                            if (item.ValueKind == VariableValueKind.Str)
                            {
                                ushort r = _emitter.EmitExprToStrReg(item);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, r));
                            }
                            else if (item.ValueKind == VariableValueKind.Real)
                            {
                                ushort r = _emitter.EmitExprToIntReg(item);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendReal, r));
                            }
                            else
                            {
                                ushort r = _emitter.EmitExprToIntReg(item);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendInt, r));
                            }

                            if (!stream.Match(ErbTokenKind.Comma))
                            {
                                break;
                            }
                        }

                        _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, strReg));
                    }

                    break;
                }

                default:
                    strReg = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(strReg, argSpan.ToString());
                    break;
            }

            PrintModifierFlags flags = spec.PrintFlags;
            OpCode op;
            if ((flags & PrintModifierFlags.SingleLine) != 0)
            {
                op = OpCode.PrintSingle;
            }
            else if (spec.Name.Contains("PRINTLC", StringComparison.OrdinalIgnoreCase)
                     || spec.Name.Contains("PRINTFORMLC", StringComparison.OrdinalIgnoreCase)
                     || spec.Name.StartsWith("PRINTC", StringComparison.OrdinalIgnoreCase)
                     || spec.Name.StartsWith("PRINTFORMC", StringComparison.OrdinalIgnoreCase))
            {
                op = OpCode.PrintColumn;
            }
            else if ((flags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0)
            {
                op = OpCode.PrintWait;
            }
            else if ((flags & PrintModifierFlags.NewLine) != 0)
            {
                op = OpCode.PrintLine;
            }
            else
            {
                op = OpCode.Print;
            }

            _module.Emit(Instruction.Reg1(op, strReg, aux: (ushort)flags));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompilePrintOrStrDataBlock(
            BuiltinInstructionSpec openSpec,
            PreprocessedLine openLine,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan openSpan,
            ref int index)
        {
            bool isStrData = openSpec.Kind == BuiltinInstructionKind.STRDATA;
            VariableAccessExpr? targetVar = null;
            string? headerTrapMessage = null;
            bool deferArgs = _options.CompatiErrorLine || _options.ReduceArgumentOnLoad == ReduceArgumentOnLoadFlag.NO;

            int hdrDiag = _diagnostics.Count;
            int hdrErr = _diagnostics.ErrorCount;
            if (isStrData)
            {
                if (argSpan.IsEmpty)
                {
                    if (_symbols.TryResolveVariable("RESULTS", null, null, out ResolvedVariable? resVar) && resVar is not null)
                    {
                        targetVar = new VariableAccessExpr(resVar, [new IntLiteralExpr(0, openSpan)], IsBareArrayReference: false, openSpan);
                    }
                }
                else
                {
                    TokenStream ts = MakeStream(argSpan.ToString(), openLine, argCol, openSpan);
                    targetVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                    if (_diagnostics.ErrorCount == hdrErr && targetVar is not null && targetVar.ValueKind != VariableValueKind.Str)
                    {
                        string msg = $"'STRDATA' target '{targetVar.Variable.Name}' must be a string variable.";
                        _diagnostics.ReportWarning("ERA1722", msg, targetVar.Span, _fn.FilePath, null, [targetVar.Variable.Name]);
                        headerTrapMessage = msg;
                        targetVar = null;
                    }
                }
            }
            else if (!argSpan.IsEmpty)
            {
                TokenStream ts = MakeStream(argSpan.ToString(), openLine, argCol, openSpan);
                targetVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                if (_diagnostics.ErrorCount == hdrErr && targetVar is not null && targetVar.ValueKind != VariableValueKind.Int)
                {
                    string msg = $"'{openSpec.Name}' target '{targetVar.Variable.Name}' must be an integer variable.";
                    _diagnostics.ReportWarning("ERA1723", msg, targetVar.Span, _fn.FilePath, null, [openSpec.Name, targetVar.Variable.Name]);
                    headerTrapMessage = msg;
                    targetVar = null;
                }
            }

            if (_diagnostics.ErrorCount > hdrErr && deferArgs)
            {
                headerTrapMessage = _diagnostics.DowngradeErrorsFrom(hdrDiag) ?? "Compile error line.";
                targetVar = null;
            }

            var entries = new List<List<(ExprNode Expr, string? TrapMessage, SourceSpan Span)>>();
            List<(ExprNode Expr, string? TrapMessage, SourceSpan Span)>? activeDataList = null;
            bool closed = false;
            StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            while (index < _lines.Count)
            {
                PreprocessedLine bl = _lines[index++];
                ReadOnlySpan<char> bt = TrimLeadingSpaces(bl.Text.AsSpan());
                if (bt.IsEmpty || bt[0] == '$') continue;

                int bLead = bl.Text.Length - bt.Length;
                SourceSpan bSpan = bl.CreateSpan(bLead, bt.Length);
                ReadFirstKeyword(bt, out ReadOnlySpan<char> bKw, out ReadOnlySpan<char> bRest);

                if (bKw.Equals("ENDDATA", cmp))
                {
                    if (activeDataList is not null)
                    {
                        _diagnostics.ReportError("ERA1724", "Unclosed 'DATALIST' before 'ENDDATA' (missing 'ENDLIST').", bSpan, _fn.FilePath);
                    }

                    closed = true;
                    break;
                }

                if (bKw.Equals("DATALIST", cmp))
                {
                    if (activeDataList is not null)
                    {
                        _diagnostics.ReportError("ERA1725", "Nested 'DATALIST' is not allowed.", bSpan, _fn.FilePath);
                    }

                    activeDataList = [];
                    continue;
                }

                if (bKw.Equals("ENDLIST", cmp))
                {
                    if (activeDataList is null)
                    {
                        _diagnostics.ReportError("ERA1726", "Unmatched 'ENDLIST' without 'DATALIST'.", bSpan, _fn.FilePath);
                    }
                    else
                    {
                        entries.Add(activeDataList);
                        activeDataList = null;
                    }

                    continue;
                }

                if (bKw.Equals("DATA", cmp) || bKw.Equals("DATAFORM", cmp))
                {
                    bool isForm = bKw.Equals("DATAFORM", cmp);
                    ReadOnlySpan<char> payload = bRest;
                    if (!payload.IsEmpty && (payload[0] == ' ' || payload[0] == '\t'))
                    {
                        payload = payload[1..];
                    }

                    int pCol = bl.StartColumn + (bl.Text.Length - payload.Length);
                    string? itemTrap = null;
                    ExprNode segExpr;
                    if (isForm)
                    {
                        int dfDiag = _diagnostics.Count;
                        int dfErr = _diagnostics.ErrorCount;
                        segExpr = ParseFormString(payload.ToString(), bl, pCol, bSpan);
                        if (_diagnostics.ErrorCount > dfErr && deferArgs)
                        {
                            itemTrap = _diagnostics.DowngradeErrorsFrom(dfDiag) ?? "Compile error line.";
                        }
                    }
                    else
                    {
                        segExpr = new StrLiteralExpr(payload.ToString(), bSpan);
                    }

                    if (activeDataList is not null)
                    {
                        activeDataList.Add((segExpr, itemTrap, bSpan));
                    }
                    else
                    {
                        entries.Add([(segExpr, itemTrap, bSpan)]);
                    }

                    continue;
                }

                string badKw = bKw.ToString();
                _diagnostics.ReportError(
                    "ERA1727",
                    $"Invalid instruction '{badKw}' inside '{openSpec.Name}': only DATA, DATAFORM, DATALIST, ENDLIST, and ENDDATA are permitted.",
                    bSpan,
                    _fn.FilePath,
                    null,
                    [badKw, openSpec.Name]);
            }

            if (!closed)
            {
                _diagnostics.ReportError("ERA1728", $"Unclosed '{openSpec.Name}' block in function '@{_fn.Name}' (missing 'ENDDATA').", openSpan, _fn.FilePath, null, [_fn.Name, openSpec.Name]);
                return;
            }

            if (headerTrapMessage is not null)
            {
                _emitter.EmitBuiltinInstruction(
                    BuiltinInstructionKind.THROW,
                    [new StrLiteralExpr(headerTrapMessage, openSpan)]);
                return;
            }

            if (entries.Count == 0)
            {
                return;
            }

            var mark = _emitter.MarkTempRegs();
            BuiltinMethodSpec randSpec = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.RAND];
            ushort choiceReg = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(randSpec, [new IntLiteralExpr(entries.Count, openSpan)], openSpan));

            if (!isStrData && targetVar is not null)
            {
                _emitter.EmitVariableStoreInt(targetVar, choiceReg);
            }

            int tableBase = _module.ReserveJumpTable(entries.Count);
            _module.Emit(Instruction.Reg1(OpCode.JumpTable, choiceReg, immediate: tableBase, aux: (ushort)entries.Count));

            var endJumps = new List<int>(entries.Count);
            PrintModifierFlags itemPrintFlags = openSpec.PrintFlags & (PrintModifierFlags.DefaultColor | PrintModifierFlags.ForceKana);

            for (int eIdx = 0; eIdx < entries.Count; eIdx++)
            {
                _module.PatchJumpTableEntry(tableBase, eIdx, _module.CurrentPc);
                var linesInEntry = entries[eIdx];

                if (isStrData)
                {
                    string? firstTrap = null;
                    SourceSpan trapSpan = openSpan;
                    for (int k = 0; k < linesInEntry.Count; k++)
                    {
                        if (linesInEntry[k].TrapMessage is not null)
                        {
                            firstTrap = linesInEntry[k].TrapMessage;
                            trapSpan = linesInEntry[k].Span;
                            break;
                        }
                    }

                    if (firstTrap is not null)
                    {
                        _emitter.EmitBuiltinInstruction(
                            BuiltinInstructionKind.THROW,
                            [new StrLiteralExpr(firstTrap, trapSpan)]);
                    }
                    else
                    {
                        ushort outReg = _emitter.AllocateStrReg();
                        if (linesInEntry.Count == 1)
                        {
                            _emitter.EmitStrExprInto(linesInEntry[0].Expr, outReg);
                        }
                        else
                        {
                            _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, outReg));
                            int nlIdx = _module.InternString("\n");
                            for (int k = 0; k < linesInEntry.Count; k++)
                            {
                                ushort lr = _emitter.EmitExprToStrReg(linesInEntry[k].Expr);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, lr));
                                if (k + 1 < linesInEntry.Count)
                                {
                                    _module.Emit(Instruction.Reg1(OpCode.StrFormAppendLiteral, outReg, nlIdx));
                                }
                            }

                            _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, outReg));
                        }

                        if (targetVar is not null)
                        {
                            _emitter.EmitVariableStoreStr(targetVar, outReg);
                        }
                    }
                }
                else
                {
                    for (int k = 0; k < linesInEntry.Count; k++)
                    {
                        if (linesInEntry[k].TrapMessage is { } trapMsg)
                        {
                            _emitter.EmitBuiltinInstruction(
                                BuiltinInstructionKind.THROW,
                                [new StrLiteralExpr(trapMsg, linesInEntry[k].Span)]);
                            break;
                        }

                        ushort lr = _emitter.EmitExprToStrReg(linesInEntry[k].Expr);
                        bool hasIntermediateNewLine = k + 1 < linesInEntry.Count;
                        OpCode pOp = hasIntermediateNewLine ? OpCode.PrintLine : OpCode.Print;
                        PrintModifierFlags pf = hasIntermediateNewLine ? (itemPrintFlags | PrintModifierFlags.NewLine) : itemPrintFlags;
                        _module.Emit(Instruction.Reg1(pOp, lr, aux: (ushort)pf));
                    }
                }

                endJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
            }

            int afterBranchesPc = _module.CurrentPc;
            foreach (int j in endJumps)
            {
                _module.PatchImmediate(j, afterBranchesPc);
            }

            if (!isStrData)
            {
                if ((openSpec.PrintFlags & PrintModifierFlags.WaitInput) != 0)
                {
                    ushort emptyReg = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(emptyReg, string.Empty);
                    _module.Emit(Instruction.Reg1(OpCode.PrintWait, emptyReg, aux: (ushort)(openSpec.PrintFlags & (PrintModifierFlags.NewLine | PrintModifierFlags.WaitInput))));
                }
                else if ((openSpec.PrintFlags & PrintModifierFlags.NewLine) != 0)
                {
                    ushort emptyReg = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(emptyReg, string.Empty);
                    _module.Emit(Instruction.Reg1(OpCode.PrintLine, emptyReg, aux: (ushort)PrintModifierFlags.NewLine));
                }
            }

            _emitter.ReleaseTempRegs(mark);
        }
    }
}
