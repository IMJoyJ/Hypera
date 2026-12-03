using Hypera.Bytecode;

namespace Hypera.Runtime;

/// <summary>
/// Schema descriptor for a per-character variable slot inside <see cref="CharacterStore"/>.
/// </summary>
public sealed record CharacterSlotSchema(
    int GlobalSlotId,
    int DenseCharaVarIndex,
    string Name,
    VariableValueKind ValueKind,
    int SubRank,
    int Dim0,
    int Dim1,
    int Dim2,
    bool IsSavedata,
    bool IsUserDefined)
{
    public int TotalLength { get; } = Math.Max(1, checked(Dim0 * Dim1 * Dim2));
}
