namespace Hypera.Runtime;

/// <summary>
/// Full snapshot of an engine's non-global game state for instant in-memory <c>SAVEDATA</c>/<c>LOADDATA</c> slots.
/// </summary>
public sealed class EngineSaveSlotSnapshot
{
    public required int SaveSlotNumber { get; init; }
    public required string SaveText { get; init; }
    public required long GameCode { get; init; }
    public required long GameVersion { get; init; }
    public required Dictionary<int, long[]> SavedIntArrays { get; init; }
    public required Dictionary<int, string[]> SavedStrArrays { get; init; }
    internal List<CharacterStore.CharacterRecord> Characters { get; set; } = [];
    public required DataTableStore DataTables { get; init; }
    public required XmlStore Xmls { get; init; }
    public required MapStore Maps { get; init; }
}
