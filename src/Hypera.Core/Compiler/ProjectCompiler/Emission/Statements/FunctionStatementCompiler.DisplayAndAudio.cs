using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        // --- Console Buttons, Bars, Colors, HTML, Shapes ---

        private void CompilePrintButton(BuiltinInstructionSpec spec, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode labelExpr = ParseCommaItemStr(ts);
            if (!ts.Match(ErbTokenKind.Comma))
            {
                _diagnostics.ReportError("ERA1574", $"Expected ',' before button value in '{spec.Name}'.", ts.Current.Span, _fn.FilePath, null, [spec.Name]);
                return;
            }

            ExprNode valExpr = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1575", $"Unexpected token '{tok}' in '{spec.Name}'.", ts.Current.Span, _fn.FilePath, null, [spec.Name, tok]);
            }

            var mark = _emitter.MarkTempRegs();
            ushort lblReg = _emitter.EmitExprToStrReg(labelExpr);
            ushort aux = (ushort)spec.PrintFlags;
            if (valExpr.ValueKind == VariableValueKind.Str)
            {
                ushort valReg = _emitter.EmitExprToStrReg(valExpr);
                _module.Emit(Instruction.Reg2(OpCode.PrintButton, lblReg, valReg, aux: (ushort)(aux | 0x8000)));
            }
            else
            {
                if (valExpr.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
                {
                    valExpr = ExpressionParser.TruncateToInt(valExpr);
                }

                ushort valReg = _emitter.EmitExprToIntReg(valExpr);
                _module.Emit(Instruction.Reg2(OpCode.PrintButton, lblReg, valReg, aux: aux));
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileBar(bool newLine, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            List<ExprNode?> args = ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 3, maxCount: 3, static _ => VariableValueKind.Int);
            if (args.Count < 3 || args[0] is null || args[1] is null || args[2] is null) return;
            var mark = _emitter.MarkTempRegs();
            ushort r0 = _emitter.EmitExprToIntReg(args[0]!);
            ushort r1 = _emitter.EmitExprToIntReg(args[1]!);
            ushort r2 = _emitter.EmitExprToIntReg(args[2]!);
            _module.Emit(Instruction.Reg3(OpCode.PrintBar, r0, r1, r2, aux: newLine ? (ushort)PrintModifierFlags.NewLine : (ushort)0));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileHtmlPrint(bool isIsland, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            List<ExprNode?> args = ParseCommaExprList(
                line,
                argSpan,
                argCol,
                lineSpan,
                minCount: 1,
                maxCount: 2,
                static i => i == 0 ? VariableValueKind.Str : VariableValueKind.Int);
            if (args.Count == 0 || args[0] is null) return;

            var mark = _emitter.MarkTempRegs();
            ushort htmlReg = _emitter.EmitExprToStrReg(args[0]!);
            PrintModifierFlags baseFlags = isIsland ? PrintModifierFlags.HtmlIsland : PrintModifierFlags.None;

            if (!isIsland && args.Count >= 2 && args[1] is not null)
            {
                if (args[1] is IntLiteralExpr lit)
                {
                    if (lit.Value != 0) baseFlags |= PrintModifierFlags.HtmlNoNewLine;
                    _module.Emit(Instruction.Reg1(OpCode.HtmlPrint, htmlReg, aux: (ushort)baseFlags));
                }
                else
                {
                    ushort optReg = _emitter.EmitExprToIntReg(args[1]!);
                    int jmpNormal = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, optReg, immediate: 0));
                    _module.Emit(Instruction.Reg1(OpCode.HtmlPrint, htmlReg, aux: (ushort)(baseFlags | PrintModifierFlags.HtmlNoNewLine)));
                    int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                    _module.PatchImmediate(jmpNormal, _module.CurrentPc);
                    _module.Emit(Instruction.Reg1(OpCode.HtmlPrint, htmlReg, aux: (ushort)baseFlags));
                    _module.PatchImmediate(jmpDone, _module.CurrentPc);
                }
            }
            else
            {
                _module.Emit(Instruction.Reg1(OpCode.HtmlPrint, htmlReg, aux: (ushort)baseFlags));
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileHtmlTagSplit(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode strExpr = ParseCommaItemStr(ts);
            VariableAccessExpr? outArr = null;
            VariableAccessExpr? outNum = null;
            if (ts.Match(ErbTokenKind.Comma))
            {
                outArr = ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd
                    ? null
                    : _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                if (ts.Match(ErbTokenKind.Comma))
                {
                    outNum = ts.Current.Kind == ErbTokenKind.Comma || ts.IsAtEnd
                        ? null
                        : _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                }
            }

            var args = new List<ExprNode?> { strExpr };
            if (outArr is not null || outNum is not null)
            {
                args.Add(outArr);
                if (outNum is not null)
                {
                    args.Add(outNum);
                }
            }

            _emitter.EmitBuiltinInstruction(BuiltinInstructionKind.HTML_TAGSPLIT, args, static idx => idx >= 1);
        }

        private void CompilePrintImg(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode nameExpr = ParseCommaItemStr(ts);
            ExprNode? wExpr = null;
            ExprNode? hExpr = null;
            ExprNode? yExpr = null;

            if (ts.Match(ErbTokenKind.Comma))
            {
                if (ts.Current.Kind != ErbTokenKind.Comma && !ts.IsAtEnd) _ = ParseCommaItemStr(ts);
                if (ts.Match(ErbTokenKind.Comma))
                {
                    if (ts.Current.Kind != ErbTokenKind.Comma && !ts.IsAtEnd) _ = ParseCommaItemStr(ts);
                    if (ts.Match(ErbTokenKind.Comma))
                    {
                        if (ts.Current.Kind != ErbTokenKind.Comma && !ts.IsAtEnd) hExpr = ParseMixedNumInt(ts);
                        if (ts.Match(ErbTokenKind.Comma))
                        {
                            if (ts.Current.Kind != ErbTokenKind.Comma && !ts.IsAtEnd) wExpr = ParseMixedNumInt(ts);
                            if (ts.Match(ErbTokenKind.Comma))
                            {
                                if (ts.Current.Kind != ErbTokenKind.Comma && !ts.IsAtEnd) yExpr = ParseMixedNumInt(ts);
                            }
                        }
                    }
                }
            }

            var mark = _emitter.MarkTempRegs();
            ushort nameReg = _emitter.EmitExprToStrReg(nameExpr);
            ushort wReg = _emitter.EmitExprToIntReg(wExpr ?? new IntLiteralExpr(18, lineSpan));
            ushort hReg = _emitter.EmitExprToIntReg(hExpr ?? new IntLiteralExpr(18, lineSpan));
            ushort yReg = _emitter.EmitExprToIntReg(yExpr ?? new IntLiteralExpr(0, lineSpan));
            _module.Emit(Instruction.Reg4(OpCode.PrintImg, nameReg, wReg, hReg, yReg));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompilePrintShape(bool isSpace, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            var nums = new List<ExprNode>(4);
            while (!ts.IsAtEnd)
            {
                nums.Add(ParseMixedNumInt(ts));
                if (!ts.Match(ErbTokenKind.Comma)) break;
            }

            var mark = _emitter.MarkTempRegs();
            if (isSpace)
            {
                ushort wReg = _emitter.EmitExprToIntReg(nums.Count > 0 ? nums[0] : new IntLiteralExpr(0, lineSpan));
                ushort zero = _emitter.AllocateIntReg();
                _emitter.EmitLoadIntLiteral(zero, 0);
                _module.Emit(Instruction.Reg4(OpCode.PrintShape, zero, zero, wReg, zero, aux: 1));
            }
            else
            {
                ushort xReg = _emitter.EmitExprToIntReg(nums.Count >= 4 ? nums[0] : new IntLiteralExpr(0, lineSpan));
                ushort yReg = _emitter.EmitExprToIntReg(nums.Count >= 4 ? nums[1] : new IntLiteralExpr(0, lineSpan));
                ushort wReg = _emitter.EmitExprToIntReg(nums.Count >= 4 ? nums[2] : (nums.Count >= 1 ? nums[0] : new IntLiteralExpr(0, lineSpan)));
                ushort hReg = nums.Count >= 4
                    ? _emitter.EmitExprToIntReg(nums[3])
                    : (nums.Count >= 2 ? _emitter.EmitExprToIntReg(nums[1]) : wReg);
                _module.Emit(Instruction.Reg4(OpCode.PrintShape, xReg, yReg, wReg, hReg));
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private ExprNode ParseMixedNumInt(TokenStream ts)
        {
            ExprNode n = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, stopAtPxSuffix: true);
            if (ts.Current.Kind == ErbTokenKind.Identifier && ts.Current.Text is not null && ts.Current.Text.Equals("px", StringComparison.OrdinalIgnoreCase))
            {
                ts.Advance();
            }

            return n;
        }

        private void CompileSetColor(bool isBg, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            List<ExprNode?> args = ParseCommaExprList(line, argSpan, argCol, lineSpan, minCount: 1, maxCount: 3, static _ => VariableValueKind.Int);
            if (args.Count is not (1 or 3))
            {
                string colorKw = isBg ? "SETBGCOLOR" : "SETCOLOR";
                _diagnostics.ReportError("ERA1576", $"'{colorKw}' expects 1 (0xRRGGBB) or 3 (R, G, B) integer arguments.", lineSpan, _fn.FilePath, null, [colorKw]);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            ushort rgbReg;
            if (args.Count == 1)
            {
                rgbReg = _emitter.EmitExprToIntReg(args[0] ?? new IntLiteralExpr(0, lineSpan));
            }
            else
            {
                BuiltinMethodSpec fromRgb = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.COLOR_FROMRGB];
                rgbReg = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(fromRgb, [args[0], args[1], args[2]], lineSpan));
            }

            _module.Emit(Instruction.Reg1(isBg ? OpCode.SetBgColor : OpCode.SetColor, rgbReg));
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileSetColorByName(bool isBg, ReadOnlySpan<char> argSpan, SourceSpan lineSpan)
        {
            string colorName = StripComment(argSpan).Trim().ToString();
            if (string.IsNullOrEmpty(colorName))
            {
                string colorKw = isBg ? "SETBGCOLORBYNAME" : "SETCOLORBYNAME";
                _diagnostics.ReportError("ERA1577", $"Missing color name in '{colorKw}'.", lineSpan, _fn.FilePath, null, [colorKw]);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            BuiltinMethodSpec fromName = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.COLOR_FROMNAME];
            ushort rgbReg = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(fromName, [new StrLiteralExpr(colorName, lineSpan)], lineSpan));
            _module.Emit(Instruction.Reg1(isBg ? OpCode.SetBgColor : OpCode.SetColor, rgbReg));
            _emitter.ReleaseTempRegs(mark);
        }

        private void EmitAudioOp(AudioSubOp subOp, IReadOnlyList<ExprNode?> args)
        {
            var mark = _emitter.MarkTempRegs();
            _emitter.PrepareCallArgumentWindow(
                args,
                static _ => false,
                BytecodeAbi.MaxInlineBuiltinArgs,
                out ushort intBase,
                out ushort strBase,
                out CallArgTag[] tags);

            ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
            _module.Emit(Instruction.Reg4(OpCode.AudioOp, 0, intBase, strBase, (ushort)args.Count, (int)subOp, aux));
            _emitter.ReleaseTempRegs(mark);
        }
    }
}
