using System.Text;

namespace Hypera.Rendering;

public sealed partial class VirtualConsoleBuffer
{
    public void Print(string text, bool useDefaultColor = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        int nl = text.IndexOf('\n');
        if (nl >= 0)
        {
            int start = 0;
            while (nl >= 0)
            {
                if (nl > start)
                {
                    AppendPendingRun(text[start..nl], useDefaultColor);
                }

                NewLine();
                start = nl + 1;
                nl = start < text.Length ? text.IndexOf('\n', start) : -1;
            }

            if (start < text.Length)
            {
                AppendPendingRun(text[start..], useDefaultColor);
            }

            return;
        }

        AppendPendingRun(text, useDefaultColor);
    }

    /// <summary>
    /// Appends plain text that never participates in automatic <c>[N]</c> bracket-button recognition
    /// (mirrors Emuera's <c>PrintStringBuffer.AppendPlainText</c> for <c>PRINTPLAIN</c> / <c>DRAWLINE</c>).
    /// </summary>
    public void PrintPlain(string text, bool useDefaultColor = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        FlushPendingRunsToHtml();
        string escaped = HtmlPrintEngine.Escape(text);
        AppendStyledPendingFragment(escaped, useDefaultColor ? DefaultForeColorRgba : CurrentForeColorRgba);
    }

    /// <summary>
    /// Appends an isolated auto-button cell (mirrors Emuera's <c>PrintStringBuffer.Append(..., force_button: true)</c>
    /// used by <c>PRINTC</c> / <c>PRINTLC</c>), flushing buffered runs before and after so adjacent cells stay separate.
    /// </summary>
    public void PrintAutoButtonCell(string text, bool useDefaultColor = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        FlushPendingRunsToHtml();
        AppendPendingRun(text, useDefaultColor);
        FlushPendingRunsToHtml();
    }

    public void PrintLine(string text = "", bool useDefaultColor = false)
    {
        if (!string.IsNullOrEmpty(text))
        {
            Print(text, useDefaultColor);
        }

        NewLine();
    }

    public void PrintButton(string caption, string value, string? title = null, bool useDefaultColor = false)
    {
        FlushPendingRunsToHtml();
        string escapedVal = HtmlPrintEngine.Escape(value);
        string escapedCap = HtmlPrintEngine.Escape(caption);
        string titleAttr = title is not null ? $" title='{HtmlPrintEngine.Escape(title)}'" : string.Empty;
        string fragment = $"<button value='{escapedVal}'{titleAttr}>{escapedCap}</button>";
        AppendStyledPendingFragment(fragment, useDefaultColor ? DefaultForeColorRgba : CurrentForeColorRgba);
    }

    public void FlushPendingAutoButtons()
    {
        if (_pendingStyledRuns.Count > 0)
        {
            FlushPendingRunsToHtml();
        }
    }

    public void NewLine(bool noWrap = false, bool isTemporary = false)
    {
        FlushPendingRunsToHtml();
        string html = _pendingHtmlBuffer.ToString();
        _pendingHtmlBuffer.Clear();
        InvalidatePendingCache();
        CommitHtmlLine(html, noWrapOverride: noWrap, isTemporary: isTemporary);
    }

    /// <summary>
    /// Implements HTML_PRINT: when <paramref name="noNewLine"/> is true (<c>HTML_PRINT str, 1</c>),
    /// flushes any buffered auto-button text run first and appends <paramref name="html"/> to the pending line buffer;
    /// otherwise flushes any pending partial line and commits an HTML logical line.
    /// </summary>
    public void HtmlPrint(string html, bool noWrap = false, bool noNewLine = false)
    {
        if (noNewLine)
        {
            if (!string.IsNullOrEmpty(html))
            {
                FlushPendingRunsToHtml();
                _pendingHtmlBuffer.Append(html);
                InvalidatePendingCache();
            }

            return;
        }

        if (HasPendingLine)
        {
            NewLine();
        }

        CommitHtmlLine(html ?? string.Empty, noWrap);
    }

    /// <summary>
    /// Implements HTML_POPPRINTINGSTR: returns and clears the currently buffered (unflushed) line HTML.
    /// </summary>
    public string HtmlPopPrintingStr()
    {
        FlushPendingRunsToHtml();
        string pending = _pendingHtmlBuffer.ToString();
        _pendingHtmlBuffer.Clear();
        InvalidatePendingCache();
        return pending;
    }

    /// <summary>
    /// Implements HTML_GETPRINTEDSTR(lineOffsetFromBottom): retrieves the raw HTML of the logical line
    /// <paramref name="lineOffsetFromBottom"/> lines above the most recently printed line (0 = last line).
    /// </summary>
    public string HtmlGetPrintedStr(int lineOffsetFromBottom = 0)
    {
        if (lineOffsetFromBottom < 0)
        {
            return string.Empty;
        }

        int seen = 0;
        for (int i = _physicalLines.Count - 1; i >= 0; i--)
        {
            if (_physicalLines[i].IsLogicalLine)
            {
                if (seen == lineOffsetFromBottom)
                {
                    return _physicalLines[i].RawHtml;
                }

                seen++;
            }
        }

        return string.Empty;
    }

    public string GetDisplayLinePlainText(int lineOffsetFromBottom = 0)
    {
        if (lineOffsetFromBottom < 0 || lineOffsetFromBottom >= _physicalLines.Count)
        {
            return string.Empty;
        }

        return _physicalLines[_physicalLines.Count - 1 - lineOffsetFromBottom].PlainText;
    }

    /// <summary>
    /// Implements GETDISPLAYLINE(lineIndex): retrieves the plain text of the display line
    /// at 0-based index <paramref name="lineIndex"/> from the top of the display buffer.
    /// </summary>
    public string GetDisplayLineTopIndexed(int lineIndex) =>
        (uint)lineIndex < (uint)_physicalLines.Count
            ? _physicalLines[lineIndex].PlainText
            : string.Empty;

    public IReadOnlyList<string> GetAllPlainTextLines()
    {
        var list = new List<string>(_physicalLines.Count + (HasPendingLine ? 1 : 0));
        for (int i = 0; i < _physicalLines.Count; i++)
        {
            list.Add(_physicalLines[i].PlainText);
        }

        if (HasPendingLine)
        {
            var sb = new StringBuilder();
            if (_pendingHtmlBuffer.Length > 0)
            {
                sb.Append(HtmlPrintEngine.ToPlainText(_pendingHtmlBuffer.ToString()));
            }

            for (int i = 0; i < _pendingStyledRuns.Count; i++)
            {
                sb.Append(_pendingStyledRuns[i].Text);
            }

            list.Add(sb.ToString());
        }

        return list;
    }

    /// <summary>
    /// Implements CLEARLINE N: deletes all physical lines belonging to the last <paramref name="logicalLineCount"/> committed logical lines.
    /// Matches Emuera <c>EmueraConsole.deleteLine</c>: does not discard unflushed text in the pending buffer.
    /// When <paramref name="logicalLineCount"/> == 1, marks the next output as an in-place replacement merge.
    /// </summary>
    public int ClearLine(int logicalLineCount)
    {
        if (logicalLineCount <= 0)
        {
            return 0;
        }

        return DeleteCommittedLogicalLinesCore(logicalLineCount, markInPlaceReplacement: logicalLineCount == 1);
    }

    private int DeleteCommittedLogicalLinesCore(int logicalLineCount, bool markInPlaceReplacement)
    {
        int remainingLogicalToDelete = logicalLineCount;
        int removedPhysical = 0;

        while (_physicalLines.Count > 0 && remainingLogicalToDelete > 0)
        {
            ConsoleLine last = _physicalLines[^1];
            if (!last.IsLogicalLine && last.LogicalLineId <= 0)
            {
                // Top-inserted MaxLog padding line: stop deleting real logical lines.
                break;
            }

            long targetLogicalId = last.LogicalLineId;
            while (_physicalLines.Count > 0 && _physicalLines[^1].LogicalLineId == targetLogicalId)
            {
                _physicalLines.RemoveAt(_physicalLines.Count - 1);
                removedPhysical++;
                if (_totalPhysicalLineNo > 0)
                {
                    _totalPhysicalLineNo--;
                }

                // Match EmueraConsole.deleteLine: once the console has overflowed MaxLog,
                // keep displayLineList anchored at MaxLog - 1 by inserting blank lines at index 0
                // so scripts indexing from MaxLog downward via GETDISPLAYLINE(MaxLog - k) stay aligned.
                if (_maxLogLines >= 2 &&
                    _physicalLines.Count == _maxLogLines - 2 &&
                    _totalPhysicalLineNo > _physicalLines.Count)
                {
                    _physicalLines.Insert(0, CreateBlankPaddingLine());
                }
            }

            remainingLogicalToDelete--;
            if (_logicalLineCount > 0)
            {
                _logicalLineCount--;
            }
        }

        if (remainingLogicalToDelete > 0)
        {
            _logicalLineCount = Math.Max(0, _logicalLineCount - remainingLogicalToDelete);
        }

        _pendingInPlaceReplacement = markInPlaceReplacement && removedPhysical > 0;
        if (removedPhysical > 0)
        {
            _visualMutationVersion++;
        }

        return removedPhysical;
    }

    public void ClearAll()
    {
        _physicalLines.Clear();
        _pendingHtmlBuffer.Clear();
        _pendingStyledRuns.Clear();
        InvalidatePendingCache();
        _logicalLineCount = 0;
        _totalPhysicalLineNo = 0;
        _pendingInPlaceReplacement = false;
        _scrollOffsetLines = 0;
        _visualMutationVersion++;
    }
}
