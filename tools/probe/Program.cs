using System.IO;
using System.Diagnostics; using System.Runtime.InteropServices; using System.Windows.Automation; using System.Text;
static class P {
 [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] static extern void mouse_event(uint f,int x,int y,uint d,IntPtr e);
 [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);
 [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint t,ref GTI i);
 [StructLayout(LayoutKind.Sequential)] struct GTI{public int cb,fl;public IntPtr act,foc,cap,mo,ms,car;public int l,t,r,b;}
 [DllImport("user32.dll",SetLastError=true)] static extern bool OpenClipboard(IntPtr h);
 [DllImport("user32.dll")] static extern bool CloseClipboard();
 [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint f);
 [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr h);
 static void Click(int x,int y){SetCursorPos(x,y);Thread.Sleep(60);mouse_event(2,0,0,0,0);Thread.Sleep(40);mouse_event(4,0,0,0,0);Thread.Sleep(900);}
 static string Describe(){
  var t=Task.Run(()=>{var sw=Stopwatch.StartNew();try{var e=AutomationElement.FocusedElement;if(e==null)return "null";var c=e.Current;
   string v="none";if(e.TryGetCurrentPattern(ValuePattern.Pattern,out var o))v="ro="+((ValuePattern)o).Current.IsReadOnly;
   bool tp=e.TryGetCurrentPattern(TextPattern.Pattern,out _);var r=c.BoundingRectangle;
   return $"{c.ControlType.ProgrammaticName} fw={c.FrameworkId} cls={c.ClassName} name={c.Name} pw={c.IsPassword} en={c.IsEnabled} kf={c.IsKeyboardFocusable} value:{v} text={tp} rect={r} ms={sw.ElapsedMilliseconds}";}catch(Exception x){return "EX "+x.Message;}});
  var s=t.Wait(5000)?t.Result:"TIMEOUT";
  var fg=GetForegroundWindow();var g=new GTI{cb=Marshal.SizeOf<GTI>()};GetGUIThreadInfo(GetWindowThreadProcessId(fg,out var pid),ref g);
  string pn="?";try{pn=Process.GetProcessById((int)pid).ProcessName;}catch{}
  return $"[{pn} hwndFocus={g.foc:x} caret={g.car:x}] {s}";}
 static void Clip(){
  // クリップボード履歴ソフトの代わり：変化のたびに、少し遅れて開いて中身を読む
  foreach(int delay in new[]{0,5,15}){
   var ready=new ManualResetEvent(false);bool stop=false;
   var th=new Thread(()=>{var f=new L(()=>{if(stop)return;Thread.Sleep(delay);for(int i=0;i<20;i++){if(OpenClipboard(IntPtr.Zero)){GetClipboardData(13);Thread.Sleep(20);CloseClipboard();break;}Thread.Sleep(5);}});AddClipboardFormatListener(f.Handle);ready.Set();System.Windows.Forms.Application.Run();});
   th.IsBackground=true;th.SetApartmentState(ApartmentState.STA);th.Start();ready.WaitOne();
   int ngOld=0,ngNew=0,bad=0;string last="";long tOld=0,tNew=0;
   for(int i=0;i<15;i++){var s=Stopwatch.StartNew();try{System.Windows.Clipboard.SetDataObject("old"+i,true);}catch(Exception x){ngOld++;last=x.GetType().Name+" "+x.HResult.ToString("x");}tOld+=s.ElapsedMilliseconds;Thread.Sleep(80);}
   for(int i=0;i<15;i++){var s=Stopwatch.StartNew();var r=VoiceDock.Services.ClipboardText.TrySet("新しい"+i);if(r!=null){ngNew++;last=r;}tNew+=s.ElapsedMilliseconds;Thread.Sleep(80);
    try{if(System.Windows.Clipboard.GetText()!="新しい"+i)bad++;}catch{}}
   Console.WriteLine($"clip delay={delay} old NG={ngOld}/15 {tOld}ms  new NG={ngNew}/15 mismatch={bad} {tNew}ms {last}");stop=true;}
 }
 class L:System.Windows.Forms.NativeWindow{Action a;public L(Action x){a=x;CreateHandle(new System.Windows.Forms.CreateParams());}protected override void WndProc(ref System.Windows.Forms.Message m){if(m.Msg==0x31D)a();base.WndProc(ref m);}}
 [STAThread] static void Main(){
  Console.OutputEncoding=Encoding.UTF8;SetProcessDPIAware();Clip();
  var html=Path.Combine(Path.GetTempPath(),"p.html");
  string S(int y)=>$"style='position:absolute;left:40px;top:{y}px;width:300px;height:30px'";
  File.WriteAllText(html,$"<meta charset=utf-8><title>probe</title><body style='margin:0'><input {S(20)} aria-label=in><textarea {S(70)} aria-label=ta></textarea><div contenteditable=true {S(120)}><p>ce</p></div><div contenteditable=true role=textbox aria-multiline=true {S(170)}><p>cetb</p></div><input type=password {S(220)}><button {S(270)}>btn</button><p {S(320)}>paragraph</p><input readonly value=ro {S(370)}><div tabindex=0 {S(420)}>focusable div</div><iframe srcdoc=\"<body contenteditable style='margin:0'>frame</body>\" {S(470)}></iframe>");
  var edge=new[]{@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",@"C:\Program Files\Google\Chrome\Application\chrome.exe"};
  foreach(var exe in edge){ if(!File.Exists(exe)){Console.WriteLine("no "+exe);continue;}
   var dir=Path.Combine(Path.GetTempPath(),"prof"+Guid.NewGuid().ToString("N"));
   Process.Start(exe,$"--no-first-run --no-default-browser-check --user-data-dir=\"{dir}\" --window-position=0,0 --window-size=900,760 --app=\"file:///{html.Replace('\\','/')}\"");
   Thread.Sleep(7000);
   Console.WriteLine("== "+exe+" start: "+Describe());
   var h=GetForegroundWindow();
   var root=AutomationElement.FromHandle(h);int ox=0,oy=40;
   try{var el=root.FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.NameProperty,"in"));if(el!=null){var r=el.Current.BoundingRectangle;ox=(int)r.X-40;oy=(int)r.Y-20;}}catch(Exception x){Console.WriteLine(x.Message);}
   Console.WriteLine($"origin {ox},{oy}");
   foreach(var (n,x,y) in new[]{("blank",600,500),("input",100,35),("blank",600,500),("textarea",100,85),("contenteditable",100,135),("ce-textbox",100,185),("paragraph",100,335),("password",100,235),("button",100,285),("readonly",100,385),("focusable-div",100,435),("iframe-ce",100,485),("blank",600,500)}){Click(ox+x,oy+y);Console.WriteLine($"{n,-16} {Describe()}");}
   Click(1000,700);Console.WriteLine("outside: "+Describe());
   foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))try{p.Kill();}catch{} Thread.Sleep(1500);}
  Process.Start("notepad.exe");Thread.Sleep(3000);Console.WriteLine("notepad: "+Describe());
  Process.Start("explorer.exe",@"C:\Windows");Thread.Sleep(4000);Console.WriteLine("explorer: "+Describe());
 }}
