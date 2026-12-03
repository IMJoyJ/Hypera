using System.Collections.Immutable;
using System.Text;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbLexer
{
    public ImmutableArray<RawFormPart> ScanFormattedString(
        string text,
        ref int pos,
        FormTerminator terminator,
        bool trimOuterSpaces,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics)
    {
        var parts = new List<RawFormPart>();
        var literal = new StringBuilder();
        int literalStart = pos;

        void FlushLiteral(int endPos)
        {
            if (literal.Length > 0)
            {
                parts.Add(new RawFormPart(
                    RawFormPartKind.Literal,
                    MakeSpan(fileId, lineNo, baseColumn, literalStart, Math.Max(1, endPos - literalStart)),
                    LiteralText: literal.ToString()));
                literal.Clear();
            }
        }

        while (pos < text.Length)
        {
            char c = text[pos];

            if (c == '"' && terminator == FormTerminator.DoubleQuote)
            {
                break;
            }

            if (c == '#' && terminator == FormTerminator.Sharp)
            {
                break;
            }

            if (c == ',' && terminator is FormTerminator.Comma or FormTerminator.CallTargetDelimiter)
            {
                break;
            }

            if (c is '(' or '[' or ';' && terminator == FormTerminator.CallTargetDelimiter)
            {
                break;
            }

            if (c == '%')
            {
                FlushLiteral(pos);
                int subStart = pos++;
                ImmutableArray<ErbToken> exprTokens = TokenizeSlice(
                    text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics, LexModeFlags.None, stopChar: '%');
                if (pos >= text.Length || text[pos] != '%')
                {
                    diagnostics.ReportError(
                        "ERA1112",
                        "Unclosed '%' placeholder in FORM string.",
                        MakeSpan(fileId, lineNo, baseColumn, subStart, pos - subStart),
                        filePath,
                        text);
                }
                else
                {
                    pos++;
                }

                parts.Add(new RawFormPart(
                    RawFormPartKind.PercentExpr,
                    MakeSpan(fileId, lineNo, baseColumn, subStart, pos - subStart),
                    ExprTokens: exprTokens));
                literalStart = pos;
                continue;
            }

            if (c == '{')
            {
                FlushLiteral(pos);
                int subStart = pos++;
                ImmutableArray<ErbToken> exprTokens = TokenizeSlice(
                    text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics, LexModeFlags.None, stopChar: '}');
                if (pos >= text.Length || text[pos] != '}')
                {
                    diagnostics.ReportError(
                        "ERA1113",
                        "Unclosed '{' placeholder in FORM string (missing '}').",
                        MakeSpan(fileId, lineNo, baseColumn, subStart, pos - subStart),
                        filePath,
                        text);
                }
                else
                {
                    pos++;
                }

                parts.Add(new RawFormPart(
                    RawFormPartKind.CurlyIntExpr,
                    MakeSpan(fileId, lineNo, baseColumn, subStart, pos - subStart),
                    ExprTokens: exprTokens));
                literalStart = pos;
                continue;
            }

            if (!_options.SystemIgnoreTripleSymbol && c is '*' or '+' or '=' or '/' or '$'
                && pos + 2 < text.Length && text[pos + 1] == c && text[pos + 2] == c)
            {
                FlushLiteral(pos);
                var span = MakeSpan(fileId, lineNo, baseColumn, pos, 3);
                pos += 3;
                parts.Add(new RawFormPart(RawFormPartKind.TripleSymbol, span, TripleSymbolChar: c));
                literalStart = pos;
                continue;
            }

            if (c == '\\')
            {
                if (pos + 1 < text.Length && text[pos + 1] == '@'
                    && terminator is FormTerminator.YenAt or FormTerminator.Sharp)
                {
                    // End of \@ ... # ... \@ branch (caller consumes \@ or #)
                    pos++; // move onto '@' so caller sees '@' when terminator == YenAt
                    break;
                }

                if (pos + 1 >= text.Length)
                {
                    diagnostics.ReportError(
                        "ERA1114",
                        "Trailing escape backslash '\\' at end of FORM string.",
                        MakeSpan(fileId, lineNo, baseColumn, pos, 1),
                        filePath,
                        text);
                    pos++;
                    break;
                }

                char esc = text[pos + 1];
                if (esc == '@')
                {
                    FlushLiteral(pos);
                    int subStart = pos;
                    pos += 2;
                    parts.Add(ScanYenAtPart(text, ref pos, subStart, fileId, filePath, lineNo, baseColumn, diagnostics));
                    literalStart = pos;
                    continue;
                }

                if (literal.Length == 0)
                {
                    literalStart = pos;
                }

                AppendEscapedChar(literal, esc);
                pos += 2;
                continue;
            }

            if (literal.Length == 0)
            {
                literalStart = pos;
            }

            literal.Append(c);
            pos++;
        }

        FlushLiteral(pos);

        if (trimOuterSpaces && parts.Count > 0)
        {
            if (parts[0].Kind == RawFormPartKind.Literal && parts[0].LiteralText is { } firstLit)
            {
                string trimmedFirst = firstLit.TrimStart(' ', '\t');
                parts[0] = parts[0] with { LiteralText = trimmedFirst };
            }

            if (parts[^1].Kind == RawFormPartKind.Literal && parts[^1].LiteralText is { } lastLit)
            {
                string trimmedLast = lastLit.TrimEnd(' ', '\t');
                parts[^1] = parts[^1] with { LiteralText = trimmedLast };
            }
        }

        return [.. parts];
    }

    private RawFormPart ScanYenAtPart(
        string text,
        ref int pos,
        int startPos,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics)
    {
        ImmutableArray<ErbToken> condTokens = TokenizeSlice(
            text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics, LexModeFlags.None, stopChar: '?');

        if (pos >= text.Length || text[pos] != '?')
        {
            diagnostics.ReportError(
                "ERA1115",
                "Missing '?' in '\\@ condition ? trueBranch # falseBranch \\@' expression.",
                MakeSpan(fileId, lineNo, baseColumn, startPos, Math.Max(1, pos - startPos)),
                filePath,
                text);
            return new RawFormPart(RawFormPartKind.YenAtConditional, MakeSpan(fileId, lineNo, baseColumn, startPos, Math.Max(1, pos - startPos)), ExprTokens: condTokens);
        }

        pos++; // skip '?'
        ImmutableArray<RawFormPart> trueBranch = ScanFormattedString(
            text, ref pos, FormTerminator.Sharp, trimOuterSpaces: true, fileId, filePath, lineNo, baseColumn, diagnostics);

        if (pos < text.Length && text[pos] == '@')
        {
            // \@ cond ? trueBranch \@ without '#' (valid in Emuera with warning, false branch = "")
            pos++;
            return new RawFormPart(
                RawFormPartKind.YenAtConditional,
                MakeSpan(fileId, lineNo, baseColumn, startPos, pos - startPos),
                ExprTokens: condTokens,
                TrueBranchParts: trueBranch,
                FalseBranchParts: [],
                HasFalseBranch: false);
        }

        if (pos >= text.Length || text[pos] != '#')
        {
            diagnostics.ReportError(
                "ERA1116",
                "Unclosed '\\@' conditional (expected '#' or '\\@').",
                MakeSpan(fileId, lineNo, baseColumn, startPos, Math.Max(1, pos - startPos)),
                filePath,
                text);
            return new RawFormPart(
                RawFormPartKind.YenAtConditional,
                MakeSpan(fileId, lineNo, baseColumn, startPos, Math.Max(1, pos - startPos)),
                ExprTokens: condTokens,
                TrueBranchParts: trueBranch);
        }

        pos++; // skip '#'
        ImmutableArray<RawFormPart> falseBranch = ScanFormattedString(
            text, ref pos, FormTerminator.YenAt, trimOuterSpaces: true, fileId, filePath, lineNo, baseColumn, diagnostics);

        if (pos >= text.Length || text[pos] != '@')
        {
            diagnostics.ReportError(
                "ERA1117",
                "Missing closing '\\@' for conditional FORM expression.",
                MakeSpan(fileId, lineNo, baseColumn, startPos, Math.Max(1, pos - startPos)),
                filePath,
                text);
        }
        else
        {
            pos++; // skip '@' of '\@'
        }

        return new RawFormPart(
            RawFormPartKind.YenAtConditional,
            MakeSpan(fileId, lineNo, baseColumn, startPos, pos - startPos),
            ExprTokens: condTokens,
            TrueBranchParts: trueBranch,
            FalseBranchParts: falseBranch,
            HasFalseBranch: true);
    }

    private static string ScanPlainString(
        string text,
        ref int pos,
        char quoteChar,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics)
    {
        var sb = new StringBuilder();
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c == quoteChar)
            {
                break;
            }

            if (c == '\\')
            {
                pos++;
                if (pos >= text.Length)
                {
                    diagnostics.ReportError(
                        "ERA1114",
                        "Trailing escape backslash '\\' at end of string literal.",
                        MakeSpan(fileId, lineNo, baseColumn, pos - 1, 1),
                        filePath,
                        text);
                    break;
                }

                AppendEscapedChar(sb, text[pos]);
                pos++;
                continue;
            }

            sb.Append(c);
            pos++;
        }

        return sb.ToString();
    }

    private static string ScanPlainStringUntilCommaOrEol(string text, ref int pos)
    {
        var sb = new StringBuilder();
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c == ',')
            {
                break;
            }

            if (c == '\\' && pos + 1 < text.Length)
            {
                pos++;
                AppendEscapedChar(sb, text[pos]);
                pos++;
                continue;
            }

            sb.Append(c);
            pos++;
        }

        return sb.ToString();
    }

    private static void AppendEscapedChar(StringBuilder sb, char esc)
    {
        switch (esc)
        {
            case 's': sb.Append(' '); break;
            case 'S': sb.Append('　'); break;
            case 't': sb.Append('\t'); break;
            case 'n': sb.Append('\n'); break;
            case '\n': break;
            default: sb.Append(esc); break;
        }
    }
}
