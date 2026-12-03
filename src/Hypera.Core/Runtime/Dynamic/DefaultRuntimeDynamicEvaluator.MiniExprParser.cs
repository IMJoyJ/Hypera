using System.Globalization;
using System.Text;
using Hypera.Bytecode;

namespace Hypera.Runtime;

public sealed partial class DefaultRuntimeDynamicEvaluator
{
    private ref struct MiniExprParser
    {
        private readonly EmueraEngine _engine;
        private readonly CallFrame? _frame;
        private readonly string _src;
        private int _pos;

        public MiniExprParser(EmueraEngine engine, CallFrame? frame, string src)
        {
            _engine = engine;
            _frame = frame;
            _src = src;
            _pos = 0;
        }

        public long ParseTernaryInt()
        {
            long cond = ParseLogicalOr();
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '?')
            {
                _pos++;
                long whenTrue = ParseTernaryInt();
                SkipWs();
                long whenFalse = 0;
                if (_pos < _src.Length && _src[_pos] == '#')
                {
                    _pos++;
                    whenFalse = ParseTernaryInt();
                }

                return cond != 0 ? whenTrue : whenFalse;
            }

            return cond;
        }

        public string ParseStringExpr()
        {
            var sb = new StringBuilder();
            while (true)
            {
                SkipWs();
                sb.Append(ParseStringAtom());
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '+')
                {
                    _pos++;
                    continue;
                }

                break;
            }

            return sb.ToString();
        }

        private string ParseStringAtom()
        {
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '"')
            {
                _pos++;
                int start = _pos;
                while (_pos < _src.Length && !(_src[_pos] == '"' && _src[_pos - 1] != '\\'))
                {
                    _pos++;
                }

                string inner = _src[start..Math.Min(_pos, _src.Length)];
                if (_pos < _src.Length) _pos++;
                return Instance.EvaluateStrForm(_engine, _frame, inner);
            }

            string designator = ReadVariableDesignator();
            return Instance.GetVariableStr(_engine, _frame, designator);
        }

        private long ParseLogicalOr()
        {
            long left = ParseLogicalAnd();
            while (true)
            {
                SkipWs();
                if (Match("||"))
                {
                    long right = ParseLogicalAnd();
                    left = (left != 0 || right != 0) ? 1L : 0L;
                }
                else if (Match("^^"))
                {
                    long right = ParseLogicalAnd();
                    left = ((left != 0) ^ (right != 0)) ? 1L : 0L;
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseLogicalAnd()
        {
            long left = ParseBitwiseOr();
            while (true)
            {
                SkipWs();
                if (Match("&&"))
                {
                    long right = ParseBitwiseOr();
                    left = (left != 0 && right != 0) ? 1L : 0L;
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseBitwiseOr()
        {
            long left = ParseBitwiseXor();
            while (true)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '|' && (_pos + 1 >= _src.Length || _src[_pos + 1] != '|'))
                {
                    _pos++;
                    left |= ParseBitwiseXor();
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseBitwiseXor()
        {
            long left = ParseBitwiseAnd();
            while (true)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '^' && (_pos + 1 >= _src.Length || _src[_pos + 1] != '^'))
                {
                    _pos++;
                    left ^= ParseBitwiseAnd();
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseBitwiseAnd()
        {
            long left = ParseEquality();
            while (true)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '&' && (_pos + 1 >= _src.Length || _src[_pos + 1] != '&'))
                {
                    _pos++;
                    left &= ParseEquality();
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseEquality()
        {
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '"')
            {
                string sLeft = ParseStringAtom();
                SkipWs();
                if (Match("=="))
                {
                    string sRight = ParseStringAtom();
                    return string.Equals(sLeft, sRight, StringComparison.Ordinal) ? 1L : 0L;
                }

                if (Match("!="))
                {
                    string sRight = ParseStringAtom();
                    return !string.Equals(sLeft, sRight, StringComparison.Ordinal) ? 1L : 0L;
                }

                return sLeft.Length > 0 ? 1L : 0L;
            }

            long left = ParseRelational();
            while (true)
            {
                SkipWs();
                if (Match("==")) left = left == ParseRelational() ? 1L : 0L;
                else if (Match("!=")) left = left != ParseRelational() ? 1L : 0L;
                else return left;
            }
        }

        private long ParseRelational()
        {
            long left = ParseShift();
            while (true)
            {
                SkipWs();
                if (Match("<=")) left = left <= ParseShift() ? 1L : 0L;
                else if (Match(">=")) left = left >= ParseShift() ? 1L : 0L;
                else if (_pos < _src.Length && _src[_pos] == '<' && (_pos + 1 >= _src.Length || _src[_pos + 1] != '<'))
                {
                    _pos++;
                    left = left < ParseShift() ? 1L : 0L;
                }
                else if (_pos < _src.Length && _src[_pos] == '>' && (_pos + 1 >= _src.Length || _src[_pos + 1] != '>'))
                {
                    _pos++;
                    left = left > ParseShift() ? 1L : 0L;
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseShift()
        {
            long left = ParseAdditive();
            while (true)
            {
                SkipWs();
                if (Match("<<")) left <<= (int)ParseAdditive();
                else if (Match(">>")) left >>= (int)ParseAdditive();
                else return left;
            }
        }

        private long ParseAdditive()
        {
            long left = ParseMultiplicative();
            while (true)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '+')
                {
                    _pos++;
                    unchecked { left += ParseMultiplicative(); }
                }
                else if (_pos < _src.Length && _src[_pos] == '-')
                {
                    _pos++;
                    unchecked { left -= ParseMultiplicative(); }
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseMultiplicative()
        {
            long left = ParseUnary();
            while (true)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '*')
                {
                    _pos++;
                    unchecked { left *= ParseUnary(); }
                }
                else if (_pos < _src.Length && _src[_pos] == '/')
                {
                    _pos++;
                    long div = ParseUnary();
                    if (div == 0) throw new DivideByZeroException("Division by zero in dynamic expression.");
                    left /= div;
                }
                else if (_pos < _src.Length && _src[_pos] == '%')
                {
                    _pos++;
                    long mod = ParseUnary();
                    if (mod == 0) throw new DivideByZeroException("Modulo by zero in dynamic expression.");
                    left %= mod;
                }
                else
                {
                    return left;
                }
            }
        }

        private long ParseUnary()
        {
            SkipWs();
            if (_pos < _src.Length)
            {
                if (_src[_pos] == '+') { _pos++; return ParseUnary(); }
                if (_src[_pos] == '-') { _pos++; return unchecked(-ParseUnary()); }
                if (_src[_pos] == '!' && (_pos + 1 >= _src.Length || _src[_pos + 1] != '=')) { _pos++; return ParseUnary() == 0 ? 1L : 0L; }
                if (_src[_pos] == '~') { _pos++; return ~ParseUnary(); }
            }

            return ParsePrimary();
        }

        private long ParsePrimary()
        {
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '(')
            {
                _pos++;
                long inner = ParseTernaryInt();
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ')') _pos++;
                return inner;
            }

            if (_pos < _src.Length && char.IsAsciiDigit(_src[_pos]))
            {
                int start = _pos;
                if (_pos + 2 <= _src.Length && _src[_pos] == '0' && (_src[_pos + 1] is 'x' or 'X'))
                {
                    _pos += 2;
                    int hexStart = _pos;
                    while (_pos < _src.Length && Uri.IsHexDigit(_src[_pos])) _pos++;
                    return long.Parse(_src.AsSpan(hexStart, _pos - hexStart), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }

                while (_pos < _src.Length && char.IsAsciiDigit(_src[_pos])) _pos++;
                long num = long.Parse(_src.AsSpan(start, _pos - start), CultureInfo.InvariantCulture);
                if (_pos < _src.Length && (_src[_pos] is 'p' or 'P'))
                {
                    _pos++;
                    long shift = ParseUnary();
                    return num << (int)shift;
                }

                return num;
            }

            string designator = ReadVariableDesignator();
            if (designator.Length == 0)
            {
                return 0L;
            }

            if (Instance.VariableExists(_engine, _frame, designator) == 2L)
            {
                string lhs = Instance.GetVariableStr(_engine, _frame, designator);
                SkipWs();
                if (Match("=="))
                {
                    string rhs = ParseStringAtom();
                    return string.Equals(lhs, rhs, StringComparison.Ordinal) ? 1L : 0L;
                }

                if (Match("!="))
                {
                    string rhs = ParseStringAtom();
                    return !string.Equals(lhs, rhs, StringComparison.Ordinal) ? 1L : 0L;
                }

                return lhs.Length;
            }

            return Instance.GetVariableInt(_engine, _frame, designator);
        }

        private string ReadVariableDesignator()
        {
            SkipWs();
            int start = _pos;
            int parenDepth = 0;
            while (_pos < _src.Length)
            {
                char c = _src[_pos];
                if (c == '(')
                {
                    parenDepth++;
                    _pos++;
                }
                else if (c == ')')
                {
                    if (parenDepth == 0) break;
                    parenDepth--;
                    _pos++;
                }
                else if (parenDepth == 0 && (char.IsWhiteSpace(c) || c is '+' or '-' or '*' or '/' or '%' or '&' or '|' or '^' or '=' or '!' or '<' or '>' or '?' or '#' or ','))
                {
                    break;
                }
                else
                {
                    _pos++;
                }
            }

            return _src[start.._pos].Trim();
        }

        private void SkipWs()
        {
            while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
            {
                _pos++;
            }
        }

        private bool Match(string token)
        {
            if (_pos + token.Length <= _src.Length && _src.AsSpan(_pos, token.Length).SequenceEqual(token))
            {
                _pos += token.Length;
                return true;
            }

            return false;
        }
    }
}
