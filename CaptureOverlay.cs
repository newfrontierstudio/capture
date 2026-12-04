using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace CaptureZoo;

internal sealed class CaptureOverlay : Form
{
    private const int DragThreshold = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    private delegate bool EnumWindowsCallback(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rectangle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maximumCount);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20;
    private const int DwmwaCloaked = 14;
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);

    private const int VkLButton = 0x01;
    private static bool LeftButtonPhysicallyDown => (GetAsyncKeyState(VkLButton) & 0x8000) != 0;

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpShowWindow = 0x0040;

    private readonly Bitmap _desktop;
    private readonly Rectangle _virtualScreen;
    private readonly System.Windows.Forms.Timer _singleClickTimer;
    private readonly System.Windows.Forms.Timer _upReCheckTimer;
    private Point? _deferredUpLocation;
    private int _deferredUpTicks;
    private Point? _start;
    private Point _pendingClickLocation;
    private Rectangle _pendingClickWindow;
    private string _pendingClickWindowTitle = string.Empty;
    private Rectangle _selection;
    private bool _finished;
    private Rectangle _hoveredWindow;
    private string _hoveredWindowTitle = string.Empty;
    private List<(Rectangle Bounds,string Title)>? _windowCandidates;

    public Bitmap? SelectedImage { get; private set; }
    public Rectangle SelectedBoundsInVirtualScreen => new(_selection.X + _virtualScreen.Left, _selection.Y + _virtualScreen.Top, _selection.Width, _selection.Height);

    public CaptureOverlay(Bitmap desktop)
    {
        _desktop = desktop;
        _virtualScreen = SystemInformation.VirtualScreen;
        Text = UiLanguage.T("CaptureZoo - 範囲選択");
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = _virtualScreen;
        TopMost = true;
        DoubleBuffered = true;
        ShowInTaskbar = true;
        Cursor = Cursors.Cross;
        KeyPreview = true;
        BackColor = Color.Black;

        _singleClickTimer = new System.Windows.Forms.Timer { Interval = SystemInformation.DoubleClickTime };
        _singleClickTimer.Tick += (_, _) => CompletePendingSingleClick();

        _upReCheckTimer = new System.Windows.Forms.Timer { Interval = 40 };
        _upReCheckTimer.Tick += (_, _) => ReCheckDeferredUp();
    }

    protected override void OnShown(EventArgs e)
    {
        _windowCandidates=ReadWindowCandidates();
        base.OnShown(e);
        // F10 から起動しても、全モニター上の全アプリより手前へ確実に表示する。
        SetWindowPos(Handle, HwndTopmost, _virtualScreen.Left, _virtualScreen.Top, _virtualScreen.Width, _virtualScreen.Height, SwpShowWindow);
        TopMost = true;
        BringToFront();
        Activate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(_desktop, 0, 0);
        using var dim = new SolidBrush(Color.FromArgb(115, Color.Black));
        e.Graphics.FillRectangle(dim, ClientRectangle);

        var isFreeSelection = _selection.Width > 1 && _selection.Height > 1;
        var bounds = isFreeSelection ? _selection : _hoveredWindow;
        if (bounds.Width <= 1 || bounds.Height <= 1) return;

        e.Graphics.DrawImage(_desktop, bounds, bounds, GraphicsUnit.Pixel);
        using var pen = new Pen(isFreeSelection ? Color.DeepPink : Color.FromArgb(84, 216, 255), 2)
        {
            DashStyle = isFreeSelection ? DashStyle.Solid : DashStyle.Dash
        };
        e.Graphics.DrawRectangle(pen, bounds);

        var description = isFreeSelection
            ? $"{bounds.Width} × {bounds.Height}"
            : string.IsNullOrWhiteSpace(_hoveredWindowTitle)
                ? UiLanguage.F("ウィンドウ  {0} × {1}",bounds.Width,bounds.Height)
                : $"{_hoveredWindowTitle}  {bounds.Width} × {bounds.Height}";
        DrawLabel(e.Graphics, bounds, description);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;

        // 保留中の MouseUp の直後に来た押しはチャタリング。保留を破棄し、ドラッグを続ける。
        if (_deferredUpLocation is not null)
        {
            _upReCheckTimer.Stop();
            _deferredUpLocation = null;
            AppLog.Info("Overlay mouse up resolved as chatter (re-press followed).");
        }

        // 単クリックを保留している間のもう一度のクリックは、キャプチャではなく
        // 選択オーバーレイのキャンセルとして扱う。
        if (_singleClickTimer.Enabled && IsWithinDoubleClickArea(e.Location, _pendingClickLocation))
        {
            _singleClickTimer.Stop();
            _start = null;
            _selection = Rectangle.Empty;
            _finished = true;
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }

        // ドラッグ中の追加の押し (チャタリング等) で開始点を動かさない。
        if (_start is not null) return;

        _start = e.Location;
        _selection = Rectangle.Empty;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var previousSelection=_selection;var previousWindow=_hoveredWindow;var previousTitle=_hoveredWindowTitle;
        if (_start is not null)
        {
            var dragBounds = Normalize(_start.Value, e.Location);
            if (dragBounds.Width >= DragThreshold || dragBounds.Height >= DragThreshold)
                _selection = dragBounds;
        }
        else
        {
            UpdateHoveredWindow(e.Location);
        }
        if(previousSelection!=_selection||previousWindow!=_hoveredWindow||previousTitle!=_hoveredWindowTitle)Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || _start is null) return;

        // 物理ボタンがまだ下りていると読める場合は、チャタリングの誤検出か
        // 状態読みの遅れかを見分けるため、その場で確定も破棄もせず短時間だけ保留する。
        // (1.0.20 ではここで無言で捨てており、クリック選択が落ちたりドラッグが消えたりした。)
        if (LeftButtonPhysicallyDown)
        {
            _deferredUpLocation = e.Location;
            _deferredUpTicks = 0;
            _upReCheckTimer.Stop();
            _upReCheckTimer.Start();
            AppLog.Info($"Overlay mouse up deferred (button still reads down) at {e.Location}.");
            return;
        }

        ProcessMouseUp(e.Location);
    }

    private void ReCheckDeferredUp()
    {
        if (_deferredUpLocation is null) { _upReCheckTimer.Stop(); return; }
        _deferredUpTicks++;
        if (!LeftButtonPhysicallyDown)
        {
            var location = _deferredUpLocation.Value;
            _deferredUpLocation = null;
            _upReCheckTimer.Stop();
            AppLog.Info($"Overlay mouse up confirmed after deferral at {location}.");
            if (_start is not null) ProcessMouseUp(location);
            return;
        }

        // 約250ms たってもボタンが下りたままなら、MouseUp は誤報として破棄しドラッグを続ける。
        if (_deferredUpTicks >= 6)
        {
            _deferredUpLocation = null;
            _upReCheckTimer.Stop();
            AppLog.Info("Overlay mouse up discarded (button remained down); drag continues.");
        }
    }

    private void ProcessMouseUp(Point location)
    {
        var dragBounds = Normalize(_start!.Value, location);
        _start = null;
        if (dragBounds.Width >= DragThreshold || dragBounds.Height >= DragThreshold)
        {
            _selection = dragBounds;
            AppLog.Info($"Selection by drag: {_selection}.");
            CompleteSelection();
            return;
        }

        UpdateHoveredWindow(location);
        _pendingClickLocation = location;
        _pendingClickWindow = _hoveredWindow;
        _pendingClickWindowTitle = _hoveredWindowTitle;
        _singleClickTimer.Stop();
        _singleClickTimer.Start();
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_finished || _start is null || Capture) return;
        // キャプチャを奪われても、物理ボタンがまだ下りていれば取り直してドラッグを続ける。
        if (LeftButtonPhysicallyDown)
        {
            Capture = true;
            AppLog.Info("Overlay mouse capture lost during drag; re-acquired (button still down).");
            return;
        }

        // ボタンが上がっているのにキャプチャだけ失われた場合は、確定もキャンセルもせずドラッグ状態だけを解除する。
        _start = null;
        _selection = Rectangle.Empty;
        Invalidate();
        AppLog.Info("Overlay mouse capture lost; drag cleared.");
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            _finished = true;
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }

        return base.ProcessCmdKey(ref message, keyData);
    }

    private void UpdateHoveredWindow(Point overlayPoint)
    {
        var desktopPoint = new Point(overlayPoint.X + _virtualScreen.Left, overlayPoint.Y + _virtualScreen.Top);
        var candidate = FindTopLevelWindowAt(desktopPoint);
        _hoveredWindow = candidate.Bounds;
        _hoveredWindowTitle = candidate.Title;
    }

    private (Rectangle Bounds,string Title) FindTopLevelWindowAt(Point desktopPoint)
    {
        var local=new Point(desktopPoint.X-_virtualScreen.Left,desktopPoint.Y-_virtualScreen.Top);
        foreach(var window in _windowCandidates??=ReadWindowCandidates())if(window.Bounds.Contains(local))return window;
        return (Rectangle.Empty,string.Empty);
    }

    private List<(Rectangle Bounds,string Title)> ReadWindowCandidates()
    {
        var windows=new List<(Rectangle Bounds,string Title)>();
        // The captured desktop is frozen, so its window geometry is captured once too.
        EnumWindows((handle,_)=>{
            if(handle==Handle||!IsWindowVisible(handle)||!GetWindowRect(handle,out var native))return true;
            // クリックを透過するオーバーレイ (Mousetroke の描画窓など) と、実際には表示されていない
            // クローク中のシェル窓は、実ウィンドウのクリック選択を遮るため候補から外す。
            if((GetWindowLongPtr(handle,GwlExStyle).ToInt64()&WsExTransparent)!=0)return true;
            if(DwmGetWindowAttribute(handle,DwmwaCloaked,out var cloaked,sizeof(int))==0&&cloaked!=0)return true;
            var bounds=Rectangle.Intersect(new Rectangle(native.Left-_virtualScreen.Left,native.Top-_virtualScreen.Top,native.Right-native.Left,native.Bottom-native.Top),ClientRectangle);
            if(bounds.Width<4||bounds.Height<4)return true;
            var title=new StringBuilder(512);GetWindowText(handle,title,title.Capacity);windows.Add((bounds,title.ToString()));return true;
        },IntPtr.Zero);
        return windows;
    }

    private void CompleteSelection()
    {
        if (_selection.Width < 3 || _selection.Height < 3) { Invalidate(); return; }
        _finished = true;
        SelectedImage = new Bitmap(_selection.Width, _selection.Height);
        using var graphics = Graphics.FromImage(SelectedImage);
        graphics.DrawImage(_desktop, new Rectangle(0, 0, _selection.Width, _selection.Height), _selection, GraphicsUnit.Pixel);
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CompletePendingSingleClick()
    {
        _singleClickTimer.Stop();
        if (IsDisposed || Disposing) return;

        _hoveredWindow = _pendingClickWindow;
        _hoveredWindowTitle = _pendingClickWindowTitle;
        if (_pendingClickWindow.Width <= 1 || _pendingClickWindow.Height <= 1)
        {
            Invalidate();
            return;
        }

        _selection = _pendingClickWindow;
        AppLog.Info($"Selection by window click: '{_pendingClickWindowTitle}' {_selection}.");
        CompleteSelection();
    }

    private static bool IsWithinDoubleClickArea(Point current, Point original)
    {
        var size = SystemInformation.DoubleClickSize;
        return Math.Abs(current.X - original.X) <= size.Width / 2
            && Math.Abs(current.Y - original.Y) <= size.Height / 2;
    }

    private void DrawLabel(Graphics graphics, Rectangle bounds, string text)
    {
        var size = TextRenderer.MeasureText(text, Font);
        var top = Math.Max(0, bounds.Top - size.Height - 5);
        using var textBack = new SolidBrush(Color.FromArgb(230, 24, 24, 28));
        graphics.FillRectangle(textBack, bounds.Left, top, Math.Min(size.Width + 8, ClientSize.Width - bounds.Left), size.Height + 4);
        TextRenderer.DrawText(graphics, text, Font, new Point(bounds.Left + 4, top + 2), Color.White, TextFormatFlags.EndEllipsis);
    }

    protected override void Dispose(bool disposing)
    {
        if(disposing){_singleClickTimer.Stop();_singleClickTimer.Dispose();_upReCheckTimer.Stop();_upReCheckTimer.Dispose();SelectedImage?.Dispose();SelectedImage=null;}
        base.Dispose(disposing);
    }

    private static Rectangle Normalize(Point a, Point b) => Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
}
