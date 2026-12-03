using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        // --- Loops: FOR/NEXT, REPEAT/REND, WHILE/WEND, DO/LOOP, BREAK, CONTINUE ---

        private void CompileForOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            VariableAccessExpr? counterVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
            if (counterVar is null)
            {
                return;
            }

            if (counterVar.ValueKind != VariableValueKind.Int)
            {
                _diagnostics.ReportError("ERA1750", $"'FOR' counter '{counterVar.Variable.Name}' must be an integer variable.", counterVar.Span, _fn.FilePath, null, [counterVar.Variable.Name]);
                return;
            }

            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1751", "Expected ',' after 'FOR' counter variable.", ts.Current.Span, _fn.FilePath);
                return;
            }

            ExprNode startExpr = ParseCommaItemInt(ts);
            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1752", "Expected ',' before 'FOR' end expression.", ts.Current.Span, _fn.FilePath);
                return;
            }

            ExprNode endExpr = ParseCommaItemInt(ts);
            ExprNode stepExpr = ts.Match(ErbTokenKind.Comma) && !ts.IsAtEnd
                ? ParseCommaItemInt(ts)
                : new IntLiteralExpr(1, lineSpan);

            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1753", $"Unexpected token '{tok}' in 'FOR' header.", ts.Current.Span, _fn.FilePath, null, [tok]);
            }

            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                startExpr = new IntLiteralExpr(0, lineSpan);
                endExpr = new IntLiteralExpr(0, lineSpan);
                stepExpr = new IntLiteralExpr(1, lineSpan);
            }

            ushort cntReg = _emitter.AllocateIntReg();
            ushort endReg = _emitter.AllocateIntReg();
            ushort stepReg = _emitter.AllocateIntReg();

            _emitter.EmitIntExprInto(startExpr, cntReg);
            _emitter.EmitVariableStoreInt(counterVar, cntReg);
            _emitter.EmitIntExprInto(endExpr, endReg);
            _emitter.EmitIntExprInto(stepExpr, stepReg);

            int initInsnIdx = _module.Emit(Instruction.Reg3(OpCode.ForInit, cntReg, endReg, stepReg, immediate: 0, aux: 0));
            int jmpBody = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
            int syncPc = _module.CurrentPc;
            _emitter.EmitVariableStoreInt(counterVar, cntReg);
            int bodyStartPc = _module.CurrentPc;
            _module.PatchImmediate(jmpBody, bodyStartPc);

            _loopStack.Push(new LoopFrame(LoopKind.For, lineSpan)
            {
                InitJumpIndex = initInsnIdx,
                SyncTargetPc = syncPc,
                ForCounterVar = counterVar,
                CntReg = cntReg,
                EndReg = endReg,
                StepReg = stepReg,
            });
        }

        private void CompileNextClose(SourceSpan lineSpan)
        {
            if (_loopStack.Count == 0 || _loopStack.Peek().Kind != LoopKind.For)
            {
                _diagnostics.ReportError("ERA1754", "Unmatched 'NEXT' without open 'FOR' loop.", lineSpan, _fn.FilePath);
                return;
            }

            LoopFrame frame = _loopStack.Pop();
            int continuePc = _module.CurrentPc;
            foreach (int cj in frame.ContinueJumps)
            {
                _module.PatchImmediate(cj, continuePc);
            }

            VariableAccessExpr counterVar = frame.ForCounterVar!;
            _emitter.EmitVariableLoadInt(counterVar, frame.CntReg);
            _module.Emit(Instruction.Reg3(OpCode.ForStep, frame.CntReg, frame.EndReg, frame.StepReg, immediate: frame.SyncTargetPc, aux: 0));
            _emitter.EmitVariableStoreInt(counterVar, frame.CntReg);

            int exitPc = _module.CurrentPc;
            _module.PatchImmediate(frame.InitJumpIndex, exitPc);
            foreach (int bj in frame.BreakJumps)
            {
                _module.PatchImmediate(bj, exitPc);
            }
        }

        private void CompileRepeatOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode countExpr = ParseSingleIntArg("REPEAT", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan, allowReduceArgDefer: true))
            {
                countExpr = new IntLiteralExpr(0, lineSpan);
            }

            ushort endReg = _emitter.AllocateIntReg();
            _emitter.EmitIntExprInto(countExpr, endReg);
            int initIdx = _module.Emit(Instruction.Reg1(OpCode.RepeatInit, endReg, immediate: 0, aux: 0));
            int bodyPc = _module.CurrentPc;

            _loopStack.Push(new LoopFrame(LoopKind.Repeat, lineSpan)
            {
                InitJumpIndex = initIdx,
                BodyStartPc = bodyPc,
                EndReg = endReg,
            });
        }

        private void CompileRendClose(SourceSpan lineSpan)
        {
            if (_loopStack.Count == 0 || _loopStack.Peek().Kind != LoopKind.Repeat)
            {
                _diagnostics.ReportError("ERA1755", "Unmatched 'REND' without open 'REPEAT' loop.", lineSpan, _fn.FilePath);
                return;
            }

            LoopFrame frame = _loopStack.Pop();
            int continuePc = _module.CurrentPc;
            foreach (int cj in frame.ContinueJumps)
            {
                _module.PatchImmediate(cj, continuePc);
            }

            _module.Emit(Instruction.Reg1(OpCode.RepeatStep, frame.EndReg, immediate: frame.BodyStartPc, aux: 0));
            int exitPc = _module.CurrentPc;
            _module.PatchImmediate(frame.InitJumpIndex, exitPc);
            foreach (int bj in frame.BreakJumps)
            {
                _module.PatchImmediate(bj, exitPc);
            }
        }

        private void CompileWhileOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            int condStartPc = _module.CurrentPc;
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode condExpr = ParseSingleConditionArg("WHILE", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan, allowReduceArgDefer: true))
            {
                condExpr = new IntLiteralExpr(0, lineSpan);
            }

            var mark = _emitter.MarkTempRegs();
            ushort condReg = _emitter.EmitExprToIntReg(condExpr);
            int jmpExit = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            _emitter.ReleaseTempRegs(mark);

            _loopStack.Push(new LoopFrame(LoopKind.While, lineSpan)
            {
                InitJumpIndex = jmpExit,
                CondStartPc = condStartPc,
            });
        }

        private void CompileWendClose(SourceSpan lineSpan)
        {
            if (_loopStack.Count == 0 || _loopStack.Peek().Kind != LoopKind.While)
            {
                _diagnostics.ReportError("ERA1756", "Unmatched 'WEND' without open 'WHILE' loop.", lineSpan, _fn.FilePath);
                return;
            }

            LoopFrame frame = _loopStack.Pop();
            foreach (int cj in frame.ContinueJumps)
            {
                _module.PatchImmediate(cj, frame.CondStartPc);
            }

            _module.Emit(Instruction.Simple(OpCode.Jump, immediate: frame.CondStartPc));
            int exitPc = _module.CurrentPc;
            _module.PatchImmediate(frame.InitJumpIndex, exitPc);
            foreach (int bj in frame.BreakJumps)
            {
                _module.PatchImmediate(bj, exitPc);
            }
        }

        private void CompileDoOpen(SourceSpan lineSpan)
        {
            _loopStack.Push(new LoopFrame(LoopKind.Do, lineSpan)
            {
                BodyStartPc = _module.CurrentPc,
            });
        }

        private void CompileLoopClose(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (_loopStack.Count == 0 || _loopStack.Peek().Kind != LoopKind.Do)
            {
                _diagnostics.ReportError("ERA1757", "Unmatched 'LOOP' without open 'DO' block.", lineSpan, _fn.FilePath);
                return;
            }

            LoopFrame frame = _loopStack.Pop();
            int condPc = _module.CurrentPc;
            foreach (int cj in frame.ContinueJumps)
            {
                _module.PatchImmediate(cj, condPc);
            }

            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode condExpr = ParseSingleConditionArg("LOOP", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                condExpr = new IntLiteralExpr(0, lineSpan);
            }

            var mark = _emitter.MarkTempRegs();
            ushort condReg = _emitter.EmitExprToIntReg(condExpr);
            _module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, condReg, immediate: frame.BodyStartPc));
            _emitter.ReleaseTempRegs(mark);

            int exitPc = _module.CurrentPc;
            foreach (int bj in frame.BreakJumps)
            {
                _module.PatchImmediate(bj, exitPc);
            }
        }

        private void CompileBreak(SourceSpan lineSpan)
        {
            if (_loopStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1758", "'BREAK' cannot be used outside a loop.", lineSpan, _fn.FilePath);
                return;
            }

            LoopFrame frame = _loopStack.Peek();
            if (frame.Kind == LoopKind.For && frame.ForCounterVar is not null)
            {
                var mark = _emitter.MarkTempRegs();
                ushort cur = _emitter.AllocateIntReg();
                _emitter.EmitVariableLoadInt(frame.ForCounterVar, cur);
                _module.Emit(Instruction.Reg3(OpCode.AddInt, cur, cur, frame.StepReg));
                _emitter.EmitVariableStoreInt(frame.ForCounterVar, cur);
                _emitter.ReleaseTempRegs(mark);
            }
            else if (frame.Kind == LoopKind.Repeat && _symbols.TryResolveVariable("COUNT", null, null, out ResolvedVariable? countVar) && countVar is not null)
            {
                var mark = _emitter.MarkTempRegs();
                var countAccess = new VariableAccessExpr(countVar, [new IntLiteralExpr(0, lineSpan)], IsBareArrayReference: false, lineSpan);
                ushort cur = _emitter.AllocateIntReg();
                ushort one = _emitter.AllocateIntReg();
                _emitter.EmitVariableLoadInt(countAccess, cur);
                _emitter.EmitLoadIntLiteral(one, 1L);
                _module.Emit(Instruction.Reg3(OpCode.AddInt, cur, cur, one));
                _emitter.EmitVariableStoreInt(countAccess, cur);
                _emitter.ReleaseTempRegs(mark);
            }

            frame.BreakJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
        }

        private void CompileContinue(SourceSpan lineSpan)
        {
            if (_loopStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1759", "'CONTINUE' cannot be used outside a loop.", lineSpan, _fn.FilePath);
                return;
            }

            LoopFrame frame = _loopStack.Peek();
            frame.ContinueJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
        }
    }
}
