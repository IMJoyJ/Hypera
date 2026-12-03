using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Module-wide constant pool and flat instruction stream builder shared across all compiled functions.
/// </summary>
internal sealed class ModuleEmitBuilder
{
    private readonly List<Instruction> _instructions = new(1024);
    private readonly List<long> _intConstants = [];
    private readonly Dictionary<long, int> _intPool = [];
    private readonly List<string> _stringConstants = [];
    private readonly Dictionary<string, int> _strPool = new(StringComparer.Ordinal);
    private readonly SourceMapBuilder _sourceMap = new();

    public ModuleEmitBuilder(SymbolTable symbols)
    {
        Symbols = symbols;
    }

    public SymbolTable Symbols { get; }
    public SourceMapBuilder SourceMap => _sourceMap;
    public int CurrentPc => _instructions.Count;

    public int InternInt(long value)
    {
        if (!_intPool.TryGetValue(value, out int index))
        {
            index = _intConstants.Count;
            _intConstants.Add(value);
            _intPool[value] = index;
        }

        return index;
    }

    public int InternString(string value)
    {
        value ??= string.Empty;
        if (!_strPool.TryGetValue(value, out int index))
        {
            index = _stringConstants.Count;
            _stringConstants.Add(value);
            _strPool[value] = index;
        }

        return index;
    }

    public void MarkSourceLocation(int fileId, int lineNo)
    {
        if (fileId >= 0 && lineNo > 0)
        {
            _sourceMap.AddMapping(_instructions.Count, fileId, lineNo);
        }
    }

    public int Emit(Instruction instruction)
    {
        int pc = _instructions.Count;
        _instructions.Add(instruction);
        return pc;
    }

    public void PatchImmediate(int instructionIndex, int newImmediate)
    {
        Instruction old = _instructions[instructionIndex];
        _instructions[instructionIndex] = old with { Immediate = newImmediate };
    }

    public void TruncateInstructions(int pc)
    {
        if (pc >= 0 && pc < _instructions.Count)
        {
            _instructions.RemoveRange(pc, _instructions.Count - pc);
        }
    }

    public int ReserveJumpTable(int count)
    {
        int tableBase = _intConstants.Count;
        for (int i = 0; i < count; i++)
        {
            _intConstants.Add(0L);
        }

        return tableBase;
    }

    public void PatchJumpTableEntry(int tableBase, int entryIndex, int targetPc)
    {
        _intConstants[tableBase + entryIndex] = targetPc;
    }

    public Instruction GetInstruction(int index) => _instructions[index];

    public ImmutableArray<Instruction> ToInstructionArray() => [.. _instructions];
    public ImmutableArray<long> ToIntConstantArray() => [.. _intConstants];
    public ImmutableArray<string> ToStringConstantArray() => [.. _stringConstants];
}
