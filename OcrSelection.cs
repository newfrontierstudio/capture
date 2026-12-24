using System.Runtime.InteropServices;
namespace CaptureZoo;
internal static class OcrSelection
{
 // Rust stage 4 (capture-core v5): selection geometry runs in
 // capture_core.dll on the OCR drag path. Managed code is the fallback only.
 static int _rustState; // 0=unprobed 1=available -1=unavailable
 internal static bool RustAvailable
 {
  get
  {
   if(_rustState==0)
   {
    try{_rustState=CaptureCoreVersion()>=5?1:-1;}
    catch(Exception e) when(e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException){_rustState=-1;}
    AppLog.Info(_rustState==1?"OcrSelection: Rust capture_core.dll active.":"OcrSelection: capture_core.dll unavailable, managed fallback.");
   }
   return _rustState==1;
  }
 }
 [DllImport("capture_core.dll",EntryPoint="capture_core_version",CallingConvention=CallingConvention.Cdecl)]
 static extern uint CaptureCoreVersion();
 [DllImport("capture_core.dll",EntryPoint="capture_ocr_bounds",CallingConvention=CallingConvention.Cdecl)]
 static extern int CaptureOcrBounds(int startX,int startY,int endX,int endY,int canvasW,int canvasH,int imageW,int imageH,int[] output);
 [DllImport("capture_core.dll",EntryPoint="capture_ocr_dragged",CallingConvention=CallingConvention.Cdecl)]
 static extern int CaptureOcrDragged(int startX,int startY,int endX,int endY);
 internal static Rectangle? Bounds(Point start,Point end,Size canvas,Size image)
 {
  if(RustAvailable)
  {
   var ltrb=new int[4];
   int rc=CaptureOcrBounds(start.X,start.Y,end.X,end.Y,canvas.Width,canvas.Height,image.Width,image.Height,ltrb);
   if(rc==1)return Rectangle.FromLTRB(ltrb[0],ltrb[1],ltrb[2],ltrb[3]);
   if(rc==0)return null;
  }
  return BoundsManaged(start,end,canvas,image);
 }
 static Rectangle? BoundsManaged(Point start,Point end,Size canvas,Size image)
 {
  if(canvas.Width<=0||canvas.Height<=0||image.Width<=0||image.Height<=0)return null;
  float scale=Math.Min((float)canvas.Width/image.Width,(float)canvas.Height/image.Height),x=(canvas.Width-image.Width*scale)/2,y=(canvas.Height-image.Height*scale)/2;
  if(!new RectangleF(x,y,image.Width*scale,image.Height*scale).Contains(start))return null;
  float X(int v)=>Math.Clamp((v-x)/scale,0,image.Width);float Y(int v)=>Math.Clamp((v-y)/scale,0,image.Height);
  int left=(int)Math.Floor(Math.Min(X(start.X),X(end.X))),top=(int)Math.Floor(Math.Min(Y(start.Y),Y(end.Y))),right=(int)Math.Ceiling(Math.Max(X(start.X),X(end.X))),bottom=(int)Math.Ceiling(Math.Max(Y(start.Y),Y(end.Y)));
  var result=Rectangle.Intersect(new Rectangle(Point.Empty,image),Rectangle.FromLTRB(left,top,right,bottom));return result.Width>0&&result.Height>0?result:null;
 }
 internal static bool Dragged(Point start,Point end)=>RustAvailable?CaptureOcrDragged(start.X,start.Y,end.X,end.Y)!=0:Math.Abs(end.X-start.X)>=4||Math.Abs(end.Y-start.Y)>=4;
}
