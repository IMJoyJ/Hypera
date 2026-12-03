using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private FunctionDescriptor CompileFunctionUnit(
        ParsedFunctionUnit unit,
        bool skipBody,
        bool isDebugMode,
        ModuleEmitBuilder moduleBuilder,
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser exprParser,
        DiagnosticBag diagnostics,
        HashSet<string>? missingFuncWarnedFiles,
        List<Diagnostic>? deferredMissingFuncWarnings)
    {
        UserFunctionSymbol fn = unit.Symbol;
        var emitter = new FunctionBytecodeEmitter(moduleBuilder, fn, lexer, exprParser, diagnostics);

        emitter.AssignFrameLocalSlots();
        fn.EntryPc = moduleBuilder.CurrentPc;

        if (skipBody)
        {
            return emitter.FinalizeFunctionDescriptor();
        }

        var fnCompiler = new FunctionStatementCompiler(
            _options,
            isDebugMode,
            symbols,
            lexer,
            exprParser,
            moduleBuilder,
            emitter,
            fn,
            unit.BodyLines,
            diagnostics,
            missingFuncWarnedFiles,
            deferredMissingFuncWarnings);

        Action<string, string, SourceSpan, ImmutableArray<string>>? prevMissingHandler = exprParser.MissingFunctionHandler;
        exprParser.MissingFunctionHandler = fnCompiler.ReportMissingFunctionWarning;
        try
        {
            emitter.EmitPrologueInitializers();
            fn.RestartBodyPc = moduleBuilder.CurrentPc;

            if (!string.IsNullOrEmpty(unit.EntryErrorTrapMessage))
            {
                emitter.EmitBuiltinInstruction(
                    BuiltinInstructionKind.THROW,
                    [new StrLiteralExpr(unit.EntryErrorTrapMessage, fn.HeaderSpan)]);
                return emitter.FinalizeFunctionDescriptor();
            }

            fnCompiler.CompileAllStatements();
        }
        finally
        {
            exprParser.MissingFunctionHandler = prevMissingHandler;
        }

        return emitter.FinalizeFunctionDescriptor();
    }

    private sealed partial class FunctionStatementCompiler
    {
        private readonly CompilerOptions _options;
        private readonly bool _isDebugMode;
        private readonly SymbolTable _symbols;
        private readonly ErbLexer _lexer;
        private readonly ExpressionParser _exprParser;
        private readonly ModuleEmitBuilder _module;
        private readonly FunctionBytecodeEmitter _emitter;
        private readonly UserFunctionSymbol _fn;
        private readonly List<PreprocessedLine> _lines;
        private readonly DiagnosticBag _diagnostics;
        private readonly HashSet<string>? _missingFuncWarnedFiles;
        private readonly List<Diagnostic>? _deferredMissingFuncWarnings;

        private readonly Stack<IfBlockFrame> _ifStack = new();
        private readonly Stack<SelectCaseFrame> _selectStack = new();
        private readonly Stack<LoopFrame> _loopStack = new();
        private readonly Stack<CatchFrame> _catchStack = new();
        private readonly Stack<ushort> _noSkipSavedRegStack = new();
        private readonly Dictionary<int, int> _catchGroupTargetPcs = [];
        private int _nextCatchGroupId = 1;

        public FunctionStatementCompiler(
            CompilerOptions options,
            bool isDebugMode,
            SymbolTable symbols,
            ErbLexer lexer,
            ExpressionParser exprParser,
            ModuleEmitBuilder module,
            FunctionBytecodeEmitter emitter,
            UserFunctionSymbol fn,
            List<PreprocessedLine> lines,
            DiagnosticBag diagnostics,
            HashSet<string>? missingFuncWarnedFiles,
            List<Diagnostic>? deferredMissingFuncWarnings)
        {
            _options = options;
            _isDebugMode = isDebugMode;
            _symbols = symbols;
            _lexer = lexer;
            _exprParser = exprParser;
            _module = module;
            _emitter = emitter;
            _fn = fn;
            _lines = lines;
            _diagnostics = diagnostics;
            _missingFuncWarnedFiles = missingFuncWarnedFiles;
            _deferredMissingFuncWarnings = deferredMissingFuncWarnings;
        }

        public void CompileAllStatements()
        {
            int index = 0;
            while (index < _lines.Count)
            {
                CompileStatementAt(ref index);
            }

            int eofPc = _module.CurrentPc;

            while (_ifStack.Count > 0)
            {
                IfBlockFrame open = _ifStack.Pop();
                if (_options.CompatiErrorLine)
                {
                    if (open.LastFalseJumpIndex >= 0) _module.PatchImmediate(open.LastFalseJumpIndex, eofPc);
                    foreach (int j in open.EndJumps) _module.PatchImmediate(j, eofPc);
                    _diagnostics.ReportWarning("ERA1701", $"Unclosed 'IF' block in function '@{_fn.Name}' (missing 'ENDIF').", open.OpenSpan, _fn.FilePath, null, [_fn.Name]);
                }
                else
                {
                    _diagnostics.ReportError("ERA1701", $"Unclosed 'IF' block in function '@{_fn.Name}' (missing 'ENDIF').", open.OpenSpan, _fn.FilePath, null, [_fn.Name]);
                }
            }

            while (_selectStack.Count > 0)
            {
                SelectCaseFrame open = _selectStack.Pop();
                if (_options.CompatiErrorLine)
                {
                    if (open.PreCaseDispatchJumpIndex >= 0) _module.PatchImmediate(open.PreCaseDispatchJumpIndex, eofPc);
                    if (open.PendingMissJumpIndex >= 0) _module.PatchImmediate(open.PendingMissJumpIndex, eofPc);
                    foreach (int j in open.EndJumps) _module.PatchImmediate(j, eofPc);
                    _diagnostics.ReportWarning("ERA1702", $"Unclosed 'SELECTCASE' block in function '@{_fn.Name}' (missing 'ENDSELECT').", open.OpenSpan, _fn.FilePath, null, [_fn.Name]);
                }
                else
                {
                    _diagnostics.ReportError("ERA1702", $"Unclosed 'SELECTCASE' block in function '@{_fn.Name}' (missing 'ENDSELECT').", open.OpenSpan, _fn.FilePath, null, [_fn.Name]);
                }
            }

            while (_loopStack.Count > 0)
            {
                LoopFrame open = _loopStack.Pop();
                if (_options.CompatiErrorLine)
                {
                    if (open.InitJumpIndex >= 0) _module.PatchImmediate(open.InitJumpIndex, eofPc);
                    foreach (int j in open.BreakJumps) _module.PatchImmediate(j, eofPc);
                    foreach (int j in open.ContinueJumps) _module.PatchImmediate(j, eofPc);
                    _diagnostics.ReportWarning("ERA1703", $"Unclosed '{open.Kind}' loop in function '@{_fn.Name}'.", open.OpenSpan, _fn.FilePath, null, [_fn.Name, open.Kind.ToString()]);
                }
                else
                {
                    _diagnostics.ReportError("ERA1703", $"Unclosed '{open.Kind}' loop in function '@{_fn.Name}'.", open.OpenSpan, _fn.FilePath, null, [_fn.Name, open.Kind.ToString()]);
                }
            }

            while (_catchStack.Count > 0)
            {
                CatchFrame open = _catchStack.Pop();
                if (_options.CompatiErrorLine)
                {
                    if (open.CatchEnterInsnIndex >= 0) _module.PatchImmediate(open.CatchEnterInsnIndex, eofPc);
                    if (open.SkipCatchJumpIndex >= 0) _module.PatchImmediate(open.SkipCatchJumpIndex, eofPc);
                    _diagnostics.ReportWarning("ERA1704", $"Unclosed '{open.OpenKeyword}' block in function '@{_fn.Name}' (missing 'CATCH'/'ENDCATCH').", open.OpenSpan, _fn.FilePath, null, [_fn.Name, open.OpenKeyword]);
                }
                else
                {
                    _diagnostics.ReportError("ERA1704", $"Unclosed '{open.OpenKeyword}' block in function '@{_fn.Name}' (missing 'CATCH'/'ENDCATCH').", open.OpenSpan, _fn.FilePath, null, [_fn.Name, open.OpenKeyword]);
                }
            }

            if (_noSkipSavedRegStack.Count > 0)
            {
                if (_options.CompatiErrorLine)
                {
                    _diagnostics.ReportWarning("ERA1705", $"Unclosed 'NOSKIP' block in function '@{_fn.Name}' (missing 'ENDNOSKIP').", _fn.HeaderSpan, _fn.FilePath, null, [_fn.Name]);
                }
                else
                {
                    _diagnostics.ReportError("ERA1705", $"Unclosed 'NOSKIP' block in function '@{_fn.Name}' (missing 'ENDNOSKIP').", _fn.HeaderSpan, _fn.FilePath, null, [_fn.Name]);
                }
            }

            _emitter.ResolvePendingLabelJumps(_catchGroupTargetPcs);
        }

        private bool TryEmitCompatiHeaderTrap(int prevDiagCount, int prevErrCount, SourceSpan span, bool allowReduceArgDefer = false)
        {
            bool canTrap = _options.CompatiErrorLine
                || (allowReduceArgDefer && _options.ReduceArgumentOnLoad == ReduceArgumentOnLoadFlag.NO);
            if (!canTrap || _diagnostics.ErrorCount <= prevErrCount)
            {
                return false;
            }

            string firstErr = _diagnostics.DowngradeErrorsFrom(prevDiagCount) ?? "Compile error line.";
            _emitter.EmitBuiltinInstruction(
                BuiltinInstructionKind.THROW,
                [new StrLiteralExpr(firstErr, span)]);
            return true;
        }

        private static bool IsForceSetArgOrStructuralInstruction(BuiltinInstructionSpec spec) =>
            (spec.Traits & InstructionTraitFlags.ForceSetArg) != 0
            || spec.IsPrintData
            || spec.Kind is BuiltinInstructionKind.DO
                or BuiltinInstructionKind.ENDCATCH
                or BuiltinInstructionKind.ENDFUNC
                or BuiltinInstructionKind.FOR
                or BuiltinInstructionKind.NEXT
                or BuiltinInstructionKind.REND
                or BuiltinInstructionKind.WEND
                or BuiltinInstructionKind.BREAK
                or BuiltinInstructionKind.CONTINUE
                or BuiltinInstructionKind.CATCH
                or BuiltinInstructionKind.TRYCALLLIST
                or BuiltinInstructionKind.TRYJUMPLIST
                or BuiltinInstructionKind.TRYGOTOLIST
                or BuiltinInstructionKind.NOSKIP
                or BuiltinInstructionKind.ENDNOSKIP
                or BuiltinInstructionKind.STRDATA
                or BuiltinInstructionKind.DATA
                or BuiltinInstructionKind.DATAFORM
                or BuiltinInstructionKind.DATALIST
                or BuiltinInstructionKind.ENDLIST
                or BuiltinInstructionKind.ENDDATA;

        private void CompileStatementAt(ref int index)
        {
            PreprocessedLine line = _lines[index];
            ReadOnlySpan<char> trimmed = TrimLeadingSpaces(line.Text.AsSpan());
            if (trimmed.IsEmpty)
            {
                index++;
                return;
            }

            int leadSkip = line.Text.Length - trimmed.Length;
            int col1Based = line.StartColumn + leadSkip;
            SourceSpan lineSpan = line.CreateSpan(leadSkip, trimmed.Length);
            _module.MarkSourceLocation(line.FileId, line.LineNo);

            bool trapAny = _options.CompatiErrorLine;
            bool deferNonForce = _options.ReduceArgumentOnLoad == ReduceArgumentOnLoadFlag.NO;
            if (!trapAny && !deferNonForce)
            {
                CompileStatementCore(ref index, line, trimmed, leadSkip, col1Based, lineSpan, out _);
                return;
            }

            int prevDiagCount = _diagnostics.Count;
            int prevErrCount = _diagnostics.ErrorCount;
            int prevPc = _module.CurrentPc;
            int prevLabelJumps = _emitter.PendingLabelJumpCount;
            var regMark = _emitter.MarkTempRegs();
            int ifDepth = _ifStack.Count;
            int selectDepth = _selectStack.Count;
            int loopDepth = _loopStack.Count;
            int catchDepth = _catchStack.Count;
            int noSkipDepth = _noSkipSavedRegStack.Count;

            CompileStatementCore(ref index, line, trimmed, leadSkip, col1Based, lineSpan, out bool isDeferrableStatement);

            if (_diagnostics.ErrorCount > prevErrCount && (trapAny || isDeferrableStatement))
            {
                string firstErr = _diagnostics.DowngradeErrorsFrom(prevDiagCount) ?? "Compile error line.";
                bool stacksUnchanged = _ifStack.Count == ifDepth
                    && _selectStack.Count == selectDepth
                    && _loopStack.Count == loopDepth
                    && _catchStack.Count == catchDepth
                    && _noSkipSavedRegStack.Count == noSkipDepth;

                if (stacksUnchanged)
                {
                    _module.TruncateInstructions(prevPc);
                    _emitter.TruncatePendingLabelJumps(prevLabelJumps);
                    _emitter.ReleaseTempRegs(regMark);
                }

                _emitter.EmitBuiltinInstruction(
                    BuiltinInstructionKind.THROW,
                    [new StrLiteralExpr(firstErr, lineSpan)]);
            }
        }

        private void CompileStatementCore(
            ref int index,
            PreprocessedLine line,
            ReadOnlySpan<char> trimmed,
            int leadSkip,
            int col1Based,
            SourceSpan lineSpan,
            out bool isDeferrableStatement)
        {
            isDeferrableStatement = false;

            // 1. $Label declaration — allowed anywhere in a function body, including between SELECTCASE and its first CASE
            if (trimmed[0] == '$')
            {
                ReadOnlySpan<char> labelSpan = trimmed[1..].Trim();
                int endId = 0;
                while (endId < labelSpan.Length
                    && !char.IsWhiteSpace(labelSpan[endId])
                    && !IsCommentStartAt(labelSpan, endId, _options.EnableSpecialCommentPrefixes, _isDebugMode))
                {
                    endId++;
                }

                string labelName = labelSpan[..endId].ToString();
                if (!string.IsNullOrEmpty(labelName))
                {
                    if (_selectStack.Count > 0 && !_selectStack.Peek().HasSeenAnyClause)
                    {
                        // Upstream semantics: a $label between SELECTCASE and the first CASE is reachable via GOTO,
                        // hits the immediately following CASE boundary, and jumps past ENDSELECT without re-dispatching.
                        // Normal SELECTCASE flow jumps over pre-CASE labels directly to the first CASE condition check.
                        SelectCaseFrame selFrame = _selectStack.Peek();
                        if (selFrame.PreCaseDispatchJumpIndex < 0)
                        {
                            selFrame.PreCaseDispatchJumpIndex = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                        }

                        _emitter.RecordLabelPc(labelName);
                        _fn.DollarLabels[labelName] = _module.CurrentPc;
                        selFrame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                    }
                    else
                    {
                        _emitter.RecordLabelPc(labelName);
                        _fn.DollarLabels[labelName] = _module.CurrentPc;
                    }
                }

                index++;
                return;
            }

            // Reject executable statements positioned directly between SELECTCASE and its first CASE / CASEELSE!
            if (_selectStack.Count > 0 && !_selectStack.Peek().HasSeenAnyClause)
            {
                ReadFirstKeyword(trimmed, out ReadOnlySpan<char> peekKw, out _);
                StringComparison sc = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!peekKw.Equals("CASE", sc) && !peekKw.Equals("CASEELSE", sc) && !peekKw.Equals("ENDSELECT", sc))
                {
                    _diagnostics.ReportError(
                        "ERA1710",
                        "Statements cannot appear between 'SELECTCASE' and the first 'CASE' or 'CASEELSE'.",
                        lineSpan,
                        _fn.FilePath);
                    index++;
                    return;
                }
            }

            // 2. Prefix ++ / -- statement
            if (trimmed[0] is '+' or '-')
            {
                isDeferrableStatement = trimmed.Length >= 2
                    && ((trimmed[0] == '+' && trimmed[1] == '+') || (trimmed[0] == '-' && trimmed[1] == '-'));
                index++;
                CompilePrefixIncDecStatement(line, trimmed, col1Based, lineSpan);
                return;
            }

            // 3. Identify leading keyword
            ReadFirstKeyword(trimmed, out ReadOnlySpan<char> kwSpan, out ReadOnlySpan<char> rawAfterKw);
            string kw = kwSpan.ToString();

            if (!string.IsNullOrEmpty(kw)
                && BuiltinInstructionCatalog.TryGet(kw, _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec)
                && spec is not null)
            {
                if (!rawAfterKw.IsEmpty)
                {
                    char sep = rawAfterKw[0];
                    if (sep != ' ' && sep != '\t' && (!_options.SystemAllowFullSpace || sep != '\u3000'))
                    {
                        if (IsCommentStartAt(rawAfterKw, 0, _options.EnableSpecialCommentPrefixes, _isDebugMode))
                        {
                            rawAfterKw = ReadOnlySpan<char>.Empty;
                        }
                        else
                        {
                            if (sep == '\u3000')
                            {
                                _diagnostics.ReportError(
                                    "ERA1505",
                                    $"Full-width space after instruction '{spec.Name}' is forbidden when SystemAllowFullSpace is false.",
                                    line.CreateSpan(leadSkip + kw.Length, 1),
                                    _fn.FilePath,
                                    null,
                                    [spec.Name]);
                            }
                            else
                            {
                                _diagnostics.ReportError(
                                    "ERA1506",
                                    $"Unexpected character '{sep}' immediately after instruction '{spec.Name}'.",
                                    line.CreateSpan(leadSkip + kw.Length, 1),
                                    _fn.FilePath,
                                    null,
                                    [spec.Name, sep.ToString()]);
                            }

                            index++;
                            return;
                        }
                    }
                }

                if (_fn.IsMethod && !spec.IsMethodSafe && spec.Kind != BuiltinInstructionKind.ENDIF)
                {
                    _diagnostics.ReportError(
                        "ERA1540",
                        $"Instruction '{spec.Name}' is forbidden inside '#FUNCTION'/'#FUNCTIONS' method '@{_fn.Name}'.",
                        line.CreateSpan(leadSkip, kw.Length),
                        _fn.FilePath,
                        null,
                        [spec.Name, _fn.Name]);
                    index++;
                    return;
                }

                ReadOnlySpan<char> argSpan;
                int leadArgSkip;
                if (PreservesLiteralArgumentWhitespace(spec))
                {
                    // Classic Emuera literal-argument rule (PRINT*, PRINTFORM*, PRINTPLAIN*, STRLEN*,
                    // CUSTOMDRAWLINE, DRAWLINEFORM, REUSELASTLINE, PUTFORM, DEBUGPRINT*, etc.):
                    // strip ONLY the single separator character immediately following the instruction keyword,
                    // preserving all remaining leading/trailing spaces (including full-width U+3000).
                    if (!rawAfterKw.IsEmpty &&
                        (rawAfterKw[0] == ' ' || rawAfterKw[0] == '\t' || (_options.SystemAllowFullSpace && rawAfterKw[0] == '\u3000')))
                    {
                        argSpan = rawAfterKw[1..];
                        leadArgSkip = 1;
                    }
                    else
                    {
                        argSpan = rawAfterKw;
                        leadArgSkip = 0;
                    }
                }
                else
                {
                    argSpan = TrimSpaces(rawAfterKw);
                    leadArgSkip = rawAfterKw.Length - TrimLeadingSpaces(rawAfterKw).Length;
                    if (!argSpan.IsEmpty && IsCommentStartAt(argSpan, 0, _options.EnableSpecialCommentPrefixes, _isDebugMode))
                    {
                        argSpan = ReadOnlySpan<char>.Empty;
                    }
                }

                int argCol1Based = rawAfterKw.IsEmpty ? col1Based + kw.Length : col1Based + kw.Length + leadArgSkip;
                isDeferrableStatement = !IsForceSetArgOrStructuralInstruction(spec)
                    && !(spec.Kind == BuiltinInstructionKind.RETURNF && !_fn.IsMethod);
                CompileInstruction(spec, line, argSpan, argCol1Based, lineSpan, ref index);
                return;
            }

            // 4. Bare expression-method call statement (e.g. GCREATE 0, 100, 100 / DT_CREATE "t" / XML_DOCUMENT ...)
            if (!string.IsNullOrEmpty(kw)
                && (rawAfterKw.IsEmpty
                    || rawAfterKw[0] is ' ' or '\t' or '('
                    || (_options.SystemAllowFullSpace && rawAfterKw[0] == '\u3000')
                    || IsCommentStartAt(rawAfterKw, 0, _options.EnableSpecialCommentPrefixes, _isDebugMode))
                && !LooksLikeAssignmentLine(trimmed, _options.SystemAllowFullSpace, _options.EnableSpecialCommentPrefixes, _isDebugMode)
                && CanResolveAsExpressionMethod(kw))
            {
                isDeferrableStatement = true;
                index++;
                CompileBareMethodCallStatement(kw, rawAfterKw, line, col1Based, lineSpan);
                return;
            }

            // 5. Assignment statement (deferrable under ReduceArgumentOnLoad=NO ONLY when syntax matches SET/++/--, not InvalidLine!)
            isDeferrableStatement = LooksLikeAssignmentLine(trimmed, _options.SystemAllowFullSpace, _options.EnableSpecialCommentPrefixes, _isDebugMode);
            index++;
            CompileAssignmentStatement(line, trimmed, col1Based, lineSpan);
        }

        // ---------------------------------------------------------------------
        // Token & StrForm Convenience Helpers
        // ---------------------------------------------------------------------

        private TokenStream MakeStream(string text, PreprocessedLine line, int col1Based, SourceSpan fallbackSpan, LexModeFlags flags = LexModeFlags.None)
        {
            ImmutableArray<ErbToken> tokens = _lexer.Tokenize(text, line.FileId, _fn.FilePath, line.LineNo, col1Based, _diagnostics, flags);
            return new TokenStream(tokens, fallbackSpan);
        }

        private StrFormExpr ParseFormString(
            string rawFormText,
            PreprocessedLine line,
            int col1Based,
            SourceSpan wholeSpan,
            bool trimOuterSpaces = false)
        {
            int pos = 0;
            ImmutableArray<RawFormPart> parts = _lexer.ScanFormattedString(
                rawFormText,
                ref pos,
                FormTerminator.EndOfLine,
                trimOuterSpaces: trimOuterSpaces,
                line.FileId,
                _fn.FilePath,
                line.LineNo,
                col1Based,
                _diagnostics);

            return _exprParser.StrFormParser.CompileParts(parts, wholeSpan, _fn, _fn.FilePath, _diagnostics);
        }

        // --- Structured Block Frame Records ---

        private sealed class IfBlockFrame(SourceSpan openSpan)
        {
            public SourceSpan OpenSpan { get; } = openSpan;
            public int LastFalseJumpIndex { get; set; } = -1;
            public bool HasSeenElse { get; set; }
            public List<int> EndJumps { get; } = [];
        }

        private sealed class SelectCaseFrame(SourceSpan openSpan, VariableValueKind subjectKind, ushort subjectReg)
        {
            public SourceSpan OpenSpan { get; } = openSpan;
            public VariableValueKind SubjectKind { get; } = subjectKind;
            public ushort SubjectReg { get; } = subjectReg;
            public bool HasSeenAnyClause { get; set; }
            public bool HasSeenCaseElse { get; set; }
            public int PreCaseDispatchJumpIndex { get; set; } = -1;
            public int PendingMissJumpIndex { get; set; } = -1;
            public List<int> EndJumps { get; } = [];
        }

        private enum LoopKind : byte
        {
            For,
            Repeat,
            While,
            Do,
        }

        private sealed class LoopFrame(LoopKind kind, SourceSpan openSpan)
        {
            public LoopKind Kind { get; } = kind;
            public SourceSpan OpenSpan { get; } = openSpan;
            public int InitJumpIndex { get; set; } = -1;
            public int BodyStartPc { get; set; }
            public int SyncTargetPc { get; set; }
            public int CondStartPc { get; set; }
            public VariableAccessExpr? ForCounterVar { get; init; }
            public ushort CntReg { get; init; }
            public ushort EndReg { get; init; }
            public ushort StepReg { get; init; }
            public List<int> BreakJumps { get; } = [];
            public List<int> ContinueJumps { get; } = [];
        }

        private sealed class CatchFrame(string openKeyword, SourceSpan openSpan, int catchGroupId, int catchEnterInsnIndex)
        {
            public string OpenKeyword { get; } = openKeyword;
            public SourceSpan OpenSpan { get; } = openSpan;
            public int CatchGroupId { get; } = catchGroupId;
            public int CatchEnterInsnIndex { get; } = catchEnterInsnIndex;
            public bool HasSeenCatch { get; set; }
            public int SkipCatchJumpIndex { get; set; } = -1;
        }
    }
}
