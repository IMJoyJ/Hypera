namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private HashSet<UserFunctionSymbol>? ComputeReachableFunctions(
        List<ParsedFunctionUnit> units,
        SymbolTable symbols)
    {
        if (!_options.IgnoreUncalledFunction || units.Count == 0)
        {
            return null;
        }

        var roots = new Queue<UserFunctionSymbol>();
        var reachable = new HashSet<UserFunctionSymbol>();
        var unitsBySymbol = new Dictionary<UserFunctionSymbol, List<ParsedFunctionUnit>>();

        foreach (ParsedFunctionUnit unit in units)
        {
            if (!unitsBySymbol.TryGetValue(unit.Symbol, out List<ParsedFunctionUnit>? list))
            {
                list = [];
                unitsBySymbol[unit.Symbol] = list;
            }

            list.Add(unit);

            if (unit.Symbol.IsEvent || unit.Symbol.IsSystem)
            {
                if (reachable.Add(unit.Symbol))
                {
                    roots.Enqueue(unit.Symbol);
                }
            }

            foreach (PreprocessedLine line in unit.BodyLines)
            {
                ReadOnlySpan<char> trimmed = TrimLeadingSpaces(line.Text.AsSpan());
                if (trimmed.IsEmpty || trimmed[0] == '$') continue;
                ReadFirstKeyword(trimmed, out ReadOnlySpan<char> kw, out _);
                if (!kw.IsEmpty
                    && BuiltinInstructionCatalog.TryGet(kw.ToString(), _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec)
                    && spec is not null)
                {
                    if (spec.Kind is BuiltinInstructionKind.CALLFORM
                        or BuiltinInstructionKind.JUMPFORM
                        or BuiltinInstructionKind.TRYCALLFORM
                        or BuiltinInstructionKind.TRYJUMPFORM
                        or BuiltinInstructionKind.TRYCCALLFORM
                        or BuiltinInstructionKind.TRYCJUMPFORM
                        or BuiltinInstructionKind.CALLFORMF
                        or BuiltinInstructionKind.TRYCALLFORMF
                        or BuiltinInstructionKind.TRYCALLLIST
                        or BuiltinInstructionKind.TRYJUMPLIST)
                    {
                        return null;
                    }
                }
            }
        }

        if (roots.Count == 0)
        {
            return null;
        }

        while (roots.Count > 0)
        {
            UserFunctionSymbol fn = roots.Dequeue();
            if (!unitsBySymbol.TryGetValue(fn, out List<ParsedFunctionUnit>? fnUnits))
            {
                continue;
            }

            foreach (ParsedFunctionUnit u in fnUnits)
            {
                foreach (PreprocessedLine line in u.BodyLines)
                {
                    ScanStaticFunctionReferencesInLine(line.Text, symbols, target =>
                    {
                        if (reachable.Add(target))
                        {
                            roots.Enqueue(target);
                        }
                    });
                }
            }
        }

        return reachable;
    }

    private static void ScanStaticFunctionReferencesInLine(
        string text,
        SymbolTable symbols,
        Action<UserFunctionSymbol> onTarget)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"')
            {
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\') i++;
                    i++;
                }

                if (i < text.Length) i++;
                continue;
            }

            if (char.IsLetter(c) || c == '_' || c > 0x7F)
            {
                int start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] > 0x7F))
                {
                    i++;
                }

                string word = text[start..i];
                if (symbols.TryGetFunctionsByName(word, out IReadOnlyList<UserFunctionSymbol> defs))
                {
                    foreach (UserFunctionSymbol d in defs)
                    {
                        onTarget(d);
                    }
                }

                continue;
            }

            i++;
        }
    }
}
