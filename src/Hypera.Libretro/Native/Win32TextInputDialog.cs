using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Hypera.Libretro.Native;

/// <summary>
/// Zero-dependency, NativeAOT-safe pure Win32 modal Unicode text input dialog
/// supporting native Windows IME (Pinyin/Japanese), Touch Keyboard, Ctrl+V paste,
/// Enter (OK), Esc (Cancel), and Tab navigation.
/// </summary>
public static partial class Win32TextInputDialog
{
    private const string WindowClassName = "HyperaLibretroTextInputDialog";

    private const uint WsOverlapped = 0x00000000;
    private const uint WsCaption = 0x00C00000;
    private const uint WsSysMenu = 0x00080000;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsBorder = 0x00800000;
    private const uint WsTabStop = 0x00010000;
    private const uint WsPopup = 0x80000000;

    private const uint WsExTopMost = 0x00000008;
    private const uint WsExDlgModalFrame = 0x00000001;
    private const uint WsExClientEdge = 0x00000200;

    private const uint SsLeft = 0x00000000;
    private const uint SsNoPrefix = 0x00000080;
    private const uint EsAutoHScroll = 0x00000080;
    private const uint BsPushButton = 0x00000000;
    private const uint BsDefPushButton = 0x00000001;

    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmSetFont = 0x0030;
    private const uint WmCommand = 0x0111;
    private const uint EmSetSel = 0x00B1;

    private const int IdOk = 1;
    private const int IdCancel = 2;
    private const int IdEdit = 101;

    private const int SwShowNormal = 1;
    private const int GwlPUserData = -21;
    private const uint SpiGetWorkArea = 0x0030;
    private const int ErrorClassAlreadyExists = 1410;
    private const uint GaRootOwner = 3;

    private const int IdcArrow = 32512;
    private const int ColorBtnFacePlusOne = 16;

    private const int FwNormal = 400;
    private const uint DefaultCharset = 1;
    private const uint OutDefaultPrecis = 0;
    private const uint ClipDefaultPrecis = 0;
    private const uint ClearTypeQuality = 5;
    private const uint DefaultPitchAndFamily = 0;

    private static readonly Lock s_classLock = new();
    private static bool s_classRegistered;

    private sealed class DialogState
    {
        public nint EditHwnd;
        public bool Accepted;
        public string? ResultText;
        public bool Closed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public Point pt;
        public uint lPrivate;
    }

    public static bool IsSupported => OperatingSystem.IsWindows();

    public static string? Show(string title, string prompt, string initialText)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        title ??= "Input";
        prompt ??= string.Empty;
        initialText ??= string.Empty;

        nint owner = nint.Zero;
        bool ownerDisabled = false;
        nint dialogHwnd = nint.Zero;
        nint hFont = nint.Zero;
        GCHandle stateHandle = default;

        try
        {
            nint hInstance = GetModuleHandleW(nint.Zero);
            if (!EnsureWindowClassRegistered(hInstance))
            {
                return null;
            }

            owner = GetForegroundWindow();
            if (owner != nint.Zero)
            {
                nint rootOwner = GetAncestor(owner, GaRootOwner);
                if (rootOwner != nint.Zero)
                {
                    owner = rootOwner;
                }
            }

            uint dpi = GetWindowDpi(owner);
            int width = ScaleDpi(500, dpi);
            int height = ScaleDpi(210, dpi);
            ComputeCenteredPosition(owner, width, height, out int posX, out int posY);

            uint currentThreadId = GetCurrentThreadId();
            bool sameThreadOwner = false;
            if (owner != nint.Zero && IsWindow(owner) != 0)
            {
                uint ownerThreadId = GetWindowThreadProcessId(owner, out _);
                sameThreadOwner = ownerThreadId == currentThreadId;
                if (sameThreadOwner && IsWindowEnabled(owner) != 0)
                {
                    EnableWindow(owner, 0);
                    ownerDisabled = true;
                }
            }

            uint dialogStyle = WsPopup | WsOverlapped | WsCaption | WsSysMenu;
            uint dialogExStyle = WsExTopMost | WsExDlgModalFrame;

            dialogHwnd = CreateWindowExW(
                dialogExStyle,
                WindowClassName,
                title,
                dialogStyle,
                posX,
                posY,
                width,
                height,
                sameThreadOwner ? owner : nint.Zero,
                nint.Zero,
                hInstance,
                nint.Zero);

            if (dialogHwnd == nint.Zero)
            {
                return null;
            }

            uint dialogDpi = GetWindowDpi(dialogHwnd);
            if (dialogDpi != dpi)
            {
                dpi = dialogDpi;
                width = ScaleDpi(500, dpi);
                height = ScaleDpi(210, dpi);
                ComputeCenteredPosition(owner, width, height, out posX, out posY);
                MoveWindow(dialogHwnd, posX, posY, width, height, 0);
            }

            if (GetClientRect(dialogHwnd, out Rect clientRect) == 0)
            {
                return null;
            }

            int clientW = Math.Max(ScaleDpi(240, dpi), clientRect.Right - clientRect.Left);
            int clientH = Math.Max(ScaleDpi(96, dpi), clientRect.Bottom - clientRect.Top);
            int margin = ScaleDpi(12, dpi);
            int gap = ScaleDpi(8, dpi);
            int btnWidth = ScaleDpi(86, dpi);
            int btnHeight = ScaleDpi(26, dpi);
            int editHeight = ScaleDpi(24, dpi);

            int btnY = clientH - margin - btnHeight;
            int editY = btnY - gap - editHeight;
            int labelY = margin;
            int labelH = Math.Max(ScaleDpi(18, dpi), editY - labelY - ScaleDpi(4, dpi));
            int contentW = Math.Max(ScaleDpi(120, dpi), clientW - (margin * 2));

            nint labelHwnd = CreateWindowExW(
                0,
                "STATIC",
                prompt,
                WsChild | WsVisible | SsLeft | SsNoPrefix,
                margin,
                labelY,
                contentW,
                labelH,
                dialogHwnd,
                nint.Zero,
                hInstance,
                nint.Zero);

            nint editHwnd = CreateWindowExW(
                WsExClientEdge,
                "EDIT",
                initialText,
                WsChild | WsVisible | WsBorder | WsTabStop | EsAutoHScroll,
                margin,
                editY,
                contentW,
                editHeight,
                dialogHwnd,
                (nint)IdEdit,
                hInstance,
                nint.Zero);

            int cancelX = clientW - margin - btnWidth;
            int okX = cancelX - gap - btnWidth;

            nint okHwnd = CreateWindowExW(
                0,
                "BUTTON",
                "OK",
                WsChild | WsVisible | WsTabStop | BsDefPushButton,
                okX,
                btnY,
                btnWidth,
                btnHeight,
                dialogHwnd,
                (nint)IdOk,
                hInstance,
                nint.Zero);

            nint cancelHwnd = CreateWindowExW(
                0,
                "BUTTON",
                "Cancel",
                WsChild | WsVisible | WsTabStop | BsPushButton,
                cancelX,
                btnY,
                btnWidth,
                btnHeight,
                dialogHwnd,
                (nint)IdCancel,
                hInstance,
                nint.Zero);

            if (editHwnd == nint.Zero || okHwnd == nint.Zero || cancelHwnd == nint.Zero)
            {
                return null;
            }

            int fontHeight = -((9 * (int)dpi + 36) / 72);
            hFont = CreateFontW(
                fontHeight,
                0,
                0,
                0,
                FwNormal,
                0,
                0,
                0,
                DefaultCharset,
                OutDefaultPrecis,
                ClipDefaultPrecis,
                ClearTypeQuality,
                DefaultPitchAndFamily,
                "Segoe UI");

            if (hFont != nint.Zero)
            {
                SendMessageW(dialogHwnd, WmSetFont, hFont, 1);
                if (labelHwnd != nint.Zero)
                {
                    SendMessageW(labelHwnd, WmSetFont, hFont, 1);
                }

                SendMessageW(editHwnd, WmSetFont, hFont, 1);
                SendMessageW(okHwnd, WmSetFont, hFont, 1);
                SendMessageW(cancelHwnd, WmSetFont, hFont, 1);
            }

            var state = new DialogState
            {
                EditHwnd = editHwnd,
            };
            stateHandle = GCHandle.Alloc(state);
            SetUserData(dialogHwnd, GCHandle.ToIntPtr(stateHandle));

            int textLen = initialText.Length;
            SendMessageW(editHwnd, EmSetSel, textLen, textLen);

            ShowWindow(dialogHwnd, SwShowNormal);
            UpdateWindow(dialogHwnd);
            SetForegroundWindow(dialogHwnd);
            SetFocus(editHwnd);

            while (!state.Closed)
            {
                int gm = GetMessageW(out Msg msg, nint.Zero, 0, 0);
                if (gm <= 0)
                {
                    if (gm == 0)
                    {
                        PostQuitMessage((int)msg.wParam);
                    }

                    break;
                }

                if (IsDialogMessageW(dialogHwnd, ref msg) == 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }

            return state.Accepted ? state.ResultText ?? string.Empty : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dialogHwnd != nint.Zero && IsWindow(dialogHwnd) != 0)
            {
                SetUserData(dialogHwnd, nint.Zero);
                DestroyWindow(dialogHwnd);
            }

            if (stateHandle.IsAllocated)
            {
                stateHandle.Free();
            }

            if (hFont != nint.Zero)
            {
                DeleteObject(hFont);
            }

            if (ownerDisabled && owner != nint.Zero && IsWindow(owner) != 0)
            {
                EnableWindow(owner, 1);
            }

            if (owner != nint.Zero && IsWindow(owner) != 0)
            {
                SetForegroundWindow(owner);
                if (GetWindowThreadProcessId(owner, out _) == GetCurrentThreadId())
                {
                    SetFocus(owner);
                }
            }
        }
    }

    private static unsafe bool EnsureWindowClassRegistered(nint hInstance)
    {
        lock (s_classLock)
        {
            if (s_classRegistered)
            {
                return true;
            }

            fixed (char* classNamePtr = WindowClassName)
            {
                var wc = new WndClassExW
                {
                    cbSize = (uint)sizeof(WndClassExW),
                    style = 0,
                    lpfnWndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&WndProc,
                    cbClsExtra = 0,
                    cbWndExtra = 0,
                    hInstance = hInstance,
                    hIcon = nint.Zero,
                    hCursor = LoadCursorW(nint.Zero, IdcArrow),
                    hbrBackground = ColorBtnFacePlusOne,
                    lpszMenuName = nint.Zero,
                    lpszClassName = (nint)classNamePtr,
                    hIconSm = nint.Zero,
                };

                ushort atom = RegisterClassExW(ref wc);
                if (atom == 0 && Marshal.GetLastPInvokeError() != ErrorClassAlreadyExists)
                {
                    return false;
                }

                s_classRegistered = true;
                return true;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            DialogState? state = TryGetState(hwnd);

            switch (msg)
            {
                case WmCommand:
                {
                    int controlId = unchecked((ushort)(long)wParam);
                    int notifyCode = unchecked((ushort)((long)wParam >> 16));
                    if (controlId == IdOk && notifyCode == 0 && state is not null)
                    {
                        FlushImeComposition(state.EditHwnd);
                        state.ResultText = ReadControlText(state.EditHwnd);
                        state.Accepted = true;
                        state.Closed = true;
                        DestroyWindow(hwnd);
                        return nint.Zero;
                    }

                    if (controlId == IdCancel && notifyCode == 0 && state is not null)
                    {
                        state.Accepted = false;
                        state.Closed = true;
                        DestroyWindow(hwnd);
                        return nint.Zero;
                    }

                    break;
                }

                case WmClose:
                {
                    if (state is not null)
                    {
                        state.Accepted = false;
                        state.Closed = true;
                    }

                    DestroyWindow(hwnd);
                    return nint.Zero;
                }

                case WmDestroy:
                {
                    if (state is not null)
                    {
                        state.Closed = true;
                    }

                    return nint.Zero;
                }
            }
        }
        catch
        {
            // Never allow managed exceptions to escape an UnmanagedCallersOnly boundary.
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static DialogState? TryGetState(nint hwnd)
    {
        nint ptr = GetUserData(hwnd);
        if (ptr == nint.Zero)
        {
            return null;
        }

        GCHandle handle = GCHandle.FromIntPtr(ptr);
        return handle.IsAllocated ? handle.Target as DialogState : null;
    }

    private static void FlushImeComposition(nint editHwnd)
    {
        if (editHwnd == nint.Zero)
        {
            return;
        }

        try
        {
            nint himc = ImmGetContext(editHwnd);
            if (himc != nint.Zero)
            {
                try
                {
                    const uint NiCompositionStr = 0x0015;
                    const uint CpsComplete = 0x0001;
                    ImmNotifyIME(himc, NiCompositionStr, CpsComplete, 0);
                }
                finally
                {
                    ImmReleaseContext(editHwnd, himc);
                }
            }
        }
        catch
        {
            // Ignore IME flush failure if imm32 is unavailable.
        }
    }

    private static unsafe string ReadControlText(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return string.Empty;
        }

        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        char[] buffer = new char[len + 1];
        fixed (char* ptr = buffer)
        {
            int copied = GetWindowTextW(hwnd, ptr, buffer.Length);
            return copied > 0 ? new string(ptr, 0, Math.Min(copied, len)) : string.Empty;
        }
    }

    private static unsafe uint GetWindowDpi(nint hwnd)
    {
        if (hwnd != nint.Zero && NativeLibrary.TryLoad("user32.dll", out nint user32))
        {
            try
            {
                if (NativeLibrary.TryGetExport(user32, "GetDpiForWindow", out nint pfn))
                {
                    uint dpi = ((delegate* unmanaged[Stdcall]<nint, uint>)pfn)(hwnd);
                    if (dpi >= 96)
                    {
                        return dpi;
                    }
                }
            }
            finally
            {
                NativeLibrary.Free(user32);
            }
        }

        return 96;
    }

    private static int ScaleDpi(int valueAt96Dpi, uint dpi) =>
        (int)Math.Round(valueAt96Dpi * (dpi / 96.0));

    private static unsafe void ComputeCenteredPosition(nint owner, int width, int height, out int x, out int y)
    {
        Rect workArea = new() { Left = 0, Top = 0, Right = 1280, Bottom = 720 };
        SystemParametersInfoW(SpiGetWorkArea, 0, (nint)(&workArea), 0);

        Rect anchor = workArea;
        if (owner != nint.Zero && GetWindowRect(owner, out Rect ownerRect) != 0 &&
            ownerRect.Right > ownerRect.Left && ownerRect.Bottom > ownerRect.Top)
        {
            anchor = ownerRect;
        }

        x = anchor.Left + (((anchor.Right - anchor.Left) - width) / 2);
        y = anchor.Top + (((anchor.Bottom - anchor.Top) - height) / 2);

        if (workArea.Right > workArea.Left && workArea.Bottom > workArea.Top)
        {
            int maxX = Math.Max(workArea.Left, workArea.Right - width);
            int maxY = Math.Max(workArea.Top, workArea.Bottom - height);
            x = Math.Clamp(x, workArea.Left, maxX);
            y = Math.Clamp(y, workArea.Top, maxY);
        }
    }

    private static nint GetUserData(nint hwnd) =>
        nint.Size == 8 ? GetWindowLongPtrW(hwnd, GwlPUserData) : GetWindowLongW(hwnd, GwlPUserData);

    private static void SetUserData(nint hwnd, nint value)
    {
        if (nint.Size == 8)
        {
            SetWindowLongPtrW(hwnd, GwlPUserData, value);
        }
        else
        {
            SetWindowLongW(hwnd, GwlPUserData, value);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetModuleHandleW(nint lpModuleName);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(ref WndClassExW lpwcx);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    private static partial int UpdateWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int MoveWindow(nint hWnd, int x, int y, int nWidth, int nHeight, int bRepaint);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint gaFlags);

    [LibraryImport("user32.dll")]
    private static partial int SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint SetFocus(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int EnableWindow(nint hWnd, int bEnable);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowEnabled(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int IsWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll")]
    private static partial int GetClientRect(nint hWnd, out Rect lpRect);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowRect(nint hWnd, out Rect lpRect);

    [LibraryImport("user32.dll")]
    private static partial int SystemParametersInfoW(uint uiAction, uint uiParam, nint pvParam, uint fWinIni);

    [LibraryImport("user32.dll")]
    private static partial nint LoadCursorW(nint hInstance, nint lpCursorName);

    [LibraryImport("user32.dll")]
    private static partial nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextLengthW(nint hWnd);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetWindowTextW(nint hWnd, char* lpString, int nMaxCount);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    private static partial int IsDialogMessageW(nint hDlg, ref Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial int TranslateMessage(ref Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(ref Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int nExitCode);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial nint GetWindowLongW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static partial nint SetWindowLongW(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFontW(
        int cHeight,
        int cWidth,
        int cEscapement,
        int cOrientation,
        int cWeight,
        uint bItalic,
        uint bUnderline,
        uint bStrikeOut,
        uint iCharSet,
        uint iOutPrecision,
        uint iClipPrecision,
        uint iQuality,
        uint iPitchAndFamily,
        string pszFaceName);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint ho);

    [LibraryImport("imm32.dll")]
    private static partial nint ImmGetContext(nint hWnd);

    [LibraryImport("imm32.dll")]
    private static partial int ImmNotifyIME(nint hIMC, uint dwAction, uint dwIndex, uint dwValue);

    [LibraryImport("imm32.dll")]
    private static partial int ImmReleaseContext(nint hWnd, nint hIMC);
}
