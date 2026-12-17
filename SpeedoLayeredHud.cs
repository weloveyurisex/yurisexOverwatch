using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace yurisex;

public sealed class SpeedoLayeredHud : IDisposable
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_POPUP = 0x80000000;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_MOVING = 0x0216;
    private const int WM_SIZING = 0x0214;
    private const int WM_MOVE = 0x0003;
    private const int WM_SIZE = 0x0005;
    private const int WM_EXITSIZEMOVE = 0x0232;
    private const int HTCAPTION = 2;
    private const int HTBOTTOMRIGHT = 17;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_HIDE = 0;
    private const int SNAP_THRESHOLD = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    private readonly IntPtr _hwnd;
    private readonly IntPtr _guideHwnd;
    private readonly WndProcDelegate _wndProc;
    private readonly WndProcDelegate _guideProc;
    private int _lastX = -1, _lastY = -1, _lastW = -1, _lastH = -1;
    private bool _visible;
    private bool _isDraggingOrSizing;
    private bool _snapX, _snapY;
    private IntPtr _memDc;
    private IntPtr _dibBmp;
    private IntPtr _oldBmp;
    private int _bmpW, _bmpH;
    private readonly Font _cachedFont = new("Consolas", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
    private float _cachedFontSize = 13f;
    private Font? _activeFont;
    public bool DragUnlocked { get; private set; }
    public event Action<int, int, int, int>? BoundsChanged;

    public SpeedoLayeredHud()
    {
        _wndProc = WndProc;
        _guideProc = GuideWndProc;
        var hInst = GetModuleHandle(null);

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInst,
            lpszClassName = "yurisexSpeedoHud"
        };
        RegisterClassExW(ref wc);

        var wcGuide = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_guideProc),
            hInstance = hInst,
            lpszClassName = "yurisexSnapGuide"
        };
        RegisterClassExW(ref wcGuide);

        int scrW = GetSystemMetrics(0);
        int scrH = GetSystemMetrics(1);
        _guideHwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            wcGuide.lpszClassName, "OW Snap Guide", WS_POPUP,
            0, 0, scrW, scrH,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

        _hwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            wc.lpszClassName, "OW Speedo HUD", WS_POPUP,
            830, 760, 260, 95,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
    }

    private IntPtr GuideWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam) => DefWindowProcW(hWnd, msg, wParam, lParam);

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_NCHITTEST && DragUnlocked)
        {
            if (GetWindowRect(hWnd, out var wr))
            {
                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (mx >= wr.Right - 14 && my >= wr.Bottom - 14)
                    return (IntPtr)HTBOTTOMRIGHT;
            }
            return (IntPtr)HTCAPTION;
        }
        if (msg == WM_MOVING && DragUnlocked && lParam != IntPtr.Zero)
        {
            _isDraggingOrSizing = true;
            var r = Marshal.PtrToStructure<RECT>(lParam);
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            int cx = r.Left + w / 2;
            int cy = r.Top + h / 2;
            int scrCx = GetSystemMetrics(0) / 2;
            int scrCy = GetSystemMetrics(1) / 2;
            _snapX = Math.Abs(cx - scrCx) <= SNAP_THRESHOLD;
            _snapY = Math.Abs(cy - scrCy) <= SNAP_THRESHOLD;
            if (_snapX) { r.Left = scrCx - w / 2; r.Right = r.Left + w; }
            if (_snapY) { r.Top = scrCy - h / 2; r.Bottom = r.Top + h; }
            Marshal.StructureToPtr(r, lParam, false);
            UpdateSnapGuide();
            return (IntPtr)1;
        }
        if (msg == WM_SIZING && DragUnlocked && lParam != IntPtr.Zero)
        {
            _isDraggingOrSizing = true;
            var r = Marshal.PtrToStructure<RECT>(lParam);
            if (r.Right - r.Left < 140) r.Right = r.Left + 140;
            if (r.Bottom - r.Top < 44) r.Bottom = r.Top + 44;
            Marshal.StructureToPtr(r, lParam, false);
            return (IntPtr)1;
        }
        if (msg == WM_EXITSIZEMOVE)
        {
            _isDraggingOrSizing = false;
            _snapX = _snapY = false;
            ShowWindow(_guideHwnd, SW_HIDE);
            if (GetWindowRect(hWnd, out var rect))
            {
                _lastX = rect.Left; _lastY = rect.Top;
                _lastW = rect.Right - rect.Left; _lastH = rect.Bottom - rect.Top;
                BoundsChanged?.Invoke(_lastX, _lastY, _lastW, _lastH);
            }
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void UpdateSnapGuide()
    {
        if (!_snapX && !_snapY)
        {
            ShowWindow(_guideHwnd, SW_HIDE);
            return;
        }
        int scrW = GetSystemMetrics(0);
        int scrH = GetSystemMetrics(1);
        using var bmp = new Bitmap(scrW, scrH, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            using var pen = new Pen(Color.FromArgb(200, 56, 189, 248), 1.5f) { DashStyle = DashStyle.Dash };
            if (_snapX) g.DrawLine(pen, scrW / 2f, 0, scrW / 2f, scrH);
            if (_snapY) g.DrawLine(pen, 0, scrH / 2f, scrW, scrH / 2f);
        }
        ShowWindow(_guideHwnd, SW_SHOWNOACTIVATE);
        BlitBitmap(_guideHwnd, bmp, 0, 0, scrW, scrH);
    }

    public void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        ShowWindow(_hwnd, visible ? SW_SHOWNOACTIVATE : SW_HIDE);
        if (!visible) ShowWindow(_guideHwnd, SW_HIDE);
    }

    public void SetDragUnlocked(bool unlocked)
    {
        DragUnlocked = unlocked;
        int style = GetWindowLong(_hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW;
        if (unlocked)
        {
            style &= ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, style);
            SetWindowPos(_hwnd, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0020); // SWP_NOSIZE | SWP_NOMOVE | SWP_FRAMECHANGED
        }
        else
        {
            style |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
            SetWindowLong(_hwnd, GWL_EXSTYLE, style);
            ShowWindow(_guideHwnd, SW_HIDE);
        }
    }

    public void SetBoundsFromUi(int x, int y, int w, int h)
    {
        if (_isDraggingOrSizing || _hwnd == IntPtr.Zero) return;
        if (x != _lastX || y != _lastY || w != _lastW || h != _lastH)
        {
            _lastX = x; _lastY = y; _lastW = w; _lastH = h;
            SetWindowPos(_hwnd, (IntPtr)(-1), x, y, w, h, 0x0010);
        }
    }

    public void Render(
        float hSpeed, bool showText, bool showGraph,
        IReadOnlyList<float> history, float maxGraph, double bgAlpha, Color accent,
        int textAlign, float fontSize, bool isScanning, bool hasVp)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var rect)) return;
        int x = rect.Left, y = rect.Top;
        int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0) return;

        if (_dibBmp == IntPtr.Zero || _bmpW != w || _bmpH != h)
        {
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBmp != IntPtr.Zero) SelectObject(_memDc, _oldBmp);
                if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
                DeleteDC(_memDc);
            }
            IntPtr scrDc = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(scrDc);
            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            _dibBmp = CreateDIBSection(scrDc, ref bmi, 0, out _, IntPtr.Zero, 0);
            _oldBmp = SelectObject(_memDc, _dibBmp);
            ReleaseDC(IntPtr.Zero, scrDc);
            _bmpW = w;
            _bmpH = h;
        }
        if (_activeFont == null || MathF.Abs(_cachedFontSize - fontSize) > 0.1f)
        {
            _activeFont?.Dispose();
            _activeFont = new Font("Consolas", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            _cachedFontSize = fontSize;
        }

        using (var g = Graphics.FromHdc(_memDc))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            byte aBg = (byte)(Math.Clamp(bgAlpha, 0.0, 1.0) * 255.0);
            if (DragUnlocked && aBg < 24) aBg = 24;
            using var path = RoundedRect(new RectangleF(0, 0, w - 1, h - 1), 10f);
            using var bgBrush = new SolidBrush(Color.FromArgb(aBg, 16, 18, 24));
            g.FillPath(bgBrush, path);

            if (DragUnlocked)
            {
                using var borderPen = new Pen(Color.FromArgb(180, accent), 1.5f);
                g.DrawPath(borderPen, path);
                using var gripBrush = new SolidBrush(Color.FromArgb(180, 255, 255, 255));
                g.FillPolygon(gripBrush, new[] { new PointF(w - 4, h - 12), new PointF(w - 12, h - 4), new PointF(w - 4, h - 4) });
            }

            using var txtBrush = new SolidBrush(accent);
            var sf = new StringFormat
            {
                Alignment = textAlign == 1 ? StringAlignment.Center : (textAlign == 2 ? StringAlignment.Far : StringAlignment.Near)
            };
            var textRect = new RectangleF(10f, 8f, Math.Max(w - 20f, 10f), fontSize + 6f);

            if (isScanning || !hasVp)
            {
                g.DrawString(isScanning ? "Scanning ViewMatrix..." : "Waiting for match...", _activeFont, txtBrush, textRect, sf);
                if (isScanning && h > 44 && w > 40)
                {
                    float barW = w - 24f;
                    using var trackBrush = new SolidBrush(Color.FromArgb(70, 255, 255, 255));
                    g.FillRectangle(trackBrush, 12f, fontSize + 18f, barW, 6f);
                    float phase = (Environment.TickCount64 % 1200) / 1200f;
                    float segW = barW * 0.30f;
                    float segX = 12f + (barW - segW) * (0.5f - 0.5f * MathF.Cos(phase * MathF.PI * 2f));
                    g.FillRectangle(txtBrush, segX, fontSize + 18f, segW, 6f);
                }
            }
            else
            {
                if (showText)
                    g.DrawString($"{hSpeed:F2} u", _activeFont, txtBrush, textRect, sf);

                float topPad = showText ? (fontSize + 16f) : 10f;
                if (showGraph && history.Count >= 2 && w > 30 && h > topPad + 12f)
                {
                    float gx0 = 10f, gy0 = topPad, gw = w - 20f, gh = h - topPad - 10f;
                    int n = history.Count;
                    var pts = new PointF[n];
                    float maxV = Math.Max(maxGraph, 1f);
                    for (int i = 0; i < n; i++)
                    {
                        float norm = Math.Min(history[i] / maxV, 1f);
                        pts[i] = new PointF(gx0 + (float)i / (n - 1) * gw, gy0 + gh - norm * gh);
                    }
                    using var linePen = new Pen(accent, 2f) { LineJoin = LineJoin.Round };
                    g.DrawCurve(linePen, pts, 0.35f);
                }
            }
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        var ptDst = new POINT { X = x, Y = y };
        var szDst = new SIZE { cx = w, cy = h };
        var ptSrc = new POINT { X = 0, Y = 0 };
        var bf = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref szDst, _memDc, ref ptSrc, 0, ref bf, 2);
        ReleaseDC(IntPtr.Zero, screenDc);
    }

    private static void BlitBitmap(IntPtr hwnd, Bitmap bmp, int x, int y, int w, int h)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr oldBmp = SelectObject(memDc, hBmp);
        var ptDst = new POINT { X = x, Y = y };
        var szDst = new SIZE { cx = w, cy = h };
        var ptSrc = new POINT { X = 0, Y = 0 };
        var bf = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref szDst, memDc, ref ptSrc, 0, ref bf, 2);
        SelectObject(memDc, oldBmp);
        DeleteObject(hBmp);
        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);
    }

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldBmp != IntPtr.Zero) SelectObject(_memDc, _oldBmp);
            if (_dibBmp != IntPtr.Zero) DeleteObject(_dibBmp);
            DeleteDC(_memDc);
        }
        _activeFont?.Dispose();
        _cachedFont.Dispose();
        if (_guideHwnd != IntPtr.Zero) DestroyWindow(_guideHwnd);
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
    }
}
