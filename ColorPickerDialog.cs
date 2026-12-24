using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
namespace CaptureZoo;
// Independent HSV editor. No third-party UI source or assets.
internal sealed class ColorPickerDialog:Form
{
    internal Color SelectedColor{get;private set;}
    internal event Action<Color>? ColorChanged;
    readonly Color original;double hue,saturation,value;bool syncing;
    readonly NumericUpDown[] numbers=new NumericUpDown[6];
    readonly TextBox hex=new(){Width=145,AccessibleName="HEX",BackColor=Color.FromArgb(30,31,36),ForeColor=Color.White,BorderStyle=BorderStyle.FixedSingle};
    readonly Panel current=new(){Width=82,Height=48},previous=new(){Width=82,Height=48};
    readonly ColorSurface square,strip;
    // Dark theme matching the editor toolbar (39,42,46 / 30,31,36).
    internal static readonly Color DarkBack=Color.FromArgb(39,42,46);
    static readonly Color DarkField=Color.FromArgb(30,31,36);
    static readonly Color DarkButton=Color.FromArgb(70,73,82);
    // Rust colour conversion (capture_core v4); managed fallback if absent.
    [DllImport("capture_core.dll",CallingConvention=CallingConvention.Cdecl)] static extern uint capture_core_version();
    [DllImport("capture_core.dll",CallingConvention=CallingConvention.Cdecl)] static extern int capture_hsv_to_rgb(double h,double s,double v,byte[] rgb);
    [DllImport("capture_core.dll",CallingConvention=CallingConvention.Cdecl)] static extern int capture_rgb_to_hsv(byte r,byte g,byte b,double[] hsv);
    [DllImport("capture_core.dll",CallingConvention=CallingConvention.Cdecl)] static extern int capture_parse_hex24(byte[] text,int len,byte[] rgb);
    static readonly bool RustColor=ProbeRust();
    internal static bool RustColorAvailable=>RustColor;
    static bool ProbeRust(){try{return capture_core_version()>=4;}catch{return false;}}
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd,int attr,ref int value,int size);
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);try{int dark=1;DwmSetWindowAttribute(Handle,20,ref dark,sizeof(int));}catch{}}
    internal ColorPickerDialog(Color color)
    {
        original=color;Text=UiLanguage.T("ペンの色");ClientSize=new Size(720,566);MinimumSize=new Size(736,605);StartPosition=FormStartPosition.CenterParent;AutoScaleMode=AutoScaleMode.Dpi;BackColor=DarkBack;ForeColor=Color.White;ShowInTaskbar=false;MaximizeBox=false;MinimizeBox=false;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(20),ColumnCount=3,RowCount=2};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,42));layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,230));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,64));Controls.Add(layout);
        square=new ColorSurface(false,()=> (hue,saturation,value),SetHsv){Dock=DockStyle.Fill,Margin=new Padding(0,0,10,0),AccessibleName=UiLanguage.T("彩度と明るさ")};strip=new ColorSurface(true,()=> (hue,saturation,value),SetHsv){Dock=DockStyle.Fill,Margin=new Padding(0,0,14,0),AccessibleName=UiLanguage.T("色相")};layout.Controls.Add(square,0,0);layout.Controls.Add(strip,1,0);
        var fields=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoScroll=false,Margin=Padding.Empty};layout.Controls.Add(fields,2,0);
        var swatches=new FlowLayoutPanel{AutoSize=true};var newer=new FlowLayoutPanel{AutoSize=true,FlowDirection=FlowDirection.TopDown};newer.Controls.Add(new Label{Text=UiLanguage.T("新しい色"),AutoSize=true,ForeColor=Color.White,BackColor=Color.Transparent});newer.Controls.Add(current);var older=new FlowLayoutPanel{AutoSize=true,FlowDirection=FlowDirection.TopDown};older.Controls.Add(new Label{Text=UiLanguage.T("元の色"),AutoSize=true,ForeColor=Color.White,BackColor=Color.Transparent});older.Controls.Add(previous);previous.BackColor=color;previous.Cursor=Cursors.Hand;previous.Click+=(_,_)=>SetColor(original);swatches.Controls.AddRange([newer,older]);fields.Controls.Add(swatches);
        string[] labels=["H","S","B","R","G","B"];
        for(int i=0;i<6;i++){int index=i;var row=new FlowLayoutPanel{AutoSize=true,Margin=new Padding(0,2,0,0)};var number=new NumericUpDown{Width=118,BackColor=DarkField,ForeColor=Color.White,BorderStyle=BorderStyle.FixedSingle,Maximum=i==0?360:i<3?100:255,DecimalPlaces=i<3?1:0,AccessibleName=new[]{"Hue","Saturation","Brightness","Red","Green","Blue"}[i]};numbers[i]=number;row.Controls.Add(new Label{Text=labels[i]+(i==0?" °":i<3?" %":""),Width=45,Height=25,TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.White,BackColor=Color.Transparent});row.Controls.Add(number);fields.Controls.Add(row);number.ValueChanged+=(_,_)=>{if(syncing)return;if(index<3)SetHsv((double)numbers[0].Value,(double)numbers[1].Value/100,(double)numbers[2].Value/100);else SetColor(Color.FromArgb((int)numbers[3].Value,(int)numbers[4].Value,(int)numbers[5].Value));};}
        var hexRow=new FlowLayoutPanel{AutoSize=true};hexRow.Controls.Add(new Label{Text="#",Width=20,ForeColor=Color.White,BackColor=Color.Transparent});hexRow.Controls.Add(hex);fields.Controls.Add(hexRow);hex.TextChanged+=(_,_)=>{if(syncing)return;if(TryHex(out var chosen)){hex.BackColor=DarkField;SetColor(chosen,false);}else hex.BackColor=Color.FromArgb(90,35,45);};
        // Eyedropper inside the dialog (toolbar picker alone was not found):
        // freeze the screen, click any pixel, return here with that colour.
        var eyedropper=new Button{Name="EyedropperButton",Text=UiLanguage.T("スポイト"),AccessibleName=UiLanguage.T("スポイト"),AutoSize=true,Width=196,Height=54,MinimumSize=new Size(196,54),FlatStyle=FlatStyle.Flat,BackColor=DarkButton,ForeColor=Color.White,Padding=new Padding(38,12,14,16),Margin=new Padding(0,14,0,0),TextAlign=ContentAlignment.MiddleCenter};
        eyedropper.FlatAppearance.BorderSize=0;
        eyedropper.Paint+=(_,args)=>DrawPipette(args.Graphics,new Rectangle(14,Math.Max(4,(eyedropper.Height-22)/2),22,22),Color.White,SelectedColor);
        eyedropper.Click+=(_,_)=>PickFromScreen();
        fields.Controls.Add(eyedropper);
        fields.Controls.Add(new Label{Text=UiLanguage.T("画面をクリックして色を取る"),AutoSize=true,ForeColor=Color.FromArgb(180,184,192),BackColor=Color.Transparent,Margin=new Padding(0,8,0,0),Padding=new Padding(0,0,0,10)});
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(0,10,0,0)};layout.Controls.Add(buttons,0,1);layout.SetColumnSpan(buttons,3);var cancel=new Button{Text=UiLanguage.T("キャンセル"),AutoSize=true,DialogResult=DialogResult.Cancel,FlatStyle=FlatStyle.Flat,BackColor=DarkButton,ForeColor=Color.White,Padding=new Padding(16,9,16,13)};cancel.FlatAppearance.BorderSize=0;var ok=new Button{Text=UiLanguage.T("適用"),AutoSize=true,FlatStyle=FlatStyle.Flat,BackColor=DarkButton,ForeColor=Color.White,Padding=new Padding(16,9,16,13)};ok.FlatAppearance.BorderSize=0;ok.Click+=(_,_)=>{if(!TryHex(out _)){hex.Focus();return;}DialogResult=DialogResult.OK;Close();};buttons.Controls.AddRange([cancel,ok]);AcceptButton=ok;CancelButton=cancel;SetColor(color);
    }
    internal static void DrawPipette(Graphics g,Rectangle box,Color line,Color fill)
    {
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using var pen=new Pen(line,2);
        // Diagonal pipette: bulb top-right, barrel to tip bottom-left.
        g.DrawLine(pen,box.Left+box.Width-3,box.Top+3,box.Left+box.Width-8,box.Top+8);
        g.DrawLine(pen,box.Left+box.Width-8,box.Top+3,box.Left+box.Width-3,box.Top+8);
        PointF[] barrel=[new(box.Left+box.Width-6,box.Top+6),new(box.Left+box.Width-11,box.Top+11),new(box.Left+3,box.Bottom-3),new(box.Left+1,box.Bottom-1),new(box.Left+6,box.Bottom-6)];
        g.DrawPolygon(pen,barrel);
        using var brush=new SolidBrush(fill);
        g.FillEllipse(brush,box.Left+2,box.Bottom-7,6,6);
    }
    internal static Color ColorAt(Bitmap image,Point point)=>Color.FromArgb(255,image.GetPixel(Math.Clamp(point.X,0,image.Width-1),Math.Clamp(point.Y,0,image.Height-1)));
    void PickFromScreen(){if(TryPickFromScreen(this,true,out var picked))SetColor(picked);}
    // Shared frozen-screen eyedropper. The dialog hides itself so it cannot
    // pick its own pixels; the editor stays visible so its image can be picked.
    internal static bool TryPickFromScreen(Form owner,bool hideOwner,out Color picked)
    {
        picked=Color.Empty;
        double opacity=owner.Opacity;
        try{
            if(hideOwner){owner.Opacity=0;Application.DoEvents();System.Threading.Thread.Sleep(70);}
            var bounds=SystemInformation.VirtualScreen;
            using var frozen=new Bitmap(bounds.Width,bounds.Height);
            using(var g=Graphics.FromImage(frozen))g.CopyFromScreen(bounds.Location,Point.Empty,bounds.Size);
            using var overlay=new EyedropperOverlay(frozen,bounds);
            if(overlay.ShowDialog(owner)==DialogResult.OK&&overlay.Picked is Color chosen){picked=chosen;return true;}
            return false;
        }catch{return false;}
        finally{if(hideOwner)owner.Opacity=opacity;owner.Activate();}
    }
    sealed class EyedropperOverlay:Form
    {
        readonly Bitmap image;Point cursor;bool moved;
        internal Color? Picked{get;private set;}
        internal EyedropperOverlay(Bitmap frozen,Rectangle bounds)
        {
            image=frozen;Bounds=bounds;FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;Cursor=Cursors.Cross;KeyPreview=true;DoubleBuffered=true;BackgroundImage=frozen;BackgroundImageLayout=ImageLayout.None;AccessibleName=UiLanguage.T("スポイト");
        }
        protected override void OnMouseMove(MouseEventArgs e){cursor=e.Location;moved=true;Invalidate();base.OnMouseMove(e);}
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if(e.Button==MouseButtons.Left){Picked=ColorAt(image,e.Location);DialogResult=DialogResult.OK;Close();}
            else if(e.Button==MouseButtons.Right){DialogResult=DialogResult.Cancel;Close();}
            base.OnMouseDown(e);
        }
        protected override void OnKeyDown(KeyEventArgs e){if(e.KeyCode==Keys.Escape){DialogResult=DialogResult.Cancel;Close();}base.OnKeyDown(e);}
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);if(!moved)return;
            var color=ColorAt(image,cursor);
            using var pen=new Pen(Color.White,1);
            e.Graphics.DrawLine(pen,cursor.X-14,cursor.Y,cursor.X+14,cursor.Y);
            e.Graphics.DrawLine(pen,cursor.X,cursor.Y-14,cursor.X,cursor.Y+14);
            string label=$"#{color.R:X2}{color.G:X2}{color.B:X2}";
            var size=e.Graphics.MeasureString(label,Font);
            int w=(int)size.Width+52,h=Math.Max(34,(int)size.Height+16);
            int x=cursor.X+20,y=cursor.Y+20;
            if(x+w>ClientSize.Width)x=cursor.X-w-20;
            if(y+h>ClientSize.Height)y=cursor.Y-h-20;
            var box=new Rectangle(x,y,w,h);
            using var back=new SolidBrush(Color.FromArgb(235,39,42,46));
            e.Graphics.FillRectangle(back,box);
            using var swatch=new SolidBrush(color);
            e.Graphics.FillRectangle(swatch,x+8,y+7,26,h-14);
            TextRenderer.DrawText(e.Graphics,label,Font,new Rectangle(x+42,y,w-46,h),Color.White,TextFormatFlags.VerticalCenter|TextFormatFlags.Left);
        }
    }
    bool TryHex(out Color color){string text=hex.Text.Trim();if(RustColor){var bytes=System.Text.Encoding.ASCII.GetBytes(text);var rgb=new byte[3];if(capture_parse_hex24(bytes,bytes.Length,rgb)==1){color=Color.FromArgb(255,rgb[0],rgb[1],rgb[2]);return true;}color=SelectedColor;return false;}string bare=text.TrimStart('#');bool valid=bare.Length==6&&int.TryParse(bare,System.Globalization.NumberStyles.HexNumber,null,out _);color=valid?Color.FromArgb(255,Color.FromArgb(Convert.ToInt32(bare,16))):SelectedColor;return valid;}
    internal void SetColor(Color color,bool updateHex=true){if(RustColor){var hsv=new double[3];capture_rgb_to_hsv(color.R,color.G,color.B,hsv);hue=hsv[0];saturation=hsv[1];value=hsv[2];}else{hue=color.GetHue();double max=Math.Max(color.R,Math.Max(color.G,color.B))/255d,min=Math.Min(color.R,Math.Min(color.G,color.B))/255d;saturation=max==0?0:(max-min)/max;value=max;}Publish(Color.FromArgb(255,color),updateHex);}
    void SetHsv(double h,double s,double v){hue=h;saturation=s;value=v;Publish(FromHsv(h,s,v),true);}
    internal static Color FromHsv(double h,double s,double v){if(RustColor){var bytes=new byte[3];if(capture_hsv_to_rgb(h,s,v,bytes)==1)return Color.FromArgb(255,bytes[0],bytes[1],bytes[2]);}h=(h%360+360)%360;double c=v*s,x=c*(1-Math.Abs(h/60%2-1)),m=v-c;var rgb=h switch{<60=>(c,x,0d),<120=>(x,c,0d),<180=>(0d,c,x),<240=>(0d,x,c),<300=>(x,0d,c),_=>(c,0d,x)};int Byte(double n)=>(int)Math.Clamp(Math.Round((n+m)*255),0,255);return Color.FromArgb(Byte(rgb.Item1),Byte(rgb.Item2),Byte(rgb.Item3));}
    void Publish(Color color,bool updateHex){SelectedColor=color;syncing=true;try{decimal[] vals=[(decimal)hue,(decimal)saturation*100,(decimal)value*100,color.R,color.G,color.B];for(int i=0;i<6;i++)numbers[i].Value=Math.Clamp(vals[i],numbers[i].Minimum,numbers[i].Maximum);if(updateHex)hex.Text=$"{color.R:X2}{color.G:X2}{color.B:X2}";current.BackColor=color;square.Invalidate();strip.Invalidate();}finally{syncing=false;}ColorChanged?.Invoke(color);}
    sealed class ColorSurface(bool hueStrip,Func<(double h,double s,double v)> read,Action<double,double,double> change):Control
    {
        public ColorSurface():this(false,()=> (0,0,0),(_,_,_)=>{}){}
        protected override void OnHandleCreated(EventArgs e){SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.UserPaint,true);base.OnHandleCreated(e);}
        protected override void OnPaint(PaintEventArgs e){var(h,s,v)=read();var bounds=ClientRectangle;if(bounds.Width<2||bounds.Height<2)return;if(hueStrip){using var gradient=new LinearGradientBrush(bounds,Color.Red,Color.Red,90);gradient.InterpolationColors=new ColorBlend{Colors=[Color.Red,Color.Yellow,Color.Lime,Color.Cyan,Color.Blue,Color.Magenta,Color.Red],Positions=[0,1/6f,2/6f,3/6f,4/6f,5/6f,1]};e.Graphics.FillRectangle(gradient,bounds);int y=(int)(h/360*(Height-1));e.Graphics.DrawRectangle(Pens.White,0,y-2,Width-1,4);e.Graphics.DrawLine(Pens.Black,0,y,Width,y);}else{using var color=new LinearGradientBrush(bounds,Color.White,FromHsv(h,1,1),0f);e.Graphics.FillRectangle(color,bounds);using var shade=new LinearGradientBrush(bounds,Color.Transparent,Color.Black,90);e.Graphics.FillRectangle(shade,bounds);int x=(int)(s*(Width-1)),y=(int)((1-v)*(Height-1));e.Graphics.DrawEllipse(Pens.Black,x-5,y-5,10,10);e.Graphics.DrawEllipse(Pens.White,x-4,y-4,8,8);}base.OnPaint(e);}
        void Pick(Point p){var(h,s,v)=read();if(hueStrip)h=360d*Math.Clamp(p.Y,0,Height-1)/Math.Max(1,Height-1);else{s=(double)Math.Clamp(p.X,0,Width-1)/Math.Max(1,Width-1);v=1-(double)Math.Clamp(p.Y,0,Height-1)/Math.Max(1,Height-1);}change(h,s,v);}
        protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button==MouseButtons.Left){Capture=true;Pick(e.Location);}}
        protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);if(Capture&&e.Button==MouseButtons.Left)Pick(e.Location);}
        protected override void OnMouseUp(MouseEventArgs e){if(Capture){Pick(e.Location);Capture=false;}base.OnMouseUp(e);}
        protected override void OnResize(EventArgs e){base.OnResize(e);Invalidate();}
    }
}
