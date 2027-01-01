using System.IO; using System.Diagnostics; using System.Runtime.InteropServices; using System.Windows.Automation; using System.Text; using System.Windows.Threading;
using VoiceDock.Services; using VoiceDock.UI;
class Fake:ISpeechEngine{
 public bool IsConnected=>true; public TimeSpan FinalGrace=>TimeSpan.FromSeconds(600); public string? CurrentMicrophone=>null; public IReadOnlyList<MicrophoneDevice> Microphones=>Array.Empty<MicrophoneDevice>();
 public (string Detail,DateTime At)? LastRecognitionError=>null; public string? LastRecognitionMode=>null; public string? LastMicError=>null; public void ClearMicError(){}
#pragma warning disable 67
 public event Action<IReadOnlyList<MicrophoneDevice>>? MicrophonesReported; public event Action<string>? SelectedMicrophoneUnavailable; public event Action<string?,string>? MicrophoneChanged; public event Action<string,bool>? FinalText; public event Action<string>? PartialText; public event Action<float>? LevelChanged; public event Action? Ready; public event Action<string>? RecognitionError; public event Action<string>? RecognitionModeReported;
 public Task StartRecognitionAsync(bool a,string b,string c,string d)=>Task.CompletedTask; public Task StopRecognitionAsync()=>Task.CompletedTask; public Task RequestMicrophonesAsync()=>Task.CompletedTask;
 public void Say(string t){FinalText?.Invoke(t,false);} public void Part(string t){PartialText?.Invoke(t);}
}
static class P {
 [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] static extern void mouse_event(uint f,int x,int y,uint d,IntPtr e);
 [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll",SetLastError=true)] static extern bool OpenClipboard(IntPtr h);
 [DllImport("user32.dll")] static extern bool CloseClipboard();
 [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint f);
 [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr h);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h,StringBuilder s,int n);
 class L:System.Windows.Forms.NativeWindow{Action a;public L(Action x){a=x;CreateHandle(new System.Windows.Forms.CreateParams());}protected override void WndProc(ref System.Windows.Forms.Message m){if(m.Msg==0x31D)a();base.WndProc(ref m);}}
 static async Task Click(int x,int y){SetCursorPos(x,y);await Task.Delay(60);mouse_event(2,0,0,0,0);await Task.Delay(25);mouse_event(4,0,0,0,0);}
 static void Clip(int delay){
  var ready=new ManualResetEvent(false);
  var th=new Thread(()=>{var f=new L(()=>{Thread.Sleep(delay);for(int i=0;i<20;i++){if(OpenClipboard(IntPtr.Zero)){GetClipboardData(13);Thread.Sleep(20);CloseClipboard();break;}Thread.Sleep(5);}});AddClipboardFormatListener(f.Handle);ready.Set();System.Windows.Forms.Application.Run();});
  th.IsBackground=true;th.SetApartmentState(ApartmentState.STA);th.Start();ready.WaitOne();
  int ng=0,bad=0;long max=0;
  for(int i=0;i<40;i++){var s=Stopwatch.StartNew();var r=ClipboardText.TrySet("新しい"+i);max=Math.Max(max,s.ElapsedMilliseconds);if(r!=null)ng++;else{Thread.Sleep(i%3==0?0:80);string g="";try{g=System.Windows.Clipboard.GetText();}catch(Exception x){g="EX"+x.HResult;}if(g!="新しい"+i)bad++;}}
  Console.WriteLine($"RESULT clip delay={delay} NG={ng}/40 mismatch={bad} max={max}ms");}
 static string Title(){var b=new StringBuilder(600);GetWindowText(_win,b,600);return b.ToString();}
 static IntPtr _win;
 static int fail=0;
 static void Check(string n,bool ok,string d){if(!ok)fail++;Console.WriteLine($"RESULT {(ok?"OK":"NG")} {n} | {d}");}
 static void Shot(string n){try{Directory.CreateDirectory("shots");using var b=new System.Drawing.Bitmap(1024,768);using var g=System.Drawing.Graphics.FromImage(b);g.CopyFromScreen(0,0,0,0,b.Size);b.Save($"shots/{n}.png");}catch(Exception x){Console.WriteLine(x.Message);}}
 [STAThread] static int Main(string[] a){
  Console.OutputEncoding=Encoding.UTF8;
  if(a[0]=="clip"){Clip(int.Parse(a[1]));return 0;}
  var app=new VoiceDock.App();app.InitializeComponent();
  Dispatcher.CurrentDispatcher.BeginInvoke(async()=>{try{await E2E(a);}catch(Exception x){Console.WriteLine("RESULT NG EX "+x);fail++;}foreach(var n in new[]{"msedge","electron","notepad"})foreach(var q in Process.GetProcessesByName(n))try{q.Kill();}catch{} Environment.Exit(fail);});
  Dispatcher.Run();return 0;}
 static async Task E2E(string[] a){
  var html=Path.Combine(Path.GetTempPath(),"p.html");
  string S(int y)=>$"style='position:absolute;left:40px;top:{y}px;width:300px;height:30px'";
  File.WriteAllText(html,$"<meta charset=utf-8><title>probe</title><body style='margin:0'><input id=i {S(20)} aria-label=in><textarea id=t {S(70)}></textarea><div id=c contenteditable=true {S(120)}><p>x</p></div><input id=p type=password {S(170)}><p {S(220)}>paragraph</p><div tabindex=0 {S(270)}>fdiv</div><button {S(320)}>b</button><script>setInterval(()=>document.title=[i.value,t.value,c.innerText.trim(),p.value,document.activeElement.id].join('|'),50);function clr(){{}}</script>");
  if(a[1]=="electron")Process.Start(new ProcessStartInfo(a[2],$"\"{Path.GetFullPath("tools/probe/el")}\" \"{html}\""){UseShellExecute=false});
  else Process.Start(a[2],$"--no-first-run --no-default-browser-check --user-data-dir=\"{Path.Combine(Path.GetTempPath(),"pf")}\" --window-position=0,0 --window-size=900,640 --app=\"file:///{html.Replace('\\','/')}\"");
  await Task.Delay(8000);_win=GetForegroundWindow();Console.WriteLine("title "+Title());
  var log=new LogService();ClipboardText.Log=log;var st=new SettingsService(log);st.Load();st.Update(s=>s.SoundFeedback=false);
  var d=new DictionaryService(log);d.Load();var sn=new SnippetService(log);sn.Load();var fk=new Fake();
  var tray=new TrayIconController();var ov=new OverlayWindow();
  var rc=new RecordingController(log,st,new TextProcessor(st,d,sn),fk,tray,ov);
  log.EntryAdded+=e=>Console.WriteLine("log "+e);
  int ox=8,oy=31;var el=await Task.Run(()=>{var r=AutomationElement.FromHandle(_win).FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.NameProperty,"in"));return r?.Current.BoundingRectangle;});
  if(el is {} r0){ox=(int)r0.X-40;oy=(int)r0.Y-20;}Console.WriteLine($"origin {ox},{oy}");
  Task C(int y)=>Click(ox+100,oy+y);Task Blank()=>Click(ox+600,oy+400);string[] V()=>Title().Split('|');
  string Diag(){var t=FocusProbe.ProbeAsync();return t.Wait(2000)?t.Result.ToString():"timeout";}
  await C(35);await Task.Delay(500);rc.Toggle();await Task.Delay(400);
  var sw=Stopwatch.StartNew();fk.Say("直接");await Task.Delay(400);Check("すぐ入る",V()[0]=="直接",Title());
  await Blank();await Task.Delay(500);Console.WriteLine("RESULT info blank "+Diag());
  fk.Say("一つ目");fk.Say("二つ目");await Task.Delay(700);Check("余白では入力待ち",V()[0]=="直接"&&rc.History[0].Pending&&rc.History[1].Pending,Title());Shot(a[1]+"-pending");
  fk.Part("話している途中");await Task.Delay(300);Shot(a[1]+"-partial");
  await Blank();await Task.Delay(900);Check("余白のクリックでは入らない",V()[0]=="直接",Title());
  await C(185);await Task.Delay(900);Check("パスワード欄には入らない",V()[3]=="",Title());
  await C(285);await Task.Delay(900);Console.WriteLine("RESULT info fdiv "+Diag());Check("ただの枠では入らない",rc.History[0].Pending,Title());
  await C(85);await Task.Delay(900);Check("入力欄のクリックで 1 回だけまとめて入る",V()[1]=="一つ目二つ目"&&!rc.History[0].Pending&&rc.History[0].App!="",Title()+" "+rc.History[0]);
  await Task.Delay(900);Check("二重に入らない",V()[1]=="一つ目二つ目",Title());
  await Blank();await Task.Delay(400);fk.Say("送る前");await Task.Delay(300);fk.Say("送信");await Task.Delay(300);Check("送信は行わない",rc.History[0].Pending,Title());
  await C(135);await Task.Delay(900);Console.WriteLine("RESULT info ce "+Diag());Check("書式つきの入力欄に入る",V()[2].Contains("送る前"),Title());
  await C(235);await Task.Delay(700);Console.WriteLine("RESULT info paragraph "+Diag()+" "+Title());
  await Blank();await Task.Delay(400);fk.Say("やめる");await Task.Delay(300);rc.UndoLastInjection("試験");await Task.Delay(300);var before=Title();await C(35);await Task.Delay(900);Check("取り消すと入らない",V()[0]=="直接"&&!rc.History[0].Pending,Title());
  // 別の窓を触ってから戻る。止めた後でも入る
  await Blank();await Task.Delay(300);var np=Process.Start("notepad.exe");await Task.Delay(2500);np!.Refresh();
  Process.Start("explorer.exe",@"C:\Windows");await Task.Delay(3500);Console.WriteLine("RESULT info explorer "+Diag());
  fk.Say("別の窓");await Task.Delay(300);Check("エクスプローラーでは入力待ち",rc.History[0].Pending,rc.History[0].ToString());rc.Toggle();await Task.Delay(700);Shot(a[1]+"-stopped");
  try{Process.GetProcessesByName("explorer");}catch{} TextInjector.TryActivateWindow(_win);await Task.Delay(900);Check("戻っただけ（余白）では入らない",rc.History[0].Pending,Title());
  await C(35);await Task.Delay(900);Check("止めた後でもクリックで入る",V()[0].Contains("別の窓"),Title());Shot(a[1]+"-after");
  // 元の入力先へクリックなしで戻る / メモ帳へクリックして入る
  rc.Toggle();await Blank();await Task.Delay(300);fk.Say("メモ");await Task.Delay(300);TextInjector.TryActivateWindow(np.MainWindowHandle);await Task.Delay(900);Check("クリックしていない別の窓には入らない",rc.History[0].Pending,rc.History[0].ToString());
  await Task.Delay(200);var rr=await Task.Run(()=>AutomationElement.FromHandle(np.MainWindowHandle).Current.BoundingRectangle);await Click((int)(rr.X+rr.Width/2),(int)(rr.Y+rr.Height/2));await Task.Delay(1000);Console.WriteLine("RESULT info notepad "+Diag());Check("メモ帳のクリックで入る",!rc.History[0].Pending&&rc.History[0].App.Contains("otepad"),rc.History[0].ToString());
  var hw=new HistoryWindow(rc,_=>{});hw.Show();await Task.Delay(800);Shot(a[1]+"-history");
  Console.WriteLine($"RESULT fail={fail}");
 }}
