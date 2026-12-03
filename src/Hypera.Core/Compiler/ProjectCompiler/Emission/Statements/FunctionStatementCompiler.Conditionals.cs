using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        // --- IF / ELSEIF / ELSE / ENDIF / SIF ---

        private void CompileIfOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode cond = ParseSingleConditionArg("IF", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                cond = new IntLiteralExpr(0, lineSpan);
            }

            var mark = _emitter.MarkTempRegs();
            ushort condReg = _emitter.EmitExprToIntReg(cond);
            int jmpFalse = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            _emitter.ReleaseTempRegs(mark);

            _ifStack.Push(new IfBlockFrame(lineSpan) { LastFalseJumpIndex = jmpFalse });
        }

        private void CompileElseIf(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (_ifStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1730", "Unmatched 'ELSEIF' outside any 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            IfBlockFrame frame = _ifStack.Peek();
            if (frame.HasSeenElse)
            {
                _diagnostics.ReportError("ERA1731", "'ELSEIF' cannot appear after 'ELSE' in the same 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
            _module.PatchImmediate(frame.LastFalseJumpIndex, _module.CurrentPc);

            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode cond = ParseSingleConditionArg("ELSEIF", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                cond = new IntLiteralExpr(0, lineSpan);
            }

            var mark = _emitter.MarkTempRegs();
            ushort condReg = _emitter.EmitExprToIntReg(cond);
            frame.LastFalseJumpIndex = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileElse(SourceSpan lineSpan)
        {
            if (_ifStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1732", "Unmatched 'ELSE' outside any 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            IfBlockFrame frame = _ifStack.Peek();
            if (frame.HasSeenElse)
            {
                _diagnostics.ReportError("ERA1733", "Duplicate 'ELSE' in the same 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            frame.HasSeenElse = true;
            frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
            _module.PatchImmediate(frame.LastFalseJumpIndex, _module.CurrentPc);
            frame.LastFalseJumpIndex = -1;
        }

        private void CompileEndIf(SourceSpan lineSpan)
        {
            if (_ifStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1734", "Unmatched 'ENDIF' outside any 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            IfBlockFrame frame = _ifStack.Pop();
            int endPc = _module.CurrentPc;
            if (frame.LastFalseJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.LastFalseJumpIndex, endPc);
            }

            foreach (int jmp in frame.EndJumps)
            {
                _module.PatchImmediate(jmp, endPc);
            }
        }

        private void CompileSif(PreprocessedLine sifLine, ReadOnlySpan<char> argSpan, int argCol, SourceSpan sifSpan, ref int nextIndex)
        {
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode cond = ParseSingleConditionArg("SIF", sifLine, argSpan, argCol, sifSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, sifSpan))
            {
                // Skip the SIF target line without emitting it so source-map PC monotonicity is preserved.
                if (nextIndex < _lines.Count)
                {
                    nextIndex++;
                }

                return;
            }

            if (nextIndex >= _lines.Count)
            {
                _diagnostics.ReportError("ERA1735", "'SIF' at end of function has no target statement.", sifSpan, _fn.FilePath);
                return;
            }

            PreprocessedLine targetLine = _lines[nextIndex];
            ReadOnlySpan<char> targetTrimmed = TrimLeadingSpaces(targetLine.Text.AsSpan());
            if (targetTrimmed.IsEmpty || targetTrimmed[0] == '$')
            {
                _diagnostics.ReportError("ERA1736", "Goto '$label' cannot be the target of 'SIF'.", targetLine.CreateSpan(0, targetLine.Text.Length), _fn.FilePath);
                return;
            }

            ReadFirstKeyword(targetTrimmed, out ReadOnlySpan<char> targetKw, out _);
            if (!targetKw.IsEmpty
                && BuiltinInstructionCatalog.TryGet(targetKw.ToString(), _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? targetSpec)
                && targetSpec is { IsPartial: true })
            {
                _diagnostics.ReportError(
                    "ERA1737",
                    $"Block/partial instruction '{targetSpec.Name}' cannot be the target of 'SIF'.",
                    targetLine.CreateSpan(0, targetLine.Text.Length),
                    _fn.FilePath,
                    null,
                    [targetSpec.Name]);
                return;
            }

            bool hasInterveningBlankOrCommentLine = targetLine.LineNo > sifLine.EndLineNo + 1;
            if (hasInterveningBlankOrCommentLine && _options.SifBlankLineBehavior == SifBlankLineBehavior.EramakerBlankLineConsumesCondition)
            {
                var m = _emitter.MarkTempRegs();
                _ = _emitter.EmitExprToIntReg(cond);
                _emitter.ReleaseTempRegs(m);
                CompileStatementAt(ref nextIndex);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            ushort condReg = _emitter.EmitExprToIntReg(cond);
            int jmpSkip = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            _emitter.ReleaseTempRegs(mark);

            CompileStatementAt(ref nextIndex);
            _module.PatchImmediate(jmpSkip, _module.CurrentPc);
        }

        // --- SELECTCASE / CASE / CASEELSE / ENDSELECT ---

        private void CompileSelectCaseOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (argSpan.IsEmpty)
            {
                _diagnostics.ReportError("ERA1740", "Missing expression after 'SELECTCASE'.", lineSpan, _fn.FilePath);
                return;
            }

            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode subject = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1741", $"Unexpected token '{tok}' in 'SELECTCASE'.", ts.Current.Span, _fn.FilePath, null, [tok]);
            }

            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                subject = new IntLiteralExpr(0, lineSpan);
            }

            ushort subjectReg;
            if (subject.ValueKind == VariableValueKind.Str)
            {
                subjectReg = _emitter.AllocateStrReg();
                _emitter.EmitStrExprInto(subject, subjectReg);
            }
            else
            {
                subjectReg = _emitter.AllocateIntReg();
                _emitter.EmitIntExprInto(subject, subjectReg);
            }

            _selectStack.Push(new SelectCaseFrame(lineSpan, subject.ValueKind, subjectReg));
        }

        private void CompileCaseClause(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (_selectStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1742", "Unmatched 'CASE' outside any 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            SelectCaseFrame frame = _selectStack.Peek();
            if (frame.HasSeenCaseElse)
            {
                _diagnostics.ReportError("ERA1743", "'CASE' cannot appear after 'CASEELSE'.", lineSpan, _fn.FilePath);
                return;
            }

            if (frame.HasSeenAnyClause)
            {
                frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                if (frame.PendingMissJumpIndex >= 0)
                {
                    _module.PatchImmediate(frame.PendingMissJumpIndex, _module.CurrentPc);
                    frame.PendingMissJumpIndex = -1;
                }
            }
            else if (frame.PreCaseDispatchJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PreCaseDispatchJumpIndex, _module.CurrentPc);
                frame.PreCaseDispatchJumpIndex = -1;
            }

            frame.HasSeenAnyClause = true;
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ImmutableArray<CaseClauseCondition> conditions = _exprParser.ParseCaseClauseConditions(ts, frame.SubjectKind, _fn, _fn.FilePath, _diagnostics);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                frame.PendingMissJumpIndex = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                return;
            }

            var matchBodyJumps = new List<int>(conditions.Length);
            foreach (CaseClauseCondition c in conditions)
            {
                var mark = _emitter.MarkTempRegs();
                ushort cmpReg = _emitter.AllocateIntReg();

                switch (c.Kind)
                {
                    case CaseMatchKind.Exact:
                        if (frame.SubjectKind == VariableValueKind.Str)
                        {
                            ushort valReg = _emitter.EmitExprToStrReg(c.PrimaryExpr);
                            _module.Emit(Instruction.Reg3(OpCode.CmpEqStr, cmpReg, frame.SubjectReg, valReg));
                        }
                        else if (frame.SubjectKind == VariableValueKind.Real)
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            _module.Emit(Instruction.Reg3(OpCode.CmpEqReal, cmpReg, frame.SubjectReg, valReg));
                        }
                        else
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            _module.Emit(Instruction.Reg3(OpCode.CmpEqInt, cmpReg, frame.SubjectReg, valReg));
                        }

                        matchBodyJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, cmpReg, immediate: 0)));
                        break;

                    case CaseMatchKind.IsRelational:
                        if (frame.SubjectKind == VariableValueKind.Str)
                        {
                            ushort valReg = _emitter.EmitExprToStrReg(c.PrimaryExpr);
                            OpCode strOp = c.RelationalOperator switch
                            {
                                OperatorKind.Equal => OpCode.CmpEqStr,
                                OperatorKind.NotEqual => OpCode.CmpNeStr,
                                OperatorKind.Less => OpCode.CmpLtStr,
                                OperatorKind.LessEqual => OpCode.CmpLeStr,
                                OperatorKind.Greater => OpCode.CmpGtStr,
                                OperatorKind.GreaterEqual => OpCode.CmpGeStr,
                                _ => OpCode.CmpEqStr,
                            };
                            _module.Emit(Instruction.Reg3(strOp, cmpReg, frame.SubjectReg, valReg));
                        }
                        else if (frame.SubjectKind == VariableValueKind.Real)
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            OpCode realOp = c.RelationalOperator switch
                            {
                                OperatorKind.Equal => OpCode.CmpEqReal,
                                OperatorKind.NotEqual => OpCode.CmpNeReal,
                                OperatorKind.Less => OpCode.CmpLtReal,
                                OperatorKind.LessEqual => OpCode.CmpLeReal,
                                OperatorKind.Greater => OpCode.CmpGtReal,
                                OperatorKind.GreaterEqual => OpCode.CmpGeReal,
                                _ => OpCode.CmpEqReal,
                            };
                            _module.Emit(Instruction.Reg3(realOp, cmpReg, frame.SubjectReg, valReg));
                        }
                        else
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            OpCode intOp = c.RelationalOperator switch
                            {
                                OperatorKind.Equal => OpCode.CmpEqInt,
                                OperatorKind.NotEqual => OpCode.CmpNeInt,
                                OperatorKind.Less => OpCode.CmpLtInt,
                                OperatorKind.LessEqual => OpCode.CmpLeInt,
                                OperatorKind.Greater => OpCode.CmpGtInt,
                                OperatorKind.GreaterEqual => OpCode.CmpGeInt,
                                _ => OpCode.CmpEqInt,
                            };
                            _module.Emit(Instruction.Reg3(intOp, cmpReg, frame.SubjectReg, valReg));
                        }

                        matchBodyJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, cmpReg, immediate: 0)));
                        break;

                    case CaseMatchKind.RangeTo:
                        {
                            ushort geReg = _emitter.AllocateIntReg();
                            ExprNode upper = c.SecondaryExpr ?? c.PrimaryExpr;
                            if (frame.SubjectKind == VariableValueKind.Str)
                            {
                                ushort lo = _emitter.EmitExprToStrReg(c.PrimaryExpr);
                                ushort hi = _emitter.EmitExprToStrReg(upper);
                                _module.Emit(Instruction.Reg3(OpCode.CmpGeStr, geReg, frame.SubjectReg, lo));
                                _module.Emit(Instruction.Reg3(OpCode.CmpLeStr, cmpReg, frame.SubjectReg, hi));
                            }
                            else if (frame.SubjectKind == VariableValueKind.Real)
                            {
                                ushort lo = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                                ushort hi = _emitter.EmitExprToIntReg(upper);
                                _module.Emit(Instruction.Reg3(OpCode.CmpGeReal, geReg, frame.SubjectReg, lo));
                                _module.Emit(Instruction.Reg3(OpCode.CmpLeReal, cmpReg, frame.SubjectReg, hi));
                            }
                            else
                            {
                                ushort lo = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                                ushort hi = _emitter.EmitExprToIntReg(upper);
                                _module.Emit(Instruction.Reg3(OpCode.CmpGeInt, geReg, frame.SubjectReg, lo));
                                _module.Emit(Instruction.Reg3(OpCode.CmpLeInt, cmpReg, frame.SubjectReg, hi));
                            }

                            _module.Emit(Instruction.Reg3(OpCode.LogicalAnd, cmpReg, geReg, cmpReg));
                            matchBodyJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, cmpReg, immediate: 0)));
                            break;
                        }
                }

                _emitter.ReleaseTempRegs(mark);
            }

            frame.PendingMissJumpIndex = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
            int bodyStartPc = _module.CurrentPc;
            foreach (int j in matchBodyJumps)
            {
                _module.PatchImmediate(j, bodyStartPc);
            }
        }

        private void CompileCaseElse(SourceSpan lineSpan)
        {
            if (_selectStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1745", "Unmatched 'CASEELSE' outside any 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            SelectCaseFrame frame = _selectStack.Peek();
            if (frame.HasSeenCaseElse)
            {
                _diagnostics.ReportError("ERA1746", "Duplicate 'CASEELSE' in 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            if (frame.HasSeenAnyClause)
            {
                frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                if (frame.PendingMissJumpIndex >= 0)
                {
                    _module.PatchImmediate(frame.PendingMissJumpIndex, _module.CurrentPc);
                    frame.PendingMissJumpIndex = -1;
                }
            }
            else if (frame.PreCaseDispatchJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PreCaseDispatchJumpIndex, _module.CurrentPc);
                frame.PreCaseDispatchJumpIndex = -1;
            }

            frame.HasSeenAnyClause = true;
            frame.HasSeenCaseElse = true;
        }

        private void CompileEndSelect(SourceSpan lineSpan)
        {
            if (_selectStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1747", "Unmatched 'ENDSELECT' outside any 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            SelectCaseFrame frame = _selectStack.Pop();
            int endPc = _module.CurrentPc;
            if (frame.PreCaseDispatchJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PreCaseDispatchJumpIndex, endPc);
            }

            if (frame.PendingMissJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PendingMissJumpIndex, endPc);
            }

            foreach (int j in frame.EndJumps)
            {
                _module.PatchImmediate(j, endPc);
            }
        }
    }
}
