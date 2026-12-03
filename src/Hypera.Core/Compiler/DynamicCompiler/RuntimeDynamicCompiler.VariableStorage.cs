using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    // =========================================================================
    // Variable Access & Built-in / User Method Dispatch Helpers
    // =========================================================================

    private int EvalSubscripts(ImmutableArray<ExprNode> exprs, Span<long> dst, EmueraEngine engine, CallFrame? frame)
    {
        int count = Math.Min(exprs.Length, dst.Length);
        for (int i = 0; i < count; i++)
        {
            dst[i] = EvalIntNode(exprs[i], engine, frame);
        }

        return count;
    }

    private long ReadVariableInt(VariableAccessExpr va, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        return ReadResolvedVariableInt(va.Variable, subs[..n], engine, frame);
    }

    private string ReadVariableStr(VariableAccessExpr va, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        return ReadResolvedVariableStr(va.Variable, subs[..n], engine, frame);
    }

    private void WriteVariableInt(VariableAccessExpr va, long value, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        WriteResolvedVariableInt(va.Variable, subs[..n], value, engine, frame);
    }

    private void WriteVariableStr(VariableAccessExpr va, string value, EmueraEngine engine, CallFrame? frame)
    {
        Span<long> subs = stackalloc long[3];
        int n = EvalSubscripts(va.Subscripts, subs, engine, frame);
        WriteResolvedVariableStr(va.Variable, subs[..n], value, engine, frame);
    }

    private long ReadResolvedVariableInt(ResolvedVariable v, ReadOnlySpan<long> subs, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope == VariableScopeKind.Constant && v.DefaultIntValues.Length > 0)
        {
            int idx = subs.Length > 0 ? (int)subs[0] : 0;
            return (uint)idx < (uint)v.DefaultIntValues.Length ? v.DefaultIntValues[idx] : 0L;
        }

        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            return local.IntArray![local.ComputeFlatIndex(subs)];
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                return rem.Length switch
                {
                    0 => fc.GetInt0D(charaIdx, v.SlotId),
                    1 => fc.GetInt1D(charaIdx, v.SlotId, rem[0]),
                    2 => fc.GetInt2D(charaIdx, v.SlotId, rem[0], rem[1]),
                    _ => fc.GetInt(charaIdx, v.SlotId, rem),
                };
            }

            return engine.RequireCharactersInterface().GetInt(charaIdx, v.SlotId, rem);
        }

        if (engine.FastVariables is VariableStore fv)
        {
            return subs.Length switch
            {
                0 => fv.GetInt0D(v.SlotId),
                1 => fv.GetInt1D(v.SlotId, subs[0]),
                2 => fv.GetInt2D(v.SlotId, subs[0], subs[1]),
                _ => fv.GetInt(v.SlotId, subs),
            };
        }

        return engine.RequireVariablesInterface().GetInt(v.SlotId, subs);
    }

    private string ReadResolvedVariableStr(ResolvedVariable v, ReadOnlySpan<long> subs, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope == VariableScopeKind.Constant && v.DefaultStrValues.Length > 0)
        {
            int idx = subs.Length > 0 ? (int)subs[0] : 0;
            return (uint)idx < (uint)v.DefaultStrValues.Length ? v.DefaultStrValues[idx] : string.Empty;
        }

        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            return local.StrArray![local.ComputeFlatIndex(subs)];
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                return rem.Length switch
                {
                    0 => fc.GetStr0D(charaIdx, v.SlotId),
                    1 => fc.GetStr1D(charaIdx, v.SlotId, rem[0]),
                    _ => fc.GetStr(charaIdx, v.SlotId, rem),
                };
            }

            return engine.RequireCharactersInterface().GetStr(charaIdx, v.SlotId, rem);
        }

        if (engine.FastVariables is VariableStore fv)
        {
            return subs.Length switch
            {
                0 => fv.GetStr0D(v.SlotId),
                1 => fv.GetStr1D(v.SlotId, subs[0]),
                _ => fv.GetStr(v.SlotId, subs),
            };
        }

        return engine.RequireVariablesInterface().GetStr(v.SlotId, subs);
    }

    private void WriteResolvedVariableInt(ResolvedVariable v, ReadOnlySpan<long> subs, long value, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            local.IntArray![local.ComputeFlatIndex(subs)] = value;
            return;
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                switch (rem.Length)
                {
                    case 0: fc.SetInt0D(charaIdx, v.SlotId, value); return;
                    case 1: fc.SetInt1D(charaIdx, v.SlotId, rem[0], value); return;
                    case 2: fc.SetInt2D(charaIdx, v.SlotId, rem[0], rem[1], value); return;
                    default: fc.SetInt(charaIdx, v.SlotId, value, rem); return;
                }
            }

            engine.RequireCharactersInterface().SetInt(charaIdx, v.SlotId, value, rem);
            return;
        }

        if (engine.FastVariables is VariableStore fv)
        {
            switch (subs.Length)
            {
                case 0: fv.SetInt0D(v.SlotId, value); return;
                case 1: fv.SetInt1D(v.SlotId, subs[0], value); return;
                case 2: fv.SetInt2D(v.SlotId, subs[0], subs[1], value); return;
                default: fv.SetInt(v.SlotId, value, subs); return;
            }
        }

        engine.RequireVariablesInterface().SetInt(v.SlotId, value, subs);
    }

    private void WriteResolvedVariableStr(ResolvedVariable v, ReadOnlySpan<long> subs, string value, EmueraEngine engine, CallFrame? frame)
    {
        if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference
            && frame is not null
            && frame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
            && local is not null)
        {
            local.StrArray![local.ComputeFlatIndex(subs)] = value;
            return;
        }

        if (v.IsCharaData)
        {
            int charaIdx = subs.Length >= 1 ? checked((int)subs[0]) : 0;
            ReadOnlySpan<long> rem = subs.Length >= 2 ? subs[1..] : default;
            if (engine.FastCharacters is CharacterStore fc)
            {
                switch (rem.Length)
                {
                    case 0: fc.SetStr0D(charaIdx, v.SlotId, value); return;
                    case 1: fc.SetStr1D(charaIdx, v.SlotId, rem[0], value); return;
                    default: fc.SetStr(charaIdx, v.SlotId, value, rem); return;
                }
            }

            engine.RequireCharactersInterface().SetStr(charaIdx, v.SlotId, value, rem);
            return;
        }

        if (engine.FastVariables is VariableStore fv)
        {
            switch (subs.Length)
            {
                case 0: fv.SetStr0D(v.SlotId, value); return;
                case 1: fv.SetStr1D(v.SlotId, subs[0], value); return;
                default: fv.SetStr(v.SlotId, value, subs); return;
            }
        }

        engine.RequireVariablesInterface().SetStr(v.SlotId, value, subs);
    }
}
