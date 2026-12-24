using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CaptureZoo;

internal sealed class EditorForm : Form
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int valueSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private bool _formActive = true;
    internal Func<MouseButtons, bool>? ButtonStateOverride;

    private bool IsPhysicallyDown(MouseButtons button)
    {
        if (ButtonStateOverride is { } check) return check(button);
        var virtualKey = button == MouseButtons.Left ? 0x01 : button == MouseButtons.Right ? 0x02 : 0x04;
        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // COLORREF uses BGR; #272A2E becomes 0x002E2A27.
        const int captionColor = 0x002E2A27;
        const int textColor = 0x00FFFFFF;
        int darkMode = 1;
        try
        {
            DwmSetWindowAttribute(Handle, 20, ref darkMode, sizeof(int));
            int caption = captionColor;
            int text = textColor;
            DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // Button の DoubleClick は環境によって通知されないため、Windows メッセージを直接拾う。
    private sealed class EditorOptionButton : Button
    {
        public event EventHandler? OptionDoubleClick;

        protected override void WndProc(ref Message m)
        {
            const int WmLButtonDblClk = 0x0203;
            var isDoubleClick = m.Msg == WmLButtonDblClk;
            base.WndProc(ref m);
            if (isDoubleClick)
                OptionDoubleClick?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class OutlineWidthSlider : Control
    {
        private int value;
        private bool dragging;
        internal event EventHandler? ValueChanged;
        internal OutlineWidthSlider(int initial){value=Math.Clamp(initial,1,24);Size=new Size(106,30);TabStop=true;SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);}
        internal int Value=>value;
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(39,42,46));e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using var track=new Pen(Color.FromArgb(76,82,88),6){StartCap=LineCap.Round,EndCap=LineCap.Round};e.Graphics.DrawLine(track,9,15,Width-10,15);
            int x=9+(int)Math.Round((Width-19)*(value-1)/23d);using var active=new Pen(Color.FromArgb(84,216,255),6){StartCap=LineCap.Round,EndCap=LineCap.Round};e.Graphics.DrawLine(active,9,15,x,15);
            using var knob=new SolidBrush(Color.FromArgb(220,224,227));e.Graphics.FillEllipse(knob,x-6,9,12,12);
            if(dragging)TextRenderer.DrawText(e.Graphics,$"{value/2f:0.0} px",Font,new Rectangle(0,0,Width,17),Color.FromArgb(220,224,227),TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPadding);
        }
        private void SetFromX(int x){int next=Math.Clamp((int)Math.Round((x-9)*23d/Math.Max(1,Width-19))+1,1,24);if(next==value)return;value=next;Invalidate();ValueChanged?.Invoke(this,EventArgs.Empty);}
        protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button!=MouseButtons.Left)return;Focus();dragging=true;Capture=true;SetFromX(e.X);Invalidate();}
        protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);if(dragging)SetFromX(e.X);}
        protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);dragging=false;Capture=false;Invalidate();}
        protected override bool IsInputKey(Keys keyData)=>keyData is Keys.Left or Keys.Right||base.IsInputKey(keyData);
        protected override void OnKeyDown(KeyEventArgs e){base.OnKeyDown(e);int next=value+(e.KeyCode==Keys.Right?1:e.KeyCode==Keys.Left?-1:0);if(next==value)return;value=Math.Clamp(next,1,24);Invalidate();ValueChanged?.Invoke(this,EventArgs.Empty);e.Handled=true;}
    }

    // PictureBox の DoubleClick は環境差があるため、Windows メッセージで確実に拾う。
    private sealed class CaptureCanvas : PictureBox
    {
        public event EventHandler? CanvasDoubleClick;
        internal Func<bool>? RenderGpu;
        bool printing,gpuPainted;
        public CaptureCanvas(){SetStyle(ControlStyles.OptimizedDoubleBuffer,false);}
        protected override void OnPaintBackground(PaintEventArgs e){if(printing||!gpuPainted)base.OnPaintBackground(e);}
        protected override void OnPaint(PaintEventArgs e){if(!printing&&RenderGpu?.Invoke()==true){gpuPainted=true;return;}gpuPainted=false;e.Graphics.Clear(BackColor);base.OnPaint(e);}

        protected override void WndProc(ref Message m)
        {
            if(m.Msg is 0x0317 or 0x0318){printing=true;try{base.WndProc(ref m);}finally{printing=false;}return;}
            const int WmLButtonDblClk = 0x0203;
            var isDoubleClick = m.Msg == WmLButtonDblClk;
            base.WndProc(ref m);
            if (isDoubleClick)
                CanvasDoubleClick?.Invoke(this, EventArgs.Empty);
        }
    }

    private const int SwatchSize = 30;
    private const int ToolbarHostBaseHeight = 52;
    private const int HistoryLimit = 10;

    // 表示倍率を保ち、キャプチャ画像を歪めない。
    private readonly CaptureCanvas _canvas = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    private readonly Bitmap _image;
    private readonly EditorPreferences _preferences;
    private readonly List<Button> _swatchButtons = new();
    private readonly List<Button> _brushSizeButtons = new();
    private readonly Panel _toolbarHost;
    private readonly Panel _toolbarViewport;
    private readonly Panel _ocrHost;
    private readonly FlowLayoutPanel _toolbar;
    private readonly ChromeHScrollBar _scrollBar;
    private readonly System.Windows.Forms.Timer _scrollBarTimer = new() { Interval = 120 };
    private int _toolbarScrollX;
    private int _thumbWidthPx;
    private long _scrollActivityTick;
    private Color _penColor;
    private int _penWidth;
    private Button? _outlineToggle;
    private Button? _outlineColorButton;
    private Button? _trpToggle;
    private readonly System.Windows.Forms.Timer _outlineSaveTimer=new(){Interval=300};
    private bool _choosingOutlineColor;
    private bool _pickingColor;
    private Button? _pickerButton;
    private Bitmap? _pendingStrokeSnapshot;
    private PointF? _last;
    private readonly SmoothStroke _smoothStroke=new();
    private readonly GpuCanvasRenderer _gpuRenderer=new();
    private readonly List<SmoothStroke.Segment> _strokeSegments=[];
    private long _gpuImageRevision;
    private int _gpuStrokeId;
    private Graphics? _strokeGraphics;
    private Pen? _strokePen;
    private readonly Action<Image> _initialCopy;
    private bool _initialCopyAttempted;
    private bool _strokeChanged;
    private readonly List<Bitmap> _undoHistory = new();
    private readonly List<Bitmap> _redoHistory = new();
    private bool _cancelled;
    private readonly ContextMenuStrip _canvasMenu=new();
    private bool _ocrSelecting;
    private Point _ocrOrigin,_ocrCurrent;
    private Rectangle? _ocrSelection;
    internal Action<Bitmap>? OcrRequestOverride;

    public Image? FinalImage { get; private set; }

    public EditorForm(Bitmap image, Action<Image>? initialCopy = null)
    {
        _image = new Bitmap(image);
        _initialCopy = initialCopy ?? ClipboardWriter.CopyForSharing;
        _preferences = EditorPreferences.Load();
        _penColor = Color.FromArgb(_preferences.PaletteColors[_preferences.SelectedPaletteIndex]);
        _penWidth = _preferences.BrushSizes[_preferences.SelectedBrushSizeIndex];
        Text = "Capture Ver."+Application.ProductVersion.Split('+')[0];
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        BackColor = Color.FromArgb(30, 31, 36);
        Font = new Font("Arial", 9F);
        KeyPreview = true;

        _toolbarHost = new Panel
        {
            Dock = DockStyle.Top,
            Height = ToolbarHostBaseHeight,
            BackColor = Color.FromArgb(39, 42, 46)
        };
        _toolbarViewport = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, AutoScroll = false };
        _ocrHost = new Panel { Dock = DockStyle.Right, Width = 80, BackColor = _toolbarHost.BackColor };
        _scrollBar = new ChromeHScrollBar();
        _scrollBar.ThumbMoved += OnThumbMoved;
        SizeToCapturedImage();

        _toolbar = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        for (var index = 0; index < _preferences.PaletteColors.Count; index++)
        {
            var currentIndex = index;
            var swatchColor = Color.FromArgb(_preferences.PaletteColors[index]);
            var swatch = new EditorOptionButton
            {
                Width = SwatchSize,
                Height = SwatchSize,
                BackColor = swatchColor,
                FlatStyle = FlatStyle.Flat,
                TabStop = false,
                Margin = new Padding(0, 0, 4, 0),
                Tag = index,
                AccessibleName = UiLanguage.F("色 {0}",index+1)
            };
            swatch.FlatAppearance.BorderColor = Color.White;
            swatch.FlatAppearance.BorderSize = 0;
            swatch.Paint+=(_,args)=>{if(currentIndex!=_preferences.OutlinePaletteIndex)return;using var outer=new Pen(OutlineColor,3);using var inner=new Pen(Color.White,1);args.Graphics.DrawRectangle(outer,1,1,swatch.Width-3,swatch.Height-3);args.Graphics.DrawRectangle(inner,4,4,swatch.Width-9,swatch.Height-9);};
            swatch.Click += (_, _) => {if(_choosingOutlineColor){_preferences.OutlinePaletteIndex=currentIndex;_choosingOutlineColor=false;UpdateOutlineControls();_preferences.Save();}else SelectColor(currentIndex);};
            swatch.OptionDoubleClick += (_, _) => EditColor(currentIndex);
            swatch.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) EditColor(currentIndex); };
            _swatchButtons.Add(swatch);
            _toolbar.Controls.Add(swatch);
        }
        HighlightSelected();
        // Colour picker (eyedropper): one click freezes the screen (editor
        // included) and the next click takes that pixel colour into the
        // selected palette slot. The old silent toggle-then-click-image
        // two-step read as "not working" and could not pick outside the image.
        _pickerButton=new Button{Name="ToolbarEyedropperButton",Width=36,Height=SwatchSize,BackColor=Color.FromArgb(39,42,46),FlatStyle=FlatStyle.Flat,TabStop=false,Margin=new Padding(6,0,0,0),AccessibleName=UiLanguage.T("スポイト")};
        _pickerButton.FlatAppearance.BorderColor=Color.White;_pickerButton.FlatAppearance.BorderSize=0;
        _pickerButton.Paint+=(_,args)=>ColorPickerDialog.DrawPipette(args.Graphics,new Rectangle(6,4,24,24),_pickingColor?Color.FromArgb(84,216,255):Color.White,_penColor);
        _pickerButton.Click+=(_,_)=>PickColorFromScreen();
        _toolbar.Controls.Add(_pickerButton);

        var brushSizeHost = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(16, 0, 0, 0)
        };
        for (var index = 0; index < _preferences.BrushSizes.Count; index++)
        {
            var currentIndex = index;
            var size = _preferences.BrushSizes[index];
            var button = new EditorOptionButton
            {
                Width = 48,
                Height = SwatchSize,
                Text = size.ToString(),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(70, 73, 82),
                FlatStyle = FlatStyle.Flat,
                TabStop = false,
                Margin = new Padding(0, 0, 4, 0),
                Tag = index,
                AccessibleName = UiLanguage.F("ブラシサイズ {0}",size)
            };
            button.FlatAppearance.BorderColor = Color.White;
            button.FlatAppearance.BorderSize = 0;
            // 押下時に選択することで、標準 Button の Click 通知に依存せず即時に切り替える。
            button.MouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Left) SelectBrushSize(currentIndex);
            };
            button.OptionDoubleClick += (_, _) => EditBrushSize(currentIndex);
            _brushSizeButtons.Add(button);
            brushSizeHost.Controls.Add(button);
        }
        _toolbar.Controls.Add(brushSizeHost);
        var outlineHost=new FlowLayoutPanel{AutoSize=true,WrapContents=false,Margin=new Padding(10,0,0,0)};
        _outlineToggle=new Button{Width=36,Height=SwatchSize,BackColor=Color.FromArgb(39,42,46),FlatStyle=FlatStyle.Flat,TabStop=false,AccessibleName="Outline off"};
        _outlineToggle.Paint+=(_,args)=>{args.Graphics.SmoothingMode=SmoothingMode.AntiAlias;using var edge=new Pen(OutlineColor,3);args.Graphics.DrawEllipse(edge,6,3,23,23);if(!_preferences.OutlineEnabled){using var slash=new Pen(Color.FromArgb(220,224,227),2);args.Graphics.DrawLine(slash,5,26,30,3);}};
        _outlineToggle.Click+=(_,_)=>{_preferences.OutlineEnabled=!_preferences.OutlineEnabled;UpdateOutlineControls();_preferences.Save();};
        _outlineColorButton=new Button{Width=32,Height=SwatchSize,BackColor=Color.FromArgb(39,42,46),FlatStyle=FlatStyle.Flat,TabStop=false,AccessibleName="Pick outline color from palette"};
        _outlineColorButton.Paint+=(_,args)=>{args.Graphics.SmoothingMode=SmoothingMode.AntiAlias;using var fill=new SolidBrush(OutlineColor);args.Graphics.FillEllipse(fill,4,3,23,23);using var edge=new Pen(_choosingOutlineColor?Color.White:Color.FromArgb(76,82,88),_choosingOutlineColor?2:1);args.Graphics.DrawEllipse(edge,4,3,23,23);};
        _outlineColorButton.Click+=(_,_)=>{_choosingOutlineColor=true;UpdateOutlineControls();};
        var outlineWidth=new OutlineWidthSlider(_preferences.OutlineHalfPixels){AccessibleName="Outline width"};
        outlineWidth.ValueChanged+=(_,_)=>{_preferences.OutlineHalfPixels=outlineWidth.Value;_outlineSaveTimer.Stop();_outlineSaveTimer.Start();};
        _outlineSaveTimer.Tick+=(_,_)=>{_outlineSaveTimer.Stop();_preferences.Save();};
        outlineHost.Controls.AddRange([_outlineToggle,_outlineColorButton,outlineWidth]);_toolbar.Controls.Add(outlineHost);UpdateOutlineControls();
        _trpToggle=new Button{Text="TRP",Width=48,Height=SwatchSize,ForeColor=Color.White,BackColor=Color.FromArgb(70,73,82),FlatStyle=FlatStyle.Flat,TabStop=false,Margin=new Padding(10,0,0,0),AccessibleName="TRP off"};
        _trpToggle.FlatAppearance.BorderColor=Color.White;_trpToggle.FlatAppearance.BorderSize=0;
        _trpToggle.Click+=(_,_)=>{_preferences.TrpEnabled=!_preferences.TrpEnabled;UpdateTrpButton();_preferences.Save();};
        _toolbar.Controls.Add(_trpToggle);UpdateTrpButton();
        var ocr=new Button{Text="OCR",Width=72,Height=SwatchSize,ForeColor=Color.White,BackColor=Color.FromArgb(70,73,82),FlatStyle=FlatStyle.Flat,Padding=new Padding(4,0,4,0),Location=new Point(4,8),AccessibleName=UiLanguage.T("文字を読み取る（OCR）")};ocr.Click+=(_,_)=>ReadText();_ocrHost.Controls.Add(ocr);
        _canvasMenu.Items.Add("Copy",null,(_,_)=>{FinishStroke(false);CopyCurrentImage();});_canvasMenu.Items.Add("OCR",null,(_,_)=>ReadText());var undoMenuItem=_canvasMenu.Items.Add("Undo",null,(_,_)=>RestoreUndo());var redoMenuItem=_canvasMenu.Items.Add("Redo",null,(_,_)=>RestoreRedo());_canvasMenu.Opening+=(_,_)=>{undoMenuItem.Enabled=_undoHistory.Count>0;redoMenuItem.Enabled=_redoHistory.Count>0;};_canvas.Disposed+=(_,_)=>_canvasMenu.Dispose();
        HighlightSelectedBrushSize();

        _toolbarViewport.Controls.Add(_toolbar);
        _toolbarViewport.Controls.Add(_scrollBar);
        _scrollBar.BringToFront();
        _toolbarHost.Controls.Add(_toolbarViewport);
        _toolbarHost.Controls.Add(_ocrHost);
        _ocrHost.BringToFront();

        Controls.Add(_canvas);
        Controls.Add(_toolbarHost);
        _canvas.Image = _image;
        _canvas.MouseDown += CanvasMouseDown;
        _canvas.MouseMove += CanvasMouseMove;
        _canvas.MouseUp += (sender, e) => { if(e.Button==MouseButtons.Right){FinishOcrSelection(e.Location);return;}if(e.Button==MouseButtons.Left)CanvasMouseMove(sender,e);EndStroke(); };
        _canvas.Paint += PaintStrokePreview;
        _canvas.Paint += PaintOcrSelection;
        _canvas.RenderGpu=()=>_gpuRenderer.Draw(_canvas.Handle,_canvas.ClientSize,_strokeChanged&&_undoHistory.Count>0?_undoHistory[^1]:_image,_gpuImageRevision,_gpuStrokeId,_strokeSegments,_smoothStroke.Preview,EffectivePenColor,_penWidth,_canvas.BackColor,_ocrSelection,_preferences.OutlineEnabled,EffectiveOutlineColor,OutlineWidth);
        Activated += (_, _) => _formActive = true;
        Deactivate += (_, _) => _formActive = false;
        _canvas.MouseCaptureChanged += (_, _) => { if (!_canvas.Capture) OnCanvasCaptureLost(); };
        _canvas.CanvasDoubleClick += (_, _) => CopyAndClose();

        _toolbarHost.Resize += (_, _) => CenterToolbar();
        _toolbarViewport.Resize += (_, _) => CenterToolbar();
        _toolbar.SizeChanged += (_, _) => CenterToolbar();
        Load += (_, _) => CenterToolbar();
        Shown += (_, _) => BeginInvoke(CenterToolbar);
        HookWheel(_toolbarHost);
        _scrollBarTimer.Tick += (_, _) => UpdateScrollBarVisibility();
        _scrollBarTimer.Start();
    }

    internal void ApplyLanguage(){UiLanguage.Apply(this);for(int i=0;i<_swatchButtons.Count;i++)_swatchButtons[i].AccessibleName=UiLanguage.F("色 {0}",i+1);for(int i=0;i<_brushSizeButtons.Count;i++)_brushSizeButtons[i].AccessibleName=UiLanguage.F("ブラシサイズ {0}",_preferences.BrushSizes[i]);foreach(ToolStripItem item in _canvasMenu.Items)UiLanguage.Apply(item);foreach(Form owned in OwnedForms)UiLanguage.Apply(owned);}
    private void ReadText(Rectangle? bounds=null){EndStroke();using var image=bounds is {} region?_image.Clone(region,System.Drawing.Imaging.PixelFormat.Format32bppArgb):new Bitmap(_image);if(OcrRequestOverride!=null){OcrRequestOverride(image);return;}using var dialog=new OcrDialog(image);dialog.ShowDialog(this);}
    // MouseCaptureChanged fires not only on a real button release but also when
    // capture is taken away for a moment (another control in this window, a
    // system transient) while the button is still held down. Ending the stroke
    // there breaks the line and forces a fresh press, so such a loss is treated
    // as temporary while the button that started the gesture is physically down
    // and this editor is still the active window: capture is taken back and the
    // gesture continues. A loss with the button up, or after this editor was
    // deactivated, is a real end and finishes the gesture exactly once.
    private void OnCanvasCaptureLost()
    {
        if (_formActive && !IsDisposed && !_canvas.IsDisposed)
        {
            if (_last is not null && IsPhysicallyDown(MouseButtons.Left)) { _canvas.Capture = true; if (_canvas.Capture) { AppLog.Info("Mouse capture lost mid-stroke; taken back because the left button is still down."); return; } }
            if (_ocrSelecting && IsPhysicallyDown(MouseButtons.Right)) { _canvas.Capture = true; if (_canvas.Capture) { AppLog.Info("Mouse capture lost during OCR selection; taken back because the right button is still down."); return; } }
        }
        CancelOcrSelection();
        EndStroke();
    }
    private void CancelOcrSelection(){if(!_ocrSelecting&&_ocrSelection==null)return;_ocrSelecting=false;_ocrSelection=null;_canvas.Invalidate();}
    private void FinishOcrSelection(Point end){if(!_ocrSelecting)return;var origin=_ocrOrigin;var region=OcrSelection.Bounds(origin,end,_canvas.ClientSize,_image.Size);bool drag=OcrSelection.Dragged(origin,end);CancelOcrSelection();_canvas.Capture=false;if(drag){if(region is {} rect&&rect.Width>=2&&rect.Height>=2)ReadText(rect);}else _canvasMenu.Show(_canvas,end);}
    private void PaintOcrSelection(object? sender,PaintEventArgs e){if(_ocrSelection is not {} rect)return;var box=_canvas.ClientRectangle;float scale=Math.Min((float)box.Width/_image.Width,(float)box.Height/_image.Height);var display=new RectangleF((box.Width-_image.Width*scale)/2+rect.Left*scale,(box.Height-_image.Height*scale)/2+rect.Top*scale,rect.Width*scale,rect.Height*scale);using var fill=new SolidBrush(Color.FromArgb(40,0,160,220));using var pen=new Pen(Color.FromArgb(0,140,210),1);e.Graphics.FillRectangle(fill,display);e.Graphics.DrawRectangle(pen,display.X,display.Y,display.Width,display.Height);}
    private void SelectColor(int index)
    {
        _penColor = Color.FromArgb(_preferences.PaletteColors[index]);
        _preferences.SelectedPaletteIndex = index;
        HighlightSelected();
        _preferences.Save();
    }

    private void EditColor(int index)
    {
        int original=_preferences.PaletteColors[index];Color originalPen=_penColor;
        bool committed=false;
        using var dialog = new ColorPickerDialog(Color.FromArgb(original));
        dialog.ColorChanged+=color=>{_swatchButtons[index].BackColor=color;if(_preferences.SelectedPaletteIndex==index)_penColor=color;HighlightSelected();};
        try{if(dialog.ShowDialog(this)!=DialogResult.OK)return;_preferences.PaletteColors[index]=dialog.SelectedColor.ToArgb();_swatchButtons[index].BackColor=dialog.SelectedColor;SelectColor(index);committed=true;}
        finally{if(!committed){_swatchButtons[index].BackColor=Color.FromArgb(original);_penColor=originalPen;HighlightSelected();}}
    }

    private void SelectBrushSize(int index)
    {
        _penWidth = _preferences.BrushSizes[index];
        _preferences.SelectedBrushSizeIndex = index;
        HighlightSelectedBrushSize();
        _preferences.Save();
    }

    private void EditBrushSize(int index)
    {
        var selected = PromptBrushSize(_preferences.BrushSizes[index]);
        if (selected is null) return;
        _preferences.BrushSizes[index] = selected.Value;
        _brushSizeButtons[index].Text = selected.Value.ToString();
        _brushSizeButtons[index].AccessibleName = UiLanguage.F("ブラシサイズ {0}",selected.Value);
        SelectBrushSize(index);
    }

    private int? PromptBrushSize(int currentSize)
    {
        using var dialog = new Form { Text = UiLanguage.T("ブラシサイズ"), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(300, 105), MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false };
        var input = new NumericUpDown { Minimum = 1, Maximum = 100, Value = currentSize, Location = new Point(18, 18), Width = 264 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(70, 61), Width = 80, Height = 31 };
        var cancel = new Button { Text = UiLanguage.T("キャンセル"), DialogResult = DialogResult.Cancel, Location = new Point(158, 61), Width = 100, Height = 31 };
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        dialog.Controls.AddRange([input, ok, cancel]);
        return dialog.ShowDialog(this) == DialogResult.OK ? (int)input.Value : null;
    }

    private void HighlightSelected()
    {
        foreach (var swatch in _swatchButtons)
        {
            var isSelected = swatch.BackColor == (_choosingOutlineColor?OutlineColor:_penColor);
            swatch.FlatAppearance.BorderSize = isSelected ? 2 : 0;
        }
    }
    private Color OutlineColor=>Color.FromArgb(_preferences.PaletteColors[_preferences.OutlinePaletteIndex]);
    // TRP オン時は、選択中の色を 50% の不透明度で描く（ペン本体と縁取りの両方）。
    private const int TrpAlpha=128;
    private Color EffectivePenColor=>_preferences.TrpEnabled?Color.FromArgb(TrpAlpha,_penColor):_penColor;
    private Color EffectiveOutlineColor=>_preferences.TrpEnabled?Color.FromArgb(TrpAlpha,OutlineColor):OutlineColor;
    private void UpdateTrpButton()
    {
        if(_trpToggle==null)return;
        var on=_preferences.TrpEnabled;
        _trpToggle.BackColor=on?Color.FromArgb(84,216,255):Color.FromArgb(70,73,82);
        _trpToggle.ForeColor=on?Color.FromArgb(30,31,36):Color.White;
        _trpToggle.AccessibleName=on?"TRP on":"TRP off";
    }
    private float OutlineWidth=>_preferences.OutlineHalfPixels/2f;
    private void UpdateOutlineControls()
    {
        if(_outlineToggle!=null){_outlineToggle.AccessibleName=_preferences.OutlineEnabled?"Outline on":"Outline off";_outlineToggle.Invalidate();}
        if(_outlineColorButton!=null){_outlineColorButton.AccessibleName=_choosingOutlineColor?"Choose outline color from palette":"Pick outline color from palette";_outlineColorButton.Invalidate();}
        HighlightSelected();foreach(var swatch in _swatchButtons)swatch.Invalidate();
    }

    private void HighlightSelectedBrushSize()
    {
        foreach (var button in _brushSizeButtons)
            button.FlatAppearance.BorderSize = button.Text == _penWidth.ToString() ? 2 : 0;
    }

    private void SizeToCapturedImage()
    {
        // キャンバスの表示領域を画像と同じ縦横比にして、Zoom 時の黒い余白をなくす。
        var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
        var maxCanvasWidth = Math.Max(1, workArea.Width - 80);
        var maxCanvasHeight = Math.Max(1, workArea.Height - _toolbarHost.Height - 100);
        var scale = Math.Min(1F, Math.Min((float)maxCanvasWidth / _image.Width, (float)maxCanvasHeight / _image.Height));
        var canvasWidth = Math.Max(1, (int)Math.Floor(_image.Width * scale));
        var canvasHeight = Math.Max(1, (int)Math.Floor(_image.Height * scale));
        ClientSize = new Size(canvasWidth, canvasHeight + _toolbarHost.Height);
    }

    private int MaxToolbarScroll() => Math.Max(0, _toolbar.Width - _toolbarViewport.ClientSize.Width);

    private void SetToolbarScroll(int value)
    {
        _toolbarScrollX = Math.Clamp(value, 0, MaxToolbarScroll());
        CenterToolbar();
    }

    private void OnThumbMoved(int thumbX)
    {
        var track = _toolbarViewport.ClientSize.Width - _thumbWidthPx;
        var max = MaxToolbarScroll();
        if (track <= 0 || max <= 0) return;
        SetToolbarScroll((int)((long)thumbX * max / track));
        _scrollActivityTick = Environment.TickCount64;
    }

    private void ToolbarMouseWheel(object? sender, MouseEventArgs e)
    {
        if (MaxToolbarScroll() <= 0) return;
        SetToolbarScroll(_toolbarScrollX - Math.Sign(e.Delta) * 48);
        _scrollActivityTick = Environment.TickCount64;
    }

    private void HookWheel(Control root)
    {
        root.MouseWheel += ToolbarMouseWheel;
        foreach (Control child in root.Controls) HookWheel(child);
    }

    private void UpdateScrollBarVisibility()
    {
        var show = MaxToolbarScroll() > 0
            && (_scrollBar.Dragging
                || _toolbarHost.ClientRectangle.Contains(_toolbarHost.PointToClient(Cursor.Position))
                || Environment.TickCount64 - _scrollActivityTick < 900);
        if (_scrollBar.Visible != show) _scrollBar.Visible = show;
    }

    private void LayoutScrollBar()
    {
        var width = _toolbarViewport.ClientSize.Width;
        var height = _toolbarViewport.ClientSize.Height;
        _scrollBar.Bounds = new Rectangle(0, height - ChromeHScrollBar.BarHeight, width, ChromeHScrollBar.BarHeight);
        var max = MaxToolbarScroll();
        if (max <= 0) { _thumbWidthPx = 0; _scrollBar.Visible = false; return; }
        _thumbWidthPx = Math.Max(28, (int)((long)width * width / Math.Max(1, _toolbar.Width)));
        var thumbX = (int)((long)_toolbarScrollX * (width - _thumbWidthPx) / max);
        _scrollBar.SetThumb(thumbX, _thumbWidthPx);
    }

    private void CenterToolbar()
    {
        var max = MaxToolbarScroll();
        _toolbarScrollX = Math.Clamp(_toolbarScrollX, 0, max);
        var x = max > 0 ? -_toolbarScrollX : Math.Max(0, (_toolbarViewport.Width - _toolbar.Width) / 2);
        _toolbar.Location = new Point(x, Math.Max(0, (_toolbarViewport.Height - _toolbar.Height) / 2));
        LayoutScrollBar();
    }

    protected override void WndProc(ref Message m)
    {
        const int WmSizing = 0x0214;
        if (m.Msg == WmSizing && m.LParam != IntPtr.Zero)
            KeepImageAspectRatio(m.WParam, m.LParam);
        base.WndProc(ref m);
    }

    private void KeepImageAspectRatio(IntPtr edge, IntPtr rectPointer)
    {
        const int Top = 3;
        const int Bottom = 6;
        var rect = Marshal.PtrToStructure<NativeRect>(rectPointer);
        var frameWidth = Width - ClientSize.Width;
        var frameHeight = Height - ClientSize.Height;
        var imageRatio = (float)_image.Width / _image.Height;
        var edgeValue = edge.ToInt32();

        if (edgeValue is Top or Bottom)
        {
            var canvasHeight = Math.Max(1, rect.Bottom - rect.Top - frameHeight - _toolbarHost.Height);
            var outerWidth = Math.Max(frameWidth + 1, (int)Math.Round(canvasHeight * imageRatio) + frameWidth);
            rect.Right = rect.Left + outerWidth;
        }
        else
        {
            var canvasWidth = Math.Max(1, rect.Right - rect.Left - frameWidth);
            var outerHeight = Math.Max(frameHeight + _toolbarHost.Height + 1, (int)Math.Round(canvasWidth / imageRatio) + _toolbarHost.Height + frameHeight);
            rect.Bottom = rect.Top + outerHeight;
        }
        Marshal.StructureToPtr(rect, rectPointer, false);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if(keyData==Keys.Escape&&_pickingColor){SetPickingColor(false);return true;}
        if(keyData==Keys.Escape&&_ocrSelecting){CancelOcrSelection();_canvas.Capture=false;return true;}
        if(keyData==(Keys.Control|Keys.Shift|Keys.O)){CancelOcrSelection();_canvas.Capture=false;ReadText();return true;}
        if (keyData == (Keys.Control | Keys.Z))
        {
            RestoreUndo();
            return true;
        }
        if (keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z))
        {
            RestoreRedo();
            return true;
        }
        if (keyData == Keys.Escape)
        {
            // 編集結果は追加コピーしない。開いた時点の画像はコピー済み。
            FinishStroke(false);
            _cancelled = true;
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // フォーカスを持つ子コントロールが Ctrl+Z を入力キーとして扱っても取り消せるようにする。
        if (e.Control && e.KeyCode == Keys.Z)
        {
            if (e.Shift) RestoreRedo();
            else RestoreUndo();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.Y)
        {
            RestoreRedo();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyDown(e);
    }

    internal void CancelCapture(){FinishStroke(false);_cancelled=true;DialogResult=DialogResult.Cancel;Close();}
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing must not replace another editor's clipboard image.
        FinishStroke(false);_outlineSaveTimer.Stop();_preferences.Save();_outlineSaveTimer.Dispose();
        base.OnFormClosing(e);
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        ClearHistory(_undoHistory);
        ClearHistory(_redoHistory);
        base.OnFormClosed(e);
    }
    private void CopyAndClose()
    {
        if (_cancelled || IsDisposed) return;
        FinishStroke(false);CopyCurrentImage();Close();
    }

    private void SetPickingColor(bool on){_pickingColor=on;_canvas.Cursor=on?Cursors.Cross:Cursors.Default;_pickerButton?.Invalidate();_pickerButton?.Update();}
    private void PickColorFromScreen()
    {
        if(_pickingColor)return;
        SetPickingColor(true);
        try{if(ColorPickerDialog.TryPickFromScreen(this,false,out var picked))ApplyPickedColor(picked);}
        finally{SetPickingColor(false);}
    }
    internal void ApplyPickedColor(Color picked)
    {
        picked=Color.FromArgb(255,picked);
        int index=_preferences.SelectedPaletteIndex;
        _preferences.PaletteColors[index]=picked.ToArgb();
        _swatchButtons[index].BackColor=picked;
        SelectColor(index);
        _pickerButton?.Invalidate();
    }
    private void PickColorAt(Point location)
    {
        var point=ImagePoint(location);
        int x=Math.Clamp((int)Math.Round(point.X),0,_image.Width-1),y=Math.Clamp((int)Math.Round(point.Y),0,_image.Height-1);
        ApplyPickedColor(_image.GetPixel(x,y));
        SetPickingColor(false);
    }
    private void CanvasMouseDown(object? sender, MouseEventArgs e)
    {
        if(_pickingColor&&e.Button==MouseButtons.Left){PickColorAt(e.Location);return;}
        if(e.Button==MouseButtons.Right){EndStroke();_ocrOrigin=_ocrCurrent=e.Location;_ocrSelecting=true;_ocrSelection=null;_canvas.Capture=true;return;}
        if (e.Button != MouseButtons.Left) return;
        CancelOcrSelection();EndStroke();
        _last = ImagePoint(e.Location);
        var box=_canvas.ClientRectangle;float scale=Math.Max(.0001f,Math.Min((float)box.Width/_image.Width,(float)box.Height/_image.Height));
        _smoothStroke.ApproximationTolerance=2.25f/scale;
        _smoothStroke.Start(_last.Value);_strokeSegments.Clear();_gpuStrokeId++;
        _pendingStrokeSnapshot=new Bitmap(_image);
        _strokeGraphics=Graphics.FromImage(_image);_strokeGraphics.SmoothingMode=SmoothingMode.AntiAlias;_strokeGraphics.PixelOffsetMode=PixelOffsetMode.HighQuality;
        _strokePen=new Pen(EffectivePenColor,_penWidth){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
        _canvas.Capture=true;
    }

    private void CanvasMouseMove(object? sender, MouseEventArgs e)
    {
        if(_ocrSelecting){_ocrCurrent=e.Location;_ocrSelection=OcrSelection.Bounds(_ocrOrigin,_ocrCurrent,_canvas.ClientSize,_image.Size);_canvas.Invalidate();return;}
        if (_last is null || e.Button != MouseButtons.Left) return;
        var next = ImagePoint(e.Location);
        if(next==_last.Value)return;
        if(!_strokeChanged&&_pendingStrokeSnapshot!=null){PushHistory(_undoHistory,_pendingStrokeSnapshot);_pendingStrokeSnapshot=null;ClearHistory(_redoHistory);}
        var before=_smoothStroke.Preview;
        var committed=_smoothStroke.Add(next);if(committed.HasValue)_strokeSegments.Add(committed.Value);_last=next;_strokeChanged=true;
        RectangleF dirty=new(next,SizeF.Empty);
        foreach(var segment in new[]{before,committed,_smoothStroke.Preview})if(segment.HasValue)dirty=RectangleF.Union(dirty,segment.Value.Bounds);
        InvalidateStroke(dirty);
    }

    private void InvalidateStroke(RectangleF dirty)
    {
        var box=_canvas.ClientRectangle;float scale=Math.Min((float)box.Width/_image.Width,(float)box.Height/_image.Height);
        dirty.Inflate(_penWidth/2f+(_preferences.OutlineEnabled?OutlineWidth:0)+3,_penWidth/2f+(_preferences.OutlineEnabled?OutlineWidth:0)+3);
        var bounds=Rectangle.FromLTRB((int)Math.Floor((box.Width-_image.Width*scale)/2+dirty.Left*scale),(int)Math.Floor((box.Height-_image.Height*scale)/2+dirty.Top*scale),(int)Math.Ceiling((box.Width-_image.Width*scale)/2+dirty.Right*scale),(int)Math.Ceiling((box.Height-_image.Height*scale)/2+dirty.Bottom*scale));
        _canvas.Invalidate(Rectangle.Intersect(bounds,box));
    }
    private void PaintStrokePreview(object? sender,PaintEventArgs e)
    {
        if(_strokePen==null)return;
        var box=_canvas.ClientRectangle;float scale=Math.Min((float)box.Width/_image.Width,(float)box.Height/_image.Height);var state=e.Graphics.Save();
        try{e.Graphics.TranslateTransform((box.Width-_image.Width*scale)/2,(box.Height-_image.Height*scale)/2);e.Graphics.ScaleTransform(scale,scale);e.Graphics.SetClip(new Rectangle(0,0,_image.Width,_image.Height),CombineMode.Intersect);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;e.Graphics.PixelOffsetMode=PixelOffsetMode.HighQuality;using var path=ActiveStrokePath();DrawStroke(e.Graphics,path);}finally{e.Graphics.Restore(state);}
    }
    private void DrawStroke(Graphics graphics,GraphicsPath path)
    {
        if(path.PointCount==0||_strokePen==null)return;
        if(_preferences.OutlineEnabled){using var edge=new Pen(EffectiveOutlineColor,_penWidth+2*OutlineWidth){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};graphics.DrawPath(edge,path);}
        graphics.DrawPath(_strokePen,path);
    }

    private GraphicsPath ActiveStrokePath()
    {
        var path=new GraphicsPath();foreach(var s in _strokeSegments)path.AddBezier(s.Start,s.C1,s.C2,s.End);if(_smoothStroke.Preview is {} tail)path.AddBezier(tail.Start,tail.C1,tail.C2,tail.End);return path;
    }
    private void EndStroke() => FinishStroke(true);
    private void FinishStroke(bool copy)
    {
        bool changed=_strokeChanged;
        if(changed&&_strokeGraphics!=null&&_strokePen!=null){if(_last.HasValue&&_smoothStroke.Add(_last.Value,true) is {} final)_strokeSegments.Add(final);using var path=ActiveStrokePath();DrawStroke(_strokeGraphics,path);}
        _smoothStroke.Clear();_strokeSegments.Clear();_strokeChanged=false;_last=null;
        _strokePen?.Dispose();_strokePen=null;_strokeGraphics?.Dispose();_strokeGraphics=null;
        _pendingStrokeSnapshot?.Dispose();_pendingStrokeSnapshot=null;
        if(changed){_gpuImageRevision++;_canvas.Invalidate();}
        if(_canvas.Capture)_canvas.Capture=false;
        if(changed && copy) CopyCurrentImage();
    }
    private void CopyCurrentImage()
    {
        string warning=UiLanguage.T(" — コピー失敗（描画またはダブルクリックで再試行）");
        try{_initialCopy(_image);Text=Text.Replace(warning, "");}
        catch(Exception error){AppLog.Error(error);if(!Text.EndsWith(warning))Text+=warning;}
    }

    private PointF ImagePoint(Point point)
    {
        var box = _canvas.ClientRectangle;
        var scale = Math.Max(.0001f,Math.Min((float)box.Width / _image.Width, (float)box.Height / _image.Height));
        return new PointF(Math.Clamp((point.X-(box.Width-_image.Width*scale)/2)/scale,0,_image.Width-1f),Math.Clamp((point.Y-(box.Height-_image.Height*scale)/2)/scale,0,_image.Height-1f));
    }

    protected override void OnShown(EventArgs e)
    {
        if(!_initialCopyAttempted){_initialCopyAttempted=true;CopyCurrentImage();}
        base.OnShown(e);
    }

    private void RestoreUndo()
    {
        EndStroke();
        if (_undoHistory.Count == 0) return;
        PushHistory(_redoHistory, new Bitmap(_image));
        RestoreLast(_undoHistory);
    }

    private void RestoreRedo()
    {
        EndStroke();
        if (_redoHistory.Count == 0) return;
        PushHistory(_undoHistory, new Bitmap(_image));
        RestoreLast(_redoHistory);
    }

    private void RestoreLast(List<Bitmap> history)
    {
        var lastIndex = history.Count - 1;
        var snapshot = history[lastIndex];
        history.RemoveAt(lastIndex);
        using (var graphics = Graphics.FromImage(_image)) graphics.DrawImageUnscaled(snapshot, 0, 0);
        snapshot.Dispose();
        _gpuImageRevision++;_canvas.Invalidate();
        CopyCurrentImage();
    }

    private static void PushHistory(List<Bitmap> history, Bitmap snapshot)
    {
        history.Add(snapshot);
        if(history.Count<=HistoryLimit)return;
        history[0].Dispose();history.RemoveAt(0);
    }

    private static void ClearHistory(List<Bitmap> history)
    {
        foreach (var snapshot in history) snapshot.Dispose();
        history.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            FinishStroke(false);
            _scrollBarTimer.Dispose();
            _gpuRenderer.Dispose();
            ClearHistory(_undoHistory);
            ClearHistory(_redoHistory);
            _image.Dispose();
        }
        base.Dispose(disposing);
    }

    // Chrome 形式の横スクロールバー。細いオーバーレイ表示で、ホバー・ホイール・ドラッグのときだけ現れる。
    private sealed class ChromeHScrollBar : Control
    {
        internal const int BarHeight = 10;
        private int _thumbX;
        private int _thumbWidth;
        private int _dragOffset = -1;

        internal event Action<int>? ThumbMoved;
        internal bool Dragging => _dragOffset >= 0;

        internal ChromeHScrollBar()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(39, 42, 46);
            Visible = false;
        }

        internal void SetThumb(int x, int width)
        {
            if (x == _thumbX && width == _thumbWidth) return;
            _thumbX = x;
            _thumbWidth = width;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_thumbWidth <= 0) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new RectangleF(_thumbX + 1, 2, _thumbWidth - 2, BarHeight - 4);
            using var path = new GraphicsPath();
            path.AddArc(rect.Left, rect.Top, rect.Height, rect.Height, 90, 180);
            path.AddArc(rect.Right - rect.Height, rect.Top, rect.Height, rect.Height, 270, 180);
            path.CloseFigure();
            using var brush = new SolidBrush(Dragging ? Color.FromArgb(170, 175, 182) : Color.FromArgb(120, 125, 132));
            e.Graphics.FillPath(brush, path);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Capture = true;
            if (e.X >= _thumbX && e.X < _thumbX + _thumbWidth)
            {
                _dragOffset = e.X - _thumbX;
            }
            else
            {
                _dragOffset = _thumbWidth / 2;
                ThumbMoved?.Invoke(e.X - _dragOffset);
            }
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Dragging) ThumbMoved?.Invoke(e.X - _dragOffset);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _dragOffset = -1;
            Capture = false;
            Invalidate();
        }
    }
}
