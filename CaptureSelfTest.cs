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
