using System.Reflection;
namespace CaptureZoo;

internal static class CaptureSelfTest
{
    private static unsafe void CheckBgraFallback()
    {
        // The crop occupies columns 1 and 2. Pixels outside it and row padding
        // must not make the all-black crop pass.
        uint[] source = [0x0000FF00u, 0xFF000000u, 0u, 0xFFFFFFFFu, 5u, 0u, 0xFF000000u, 9u];
        var crop = new Rectangle(11, 20, 2, 2);
        fixed (uint* pixels = source)
        {
            using var black = HdrDesktopCapture.CopyBgraRegion((nint)pixels, 16, crop, 10, 20);
            if (black is not null) throw new Exception("An all-black BGRA crop did not request GDI fallback.");

            source[6] = 0x00000001u;
            using var dark = HdrDesktopCapture.CopyBgraRegion((nint)pixels, 16, crop, 10, 20);
            if (dark is null || dark.GetPixel(1, 1).ToArgb() != Color.FromArgb(255, 0, 0, 1).ToArgb())
                throw new Exception("A visible dark BGRA pixel was lost or treated as black.");
        }
    }

    internal static int Run()
    {
        string? previous=EditorPreferences.TestPath;string root=Path.Combine(Environment.CurrentDirectory,"work","capture-source-check");Directory.CreateDirectory(root);EditorPreferences.TestPath=Path.Combine(root,"preferences-"+Guid.NewGuid().ToString("N")+".json");
        try{
            ApplicationConfiguration.Initialize();
            CheckBgraFallback();
            if(!HdrDesktopCapture.RustAvailable)throw new Exception("Rust capture_core.dll (HDR readback) is not active.");
            if(!ColorPickerDialog.RustColorAvailable)throw new Exception("Rust capture_core.dll (colour conversion) is not active.");
            if(!SmoothStroke.RustFilterAvailable)throw new Exception("Rust capture_core.dll (stroke filter) is not active.");
            if(!OcrSelection.RustAvailable)throw new Exception("Rust capture_core.dll (OCR selection) is not active.");
            if(OcrSelection.Bounds(new Point(100,0),new Point(700,600),new Size(800,600),new Size(400,400))!=new Rectangle(0,0,400,400))throw new Exception("Rust OCR bounds mismatch.");
            if(OcrSelection.Bounds(new Point(99,300),new Point(400,300),new Size(800,600),new Size(400,400))!=null)throw new Exception("Rust OCR bounds accepted a letterbox start.");
            if(OcrSelection.Dragged(new Point(10,10),new Point(13,10))||!OcrSelection.Dragged(new Point(10,10),new Point(14,10)))throw new Exception("Rust OCR dragged threshold mismatch.");
            {var stroke=new SmoothStroke();long t0=System.Diagnostics.Stopwatch.GetTimestamp();long ms=System.Diagnostics.Stopwatch.Frequency/1000;
             stroke.Start(new PointF(0,0),t0);
             if(stroke.Add(new PointF(0.4f,0),false,t0+10*ms)!=null)throw new Exception("Rust stroke filter accepted a sub-0.5px move.");
             stroke.Add(new PointF(10,0),false,t0+20*ms);
             var segment=stroke.Add(new PointF(10,10),false,t0+200*ms);
             if(segment==null||segment.Value.Start!=new PointF(0,0)||segment.Value.End!=new PointF(8,0))throw new Exception($"Rust stroke filter mismatch: {segment?.Start}..{segment?.End}.");}
            using(var picker=new ColorPickerDialog(Color.FromArgb(255,0,93))){
                if(picker.BackColor!=ColorPickerDialog.DarkBack)throw new Exception("Colour picker is not dark themed.");
                if(picker.SelectedColor.ToArgb()!=Color.FromArgb(255,0,93).ToArgb())throw new Exception("Colour picker lost FF005D.");
                if(ColorPickerDialog.FromHsv(338.1176,1,1).ToArgb()!=Color.FromArgb(255,0,93).ToArgb())throw new Exception("Rust HSV->RGB mismatch.");
                var eyedropper=picker.Controls.Find("EyedropperButton",true);
                if(eyedropper.Length!=1)throw new Exception("Eyedropper button missing in colour dialog.");
                var eyeButton=(Button)eyedropper[0];
                if(eyeButton.Height<54||eyeButton.Padding.Bottom<16||eyeButton.Height<eyeButton.Font.Height+eyeButton.Padding.Vertical)throw new Exception($"Eyedropper button text can clip: height={eyeButton.Height} font={eyeButton.Font.Height} padding={eyeButton.Padding}.");
                if(picker.ClientSize.Height<566)throw new Exception("Colour dialog is too short; right column clips the eyedropper button.");
                using var probe=new Bitmap(4,4);probe.SetPixel(2,1,Color.FromArgb(255,237,29,142));
                if(ColorPickerDialog.ColorAt(probe,new Point(2,1)).ToArgb()!=Color.FromArgb(255,237,29,142).ToArgb())throw new Exception("Eyedropper pixel pick mismatch.");
            }
            using var icon=AppIcon.Load();
            using var source=new Bitmap(160,100);
            using(var graphics=Graphics.FromImage(source))graphics.Clear(Color.White);
            using var editor=new EditorForm(source,_=>{});
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var image=(Bitmap)typeof(EditorForm).GetField("_image",flags)!.GetValue(editor)!;
            var undo=(List<Bitmap>)typeof(EditorForm).GetField("_undoHistory",flags)!.GetValue(editor)!;
            undo.Add(new Bitmap(image));image.SetPixel(30,30,Color.Black);
            typeof(EditorForm).GetMethod("RestoreUndo",flags)!.Invoke(editor,null);
            if(image.GetPixel(30,30).ToArgb()!=Color.White.ToArgb())throw new Exception("Undo did not restore the image");
            typeof(EditorForm).GetMethod("RestoreRedo",flags)!.Invoke(editor,null);
            if(image.GetPixel(30,30).ToArgb()!=Color.Black.ToArgb())throw new Exception("Redo did not restore the stroke");
            if(source.GetPixel(30,30).ToArgb()!=Color.White.ToArgb())throw new Exception("Editing changed the original image");
            if(!editor.Text.StartsWith("Capture Ver."))throw new Exception("Application branding mismatch");
            var toolbarPicker=editor.Controls.Find("ToolbarEyedropperButton",true);
            if(toolbarPicker.Length!=1)throw new Exception("Toolbar eyedropper button missing.");
            editor.ApplyPickedColor(Color.FromArgb(255,18,52,86));
            var pickedPrefs=(EditorPreferences)typeof(EditorForm).GetField("_preferences",flags)!.GetValue(editor)!;
            if(pickedPrefs.PaletteColors[pickedPrefs.SelectedPaletteIndex]!=Color.FromArgb(255,18,52,86).ToArgb())throw new Exception("Toolbar eyedropper did not apply the picked colour to the selected swatch.");
            var editorPreferences=(EditorPreferences)typeof(EditorForm).GetField("_preferences",flags)!.GetValue(editor)!;
            var effectivePenColor=typeof(EditorForm).GetProperty("EffectivePenColor",flags)!;
            editorPreferences.TrpEnabled=false;
            if(((Color)effectivePenColor.GetValue(editor)!).A!=255)throw new Exception("TRP off must keep pen strokes opaque");
            editorPreferences.TrpEnabled=true;
            if(((Color)effectivePenColor.GetValue(editor)!).A!=128)throw new Exception("TRP on must draw pen strokes at 50% opacity");
            editorPreferences.TrpEnabled=false;
            using(var recovery=new EditorForm(source,_=>{})){
                Exception? failure=null;
                recovery.Shown+=(_,_)=>recovery.BeginInvoke((Action)(()=>{
                    try{
                        recovery.Location=new Point(-100000,-100000);recovery.WindowState=FormWindowState.Minimized;
                        if(!TrayApplicationContext.PresentCaptureWindow(recovery)||recovery.WindowState==FormWindowState.Minimized||!Screen.AllScreens.Any(s=>s.WorkingArea.IntersectsWith(recovery.Bounds)))throw new Exception("Hidden editor recovery failed");
                    }catch(Exception e){failure=e;}finally{recovery.CancelCapture();}
                }));
                if(recovery.ShowDialog()!=DialogResult.Cancel||recovery.FinalImage!=null)throw new Exception("Cancel must not confirm an image");
                if(failure!=null)throw failure;
            }
            using(var disposed=new Form()){disposed.Dispose();if(TrayApplicationContext.PresentCaptureWindow(disposed))throw new Exception("Disposed window must not be restored");}
            if(TrayApplicationContext.PresentCaptureWindow(null))throw new Exception("Missing window must not be restored");
            CaptureImprovementTests.Run(source,root);
            SmoothStrokeTests.Run(root);
            GpuDrawingTests.Run(root);
            Console.WriteLine("PASS: icon, editor initialization, undo, redo, source image isolation, initial-copy timing, pen-release copies, no copy on close, simultaneous editors, anti-aliased strokes and color preview. No screen capture or clipboard writes.");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}finally{EditorPreferences.TestPath=previous;}
    }
}
