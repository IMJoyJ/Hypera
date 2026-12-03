namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private static bool PreservesLiteralArgumentWhitespace(BuiltinInstructionSpec spec) =>
        (spec.ArgPattern is InstructionArgumentPattern.RawStringNullable or InstructionArgumentPattern.FormStringNullable
            && spec.Kind != BuiltinInstructionKind.RETURNFORM)
        || spec.Kind is BuiltinInstructionKind.CUSTOMDRAWLINE or BuiltinInstructionKind.DRAWLINEFORM;

    private static ReadOnlySpan<char> TrimLeadingSpaces(ReadOnlySpan<char> span)
    {
        int i = 0;
        while (i < span.Length && (span[i] == ' ' || span[i] == '\t' || span[i] == '\u3000'))
        {
            i++;
        }

        return span[i..];
    }

    private static ReadOnlySpan<char> TrimSpaces(ReadOnlySpan<char> span)
    {
        int start = 0;
        while (start < span.Length && (span[start] == ' ' || span[start] == '\t' || span[start] == '\u3000'))
        {
            start++;
        }

        int end = span.Length;
        while (end > start && (span[end - 1] == ' ' || span[end - 1] == '\t'))
        {
            end--;
        }

        return span[start..end];
    }

    private static void ReadFirstKeyword(ReadOnlySpan<char> span, out ReadOnlySpan<char> keyword, out ReadOnlySpan<char> rest)
    {
        int i = 0;
        if (i < span.Length && (char.IsLetter(span[i]) || span[i] == '_' || span[i] > 0x7F))
        {
            while (i < span.Length && (char.IsLetterOrDigit(span[i]) || span[i] == '_' || (span[i] > 0x7F && span[i] != '\u3000')))
            {
                i++;
            }
        }

        keyword = span[..i];
        rest = span[i..];
    }

    private static bool IsCommentStartAt(
        ReadOnlySpan<char> text,
        int pos,
        bool enableSpecialPrefixes,
        bool isDebugMode)
    {
        if ((uint)pos >= (uint)text.Length || text[pos] != ';')
        {
            return false;
        }

        if (enableSpecialPrefixes && pos + 2 < text.Length && text[pos + 2] == ';')
        {
            char mid = text[pos + 1];
            if (mid is '!' or '^' || (mid == '#' && isDebugMode))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TrySkipStringLiteral(ReadOnlySpan<char> text, ref int index)
    {
        if (index < text.Length && text[index] == '@' && index + 1 < text.Length && text[index + 1] == '"')
        {
            index += 2;
            int braceDepth = 0;
            bool inPercent = false;
            while (index < text.Length)
            {
                char c = text[index];
                if (c == '\\' && index + 1 < text.Length)
                {
                    index += 2;
                    continue;
                }

                if ((braceDepth > 0 || inPercent) && c == '"')
                {
                    index++;
                    while (index < text.Length)
                    {
                        if (text[index] == '\\' && index + 1 < text.Length)
                        {
                            index += 2;
                            continue;
                        }

                        if (text[index] == '"')
                        {
                            index++;
                            break;
                        }

                        index++;
                    }

                    continue;
                }

                if (c == '{')
                {
                    braceDepth++;
                }
                else if (c == '}' && braceDepth > 0)
                {
                    braceDepth--;
                }
                else if (c == '%')
                {
                    inPercent = !inPercent;
                }
                else if (c == '"' && braceDepth == 0 && !inPercent)
                {
                    index++;
                    break;
                }

                index++;
            }

            return true;
        }

        if (index < text.Length && text[index] == '"')
        {
            index++;
            while (index < text.Length)
            {
                char c = text[index];
                if (c == '\\' && index + 1 < text.Length)
                {
                    index += 2;
                    continue;
                }

                index++;
                if (c == '"')
                {
                    break;
                }
            }

            return true;
        }

        return false;
    }

    private static ReadOnlySpan<char> StripTrailingCommentOutsideQuotes(
        ReadOnlySpan<char> span,
        bool enableSpecialPrefixes,
        bool isDebugMode,
        bool allowFullSpace)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (TrySkipStringLiteral(span, ref i))
            {
                i--;
                continue;
            }

            if (span[i] == ';')
            {
                if (IsCommentStartAt(span, i, enableSpecialPrefixes, isDebugMode))
                {
                    ReadOnlySpan<char> before = span[..i];
                    int end = before.Length;
                    while (end > 0 && (before[end - 1] is ' ' or '\t' || (allowFullSpace && before[end - 1] == '\u3000')))
                    {
                        end--;
                    }

                    return before[..end];
                }

                i += 2;
            }
        }

        return span;
    }

    private static ReadOnlySpan<char> StripTrailingFormComment(
        ReadOnlySpan<char> span,
        bool enableSpecialPrefixes,
        bool isDebugMode,
        bool allowFullSpace)
    {
        int braceDepth = 0;
        bool inPercent = false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '\\' && i + 1 < span.Length)
            {
                i++;
                continue;
            }

            if ((braceDepth > 0 || inPercent) && TrySkipStringLiteral(span, ref i))
            {
                i--;
                continue;
            }

            if (c == '{') braceDepth++;
            else if (c == '}' && braceDepth > 0) braceDepth--;
            else if (c == '%') inPercent = !inPercent;
            else if (braceDepth == 0 && !inPercent && c == ';')
            {
                if (IsCommentStartAt(span, i, enableSpecialPrefixes, isDebugMode))
                {
                    ReadOnlySpan<char> before = span[..i];
                    int end = before.Length;
                    while (end > 0 && (before[end - 1] is ' ' or '\t' || (allowFullSpace && before[end - 1] == '\u3000')))
                    {
                        end--;
                    }

                    return before[..end];
                }

                i += 2;
            }
        }

        return span;
    }

    private static bool IsSingleGroupedParenthesizedExpression(ReadOnlySpan<char> trimmedRest)
    {
        if (trimmedRest.IsEmpty || trimmedRest[0] != '(')
        {
            return false;
        }

        int depth = 0;
        for (int i = 0; i < trimmedRest.Length; i++)
        {
            if (TrySkipStringLiteral(trimmedRest, ref i))
            {
                i--;
                continue;
            }

            char c = trimmedRest[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i == trimmedRest.Length - 1;
                }
            }
        }

        return false;
    }

    private static bool TryFindTopLevelAssignmentOperator(
        ReadOnlySpan<char> text,
        bool enableSpecialPrefixes,
        bool isDebugMode,
        out int opIndex,
        out int opLength,
        out OperatorKind opKind)
    {
        opIndex = -1;
        opLength = 0;
        opKind = OperatorKind.None;

        int parenDepth = 0;
        int bracketDepth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (TrySkipStringLiteral(text, ref i))
            {
                i--;
                continue;
            }

            char c = text[i];
            if (c == '(')
            {
                parenDepth++;
                continue;
            }

            if (c == ')')
            {
                if (parenDepth > 0) parenDepth--;
                continue;
            }

            if (c == '[')
            {
                bracketDepth++;
                continue;
            }

            if (c == ']')
            {
                if (bracketDepth > 0) bracketDepth--;
                continue;
            }

            if (parenDepth != 0 || bracketDepth != 0)
            {
                continue;
            }

            if (c == ';')
            {
                if (IsCommentStartAt(text, i, enableSpecialPrefixes, isDebugMode))
                {
                    return false;
                }

                i += 2;
                continue;
            }

            char next = i + 1 < text.Length ? text[i + 1] : '\0';
            char next2 = i + 2 < text.Length ? text[i + 2] : '\0';

            switch (c)
            {
                case '<':
                    if (next == '<' && next2 == '=')
                    {
                        opIndex = i;
                        opLength = 3;
                        opKind = OperatorKind.ShiftLeftAssign;
                        return true;
                    }

                    if (next is '<' or '=')
                    {
                        i++;
                    }
                    break;

                case '>':
                    if (next == '>' && next2 == '=')
                    {
                        opIndex = i;
                        opLength = 3;
                        opKind = OperatorKind.ShiftRightAssign;
                        return true;
                    }

                    if (next is '>' or '=')
                    {
                        i++;
                    }
                    break;

                case '!':
                    if (next is '=' or '&' or '|')
                    {
                        i++;
                    }
                    break;

                case '=':
                    opIndex = i;
                    if (next == '=')
                    {
                        opLength = 2;
                        opKind = OperatorKind.Equal;
                    }
                    else
                    {
                        opLength = 1;
                        opKind = OperatorKind.Assign;
                    }

                    return true;

                case '\'':
                    if (next == '=')
                    {
                        opIndex = i;
                        opLength = 2;
                        opKind = OperatorKind.AssignStr;
                        return true;
                    }
                    break;

                case '+':
                case '-':
                case '*':
                case '/':
                case '%':
                case '&':
                case '|':
                case '^':
                    if (next == '=')
                    {
                        opIndex = i;
                        opLength = 2;
                        opKind = c switch
                        {
                            '+' => OperatorKind.AddAssign,
                            '-' => OperatorKind.SubAssign,
                            '*' => OperatorKind.MulAssign,
                            '/' => OperatorKind.DivAssign,
                            '%' => OperatorKind.ModAssign,
                            '&' => OperatorKind.BitAndAssign,
                            '|' => OperatorKind.BitOrAssign,
                            _ => OperatorKind.BitXorAssign,
                        };
                        return true;
                    }
                    break;
            }
        }

        return false;
    }

    private static int FindTopLevelEquals(ReadOnlySpan<char> span)
    {
        int depth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (TrySkipStringLiteral(span, ref i))
            {
                i--;
                continue;
            }

            char c = span[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (depth == 0 && c == '=')
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindTopLevelComma(ReadOnlySpan<char> span)
    {
        int depth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (TrySkipStringLiteral(span, ref i))
            {
                i--;
                continue;
            }

            char c = span[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (depth == 0 && c == ',')
            {
                return i;
            }
        }

        return -1;
    }
}
