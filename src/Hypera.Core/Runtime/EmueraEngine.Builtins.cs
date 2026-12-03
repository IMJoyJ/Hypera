using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

public readonly record struct EngineDebugLogEntry(
    DateTime TimestampUtc,
    string Category,
    string Message,
    string? SourceLocation = null)
{
    public string FormatLine()
    {
        string ts = TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(SourceLocation)
            ? $"[{ts}] [{Category}] {Message}"
            : $"[{ts}] [{Category}] {Message}  ({SourceLocation})";
    }
}

public sealed partial class EmueraEngine
{
    private const int MaxTraceLogEntries = 4000;
    private readonly Dictionary<int, bool> _keyStates = [];
    private readonly HashSet<int> _keyTriggered = [];
    private readonly Dictionary<int, long> _hotkeyStates = [];
    private readonly List<string> _debugLog = [];
    private readonly List<EngineDebugLogEntry> _traceLog = [];
    private readonly HashSet<string> _dedupedDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<ConfigCode, object> DefaultConfigValues = ConfigLoader.CreateDefaultConfigValues();

    public IReadOnlyList<string> DebugLog => _debugLog;
    public IReadOnlyList<EngineDebugLogEntry> TraceLog => _traceLog;
    public bool AlwaysCaptureDebugPrint { get; set; }
    public event Action<EngineDebugLogEntry>? DebugEntryLogged;

    public void ConfigureConfigValues(IReadOnlyDictionary<ConfigCode, object> rawValues)
    {
        ArgumentNullException.ThrowIfNull(rawValues);
        ConfigRawValues = rawValues;
    }

    public void SetKeyState(int vkCode, bool isDown)
    {
        bool wasDown = _keyStates.TryGetValue(vkCode, out bool prev) && prev;
        _keyStates[vkCode] = isDown;
        if (isDown && !wasDown)
        {
            _keyTriggered.Add(vkCode);
        }
    }

    public bool IsKeyDown(int vkCode) =>
        IsWindowActive && (uint)vkCode <= 255u && _keyStates.TryGetValue(vkCode, out bool down) && down;

    public bool ConsumeKeyTriggered(int vkCode) =>
        IsWindowActive && (uint)vkCode <= 255u && _keyTriggered.Remove(vkCode);

    public void SetHotkeyState(int key, long state) => _hotkeyStates[key] = state;

    public long GetHotkeyState(int key) => _hotkeyStates.TryGetValue(key, out long val) ? val : 0L;

    public void InitHotkeyStates(int mode = 0)
    {
        _hotkeyStates.Clear();
        if (mode != 0)
        {
            _hotkeyStates[0] = mode;
        }
    }

    private readonly StringBuilder _pendingDebugLine = new();

    public void AppendDebugLog(string message, bool newLine = true)
    {
        if (!string.IsNullOrEmpty(message))
        {
            _pendingDebugLine.Append(message);
        }

        if (newLine)
        {
            string line = _pendingDebugLine.ToString();
            _debugLog.Add(line);
            _pendingDebugLine.Clear();
            RecordDiagnostic("DEBUGPRINT", line, dedupeKey: null, includeCallerLocation: true);
        }
    }

    public void ClearDebugLog()
    {
        _pendingDebugLine.Clear();
        _debugLog.Clear();
        _traceLog.Clear();
        _dedupedDiagnostics.Clear();
    }

    public void RecordDiagnostic(
        string category,
        string message,
        string? dedupeKey = null,
        bool includeCallerLocation = true)
    {
        if (!string.IsNullOrEmpty(dedupeKey) && !_dedupedDiagnostics.Add(dedupeKey))
        {
            return;
        }

        string? location = null;
        if (includeCallerLocation && _callStack.Count > 0)
        {
            string file = ResolveCurrentSourceFile();
            long line = ResolveCurrentSourceLine();
            if (!string.IsNullOrEmpty(file))
            {
                location = line > 0 ? $"{file}:{line}" : file;
            }
        }

        var entry = new EngineDebugLogEntry(DateTime.UtcNow, category, message, location);
        if (_traceLog.Count >= MaxTraceLogEntries)
        {
            _traceLog.RemoveRange(0, MaxTraceLogEntries / 4);
        }

        _traceLog.Add(entry);
        DebugEntryLogged?.Invoke(entry);
    }

    /// <summary>
    /// Evaluates an interactive debug console expression (variable lookup, FORM string, or arithmetic/builtin expression)
    /// against the live engine state without mutating the call stack.
    /// </summary>
    public bool TryEvaluateDebugExpression(string expression, out string formattedResult)
    {
        formattedResult = string.Empty;
        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        string trimmed = expression.Trim();
        CallFrame? topFrame = _callStack.Count > 0 ? _callStack[^1] : null;
        IDynamicEvaluator eval = ActiveDynamicEvaluator;

        // Fast-path: CHKFONT("...") helper for convenient interactive font diagnostics
        if (trimmed.StartsWith("CHKFONT(", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(')'))
        {
            string inner = trimmed[8..^1].Trim().Trim('"', '\'');
            bool has = Fonts.HasFont(inner);
            formattedResult = has ? "1 (found)" : "0 (not found)";
            return true;
        }

        // Fast-path: explicit string literal or FORM string
        if (trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            try
            {
                string val = eval.EvaluateStrExpression(this, topFrame, trimmed);
                formattedResult = $"\"{val}\"";
                return true;
            }
            catch (Exception ex)
            {
                formattedResult = $"Error: {ex.Message}";
                return false;
            }
        }

        // Check if identifier looks like a string variable first
        long varKind = 0;
        try
        {
            varKind = eval.VariableExists(this, topFrame, trimmed);
        }
        catch
        {
            varKind = 0;
        }

        if (varKind == 2L)
        {
            try
            {
                string s = eval.GetVariableStr(this, topFrame, trimmed);
                formattedResult = $"\"{s}\"";
                return true;
            }
            catch (Exception ex)
            {
                formattedResult = $"Error: {ex.Message}";
                return false;
            }
        }

        try
        {
            long intVal = eval.EvaluateIntExpression(this, topFrame, trimmed);
            formattedResult = intVal.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception intEx)
        {
            try
            {
                string strVal = eval.EvaluateStrExpression(this, topFrame, trimmed);
                formattedResult = $"\"{strVal}\"";
                return true;
            }
            catch
            {
                formattedResult = $"Error: {intEx.Message}";
                return false;
            }
        }
    }

    // -------------------------------------------------------------------------
    // GETCONFIG / GETCONFIGS Resolution
    // -------------------------------------------------------------------------

    internal long ResolveConfigInt(string key)
    {
        if (!ConfigLoader.TryResolveConfigCode(key, out ConfigCode code))
        {
            return 0L;
        }

        ReplaceConfiguration rep = FastVariables?.ReplaceConfig ?? Module.ReplaceConfig;
        CompilerOptions comp = Module.CompilerOptions;

        switch (code)
        {
            // Live RuntimeOptions
            case ConfigCode.WindowX: return Viewport.LogicalWidth;
            case ConfigCode.WindowY: return Viewport.LogicalHeight;
            case ConfigCode.FontSize: return Options.FontSize;
            case ConfigCode.LineHeight: return Options.LineHeight;
            case ConfigCode.PrintCPerLine: return Options.PrintCPerLine;
            case ConfigCode.PrintCLength: return Options.PrintCLength;
            case ConfigCode.SaveDataNos: return Options.SaveDataNos;
            case ConfigCode.MaxLog: return Options.MaxLog;
            case ConfigCode.InfiniteLoopAlertTime: return Options.InfiniteLoopAlertTimeMs;
            case ConfigCode.UseMouse: return Options.UseMouse ? 1L : 0L;
            case ConfigCode.UseSaveFolder: return Options.UseSaveFolder ? 1L : 0L;
            case ConfigCode.SystemSaveInBinary: return Options.SystemSaveInBinary ? 1L : 0L;
            case ConfigCode.ZipSaveData: return Options.ZipSaveData ? 1L : 0L;
            case ConfigCode.UseDebugCommand: return Options.UseDebugCommand ? 1L : 0L;
            case ConfigCode.TextDrawingMode: return (long)Options.TextDrawingMode;
            case ConfigCode.ButtonWrap: return Options.ButtonWrap ? 1L : 0L;
            case ConfigCode.AllowLongInputByMouse: return Options.AllowLongInputByMouse ? 1L : 0L;
            case ConfigCode.ForeColor: return (Options.ForeColorRgba >> 8) & 0x00FF_FFFFu;
            case ConfigCode.BackColor: return (Options.BackColorRgba >> 8) & 0x00FF_FFFFu;
            case ConfigCode.FocusColor: return (Options.FocusColorRgba >> 8) & 0x00FF_FFFFu;
            case ConfigCode.LogColor: return (Options.LogColorRgba >> 8) & 0x00FF_FFFFu;

            // Live ReplaceConfiguration
            case ConfigCode.MoneyFirst: return rep.MoneyFirst ? 1L : 0L;
            case ConfigCode.MaxShopItem: return rep.MaxShopItem;
            case ConfigCode.ComAbleDefault: return rep.ComAbleDefault;
            case ConfigCode.pbandDef: return rep.PbandDef;
            case ConfigCode.RelationDef: return rep.RelationDef;

            // Live CompilerOptions
            case ConfigCode.IgnoreCase: return comp.IgnoreCase ? 1L : 0L;
            case ConfigCode.CompatiFunctionNoignoreCase: return comp.CompatiFunctionNoIgnoreCase ? 1L : 0L;
            case ConfigCode.SystemAllowFullSpace: return comp.SystemAllowFullSpace ? 1L : 0L;
            case ConfigCode.SystemIgnoreTripleSymbol: return comp.SystemIgnoreTripleSymbol ? 1L : 0L;
            case ConfigCode.CompatiErrorLine: return comp.CompatiErrorLine ? 1L : 0L;
            case ConfigCode.CompatiRAND: return comp.CompatiRAND ? 1L : 0L;
            case ConfigCode.CompatiCALLNAME: return comp.CompatiCALLNAME ? 1L : 0L;
            case ConfigCode.CompatiCallEvent: return comp.CompatiCallEvent ? 1L : 0L;
            case ConfigCode.CompatiSPChara: return comp.CompatiSPChara ? 1L : 0L;
            case ConfigCode.CompatiLinefeedAs1739: return comp.CompatiLinefeedAs1739 ? 1L : 0L;
            case ConfigCode.CompatiFuncArgOptional: return comp.CompatiFuncArgOptional ? 1L : 0L;
            case ConfigCode.CompatiFuncArgAutoConvert: return comp.CompatiFuncArgAutoConvert ? 1L : 0L;
            case ConfigCode.TimesNotRigorousCalculation: return comp.TimesNotRigorousCalculation ? 1L : 0L;
            case ConfigCode.SystemNoTarget: return comp.SystemNoTarget ? 1L : 0L;
            case ConfigCode.SystemIgnoreStringSet: return comp.SystemIgnoreStringSet ? 1L : 0L;
            case ConfigCode.ReduceArgumentOnLoad: return (long)comp.ReduceArgumentOnLoad;
            case ConfigCode.FunctionNotFoundWarning: return (long)comp.FunctionNotFoundWarning;
            case ConfigCode.UseERD: return comp.UseERD ? 1L : 0L;
            case ConfigCode.VarsizeDimConfig: return comp.VarsizeDimConfig ? 1L : 0L;
            case ConfigCode.CheckDuplicateIdentifier: return comp.CheckDuplicateIdentifier ? 1L : 0L;
            case ConfigCode.IgnoreUncalledFunction: return comp.IgnoreUncalledFunction ? 1L : 0L;
            case ConfigCode.AllowFunctionOverloading: return comp.AllowFunctionOverloading ? 1L : 0L;
            case ConfigCode.WarnFunctionOverloading: return comp.WarnFunctionOverloading ? 1L : 0L;
            case ConfigCode.WarnNormalFunctionOverloading: return comp.WarnNormalFunctionOverloading ? 1L : 0L;
            case ConfigCode.SearchSubdirectory: return comp.SearchSubdirectory ? 1L : 0L;
            case ConfigCode.SortWithFilename: return comp.SortWithFilename ? 1L : 0L;
            case ConfigCode.UseRenameFile: return comp.UseRenameFile ? 1L : 0L;
            case ConfigCode.UseReplaceFile: return comp.UseReplaceFile ? 1L : 0L;
        }

        object? raw = null;
        if (ConfigRawValues is not null && ConfigRawValues.TryGetValue(code, out object? configured))
        {
            raw = configured;
        }
        else if (DefaultConfigValues.TryGetValue(code, out object? defVal))
        {
            raw = defVal;
        }

        return raw switch
        {
            bool b => b ? 1L : 0L,
            int i => i,
            long l => l,
            uint u => (u >> 8) & 0x00FF_FFFFu,
            Enum e => Convert.ToInt64(e, CultureInfo.InvariantCulture),
            _ => 0L,
        };
    }

    internal string ResolveConfigStr(string key)
    {
        if (!ConfigLoader.TryResolveConfigCode(key, out ConfigCode code))
        {
            return string.Empty;
        }

        ReplaceConfiguration rep = FastVariables?.ReplaceConfig ?? Module.ReplaceConfig;
        switch (code)
        {
            case ConfigCode.TextDrawingMode: return Options.TextDrawingMode.ToString();
            case ConfigCode.FontName: return Options.FontName;
            case ConfigCode.MoneyLabel: return rep.MoneyLabel;
            case ConfigCode.LoadLabel: return rep.LoadLabel;
            case ConfigCode.DrawLineString: return rep.DrawLineString;
            case ConfigCode.BarChar1: return rep.BarChar1.ToString();
            case ConfigCode.BarChar2: return rep.BarChar2.ToString();
            case ConfigCode.TitleMenuString0: return rep.TitleMenuString0;
            case ConfigCode.TitleMenuString1: return rep.TitleMenuString1;
            case ConfigCode.TimeupLabel: return rep.TimeupLabel;
            case ConfigCode.ReplaceContinuationBR: return Module.CompilerOptions.ReplaceContinuationBR;
            case ConfigCode.ReduceArgumentOnLoad: return Module.CompilerOptions.ReduceArgumentOnLoad.ToString();
            case ConfigCode.FunctionNotFoundWarning: return Module.CompilerOptions.FunctionNotFoundWarning.ToString();
        }

        object? raw = null;
        if (ConfigRawValues is not null && ConfigRawValues.TryGetValue(code, out object? configured))
        {
            raw = configured;
        }
        else if (DefaultConfigValues.TryGetValue(code, out object? defVal))
        {
            raw = defVal;
        }

        return raw switch
        {
            string s => s,
            char c => c.ToString(),
            Enum e => e.ToString(),
            _ => string.Empty,
        };
    }

    // -------------------------------------------------------------------------
    // Method Function Lookup & Dynamic Invocation (EXISTMETH / GETMETH / GETMETHS)
    // -------------------------------------------------------------------------

    internal bool TryGetMethodFunction(string name, out FunctionDescriptor? descriptor)
    {
        descriptor = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (_functionsByName.TryGetValue(name.Trim(), out int fnId) &&
            (uint)fnId < (uint)Module.Functions.Length &&
            Module.Functions[fnId].IsMethodFunction)
        {
            descriptor = Module.Functions[fnId];
            return true;
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // ENUMFILES (VFS + SaveDirectory)
    // -------------------------------------------------------------------------

    internal int EnumerateFilesForScript(string dirArg, string pattern, bool recursive, out string[] matchedPaths)
    {
        matchedPaths = [];
        string normalizedDir = VfsPathNormalizer.Normalize(dirArg ?? string.Empty);
        string effectivePattern = string.IsNullOrEmpty(pattern) ? "*" : pattern;

        bool vfsHasDir = string.IsNullOrEmpty(normalizedDir) || FileSystem.DirectoryExists(normalizedDir);
        bool storageHasDir = _writableStorage is not null && _writableStorage.DirectoryExists(normalizedDir);

        if (!vfsHasDir && !storageHasDir)
        {
            RecordDiagnostic(
                "VFS",
                $"ENUMFILES directory not found (-1): '{dirArg}' (pattern='{effectivePattern}')",
                dedupeKey: $"ENUMFILES:{normalizedDir}");
            return -1;
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (vfsHasDir)
        {
            foreach (string relPath in FileSystem.EnumerateFiles(normalizedDir, "*", recursive))
            {
                string fileName = Path.GetFileName(relPath);
                if (!FileSystemName.MatchesSimpleExpression(effectivePattern, fileName, ignoreCase: true))
                {
                    continue;
                }

                string winRel = relPath.Replace('/', '\\');
                if (seen.Add(winRel))
                {
                    results.Add(winRel);
                }
            }
        }

        if (storageHasDir && _writableStorage is not null)
        {
            foreach (string relPath in _writableStorage.EnumerateFiles(normalizedDir, "*", recursive))
            {
                string fileName = Path.GetFileName(relPath);
                if (!FileSystemName.MatchesSimpleExpression(effectivePattern, fileName, ignoreCase: true))
                {
                    continue;
                }

                string winRel = relPath.Replace('/', '\\');
                if (seen.Add(winRel))
                {
                    results.Add(winRel);
                }
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        matchedPaths = [.. results];
        return matchedPaths.Length;
    }
}
