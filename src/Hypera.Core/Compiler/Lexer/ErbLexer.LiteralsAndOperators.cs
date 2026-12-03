using System.Globalization;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbLexer
{
    public AssignmentScanResult TryScanAssignmentOperator(
        string text,
        ref int pos,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics)
    {
        SkipWhitespaceAndSpecialPrefixes(text, ref pos);
        if (pos >= text.Length)
        {
            return default;
        }

        int start = pos;
        char c0 = text[pos];
        char c1 = pos + 1 < text.Length ? text[pos + 1] : '\0';
        char c2 = pos + 2 < text.Length ? text[pos + 2] : '\0';

        OperatorKind op = (c0, c1, c2) switch
        {
            ('+', '+', _) => AdvanceBy(ref pos, 2, OperatorKind.Increment),
            ('-', '-', _) => AdvanceBy(ref pos, 2, OperatorKind.Decrement),
            ('+', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.AddAssign),
            ('-', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.SubAssign),
            ('*', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.MulAssign),
            ('/', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.DivAssign),
            ('%', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.ModAssign),
            ('&', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.BitAndAssign),
            ('|', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.BitOrAssign),
            ('^', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.BitXorAssign),
            ('\'', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.AssignStr),
            ('<', '<', '=') => AdvanceBy(ref pos, 3, OperatorKind.ShiftLeftAssign),
            ('>', '>', '=') => AdvanceBy(ref pos, 3, OperatorKind.ShiftRightAssign),
            ('=', '=', _) => AdvanceBy(ref pos, 2, OperatorKind.Equal),
            ('=', _, _) => AdvanceBy(ref pos, 1, OperatorKind.Assign),
            _ => OperatorKind.None,
        };

        if (op == OperatorKind.Equal)
        {
            // Upstream Emuera compatibility: '==' in statement assignment position warns at level 0 and acts as '='.
            diagnostics.ReportInfo(
                "ERA1111",
                "'==' used as assignment operator; treating as '='.",
                MakeSpan(fileId, lineNo, baseColumn, start, 2),
                filePath,
                text);
            op = OperatorKind.Assign;
        }

        return new AssignmentScanResult(op != OperatorKind.None, op, MakeSpan(fileId, lineNo, baseColumn, start, pos - start));
    }

    private static bool TryScanRealLiteral(
        string text,
        ref int pos,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics,
        out double value)
    {
        value = 0.0;
        int start = pos;

        // Hex (0x) and binary (0b) literals are always integer literals
        if (text[start] == '0' && start + 1 < text.Length && text[start + 1] is 'x' or 'X' or 'b' or 'B')
        {
            return false;
        }

        int scan = start;
        while (scan < text.Length && char.IsAsciiDigit(text[scan]))
        {
            scan++;
        }

        // Must contain a decimal point followed by at least one ASCII digit (e.g. 0.7, 1.4, .5, 1.5e-3)
        if (scan >= text.Length || text[scan] != '.' || scan + 1 >= text.Length || !char.IsAsciiDigit(text[scan + 1]))
        {
            return false;
        }

        scan++; // skip '.'
        while (scan < text.Length && char.IsAsciiDigit(text[scan]))
        {
            scan++;
        }

        // Optional scientific exponent [eE][+-]?\d+
        if (scan < text.Length && text[scan] is 'e' or 'E')
        {
            int expPos = scan + 1;
            if (expPos < text.Length && text[expPos] is '+' or '-')
            {
                expPos++;
            }

            int expDigitsStart = expPos;
            while (expPos < text.Length && char.IsAsciiDigit(text[expPos]))
            {
                expPos++;
            }

            if (expPos > expDigitsStart)
            {
                scan = expPos;
            }
        }

        ReadOnlySpan<char> slice = text.AsSpan(start, scan - start);
        if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || double.IsNaN(value))
        {
            string litText = slice.ToString();
            diagnostics.ReportError(
                "ERA1119",
                $"Invalid real literal '{litText}'.",
                MakeSpan(fileId, lineNo, baseColumn, start, scan - start),
                filePath,
                text,
                [litText]);
            value = 0.0;
        }

        pos = scan;
        return true;
    }

    private static long ScanInt64Literal(
        string text,
        ref int pos,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics)
    {
        int literalStart = pos;
        int radix = 10;

        if (text[pos] == '0' && pos + 1 < text.Length)
        {
            char prefix = text[pos + 1];
            if (prefix is 'x' or 'X')
            {
                radix = 16;
                pos += 2;
            }
            else if (prefix is 'b' or 'B')
            {
                radix = 2;
                pos += 2;
            }
        }

        if (!TryScanRadixDigits(text, ref pos, radix, allowSign: false, out long significand, out string? digitErr))
        {
            string litSlice = text[literalStart..pos];
            diagnostics.ReportError(
                "ERA1119",
                digitErr ?? $"Invalid integer literal '{litSlice}'.",
                MakeSpan(fileId, lineNo, baseColumn, literalStart, Math.Max(1, pos - literalStart)),
                filePath,
                text,
                [litSlice]);
            return 0;
        }

        if (pos < text.Length && radix == 10 && text[pos] is 'p' or 'P' or 'e' or 'E')
        {
            bool isBinaryExp = text[pos] is 'p' or 'P';
            pos++;
            if (!TryScanRadixDigits(text, ref pos, 10, allowSign: true, out long exponent, out string? expErr))
            {
                string litSlice = text[literalStart..pos];
                diagnostics.ReportError(
                    "ERA1120",
                    expErr ?? $"Invalid exponent in numeric literal '{litSlice}'.",
                    MakeSpan(fileId, lineNo, baseColumn, literalStart, pos - literalStart),
                    filePath,
                    text,
                    [litSlice]);
                return 0;
            }

            if (exponent != 0 && significand != 0)
            {
                if (isBinaryExp && exponent is > 0 and < 63)
                {
                    Int128 shifted = (Int128)significand << (int)exponent;
                    if (shifted > long.MaxValue || shifted < long.MinValue)
                    {
                        string litSlice = text[literalStart..pos];
                        diagnostics.ReportError(
                            "ERA1121",
                            $"Integer literal '{litSlice}' overflows 64-bit signed integer.",
                            MakeSpan(fileId, lineNo, baseColumn, literalStart, pos - literalStart),
                            filePath,
                            text,
                            [litSlice]);
                        return 0;
                    }

                    return (long)shifted;
                }

                double scaled = significand * Math.Pow(isBinaryExp ? 2.0 : 10.0, exponent);
                if (double.IsNaN(scaled) || double.IsInfinity(scaled) || scaled > long.MaxValue || scaled < long.MinValue)
                {
                    string litSlice = text[literalStart..pos];
                    diagnostics.ReportError(
                        "ERA1121",
                        $"Integer literal '{litSlice}' overflows 64-bit signed integer.",
                        MakeSpan(fileId, lineNo, baseColumn, literalStart, pos - literalStart),
                        filePath,
                        text,
                        [litSlice]);
                    return 0;
                }

                significand = (long)scaled;
            }
        }

        return significand;
    }

    private static bool TryScanRadixDigits(
        string text,
        ref int pos,
        int radix,
        bool allowSign,
        out long value,
        out string? errorMessage)
    {
        value = 0;
        errorMessage = null;
        int start = pos;

        if (allowSign && pos < text.Length && text[pos] is '+' or '-')
        {
            pos++;
        }

        int digitsStart = pos;
        while (pos < text.Length)
        {
            char c = text[pos];
            if (radix == 10 && char.IsAsciiDigit(c))
            {
                pos++;
            }
            else if (radix == 16 && Uri.IsHexDigit(c))
            {
                pos++;
            }
            else if (radix == 2 && char.IsAsciiDigit(c))
            {
                if (c is not ('0' or '1'))
                {
                    pos++;
                    errorMessage = $"Invalid digit '{c}' in binary literal.";
                    return false;
                }

                pos++;
            }
            else
            {
                break;
            }
        }

        if (pos == digitsStart)
        {
            errorMessage = "Expected digits in numeric literal.";
            return false;
        }

        ReadOnlySpan<char> slice = text.AsSpan(start, pos - start);
        try
        {
            if (radix == 10)
            {
                value = long.Parse(slice, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                return true;
            }

            value = Convert.ToInt64(slice.ToString(), radix);
            return true;
        }
        catch (OverflowException)
        {
            errorMessage = $"Numeric literal '{slice}' overflows 64-bit integer.";
            return false;
        }
        catch (FormatException)
        {
            errorMessage = $"Malformed numeric literal '{slice}'.";
            return false;
        }
    }

    private static bool IsOperatorStartChar(char c) =>
        c is '+' or '-' or '*' or '/' or '%' or '=' or '!' or '<' or '>' or '|' or '&' or '^' or '~' or '?' or '#';

    private static OperatorKind ScanOperator(
        string text,
        ref int pos,
        bool allowAssignment,
        int fileId,
        string? filePath,
        int lineNo,
        int baseColumn,
        DiagnosticBag diagnostics)
    {
        int start = pos;
        char cur = text[pos++];
        char next = pos < text.Length ? text[pos] : '\0';

        switch (cur)
        {
            case '+':
                if (next == '+') { pos++; return OperatorKind.Increment; }
                if (allowAssignment && next == '=') { pos++; return OperatorKind.AddAssign; }
                return OperatorKind.Plus;

            case '-':
                if (next == '-') { pos++; return OperatorKind.Decrement; }
                if (allowAssignment && next == '=') { pos++; return OperatorKind.SubAssign; }
                return OperatorKind.Minus;

            case '*':
                if (allowAssignment && next == '=') { pos++; return OperatorKind.MulAssign; }
                return OperatorKind.Multiply;

            case '/':
                if (allowAssignment && next == '=') { pos++; return OperatorKind.DivAssign; }
                return OperatorKind.Divide;

            case '%':
                if (allowAssignment && next == '=') { pos++; return OperatorKind.ModAssign; }
                return OperatorKind.Modulo;

            case '=':
                if (next == '=') { pos++; return OperatorKind.Equal; }
                if (allowAssignment) { return OperatorKind.Assign; }
                diagnostics.ReportError("ERA1122", "Unexpected '=' in expression (did you mean '=='?).", MakeSpan(fileId, lineNo, baseColumn, start, 1), filePath, text);
                return OperatorKind.None;

            case '!':
                if (next == '=') { pos++; return OperatorKind.NotEqual; }
                if (next == '&') { pos++; return OperatorKind.LogicalNand; }
                if (next == '|') { pos++; return OperatorKind.LogicalNor; }
                return OperatorKind.LogicalNot;

            case '<':
                if (next == '=') { pos++; return OperatorKind.LessEqual; }
                if (next == '<')
                {
                    pos++;
                    if (allowAssignment && pos < text.Length && text[pos] == '=')
                    {
                        pos++;
                        return OperatorKind.ShiftLeftAssign;
                    }

                    return OperatorKind.ShiftLeft;
                }

                return OperatorKind.Less;

            case '>':
                if (next == '=') { pos++; return OperatorKind.GreaterEqual; }
                if (next == '>')
                {
                    pos++;
                    if (allowAssignment && pos < text.Length && text[pos] == '=')
                    {
                        pos++;
                        return OperatorKind.ShiftRightAssign;
                    }

                    return OperatorKind.ShiftRight;
                }

                return OperatorKind.Greater;

            case '|':
                if (next == '|') { pos++; return OperatorKind.LogicalOr; }
                if (allowAssignment && next == '=') { pos++; return OperatorKind.BitOrAssign; }
                return OperatorKind.BitOr;

            case '&':
                if (next == '&') { pos++; return OperatorKind.LogicalAnd; }
                if (allowAssignment && next == '=') { pos++; return OperatorKind.BitAndAssign; }
                return OperatorKind.BitAnd;

            case '^':
                if (next == '^') { pos++; return OperatorKind.LogicalXor; }
                if (allowAssignment && next == '=') { pos++; return OperatorKind.BitXorAssign; }
                return OperatorKind.BitXor;

            case '~':
                return OperatorKind.BitNot;

            case '?':
                return OperatorKind.TernaryQuestion;

            case '#':
                return OperatorKind.TernaryHash;

            default:
                diagnostics.ReportError("ERA1123", $"Unrecognized operator '{cur}'.", MakeSpan(fileId, lineNo, baseColumn, start, 1), filePath, text, [cur.ToString()]);
                return OperatorKind.None;
        }
    }

    private static OperatorKind AdvanceBy(ref int pos, int count, OperatorKind op)
    {
        pos += count;
        return op;
    }
}
