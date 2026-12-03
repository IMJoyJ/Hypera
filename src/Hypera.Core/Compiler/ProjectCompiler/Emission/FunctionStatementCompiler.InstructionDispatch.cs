using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private void CompileInstruction(
            BuiltinInstructionSpec spec,
            PreprocessedLine line,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan lineSpan,
            ref int index)
        {
            index++;

            if (spec.ArgPattern == InstructionArgumentPattern.Void && !argSpan.IsEmpty)
            {
                if (IsCommentStartAt(argSpan, 0, _options.EnableSpecialCommentPrefixes, _isDebugMode))
                {
                    argSpan = ReadOnlySpan<char>.Empty;
                }
                else
                {
                    _diagnostics.ReportError("ERA1570", $"Instruction '{spec.Name}' does not accept arguments.", lineSpan, _fn.FilePath, null, [spec.Name]);
                    return;
                }
            }

            if ((spec.Traits & InstructionTraitFlags.IsPrint) != 0
                && !spec.IsPrintData
                && (spec.Traits & InstructionTraitFlags.IsInput) == 0
                && spec.Kind is not (BuiltinInstructionKind.PRINTBUTTON
                    or BuiltinInstructionKind.PRINTBUTTONC
                    or BuiltinInstructionKind.PRINTBUTTONLC
                    or BuiltinInstructionKind.PRINTPLAIN
                    or BuiltinInstructionKind.PRINTPLAINFORM
                    or BuiltinInstructionKind.BAR
                    or BuiltinInstructionKind.BARL
                    or BuiltinInstructionKind.CLEARLINE
                    or BuiltinInstructionKind.REUSELASTLINE
                    or BuiltinInstructionKind.WAIT
                    or BuiltinInstructionKind.FORCEWAIT
                    or BuiltinInstructionKind.WAITANYKEY
                    or BuiltinInstructionKind.TWAIT))
            {
                CompileStandardPrintInstruction(spec, line, argSpan, argCol, lineSpan);
                return;
            }

            if (spec.IsPrintData || spec.Kind == BuiltinInstructionKind.STRDATA)
            {
                CompilePrintOrStrDataBlock(spec, line, argSpan, argCol, lineSpan, ref index);
                return;
            }

            switch (spec.Kind)
            {
                case BuiltinInstructionKind.VARI:
                case BuiltinInstructionKind.VARS:
                    CompileScopedVarRuntimeInit(spec.Kind == BuiltinInstructionKind.VARS, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.IF:
                    CompileIfOpen(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.ELSEIF:
                    CompileElseIf(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.ELSE:
                    CompileElse(lineSpan);
                    return;

                case BuiltinInstructionKind.ENDIF:
                    CompileEndIf(lineSpan);
                    return;

                case BuiltinInstructionKind.SIF:
                    CompileSif(line, argSpan, argCol, lineSpan, ref index);
                    return;

                case BuiltinInstructionKind.SELECTCASE:
                    CompileSelectCaseOpen(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CASE:
                    CompileCaseClause(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CASEELSE:
                    CompileCaseElse(lineSpan);
                    return;

                case BuiltinInstructionKind.ENDSELECT:
                    CompileEndSelect(lineSpan);
                    return;

                case BuiltinInstructionKind.FOR:
                    CompileForOpen(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.NEXT:
                    CompileNextClose(lineSpan);
                    return;

                case BuiltinInstructionKind.REPEAT:
                    CompileRepeatOpen(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.REND:
                    CompileRendClose(lineSpan);
                    return;

                case BuiltinInstructionKind.WHILE:
                    CompileWhileOpen(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.WEND:
                    CompileWendClose(lineSpan);
                    return;

                case BuiltinInstructionKind.DO:
                    CompileDoOpen(lineSpan);
                    return;

                case BuiltinInstructionKind.LOOP:
                    CompileLoopClose(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.BREAK:
                    CompileBreak(lineSpan);
                    return;

                case BuiltinInstructionKind.CONTINUE:
                    CompileContinue(lineSpan);
                    return;

                case BuiltinInstructionKind.GOTO:
                case BuiltinInstructionKind.TRYGOTO:
                case BuiltinInstructionKind.TRYCGOTO:
                    CompileStaticGoto(spec, argSpan, lineSpan);
                    return;

                case BuiltinInstructionKind.GOTOFORM:
                case BuiltinInstructionKind.TRYGOTOFORM:
                case BuiltinInstructionKind.TRYCGOTOFORM:
                    CompileDynamicGoto(spec, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.TRYGOTOLIST:
                    CompileTryGotoList(lineSpan, ref index);
                    return;

                case BuiltinInstructionKind.CALL:
                case BuiltinInstructionKind.TRYCALL:
                case BuiltinInstructionKind.TRYCCALL:
                case BuiltinInstructionKind.JUMP:
                case BuiltinInstructionKind.TRYJUMP:
                case BuiltinInstructionKind.TRYCJUMP:
                    CompileStaticCallOrJump(spec, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CALLFORM:
                case BuiltinInstructionKind.TRYCALLFORM:
                case BuiltinInstructionKind.TRYCCALLFORM:
                case BuiltinInstructionKind.JUMPFORM:
                case BuiltinInstructionKind.TRYJUMPFORM:
                case BuiltinInstructionKind.TRYCJUMPFORM:
                    CompileDynamicCallOrJump(spec, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CATCH:
                    CompileCatch(lineSpan);
                    return;

                case BuiltinInstructionKind.ENDCATCH:
                    CompileEndCatch(lineSpan);
                    return;

                case BuiltinInstructionKind.TRYCALLLIST:
                case BuiltinInstructionKind.TRYJUMPLIST:
                    CompileTryCallOrJumpList(spec.Kind == BuiltinInstructionKind.TRYJUMPLIST, lineSpan, ref index);
                    return;

                case BuiltinInstructionKind.FUNC:
                case BuiltinInstructionKind.ENDFUNC:
                    _diagnostics.ReportError("ERA1720", $"'{spec.Name}' can only appear inside a 'TRYCALLLIST'/'TRYJUMPLIST'/'TRYGOTOLIST' block.", lineSpan, _fn.FilePath, null, [spec.Name]);
                    return;

                case BuiltinInstructionKind.DATA:
                case BuiltinInstructionKind.DATAFORM:
                case BuiltinInstructionKind.DATALIST:
                case BuiltinInstructionKind.ENDLIST:
                case BuiltinInstructionKind.ENDDATA:
                    _diagnostics.ReportError("ERA1721", $"'{spec.Name}' can only appear inside a 'PRINTDATA*' or 'STRDATA' block.", lineSpan, _fn.FilePath, null, [spec.Name]);
                    return;

                case BuiltinInstructionKind.CALLF:
                case BuiltinInstructionKind.TRYCALLF:
                    CompileStaticCallF(spec.Kind == BuiltinInstructionKind.TRYCALLF, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CALLFORMF:
                case BuiltinInstructionKind.TRYCALLFORMF:
                    CompileDynamicCallF(spec.Kind == BuiltinInstructionKind.TRYCALLFORMF, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CALLEVENT:
                    CompileCallEvent(argSpan, lineSpan);
                    return;

                case BuiltinInstructionKind.CALLSHARP:
                    CompileCallSharp(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.RETURN:
                    CompileReturn(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.RETURNFORM:
                    CompileReturnForm(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.RETURNF:
                    CompileReturnF(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.RESTART:
                    _module.Emit(Instruction.Simple(OpCode.Jump, immediate: _fn.RestartBodyPc));
                    return;

                case BuiltinInstructionKind.BEGIN:
                case BuiltinInstructionKind.FORCE_BEGIN:
                    CompileBeginPhase(spec.Kind == BuiltinInstructionKind.FORCE_BEGIN, argSpan, lineSpan);
                    return;

                case BuiltinInstructionKind.SAVEGAME:
                    _module.Emit(Instruction.Simple(OpCode.BeginSystemPhase, immediate: (int)SystemPhaseKind.SaveGame));
                    return;

                case BuiltinInstructionKind.LOADGAME:
                    _module.Emit(Instruction.Simple(OpCode.BeginSystemPhase, immediate: (int)SystemPhaseKind.LoadGame));
                    return;

                case BuiltinInstructionKind.QUIT:
                    _module.Emit(Instruction.Simple(OpCode.BeginSystemPhase, immediate: (int)SystemPhaseKind.Quit));
                    return;

                case BuiltinInstructionKind.QUIT_AND_RESTART:
                    _module.Emit(Instruction.Simple(OpCode.BeginSystemPhase, immediate: (int)SystemPhaseKind.QuitAndRestart));
                    return;

                case BuiltinInstructionKind.FORCE_QUIT:
                    _module.Emit(Instruction.Simple(OpCode.BeginSystemPhase, immediate: (int)SystemPhaseKind.ForceQuit, aux: 0x8000));
                    return;

                case BuiltinInstructionKind.FORCE_QUIT_AND_RESTART:
                    _module.Emit(Instruction.Simple(OpCode.BeginSystemPhase, immediate: (int)SystemPhaseKind.ForceQuitAndRestart, aux: 0x8000));
                    return;

                case BuiltinInstructionKind.PRINTPLAIN:
                case BuiltinInstructionKind.PRINTPLAINFORM:
                {
                    var m = _emitter.MarkTempRegs();
                    ExprNode sExpr = spec.Kind == BuiltinInstructionKind.PRINTPLAINFORM
                        ? ParseFormString(argSpan.ToString(), line, argCol, lineSpan)
                        : new StrLiteralExpr(argSpan.ToString(), lineSpan);
                    ushort sr = _emitter.EmitExprToStrReg(sExpr);
                    _module.Emit(Instruction.Reg1(OpCode.Print, sr, aux: (ushort)PrintModifierFlags.PlainText));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.DEBUGPRINT:
                case BuiltinInstructionKind.DEBUGPRINTL:
                case BuiltinInstructionKind.DEBUGPRINTFORM:
                case BuiltinInstructionKind.DEBUGPRINTFORML:
                {
                    int guardPc = _module.Emit(Instruction.Simple(OpCode.BeginDebugGuard, immediate: 0, aux: 0));
                    var m = _emitter.MarkTempRegs();
                    bool isForm = spec.Kind is BuiltinInstructionKind.DEBUGPRINTFORM or BuiltinInstructionKind.DEBUGPRINTFORML;
                    ExprNode sExpr = isForm
                        ? ParseFormString(argSpan.ToString(), line, argCol, lineSpan)
                        : new StrLiteralExpr(argSpan.ToString(), lineSpan);
                    ushort sr = _emitter.EmitExprToStrReg(sExpr);
                    OpCode op = (spec.PrintFlags & PrintModifierFlags.NewLine) != 0 ? OpCode.PrintLine : OpCode.Print;
                    _module.Emit(Instruction.Reg1(op, sr, aux: (ushort)spec.PrintFlags));
                    _emitter.ReleaseTempRegs(m);
                    _module.PatchImmediate(guardPc, _module.CurrentPc);
                    return;
                }

                case BuiltinInstructionKind.DEBUGCLEAR:
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.DEBUGCLEAR, []);
                    return;

                case BuiltinInstructionKind.PRINTBUTTON:
                case BuiltinInstructionKind.PRINTBUTTONC:
                case BuiltinInstructionKind.PRINTBUTTONLC:
                    CompilePrintButton(spec, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.BAR:
                case BuiltinInstructionKind.BARL:
                    CompileBar(spec.Kind == BuiltinInstructionKind.BARL, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.DRAWLINE:
                    _module.Emit(Instruction.Simple(OpCode.DrawLine, aux: 0));
                    return;

                case BuiltinInstructionKind.CUSTOMDRAWLINE:
                {
                    if (argSpan.IsEmpty)
                    {
                        _diagnostics.ReportError("ERA1571", "Missing string argument for 'CUSTOMDRAWLINE'.", lineSpan, _fn.FilePath);
                        return;
                    }

                    var m = _emitter.MarkTempRegs();
                    ushort sr = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(sr, argSpan.ToString());
                    _module.Emit(Instruction.Reg1(OpCode.DrawLine, sr, aux: 1));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.DRAWLINEFORM:
                {
                    var m = _emitter.MarkTempRegs();
                    StrFormExpr form = ParseFormString(argSpan.ToString(), line, argCol, lineSpan);
                    ushort sr = _emitter.EmitExprToStrReg(form);
                    _module.Emit(Instruction.Reg1(OpCode.DrawLine, sr, aux: 1));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.CLEARLINE:
                {
                    var m = _emitter.MarkTempRegs();
                    ExprNode nExpr = ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan);
                    ushort r = _emitter.EmitExprToIntReg(nExpr);
                    _module.Emit(Instruction.Reg1(OpCode.ClearLine, r));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.REUSELASTLINE:
                {
                    var m = _emitter.MarkTempRegs();
                    StrFormExpr form = ParseFormString(argSpan.ToString(), line, argCol, lineSpan);
                    ushort sr = _emitter.EmitExprToStrReg(form);
                    _module.Emit(Instruction.Reg1(OpCode.ReuseLastLine, sr));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.HTML_PRINT:
                case BuiltinInstructionKind.HTML_PRINT_ISLAND:
                    CompileHtmlPrint(spec.Kind == BuiltinInstructionKind.HTML_PRINT_ISLAND, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.HTML_PRINT_ISLAND_CLEAR:
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.HTML_PRINT_ISLAND_CLEAR, []);
                    return;

                case BuiltinInstructionKind.HTML_TAGSPLIT:
                    CompileHtmlTagSplit(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.PRINT_IMG:
                    CompilePrintImg(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.PRINT_RECT:
                case BuiltinInstructionKind.PRINT_SPACE:
                    CompilePrintShape(spec.Kind == BuiltinInstructionKind.PRINT_SPACE, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.SETCOLOR:
                case BuiltinInstructionKind.SETBGCOLOR:
                    CompileSetColor(spec.Kind == BuiltinInstructionKind.SETBGCOLOR, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.SETCOLORBYNAME:
                case BuiltinInstructionKind.SETBGCOLORBYNAME:
                    CompileSetColorByName(spec.Kind == BuiltinInstructionKind.SETBGCOLORBYNAME, argSpan, lineSpan);
                    return;

                case BuiltinInstructionKind.RESETCOLOR:
                    _module.Emit(Instruction.Simple(OpCode.SetColor, aux: 0xFFFF));
                    return;

                case BuiltinInstructionKind.RESETBGCOLOR:
                    _module.Emit(Instruction.Simple(OpCode.SetBgColor, aux: 0xFFFF));
                    return;

                case BuiltinInstructionKind.FONTSTYLE:
                {
                    var m = _emitter.MarkTempRegs();
                    ExprNode styleExpr = argSpan.IsEmpty ? new IntLiteralExpr(0, lineSpan) : ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan);
                    ushort r = _emitter.EmitExprToIntReg(styleExpr);
                    _module.Emit(Instruction.Reg1(OpCode.SetStyle, r));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.FONTBOLD:
                case BuiltinInstructionKind.FONTITALIC:
                {
                    var m = _emitter.MarkTempRegs();
                    long flagBit = spec.Kind == BuiltinInstructionKind.FONTBOLD ? 1L : 2L;
                    BuiltinMethodSpec getStyle = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.GETSTYLE];
                    ushort curReg = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(getStyle, [], lineSpan));
                    ushort bitReg = _emitter.AllocateIntReg();
                    _emitter.EmitLoadIntLiteral(bitReg, flagBit);
                    _module.Emit(Instruction.Reg3(OpCode.BitOr, curReg, curReg, bitReg));
                    _module.Emit(Instruction.Reg1(OpCode.SetStyle, curReg));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.FONTREGULAR:
                    _module.Emit(Instruction.Simple(OpCode.SetStyle, aux: 0xFFFF));
                    return;

                case BuiltinInstructionKind.SETFONT:
                {
                    if (argSpan.IsEmpty)
                    {
                        _module.Emit(Instruction.Simple(OpCode.SetFont, aux: 0xFFFF));
                        return;
                    }

                    var m = _emitter.MarkTempRegs();
                    ExprNode fExpr = ParseSingleStrArg(spec.Name, line, argSpan, argCol, lineSpan);
                    ushort sr = _emitter.EmitExprToStrReg(fExpr);
                    _module.Emit(Instruction.Reg1(OpCode.SetFont, sr));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.ALIGNMENT:
                {
                    string align = StripComment(argSpan).Trim().ToString().ToUpperInvariant();
                    if (align is not ("LEFT" or "CENTER" or "RIGHT"))
                    {
                        string rawAlign = argSpan.ToString();
                        _diagnostics.ReportError("ERA1572", $"Invalid ALIGNMENT keyword '{rawAlign}': expected LEFT, CENTER, or RIGHT.", lineSpan, _fn.FilePath, null, [rawAlign]);
                        return;
                    }

                    var m = _emitter.MarkTempRegs();
                    ushort sr = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(sr, align);
                    _module.Emit(Instruction.Reg1(OpCode.SetAlignment, sr));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.WAIT:
                case BuiltinInstructionKind.WAITANYKEY:
                    _module.Emit(Instruction.Simple(
                        OpCode.WaitInput,
                        aux: (ushort)InputRequestKind.AnyKey | (ushort)WaitInputFlags.CanSkipWithMessageSkip));
                    return;

                case BuiltinInstructionKind.FORCEWAIT:
                    _module.Emit(Instruction.Simple(OpCode.WaitInput, aux: (ushort)InputRequestKind.AnyKey));
                    return;

                case BuiltinInstructionKind.AWAIT:
                {
                    var m = _emitter.MarkTempRegs();
                    ExprNode msExpr = argSpan.IsEmpty ? new IntLiteralExpr(1, lineSpan) : ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan);
                    ushort r = _emitter.EmitExprToIntReg(msExpr);
                    _module.Emit(Instruction.Reg1(OpCode.AwaitMillis, r, aux: 1));
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                case BuiltinInstructionKind.TWAIT:
                {
                    List<ExprNode?> args = ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 2, maxCount: 2, static _ => VariableValueKind.Int);
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.TWAIT, args);
                    return;
                }

                case BuiltinInstructionKind.INPUT:
                case BuiltinInstructionKind.ONEINPUT:
                case BuiltinInstructionKind.BINPUT:
                case BuiltinInstructionKind.ONEBINPUT:
                {
                    List<ExprNode?> args = argSpan.IsEmpty
                        ? []
                        : ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 0, maxCount: 3, static _ => VariableValueKind.Int);
                    _emitter.EmitBuiltinInstruction(spec.Kind, args);
                    return;
                }

                case BuiltinInstructionKind.INPUTS:
                case BuiltinInstructionKind.ONEINPUTS:
                case BuiltinInstructionKind.BINPUTS:
                case BuiltinInstructionKind.ONEBINPUTS:
                {
                    List<ExprNode?> args = CompileStringInputArgs(line, argSpan, argCol, lineSpan);
                    _emitter.EmitBuiltinInstruction(spec.Kind, args);
                    return;
                }

                case BuiltinInstructionKind.TINPUT:
                case BuiltinInstructionKind.TONEINPUT:
                case BuiltinInstructionKind.TINPUTNF:
                case BuiltinInstructionKind.TONEINPUTNF:
                {
                    List<ExprNode?> args = ParseCommaExprList(
                        line,
                        argSpan,
                        argCol,
                        lineSpan,
                        minCount: 2,
                        maxCount: 6,
                        static i => i == 3 ? VariableValueKind.Str : VariableValueKind.Int);
                    ValidateTimedInputArgs(spec, args);
                    _emitter.EmitBuiltinInstruction(spec.Kind, args);
                    return;
                }

                case BuiltinInstructionKind.TINPUTS:
                case BuiltinInstructionKind.TONEINPUTS:
                case BuiltinInstructionKind.TINPUTSNF:
                case BuiltinInstructionKind.TONEINPUTSNF:
                {
                    List<ExprNode?> args = ParseCommaExprList(
                        line,
                        argSpan,
                        argCol,
                        lineSpan,
                        minCount: 2,
                        maxCount: 6,
                        static i => i is 1 or 3 ? VariableValueKind.Str : VariableValueKind.Int);
                    ValidateTimedInputArgs(spec, args);
                    _emitter.EmitBuiltinInstruction(spec.Kind, args);
                    return;
                }

                case BuiltinInstructionKind.INPUTMOUSEKEY:
                {
                    List<ExprNode?> args = argSpan.IsEmpty
                        ? []
                        : ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 0, maxCount: 1, static _ => VariableValueKind.Int);
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.INPUTMOUSEKEY, args);
                    return;
                }

                case BuiltinInstructionKind.INPUTANY:
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.INPUTANY, []);
                    return;

                case BuiltinInstructionKind.PLAYSOUND:
                {
                    List<ExprNode?> args = ParseCommaExprList(
                        line,
                        argSpan,
                        argCol,
                        lineSpan,
                        minCount: 1,
                        maxCount: 3,
                        static i => i == 0 ? VariableValueKind.Str : VariableValueKind.Int);
                    EmitAudioOp(AudioSubOp.PlaySound, args);
                    return;
                }

                case BuiltinInstructionKind.STOPSOUND:
                    EmitAudioOp(AudioSubOp.StopSound, []);
                    return;

                case BuiltinInstructionKind.PLAYBGM:
                {
                    ExprNode pathExpr = ParseSingleStrArg(spec.Name, line, argSpan, argCol, lineSpan);
                    EmitAudioOp(AudioSubOp.PlayBgm, [pathExpr]);
                    return;
                }

                case BuiltinInstructionKind.STOPBGM:
                    EmitAudioOp(AudioSubOp.StopBgm, []);
                    return;

                case BuiltinInstructionKind.SETSOUNDVOLUME:
                {
                    ExprNode vol = ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan);
                    EmitAudioOp(AudioSubOp.SetSoundVolume, [vol]);
                    return;
                }

                case BuiltinInstructionKind.SETBGMVOLUME:
                {
                    ExprNode vol = ParseSingleIntArg(spec.Name, line, argSpan, argCol, lineSpan);
                    EmitAudioOp(AudioSubOp.SetBgmVolume, [vol]);
                    return;
                }

                case BuiltinInstructionKind.TIMES:
                    CompileTimes(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.POWER:
                    CompilePower(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.SWAP:
                    CompileSwapVar(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.SETBIT:
                case BuiltinInstructionKind.CLEARBIT:
                case BuiltinInstructionKind.INVERTBIT:
                    CompileBitInstruction(spec.Kind, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.STRLEN:
                case BuiltinInstructionKind.STRLENFORM:
                case BuiltinInstructionKind.STRLENU:
                case BuiltinInstructionKind.STRLENFORMU:
                {
                    bool isForm = spec.Kind is BuiltinInstructionKind.STRLENFORM or BuiltinInstructionKind.STRLENFORMU;
                    ExprNode sExpr = isForm
                        ? ParseFormString(argSpan.ToString(), line, argCol, lineSpan)
                        : new StrLiteralExpr(argSpan.ToString(), lineSpan);
                    _emitter.EmitBuiltinInstruction(spec.Kind, [sExpr]);
                    return;
                }

                case BuiltinInstructionKind.PUTFORM:
                {
                    StrFormExpr form = ParseFormString(argSpan.ToString(), line, argCol, lineSpan);
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.PUTFORM, [form]);
                    return;
                }

                case BuiltinInstructionKind.REF:
                    CompileRefInstruction(byName: false, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.REFBYNAME:
                    CompileRefInstruction(byName: true, line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.VARSET:
                    CompileVarSet(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.CVARSET:
                    CompileCVarSet(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.ARRAYSHIFT:
                    CompileArrayShift(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.ARRAYREMOVE:
                    CompileArrayRemove(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.ARRAYSORT:
                    CompileArraySort(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.ARRAYCOPY:
                    CompileArrayCopy(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.SPLIT:
                    CompileSplit(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.VARSIZE:
                    CompileVarSize(argSpan, lineSpan);
                    return;

                case BuiltinInstructionKind.PRINTCPERLINE:
                case BuiltinInstructionKind.SAVENOS:
                    CompileGetConfigIntoVar(
                        spec.Kind == BuiltinInstructionKind.PRINTCPERLINE ? BuiltinMethodKind.PRINTCPERLINE : BuiltinMethodKind.SAVENOS,
                        line,
                        argSpan,
                        argCol,
                        lineSpan);
                    return;

                case BuiltinInstructionKind.SORTCHARA:
                    CompileSortChara(line, argSpan, argCol, lineSpan);
                    return;

                case BuiltinInstructionKind.NOSKIP:
                {
                    ushort saveReg = _emitter.AllocateIntReg();
                    BuiltinMethodSpec isSkip = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.ISSKIP];
                    _emitter.EmitIntExprInto(new BuiltinMethodCallExpr(isSkip, [], lineSpan), saveReg);
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.SKIPDISP, [new IntLiteralExpr(0, lineSpan)]);
                    _noSkipSavedRegStack.Push(saveReg);
                    return;
                }

                case BuiltinInstructionKind.ENDNOSKIP:
                {
                    if (_noSkipSavedRegStack.Count == 0)
                    {
                        _diagnostics.ReportError("ERA1706", "Unmatched 'ENDNOSKIP' without corresponding 'NOSKIP'.", lineSpan, _fn.FilePath);
                        return;
                    }

                    ushort savedReg = _noSkipSavedRegStack.Pop();
                    int jmpNoRestore = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, savedReg, immediate: 0));
                    _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.SKIPDISP, [new IntLiteralExpr(1, lineSpan)]);
                    _module.PatchImmediate(jmpNoRestore, _module.CurrentPc);
                    return;
                }

                case BuiltinInstructionKind.DT_COLUMN_OPTIONS:
                    CompileDtColumnOptions(line, argSpan, argCol, lineSpan);
                    return;

                default:
                    CompileRemainingBuiltinInstruction(spec, line, argSpan, argCol, lineSpan);
                    return;
            }
        }
    }
}
