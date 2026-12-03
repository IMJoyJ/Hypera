using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    private readonly Dictionary<string, byte[]> _memoryVarDataFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _memoryCharaDataFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _memoryTextFiles = new(StringComparer.OrdinalIgnoreCase);

    // -------------------------------------------------------------------------
    // SAVEVAR / LOADVAR / SAVECHARA / LOADCHARA / CHK*DATA / FIND_*DATA
    // -------------------------------------------------------------------------

    internal void SaveVarData(string name, string description, IReadOnlyList<string> varNames)
    {
        VariableStore vars = RequireVariableStore();
        EraSaveFormat fmt = Options.ZipSaveData ? EraSaveFormat.GZipBinary : EraSaveFormat.Binary;
        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(vars.GameBase.Code, vars.GameBase.Version, description ?? string.Empty, EraSaveFileType.Var, EraSaveSerializer.CurrentBinaryVersion, fmt),
        };

        foreach (string rawName in varNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            if (!vars.TryResolveExistingSlot(rawName.Trim(), out int slotId))
            {
                throw new KeyNotFoundException($"SAVEVAR: unknown variable '{rawName}'.");
            }

            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (slot.IsCharaData || slot.IsConst || slot.CalcKind != BuiltinCalcKind.None)
            {
                throw new InvalidOperationException($"SAVEVAR: variable '{slot.Name}' cannot be saved with SAVEVAR.");
            }

            snap.Variables[slot.Name] = PackSlotToSaveValue(slot);
        }

        byte[] payload = EraSaveSerializer.Save(snap, fmt);
        _memoryVarDataFiles[name.Trim()] = payload;
        if (_writableStorage is not null)
        {
            string rel = _writableStorage.GetDatVirtualPath(name, isCharaVar: false);
            _writableStorage.WriteAllBytes(rel, payload);
            RecordDiagnostic("IO", $"SAVEVAR '{name}' -> '{rel}'");
        }
    }

    internal bool LoadVarData(string name)
    {
        VariableStore vars = RequireVariableStore();
        if (!TryReadDatBytes(name, isCharaVar: false, out byte[]? bytes) || bytes is null)
        {
            return false;
        }

        EraSaveSnapshot snap = EraSaveSerializer.Load(bytes);
        if (snap.Header.FileType != EraSaveFileType.Var)
        {
            return false;
        }

        foreach ((string varName, EraSaveValue val) in snap.Variables)
        {
            if (!vars.TryResolveExistingSlot(varName, out int slotId))
            {
                continue;
            }

            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (slot.IsConst || slot.IsCharaData)
            {
                continue;
            }

            UnpackSaveValueIntoSlot(slot, val);
        }

        return true;
    }

    internal void SaveCharaData(string name, string description, IReadOnlyList<int> charaIndices)
    {
        VariableStore vars = RequireVariableStore();
        CharacterStore chars = vars.Characters;
        EraSaveFormat fmt = Options.ZipSaveData ? EraSaveFormat.GZipBinary : EraSaveFormat.Binary;

        var seen = new HashSet<int>();
        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(vars.GameBase.Code, vars.GameBase.Version, description ?? string.Empty, EraSaveFileType.CharVar, EraSaveSerializer.CurrentBinaryVersion, fmt),
        };

        foreach (int idx in charaIndices)
        {
            if ((uint)idx >= (uint)chars.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(charaIndices), $"SAVECHARA: character index {idx} is out of range [0..{chars.Count}).");
            }

            if (!seen.Add(idx))
            {
                throw new InvalidOperationException($"SAVECHARA: duplicate character index {idx}.");
            }

            snap.Characters.Add(BuildCharacterSaveData(chars, idx));
        }

        byte[] payload = EraSaveSerializer.Save(snap, fmt);
        _memoryCharaDataFiles[name.Trim()] = payload;
        if (_writableStorage is not null)
        {
            string rel = _writableStorage.GetDatVirtualPath(name, isCharaVar: true);
            _writableStorage.WriteAllBytes(rel, payload);
            RecordDiagnostic("IO", $"SAVECHARA '{name}' -> '{rel}'");
        }
    }

    internal bool LoadCharaData(string name)
    {
        VariableStore vars = RequireVariableStore();
        if (!TryReadDatBytes(name, isCharaVar: true, out byte[]? bytes) || bytes is null)
        {
            return false;
        }

        EraSaveSnapshot snap = EraSaveSerializer.Load(bytes);
        if (snap.Header.FileType != EraSaveFileType.CharVar)
        {
            return false;
        }

        CharacterStore chars = vars.Characters;
        foreach (EraCharacterSaveData cData in snap.Characters)
        {
            int idx = chars.AddVoidCharacter();
            if (chars.NoSlotId >= 0) chars.SetInt0D(idx, chars.NoSlotId, cData.No);
            if (chars.IsAssiSlotId >= 0) chars.SetInt0D(idx, chars.IsAssiSlotId, cData.IsAssi);
            if (chars.NameSlotId >= 0) chars.SetStr0D(idx, chars.NameSlotId, cData.Name);
            if (chars.CallNameSlotId >= 0) chars.SetStr0D(idx, chars.CallNameSlotId, cData.CallName);
            if (chars.NickNameSlotId >= 0) chars.SetStr0D(idx, chars.NickNameSlotId, cData.NickName);
            if (chars.MasterNameSlotId >= 0) chars.SetStr0D(idx, chars.MasterNameSlotId, cData.MasterName);
            ApplyCharacterVarDict(chars, idx, cData.BuiltinVariables);
            ApplyCharacterVarDict(chars, idx, cData.UserVariables);
        }

        return true;
    }

    internal long CheckDatFile(string name, bool isCharaVar, out string message)
    {
        VariableStore vars = RequireVariableStore();
        if (!TryReadDatBytes(name, isCharaVar, out byte[]? bytes) || bytes is null)
        {
            message = "File not found";
            return 1L;
        }

        return ValidateSaveHeaderBytes(bytes, vars.GameBase, isCharaVar ? EraSaveFileType.CharVar : EraSaveFileType.Var, out message);
    }

    internal long CheckGlobalData(out string message)
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string rel = _writableStorage.GetGlobalSaveVirtualPath(Options.UseSaveFolder);
            if (_writableStorage.FileExists(rel))
            {
                return ValidateSaveHeaderBytes(_writableStorage.ReadAllBytes(rel), vars.GameBase, EraSaveFileType.Global, out message);
            }
        }

        if (_memoryGlobalSnapshot is not null)
        {
            return ValidateSaveHeader(_memoryGlobalSnapshot.Header, vars.GameBase, EraSaveFileType.Global, out message);
        }

        message = "Global save file not found";
        return 1L;
    }

    internal string[] FindDatFiles(string pattern, bool isCharaVar)
    {
        string effectivePattern = string.IsNullOrEmpty(pattern) ? "*" : pattern;
        string prefix = isCharaVar ? "chara_" : "var_";
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, byte[]> mem = isCharaVar ? _memoryCharaDataFiles : _memoryVarDataFiles;
        foreach (string key in mem.Keys)
        {
            if (FileSystemName.MatchesSimpleExpression(effectivePattern, key, ignoreCase: true) && seen.Add(key))
            {
                names.Add(key);
            }
        }

        if (_writableStorage is not null && _writableStorage.DirectoryExists("dat"))
        {
            foreach (string relPath in _writableStorage.EnumerateFiles("dat", $"{prefix}*.dat", recursive: false))
            {
                string fileName = Path.GetFileName(relPath);
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    fileName.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                {
                    string inner = fileName[prefix.Length..^4];
                    if (FileSystemName.MatchesSimpleExpression(effectivePattern, inner, ignoreCase: true) && seen.Add(inner))
                    {
                        names.Add(inner);
                    }
                }
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return [.. names];
    }

    // -------------------------------------------------------------------------
    // SAVETEXT / LOADTEXT / OUTPUTLOG
    // -------------------------------------------------------------------------

    internal bool SaveTextFile(string content, bool isIntNo, long fileNo, string pathArg, bool forceSavDir, bool forceUtf8)
    {
        try
        {
            string relPath;
            if (isIntNo)
            {
                if (fileNo < 0 || fileNo > int.MaxValue)
                {
                    return false;
                }

                string fileName = $"txt{fileNo:00}.txt";
                relPath = (forceSavDir || Options.UseSaveFolder) ? $"sav/{fileName}" : fileName;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(pathArg))
                {
                    return false;
                }

                relPath = VfsPathNormalizer.Normalize(pathArg);
                if (relPath.Length == 0)
                {
                    return false;
                }

                string ext = VfsPathNormalizer.GetExtension(relPath).TrimStart('.');
                bool allowed = _writableStorage is not null
                    ? _writableStorage.IsExtensionAllowed(relPath)
                    : Options.ValidExtensions.Any(e => e.TrimStart('.').Equals(ext, StringComparison.OrdinalIgnoreCase));
                if (!allowed)
                {
                    relPath = Path.ChangeExtension(relPath, ".txt").Replace('\\', '/');
                }
            }

            _memoryTextFiles[relPath] = content ?? string.Empty;
            if (_writableStorage is not null)
            {
                Encoding enc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                _writableStorage.SaveText(relPath, content ?? string.Empty, enc);
                RecordDiagnostic("IO", $"SAVETEXT -> '{relPath}' ({(content ?? string.Empty).Length:N0} chars)");
            }

            return true;
        }
        catch (Exception ex)
        {
            RecordDiagnostic("IO", $"SAVETEXT failed: {ex.Message}");
            return false;
        }
    }

    internal string LoadTextFile(bool isIntNo, long fileNo, string pathArg, bool forceSavDir, bool forceUtf8)
    {
        try
        {
            string relPath;
            if (isIntNo)
            {
                if (fileNo < 0 || fileNo > int.MaxValue)
                {
                    return string.Empty;
                }

                string fileName = $"txt{fileNo:00}.txt";
                relPath = (forceSavDir || Options.UseSaveFolder) ? $"sav/{fileName}" : fileName;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(pathArg))
                {
                    return string.Empty;
                }

                relPath = VfsPathNormalizer.Normalize(pathArg);
                if (relPath.Length == 0)
                {
                    return string.Empty;
                }

                string ext = VfsPathNormalizer.GetExtension(relPath).TrimStart('.');
                bool allowed = _writableStorage is not null
                    ? _writableStorage.IsExtensionAllowed(relPath)
                    : Options.ValidExtensions.Any(e => e.TrimStart('.').Equals(ext, StringComparison.OrdinalIgnoreCase));
                if (!allowed)
                {
                    return string.Empty;
                }
            }

            string? loaded = null;
            if (_writableStorage is not null && _writableStorage.FileExists(relPath))
            {
                Encoding? enc = forceUtf8 ? Encoding.UTF8 : null;
                loaded = _writableStorage.LoadText(relPath, enc);
            }
            else if (_memoryTextFiles.TryGetValue(relPath, out string? memText))
            {
                loaded = memText;
            }
            else if (FileSystem.FileExists(relPath))
            {
                byte[] bytes = FileSystem.ReadAllBytes(relPath);
                loaded = forceUtf8 ? Encoding.UTF8.GetString(bytes) : EncodingDetector.Default.Decode(bytes, out _);
            }

            return loaded is null ? string.Empty : loaded.Replace("\r", string.Empty);
        }
        catch
        {
            return string.Empty;
        }
    }

    internal bool WriteOutputLog(string filename, bool hideTimestamp)
    {
        try
        {
            IReadOnlyList<string> lines = ConsoleBuffer.GetAllPlainTextLines();
            var sb = new StringBuilder();
            if (!hideTimestamp)
            {
                sb.AppendLine($"=== OutputLog {DateTime.Now:yyyy/MM/dd HH:mm:ss} ===");
            }

            foreach (string line in lines)
            {
                sb.AppendLine(line);
            }

            string content = sb.ToString();
            LastOutputLog = content;

            string rel = string.IsNullOrWhiteSpace(filename)
                ? "emuera.log"
                : VfsPathNormalizer.Normalize(filename);
            if (rel.Length == 0)
            {
                rel = "emuera.log";
            }

            _memoryTextFiles[rel] = content;
            if (_writableStorage is not null)
            {
                var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                byte[] bytes = [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes(content)];
                _writableStorage.WriteAllBytes(rel, bytes);
                RecordDiagnostic("IO", $"OUTPUTLOG -> '{rel}'");
            }

            return true;
        }
        catch (Exception ex)
        {
            RecordDiagnostic("IO", $"OUTPUTLOG failed: {ex.Message}");
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Shared Character & Header Helpers
    // -------------------------------------------------------------------------

    private bool TryReadDatBytes(string name, bool isCharaVar, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim();
        if (_writableStorage is not null)
        {
            try
            {
                string rel = _writableStorage.GetDatVirtualPath(trimmed, isCharaVar);
                if (_writableStorage.FileExists(rel))
                {
                    bytes = _writableStorage.ReadAllBytes(rel);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        Dictionary<string, byte[]> mem = isCharaVar ? _memoryCharaDataFiles : _memoryVarDataFiles;
        return mem.TryGetValue(trimmed, out bytes);
    }

    private static long ValidateSaveHeaderBytes(byte[] bytes, GameBaseData gameBase, EraSaveFileType expectedType, out string message)
    {
        try
        {
            EraSaveHeader header = EraSaveSerializer.PeekHeader(bytes);
            return ValidateSaveHeader(header, gameBase, expectedType, out message);
        }
        catch (Exception ex)
        {
            message = $"Invalid save data: {ex.Message}";
            return 4L;
        }
    }

    private static long ValidateSaveHeader(EraSaveHeader header, GameBaseData gameBase, EraSaveFileType expectedType, out string message)
    {
        if (header.FileType != expectedType)
        {
            message = $"Save data type mismatch: expected {expectedType}, got {header.FileType}.";
            return 4L;
        }

        if (gameBase.Code != 0 && header.ScriptUniqueCode != gameBase.Code)
        {
            message = "Game code mismatch.";
            return 2L;
        }

        if (gameBase.Version != 0 &&
            header.ScriptVersion != gameBase.Version &&
            (gameBase.AllowVersion < 0 || header.ScriptVersion < gameBase.AllowVersion))
        {
            message = "Game version mismatch.";
            return 3L;
        }

        message = header.SaveDataText;
        return 0L;
    }

    private static EraCharacterSaveData BuildCharacterSaveData(CharacterStore chars, int c)
    {
        var charaData = new EraCharacterSaveData
        {
            No = chars.NoSlotId >= 0 ? chars.GetInt0D(c, chars.NoSlotId) : 0L,
            IsAssi = chars.IsAssiSlotId >= 0 ? chars.GetInt0D(c, chars.IsAssiSlotId) : 0L,
            Name = chars.NameSlotId >= 0 ? chars.GetStr0D(c, chars.NameSlotId) : string.Empty,
            CallName = chars.CallNameSlotId >= 0 ? chars.GetStr0D(c, chars.CallNameSlotId) : string.Empty,
            NickName = chars.NickNameSlotId >= 0 ? chars.GetStr0D(c, chars.NickNameSlotId) : string.Empty,
            MasterName = chars.MasterNameSlotId >= 0 ? chars.GetStr0D(c, chars.MasterNameSlotId) : string.Empty,
        };

        foreach (CharacterSlotSchema schema in chars.IntSlotSchemas)
        {
            if (!schema.IsSavedata ||
                schema.GlobalSlotId == chars.NoSlotId ||
                schema.GlobalSlotId == chars.IsAssiSlotId ||
                !chars.HasNonDefaultIntData(c, schema))
            {
                continue;
            }

            EraSaveValue val;
            if (schema.ValueKind == VariableValueKind.Real)
            {
                if (schema.SubRank <= 0)
                {
                    val = EraSaveValue.FromFloat(BitConverter.Int64BitsToDouble(chars.ReadFlatInt(c, schema, 0)));
                }
                else if (schema.SubRank == 1)
                {
                    long[] trimmedBits = chars.ExportTrimmedIntArray(c, schema);
                    var doubles = new double[trimmedBits.Length];
                    for (int i = 0; i < trimmedBits.Length; i++)
                    {
                        doubles[i] = BitConverter.Int64BitsToDouble(trimmedBits[i]);
                    }

                    val = EraSaveValue.FromFloatArray(doubles);
                }
                else
                {
                    ReadOnlySpan<long> raw = chars.GetIntSpan(c, schema.GlobalSlotId);
                    val = PackRealSaveValue(raw, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2);
                }
            }
            else if (schema.SubRank <= 0)
            {
                val = EraSaveValue.FromInt(chars.ReadFlatInt(c, schema, 0));
            }
            else if (schema.SubRank == 1)
            {
                val = EraSaveValue.FromIntArray(chars.ExportTrimmedIntArray(c, schema));
            }
            else
            {
                ReadOnlySpan<long> raw = chars.GetIntSpan(c, schema.GlobalSlotId);
                val = PackIntSaveValue(raw, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2);
            }

            if (schema.IsUserDefined)
            {
                charaData.UserVariables[schema.Name] = val;
            }
            else
            {
                charaData.BuiltinVariables[schema.Name] = val;
            }
        }

        foreach (CharacterSlotSchema schema in chars.StrSlotSchemas)
        {
            if (!schema.IsSavedata ||
                schema.GlobalSlotId == chars.NameSlotId ||
                schema.GlobalSlotId == chars.CallNameSlotId ||
                schema.GlobalSlotId == chars.NickNameSlotId ||
                schema.GlobalSlotId == chars.MasterNameSlotId ||
                !chars.HasNonDefaultStrData(c, schema))
            {
                continue;
            }

            EraSaveValue val;
            if (schema.SubRank <= 0)
            {
                val = EraSaveValue.FromStr(chars.ReadFlatStr(c, schema, 0));
            }
            else if (schema.SubRank == 1)
            {
                val = EraSaveValue.FromStrArray(chars.ExportTrimmedStrArray(c, schema));
            }
            else
            {
                ReadOnlySpan<string> raw = chars.GetStrSpan(c, schema.GlobalSlotId);
                val = PackStrSaveValue(raw, schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2);
            }

            if (schema.IsUserDefined)
            {
                charaData.UserVariables[schema.Name] = val;
            }
            else
            {
                charaData.BuiltinVariables[schema.Name] = val;
            }
        }

        return charaData;
    }
}
