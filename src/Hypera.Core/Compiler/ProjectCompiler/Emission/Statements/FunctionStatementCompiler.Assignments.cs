using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private static bool LooksLikeAssignmentLine(
            ReadOnlySpan<char> trimmed,
            bool allowFullSpace,
            bool enableSpecialPrefixes,
            bool isDebugMode)
        {
            int len = trimmed.Length;
            if (len == 0)
            {
                return false;
            }

            // Scan ONLY the LHS grammar: IDENT ('@' IDENT)? (':' subscript)*
            int i = 0;
            if (!(char.IsLetter(trimmed[0]) || trimmed[0] == '_' || trimmed[0] > 0x7F))
            {
                return false;
            }

            i++;
            while (i < len && (char.IsLetterOrDigit(trimmed[i]) || trimmed[i] == '_' || trimmed[i] > 0x7F))
            {
                i++;
            }

            if (i < len && trimmed[i] == '@')
            {
                i++;
                if (i >= len || !(char.IsLetter(trimmed[i]) || trimmed[i] == '_' || trimmed[i] > 0x7F))
                {
                    return false;
                }

                while (i < len && (char.IsLetterOrDigit(trimmed[i]) || trimmed[i] == '_' || trimmed[i] > 0x7F))
                {
                    i++;
                }
            }

            while (i < len && trimmed[i] == ':')
            {
                i++;
                if (i >= len)
                {
                    return false;
                }

                if (trimmed[i] is '(' or '[')
                {
                    int depth = 0;
                    while (i < len)
                    {
                        if (TrySkipStringLiteral(trimmed, ref i))
                        {
                            continue;
                        }

                        char sc = trimmed[i++];
                        if (sc is '(' or '[')
                        {
                            depth++;
                        }
                        else if (sc is ')' or ']')
                        {
                            depth--;
                            if (depth == 0)
                            {
                                break;
                            }
                        }
                    }

                    if (depth != 0)
                    {
                        return false;
                    }
                }
                else if (TrySkipStringLiteral(trimmed, ref i))
                {
                    // String or @"..." literal subscript consumed
                }
                else if (char.IsLetterOrDigit(trimmed[i]) || trimmed[i] == '_' || trimmed[i] > 0x7F)
                {
                    while (i < len && (char.IsLetterOrDigit(trimmed[i]) || trimmed[i] == '_' || trimmed[i] > 0x7F))
                    {
                        i++;
                    }
                }
                else
                {
                    return false;
                }
            }

            while (i < len && (trimmed[i] == ' ' || trimmed[i] == '\t' || (allowFullSpace && trimmed[i] == '\u3000')))
            {
                i++;
            }

            if (i >= len)
            {
                return false;
            }

            char c = trimmed[i];
            if (c == '=')
            {
                // '=' or legacy '==' assignment
                return true;
            }

            if (c == '\'' && i + 1 < len && trimmed[i + 1] == '=')
            {
                // String expression assignment '=
                return true;
            }

            if (i + 1 < len && trimmed[i + 1] == '=' && c is '+' or '-' or '*' or '/' or '%' or '&' or '|' or '^')
            {
                // Compound assignment +=, -=, *=, /=, %=, &=, |=, ^=
                return true;
            }

            if (i + 2 < len
                && trimmed[i + 2] == '='
                && ((c == '<' && trimmed[i + 1] == '<') || (c == '>' && trimmed[i + 1] == '>')))
            {
                // Shift compound assignment <<= or >>=
                return true;
            }

            if (i + 1 < len && ((c == '+' && trimmed[i + 1] == '+') || (c == '-' && trimmed[i + 1] == '-')))
            {
                // Postfix ++ / -- statement must be followed only by whitespace or EOL/comment
                int j = i + 2;
                while (j < len && (trimmed[j] == ' ' || trimmed[j] == '\t' || (allowFullSpace && trimmed[j] == '\u3000')))
                {
                    j++;
                }

                return j >= len || IsCommentStartAt(trimmed, j, enableSpecialPrefixes, isDebugMode);
            }

            return false;
        }

        private bool CanResolveAsExpressionMethod(string name)
        {
            bool ignoreFuncCase = _options.IgnoreCase && !_options.CompatiFunctionNoIgnoreCase;
            if (_options.AllowFunctionOverloading && _symbols.TryResolveCallableFunction(name) is { IsMethod: true })
            {
                return true;
            }

            if (BuiltinMethodCatalog.TryGet(name, ignoreFuncCase, _options.SkiaRealNumericProfile, out _))
            {
                return true;
            }

            return _symbols.TryResolveCallableFunction(name) is { IsMethod: true };
        }

        private void CompilePrefixIncDecStatement(PreprocessedLine line, ReadOnlySpan<char> trimmed, int col1Based, SourceSpan lineSpan)
        {
            TokenStream stream = MakeStream(trimmed.ToString(), line, col1Based, lineSpan);
            if (stream.Current.Kind != ErbTokenKind.Operator || stream.Current.Operator is not (OperatorKind.Increment or OperatorKind.Decrement))
            {
                _diagnostics.ReportError("ERA1550", $"Invalid statement starting with '{trimmed[0]}': expected '++' or '--'.", lineSpan, _fn.FilePath, null, [trimmed[0].ToString()]);
                return;
            }

            OperatorKind op = stream.Advance().Operator;
            VariableAccessExpr? target = _exprParser.ParseVariableLValue(stream, _fn, _fn.FilePath, _diagnostics);
            if (target is null)
            {
                return;
            }

            if (target.ValueKind == VariableValueKind.Str
                || (target.ValueKind == VariableValueKind.Real && !_options.SkiaRealNumericProfile))
            {
                string opStr = op == OperatorKind.Increment ? "++" : "--";
                _diagnostics.ReportError("ERA1551", $"Cannot apply '{opStr}' to string variable '{target.Variable.Name}'.", target.Span, _fn.FilePath, null, [opStr, target.Variable.Name]);
                return;
            }

            if (!stream.IsAtEnd)
            {
                string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1552", $"Unexpected token '{tok}' after increment/decrement target.", stream.Current.Span, _fn.FilePath, null, [tok]);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            ushort tmp = _emitter.AllocateIntReg();
            _emitter.EmitIntExprInto(new IncDecExpr(op, target, IsPostfix: false, lineSpan), tmp);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileAssignmentStatement(
            PreprocessedLine line,
            ReadOnlySpan<char> text,
            int col1Based,
            SourceSpan lineSpan)
        {
            if (text.IsEmpty)
            {
                _diagnostics.ReportError("ERA1553", "Empty assignment statement.", lineSpan, _fn.FilePath);
                return;
            }

            if (TryFindTopLevelAssignmentOperator(
                    text,
                    _options.EnableSpecialCommentPrefixes,
                    _isDebugMode,
                    out int opIdx,
                    out int opLen,
                    out OperatorKind scannedOp)
                && scannedOp is OperatorKind.Assign or OperatorKind.Equal)
            {
                ReadOnlySpan<char> lhsText = text[..opIdx];
                TokenStream lhsStream = MakeStream(lhsText.ToString(), line, col1Based, lineSpan, LexModeFlags.AllowAssignment);
                VariableAccessExpr? directLhs = _exprParser.ParseVariableLValue(lhsStream, _fn, _fn.FilePath, _diagnostics);
                if (directLhs is null)
                {
                    return;
                }

                if (!lhsStream.IsAtEnd)
                {
                    _diagnostics.ReportError(
                        "ERA1554",
                        $"Expected assignment operator after '{directLhs.Variable.Name}'.",
                        lhsStream.Current.Span,
                        _fn.FilePath,
                        null,
                        [directLhs.Variable.Name],
                        "diag.ERA1554.expected_op");
                    return;
                }

                SourceSpan opSpan = line.CreateSpan((col1Based - line.StartColumn) + opIdx, opLen);
                if (scannedOp == OperatorKind.Equal)
                {
                    _diagnostics.ReportWarning("ERA1555", "Using '==' as an assignment operator; prefer '='.", opSpan, _fn.FilePath);
                }

                ReadOnlySpan<char> rawRhs = text[(opIdx + opLen)..];
                if (directLhs.ValueKind == VariableValueKind.Str)
                {
                    EmitRawFormStringAssignment(line, directLhs, opSpan, text, rawRhs, col1Based, lineSpan);
                    return;
                }

                int rhsCol = col1Based + (text.Length - rawRhs.Length);
                TokenStream rhsStream = MakeStream(rawRhs.ToString(), line, rhsCol, lineSpan, LexModeFlags.AllowAssignment);
                if (rhsStream.IsAtEnd)
                {
                    _diagnostics.ReportError("ERA1558", $"Missing right-hand expression in assignment to '{directLhs.Variable.Name}'.", opSpan, _fn.FilePath, null, [directLhs.Variable.Name]);
                    return;
                }

                CompileIntAssignmentRhs(directLhs, opSpan, OperatorKind.Assign, rhsStream);
                return;
            }

            // Remaining cases: '= / compound assignments (+=, -=, ...) / standalone postfix VAR++ / VAR--
            TokenStream probeStream = MakeStream(text.ToString(), line, col1Based, lineSpan, LexModeFlags.AllowAssignment);
            int topAssignIdx = FindTopLevelAssignmentInStream(probeStream);

            if (topAssignIdx < 0)
            {
                // Could be `VAR++` / `VAR--` (which ParseExpression already parses as IncDecExpr!)
                TokenStream incStream = MakeStream(text.ToString(), line, col1Based, lineSpan);
                ExprNode parsed = _exprParser.ParseExpression(incStream, _fn, _fn.FilePath, _diagnostics);
                if (parsed is IncDecExpr incExpr && incStream.IsAtEnd)
                {
                    var m = _emitter.MarkTempRegs();
                    ushort tmp = _emitter.AllocateIntReg();
                    _emitter.EmitIntExprInto(incExpr, tmp);
                    _emitter.ReleaseTempRegs(m);
                    return;
                }

                if (!_diagnostics.HasErrors)
                {
                    string stmtText = text.ToString();
                    _diagnostics.ReportError(
                        "ERA1554",
                        $"Unknown instruction or invalid assignment statement '{stmtText}'.",
                        lineSpan,
                        _fn.FilePath,
                        null,
                        [stmtText],
                        "diag.ERA1554.unknown");
                }

                return;
            }

            VariableAccessExpr? lhs = _exprParser.ParseVariableLValue(probeStream, _fn, _fn.FilePath, _diagnostics);
            if (lhs is null)
            {
                return;
            }

            if (probeStream.Current.Kind != ErbTokenKind.Operator)
            {
                _diagnostics.ReportError(
                    "ERA1554",
                    $"Expected assignment operator after '{lhs.Variable.Name}'.",
                    probeStream.Current.Span,
                    _fn.FilePath,
                    null,
                    [lhs.Variable.Name],
                    "diag.ERA1554.expected_op");
                return;
            }

            ErbToken opTok = probeStream.Advance();
            OperatorKind assignOp = opTok.Operator;

            if (assignOp == OperatorKind.Equal)
            {
                _diagnostics.ReportWarning("ERA1555", "Using '==' as an assignment operator; prefer '='.", opTok.Span, _fn.FilePath);
                assignOp = OperatorKind.Assign;
            }

            if (lhs.ValueKind == VariableValueKind.Str)
            {
                CompileStringAssignment(line, text, col1Based, lhs, opTok, assignOp, probeStream, lineSpan);
                return;
            }

            if (assignOp == OperatorKind.AssignStr)
            {
                _diagnostics.ReportError("ERA1556", $"String assignment operator ''='' cannot be applied to integer variable '{lhs.Variable.Name}'.", opTok.Span, _fn.FilePath, null, [lhs.Variable.Name]);
                return;
            }

            if (!IsAssignmentOperator(assignOp))
            {
                string opText = opTok.Text ?? opTok.Operator.ToString();
                _diagnostics.ReportError("ERA1557", $"Invalid integer assignment operator '{opText}'.", opTok.Span, _fn.FilePath, null, [opText]);
                return;
            }

            if (probeStream.IsAtEnd)
            {
                _diagnostics.ReportError("ERA1558", $"Missing right-hand expression in assignment to '{lhs.Variable.Name}'.", opTok.Span, _fn.FilePath, null, [lhs.Variable.Name]);
                return;
            }

            CompileIntAssignmentRhs(lhs, opTok.Span, assignOp, probeStream);
        }

        private static int FindTopLevelAssignmentInStream(TokenStream stream)
        {
            int saved = stream.Position;
            int depth = 0;
            int idx = 0;
            int found = -1;
            while (!stream.IsAtEnd)
            {
                ErbToken t = stream.Advance();
                if (t.Kind == ErbTokenKind.OpenParen) depth++;
                else if (t.Kind == ErbTokenKind.CloseParen && depth > 0) depth--;
                else if (depth == 0 && t.Kind == ErbTokenKind.Operator)
                {
                    if (IsAssignmentOperator(t.Operator) || t.Operator is OperatorKind.AssignStr or OperatorKind.Equal)
                    {
                        found = idx;
                        break;
                    }
                }

                idx++;
            }

            stream.Position = saved;
            return found;
        }

        private static bool IsAssignmentOperator(OperatorKind op) =>
            op is OperatorKind.Assign
                or OperatorKind.AddAssign
                or OperatorKind.SubAssign
                or OperatorKind.MulAssign
                or OperatorKind.DivAssign
                or OperatorKind.ModAssign
                or OperatorKind.BitAndAssign
                or OperatorKind.BitOrAssign
                or OperatorKind.BitXorAssign
                or OperatorKind.ShiftLeftAssign
                or OperatorKind.ShiftRightAssign;
    }
}
