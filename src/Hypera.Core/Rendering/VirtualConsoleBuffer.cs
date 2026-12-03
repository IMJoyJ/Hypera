using System.Text;

namespace Hypera.Rendering;

/// <summary>
/// Authoritative instance-scoped virtual console buffer tracking logical &amp; wrapped physical lines,
/// CLEARLINE logical-group deletion with in-place replacement merging, HTML_PRINT / HTML_PRINT_ISLAND,
/// SETBGIMAGE, CBG layers, and TOOLTIP state.
/// </summary>
public sealed partial class VirtualConsoleBuffer
{
    private readonly List<ConsoleLine> _physicalLines = [];
    private readonly List<BackgroundImageLayer> _backgroundImages = [];
    private readonly List<CbgLayer> _cbgLayers = [];
    private readonly List<HtmlIslandLayer> _islandLayers = [];
    private readonly StringBuilder _pendingHtmlBuffer = new();
    private readonly List<PendingStyledRun> _pendingStyledRuns = [];
    private readonly GlyphMeasurer _measurer;
    private readonly SpriteRegistry? _sprites;
    private readonly GraphicsManager? _graphics;

    internal readonly record struct PendingStyledRun(
        string Text,
        string FontFamily,
        uint ForeColorRgba,
        uint FocusColorRgba,
        FontStyleFlags FontStyle);

    private long _nextLogicalLineId = 1;
    private long _buttonGeneration = 1;
    private int _logicalLineCount;
    private long _totalPhysicalLineNo;
    private int _maxLogLines;
    private int _scrollOffsetLines;
    private bool _pendingInPlaceReplacement;
    private int? _cbgButtonMapGraphicsId;
    private TooltipState _tooltip = new();

    private ConsoleLine? _cachedPendingLine;
    private long _cachedPendingVersion = -1;
    private long _pendingVersion;
    private long _visualMutationVersion = 1;
    private uint _currentBackColorRgba;
    private long _cachedPendingGeneration = -1;
    private LogicalViewport _cachedPendingViewport;
    private HtmlParseStyle? _cachedPendingStyle;

    public VirtualConsoleBuffer(
        LogicalViewport viewport,
        GlyphMeasurer measurer,
        SpriteRegistry? sprites = null,
        string defaultFontFamily = "MS Gothic",
        uint foreColorRgba = 0xC0C0C0FFu,
        uint backColorRgba = 0x000000FFu,
        uint focusColorRgba = 0xFFFF00FFu,
        int maxLogLines = 5000,
        GraphicsManager? graphics = null)
    {
        ArgumentNullException.ThrowIfNull(measurer);
        Viewport = viewport;
        _measurer = measurer;
        _sprites = sprites;
        _graphics = graphics;
        DefaultFontFamily = defaultFontFamily;
        CurrentFontFamily = defaultFontFamily;
        DefaultForeColorRgba = foreColorRgba;
        CurrentForeColorRgba = foreColorRgba;
        DefaultBackColorRgba = backColorRgba;
        CurrentBackColorRgba = backColorRgba;
        FocusColorRgba = focusColorRgba;
        _maxLogLines = Math.Max(1, maxLogLines);
        _tooltip = new TooltipState(FontFamily: defaultFontFamily);
    }

    public LogicalViewport Viewport { get; set; }
    public string DefaultFontFamily { get; }
    public string CurrentFontFamily { get; set; }
    public uint DefaultForeColorRgba { get; }
    public uint CurrentForeColorRgba { get; set; }
    public uint DefaultBackColorRgba { get; }
    public uint CurrentBackColorRgba
    {
        get => _currentBackColorRgba;
        set
        {
            if (_currentBackColorRgba != value)
            {
                _currentBackColorRgba = value;
                _visualMutationVersion++;
            }
        }
    }

    public uint FocusColorRgba { get; set; }
    public TextAlignment Alignment { get; set; } = TextAlignment.Left;
    public FontStyleFlags FontStyle { get; set; } = FontStyleFlags.Regular;
    public PixelSamplingMode SamplingMode { get; set; } = PixelSamplingMode.Auto;
    public bool ReplaceBackslashWithYen { get; set; }
    public bool ButtonWrap { get; set; }
    public bool ExpandTabs { get; set; }

    public long VisualMutationVersion => _visualMutationVersion;
    public long ButtonGeneration => _buttonGeneration;
    public IReadOnlyList<ConsoleLine> PhysicalLines => _physicalLines;
    public int PhysicalLineCount => _physicalLines.Count;
    public bool HasPendingLine => _pendingHtmlBuffer.Length > 0 || _pendingStyledRuns.Count > 0;
    public bool LastLineIsTemporary => _physicalLines.Count > 0 && _physicalLines[^1].IsTemporary;
    public bool LastOutputWasInPlaceReplacement { get; private set; }
    public Action<string, long>? AutoButtonDetected { get; set; }
    internal string LastCommittedPlainText => _physicalLines.Count > 0 ? _physicalLines[^1].PlainText : string.Empty;
    public int ScrollOffsetLines
    {
        get => _scrollOffsetLines;
        set
        {
            int clamped = Math.Clamp(value, 0, MaxScrollOffsetLines);
            if (_scrollOffsetLines != clamped)
            {
                _scrollOffsetLines = clamped;
                _visualMutationVersion++;
            }
        }
    }

    public int MaxScrollOffsetLines
    {
        get
        {
            int effLineH = _measurer.GetEffectiveLineHeight(
                CurrentFontFamily,
                Viewport.FontSize,
                Viewport.LineHeight,
                SamplingMode);
            int visibleCapacity = Math.Max(1, Viewport.LogicalHeight / effLineH);
            int total = _physicalLines.Count + (HasPendingLine ? 1 : 0);
            return Math.Max(0, total - visibleCapacity);
        }
    }

    public TooltipState Tooltip
    {
        get => _tooltip;
        set
        {
            TooltipState next = value ?? new TooltipState(FontFamily: DefaultFontFamily);
            if (!Equals(_tooltip, next))
            {
                _tooltip = next;
                _visualMutationVersion++;
            }
        }
    }

    /// <summary>
    /// Emuera LINECOUNT: monotonic count of logical lines (wrapping into multiple physical lines still counts as 1 logical line,
    /// decremented by CLEARLINE and reset by ClearAll, and NOT decremented when MaxLog trims old history lines).
    /// </summary>
    public int LineCount => _logicalLineCount;

    public long AdvanceButtonGeneration() => ++_buttonGeneration;
}
