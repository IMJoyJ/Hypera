using System.Buffers;
using System.Collections.Immutable;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

[Flags]
public enum LexModeFlags : byte
{
    None = 0,
    AllowAssignment = 1 << 0,
    StopAtAssignment = 1 << 1,
    AnalyzePrintV = 1 << 2,
    AllowSingleQuoteString = 1 << 3,
    DisableMacroExpansion = 1 << 4,
}

public enum FormTerminator : byte
{
    EndOfLine = 0,
    DoubleQuote = 1,
    Comma = 2,
    Sharp = 3,
    YenAt = 4,
    CallTargetDelimiter = 5, // '(', '[', ',', or ';'
}

/// <summary>
/// Stateless lexical scanner for ERH/ERB expressions, statements, numeric literals (<c>0x</c>, <c>0b</c>, <c>1pN</c>, <c>1eN</c>),
/// <c>FORM</c> strings (<c>%...%</c>, <c>{...}</c>, <c>\@ ... \@</c>, triple symbols), and <c>#DEFINE</c> macro expansion.
/// </summary>
public sealed partial class ErbLexer
{
    public const int MaxMacroExpansions = 100;

    private static readonly SearchValues<char> IdentifierStopChars = SearchValues.Create(
        "+-*/%=!<>|&^~ \t\u3000\"(){}[].,:\\@$#?;'");

    private readonly CompilerOptions _options;
    private readonly bool _isDebugMode;
    private readonly Func<string, ImmutableArray<ErbToken>?>? _macroResolver;

    public ErbLexer(
        CompilerOptions options,
        bool isDebugMode = false,
        Func<string, ImmutableArray<ErbToken>?>? macroResolver = null)
    {
        _options = options ?? CompilerOptions.Default;
        _isDebugMode = isDebugMode;
        _macroResolver = macroResolver;
    }

    public CompilerOptions Options => _options;

    public ImmutableArray<ErbToken> Tokenize(
        string text,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics,
        LexModeFlags flags = LexModeFlags.None)
    {
        int pos = 0;
        return TokenizeSlice(text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics, flags, stopChar: '\0');
    }

    public ImmutableArray<ErbToken> TokenizeSlice(
        string text,
        ref int pos,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics,
        LexModeFlags flags,
        char stopChar)
    {
        var tokens = new List<ErbToken>(16);
        int parenDepth = 0;
        int bracketDepth = 0;
        bool stopAtAssign = (flags & LexModeFlags.StopAtAssignment) != 0;
        bool allowAssign = (flags & LexModeFlags.AllowAssignment) != 0;

        while (pos < text.Length)
        {
            char c = text[pos];

            if (parenDepth == 0 && bracketDepth == 0)
            {
                if (stopChar != '\0' && c == stopChar)
                {
                    break;
                }

                if (stopChar == ',' && c == ';')
                {
                    // Inline comment check
                    if (!TryConsumeSpecialCommentPrefix(text, ref pos))
                    {
                        pos = text.Length;
                        break;
                    }

                    continue;
                }
            }

            if (c is ' ' or '\t')
            {
                pos++;
                continue;
            }

            if (c == '　')
            {
                if (!_options.SystemAllowFullSpace)
                {
                    diagnostics.ReportError(
                        "ERA1101",
                        "Unexpected full-width space '　' when SystemAllowFullSpace is disabled.",
                        MakeSpan(fileId, lineNo, baseColumn, pos, 1),
                        filePath,
                        text);
                }

                pos++;
                continue;
            }

            if (c == ';')
            {
                if (TryConsumeSpecialCommentPrefix(text, ref pos))
                {
                    continue;
                }

                pos = text.Length;
                break;
            }

            if (char.IsAsciiDigit(c))
            {
                int start = pos;
                if (_options.SkiaRealNumericProfile && TryScanRealLiteral(text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics, out double realVal))
                {
                    tokens.Add(new ErbToken(
                        ErbTokenKind.RealLiteral,
                        MakeSpan(fileId, lineNo, baseColumn, start, pos - start),
                        IntValue: BitConverter.DoubleToInt64Bits(realVal)));
                    continue;
                }

                long val = ScanInt64Literal(text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics);
                tokens.Add(new ErbToken(ErbTokenKind.IntegerLiteral, MakeSpan(fileId, lineNo, baseColumn, start, pos - start), IntValue: val));
                continue;
            }

            if (c == '(')
            {
                parenDepth++;
                tokens.Add(new ErbToken(ErbTokenKind.OpenParen, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == ')')
            {
                parenDepth--;
                tokens.Add(new ErbToken(ErbTokenKind.CloseParen, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == '[')
            {
                if (pos + 1 < text.Length && text[pos + 1] == '[')
                {
                    int closeIdx = text.IndexOf("]]", pos + 2, StringComparison.Ordinal);
                    int len = closeIdx >= 0 ? (closeIdx + 2 - pos) : (text.Length - pos);
                    string rawKey = text.Substring(pos, len);
                    string msg = closeIdx < 0
                        ? "Unclosed '[[' rename token (missing ']]')."
                        : closeIdx == pos + 2
                            ? "Empty '[[]]' rename token is invalid."
                            : $"Unresolved rename key '{rawKey}'.";
                    diagnostics.ReportError("ERA1102", msg, MakeSpan(fileId, lineNo, baseColumn, pos, len), filePath, text, [msg]);
                    pos += len;
                    continue;
                }

                bracketDepth++;
                tokens.Add(new ErbToken(ErbTokenKind.OpenBracket, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == ']')
            {
                bracketDepth--;
                tokens.Add(new ErbToken(ErbTokenKind.CloseBracket, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == ':')
            {
                tokens.Add(new ErbToken(ErbTokenKind.Colon, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == ',')
            {
                tokens.Add(new ErbToken(ErbTokenKind.Comma, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == '.')
            {
                if (_options.SkiaRealNumericProfile && pos + 1 < text.Length && char.IsAsciiDigit(text[pos + 1]))
                {
                    int start = pos;
                    if (TryScanRealLiteral(text, ref pos, fileId, filePath, lineNo, baseColumn, diagnostics, out double realVal))
                    {
                        tokens.Add(new ErbToken(
                            ErbTokenKind.RealLiteral,
                            MakeSpan(fileId, lineNo, baseColumn, start, pos - start),
                            IntValue: BitConverter.DoubleToInt64Bits(realVal)));
                        continue;
                    }
                }

                tokens.Add(new ErbToken(ErbTokenKind.Dot, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == '"')
            {
                int start = pos;
                pos++; // skip opening '"'
                string str = ScanPlainString(text, ref pos, '"', fileId, filePath, lineNo, baseColumn, diagnostics);
                if (pos >= text.Length || text[pos] != '"')
                {
                    diagnostics.ReportError(
                        "ERA1103",
                        "Unterminated string literal (missing closing '\"').",
                        MakeSpan(fileId, lineNo, baseColumn, start, pos - start),
                        filePath,
                        text);
                }
                else
                {
                    pos++; // skip closing '"'
                }

                tokens.Add(new ErbToken(ErbTokenKind.StringLiteral, MakeSpan(fileId, lineNo, baseColumn, start, pos - start), Text: str));
                continue;
            }

            if (c == '\'')
            {
                if (stopAtAssign && parenDepth == 0 && bracketDepth == 0 && pos + 1 < text.Length && text[pos + 1] == '=')
                {
                    break;
                }

                if ((flags & LexModeFlags.AllowAssignment) != 0 && pos + 1 < text.Length && text[pos + 1] == '=')
                {
                    tokens.Add(new ErbToken(ErbTokenKind.Operator, MakeSpan(fileId, lineNo, baseColumn, pos, 2), Operator: OperatorKind.AssignStr));
                    pos += 2;
                    continue;
                }

                if ((flags & LexModeFlags.AllowSingleQuoteString) != 0)
                {
                    int start = pos++;
                    string str = ScanPlainString(text, ref pos, '\'', fileId, filePath, lineNo, baseColumn, diagnostics);
                    if (pos >= text.Length || text[pos] != '\'')
                    {
                        diagnostics.ReportError("ERA1103", "Unterminated single-quoted string literal.", MakeSpan(fileId, lineNo, baseColumn, start, pos - start), filePath, text, [], "diag.ERA1103.single");
                    }
                    else
                    {
                        pos++;
                    }

                    tokens.Add(new ErbToken(ErbTokenKind.StringLiteral, MakeSpan(fileId, lineNo, baseColumn, start, pos - start), Text: str));
                    continue;
                }

                if ((flags & LexModeFlags.AnalyzePrintV) != 0)
                {
                    int start = pos++;
                    string str = ScanPlainStringUntilCommaOrEol(text, ref pos);
                    tokens.Add(new ErbToken(ErbTokenKind.StringLiteral, MakeSpan(fileId, lineNo, baseColumn, start, pos - start), Text: str));
                    continue;
                }

                diagnostics.ReportError("ERA1104", "Unexpected character ''' in expression.", MakeSpan(fileId, lineNo, baseColumn, pos, 1), filePath, text);
                pos++;
                continue;
            }

            if (c == '@')
            {
                if (pos + 1 < text.Length && text[pos + 1] == '"')
                {
                    int start = pos;
                    pos += 2; // skip @"
                    ImmutableArray<RawFormPart> parts = ScanFormattedString(
                        text, ref pos, FormTerminator.DoubleQuote, trimOuterSpaces: false, fileId, filePath, lineNo, baseColumn, diagnostics);
                    if (pos >= text.Length || text[pos] != '"')
                    {
                        diagnostics.ReportError(
                            "ERA1105",
                            "Unterminated @\"...\" formatted string literal.",
                            MakeSpan(fileId, lineNo, baseColumn, start, pos - start),
                            filePath,
                            text);
                    }
                    else
                    {
                        pos++;
                    }

                    tokens.Add(new ErbToken(
                        ErbTokenKind.FormStringLiteral,
                        MakeSpan(fileId, lineNo, baseColumn, start, pos - start),
                        FormParts: parts));
                    continue;
                }

                tokens.Add(new ErbToken(ErbTokenKind.At, MakeSpan(fileId, lineNo, baseColumn, pos, 1)));
                pos++;
                continue;
            }

            if (c == '\\')
            {
                if (pos + 1 < text.Length && text[pos + 1] == '@')
                {
                    int start = pos;
                    pos += 2;
                    RawFormPart yenAt = ScanYenAtPart(text, ref pos, start, fileId, filePath, lineNo, baseColumn, diagnostics);
                    tokens.Add(new ErbToken(
                        ErbTokenKind.InlineYenAtForm,
                        MakeSpan(fileId, lineNo, baseColumn, start, pos - start),
                        FormParts: [yenAt]));
                    continue;
                }

                diagnostics.ReportError("ERA1106", "Unexpected character '\\' outside string or '\\@' conditional.", MakeSpan(fileId, lineNo, baseColumn, pos, 1), filePath, text);
                pos++;
                continue;
            }

            if (c is '{' or '}' or '$')
            {
                diagnostics.ReportError("ERA1107", $"Unexpected character '{c}' in expression.", MakeSpan(fileId, lineNo, baseColumn, pos, 1), filePath, text, [c.ToString()]);
                pos++;
                continue;
            }

            if (IsOperatorStartChar(c))
            {
                if (stopAtAssign && parenDepth == 0 && bracketDepth == 0)
                {
                    // In LHS of assignment, stop as soon as we hit any top-level operator (`=`, `+=`, `++`, etc.)
                    break;
                }

                int start = pos;
                OperatorKind op = ScanOperator(text, ref pos, allowAssign, fileId, filePath, lineNo, baseColumn, diagnostics);
                if (op != OperatorKind.None)
                {
                    tokens.Add(new ErbToken(ErbTokenKind.Operator, MakeSpan(fileId, lineNo, baseColumn, start, pos - start), Operator: op));
                }

                continue;
            }

            // Identifier
            int idStart = pos;
            string ident = ReadIdentifierSlice(text, ref pos);
            if (ident.Length == 0)
            {
                diagnostics.ReportError("ERA1108", $"Unexpected character '{text[pos]}'.", MakeSpan(fileId, lineNo, baseColumn, pos, 1), filePath, text, [text[pos].ToString()]);
                pos++;
                continue;
            }

            tokens.Add(new ErbToken(
                ErbTokenKind.Identifier,
                MakeSpan(fileId, lineNo, baseColumn, idStart, pos - idStart),
                Text: ident));
        }

        if (parenDepth != 0)
        {
            diagnostics.ReportError(
                "ERA1109",
                parenDepth > 0 ? "Unclosed parenthesis '('." : "Unexpected closing parenthesis ')'.",
                MakeSpan(fileId, lineNo, baseColumn, Math.Max(0, pos - 1), 1),
                filePath,
                text,
                [],
                parenDepth > 0 ? "diag.ERA1109.open" : "diag.ERA1109.close");
        }

        if (bracketDepth != 0)
        {
            diagnostics.ReportError(
                "ERA1110",
                bracketDepth > 0 ? "Unclosed bracket '['." : "Unexpected closing bracket ']'.",
                MakeSpan(fileId, lineNo, baseColumn, Math.Max(0, pos - 1), 1),
                filePath,
                text,
                [],
                bracketDepth > 0 ? "diag.ERA1110.open" : "diag.ERA1110.close");
        }

        ImmutableArray<ErbToken> result = [.. tokens];
        if ((flags & LexModeFlags.DisableMacroExpansion) == 0 && _macroResolver is not null && result.Length > 0)
        {
            result = ExpandMacros(result, fileId, filePath, lineNo, diagnostics);
        }

        return result;
    }

    private ImmutableArray<ErbToken> ExpandMacros(
        ImmutableArray<ErbToken> tokens,
        int fileId,
        string? filePath,
        int lineNo,
        DiagnosticBag diagnostics)
    {
        var list = new List<ErbToken>(tokens);
        int expansions = 0;
        int i = 0;

        while (i < list.Count)
        {
            ErbToken tok = list[i];
            if (tok.Kind != ErbTokenKind.Identifier || string.IsNullOrEmpty(tok.Text))
            {
                i++;
                continue;
            }

            ImmutableArray<ErbToken>? replacement = _macroResolver!(tok.Text);
            if (replacement is null)
            {
                i++;
                continue;
            }

            expansions++;
            if (expansions > MaxMacroExpansions)
            {
                diagnostics.ReportError(
                    "ERA1118",
                    $"Macro expansion exceeded maximum depth ({MaxMacroExpansions}); circular #DEFINE macro '{tok.Text}' detected.",
                    tok.Span,
                    filePath,
                    null,
                    [MaxMacroExpansions.ToString(), tok.Text ?? string.Empty]);
                break;
            }

            list.RemoveAt(i);
            ImmutableArray<ErbToken> repTokens = replacement.Value;
            for (int k = 0; k < repTokens.Length; k++)
            {
                // Preserve call-site span for accurate error attribution
                list.Insert(i + k, repTokens[k] with { Span = tok.Span });
            }
        }

        return [.. list];
    }

    public static string ReadIdentifierSlice(string text, ref int pos)
    {
        if (pos >= text.Length)
        {
            return string.Empty;
        }

        ReadOnlySpan<char> rem = text.AsSpan(pos);
        int stop = rem.IndexOfAny(IdentifierStopChars);
        if (stop < 0)
        {
            string rest = text[pos..];
            pos = text.Length;
            return rest;
        }

        string slice = text.Substring(pos, stop);
        pos += stop;
        return slice;
    }

    public void SkipWhitespaceAndSpecialPrefixes(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c is ' ' or '\t' || (c == '　' && _options.SystemAllowFullSpace))
            {
                pos++;
                continue;
            }

            if (c == ';')
            {
                if (TryConsumeSpecialCommentPrefix(text, ref pos))
                {
                    continue;
                }

                pos = text.Length;
                return;
            }

            break;
        }
    }

    private bool TryConsumeSpecialCommentPrefix(string text, ref int pos)
    {
        if (!_options.EnableSpecialCommentPrefixes || pos + 2 >= text.Length || text[pos] != ';' || text[pos + 2] != ';')
        {
            return false;
        }

        char mid = text[pos + 1];
        if (mid is '!' or '^' || (mid == '#' && _isDebugMode))
        {
            pos += 3;
            return true;
        }

        return false;
    }

    private static SourceSpan MakeSpan(int fileId, int lineNo, int baseColumn, int offset, int length)
    {
        int startCol = Math.Max(1, baseColumn + offset);
        int endCol = Math.Max(startCol, startCol + Math.Max(1, length) - 1);
        return new SourceSpan(fileId, lineNo, startCol, lineNo, endCol);
    }
}

public readonly record struct AssignmentScanResult(
    bool IsValid,
    OperatorKind Operator,
    SourceSpan Span);
