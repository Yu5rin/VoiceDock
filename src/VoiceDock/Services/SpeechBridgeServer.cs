using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VoiceDock.Services;

/// <summary>認識用ブラウザから見えるマイク（Id はブラウザが付ける装置 ID）。</summary>
public sealed record MicrophoneDevice(string Id, string Label);

/// <summary>
/// Web Speech API ブリッジのローカルサーバー。
/// 127.0.0.1 上で認識用 HTML を配信し、WebSocket でブラウザ(Edge)と双方向通信する。
/// ブラウザ側が Web Speech API で音声認識を行い、確定/暫定テキストと音量レベルを送ってくる。
/// 本体からは「開始」「停止」コマンドを送る。
/// </summary>
public sealed class SpeechBridgeServer : ISpeechEngine, IDisposable
{
    /// <summary>停止直後の確定テキストは、すぐに届く。</summary>
    public TimeSpan FinalGrace => TimeSpan.FromSeconds(3);

    private readonly LogService _log;

    /// <summary>WebSocket 接続用のトークン。ページの中にだけ埋め込み、外には出さない。</summary>
    private readonly string _token = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 認識ページを 1 回だけ取得できる使い捨てトークン。
    /// ページの URL はブラウザの起動引数に載るため、同じ PC の別プロセスから
    /// コマンドラインを読まれる可能性がある。使い捨てにしておけば、読まれた時点では
    /// 既に消費済みでページを取得できず、WebSocket 用トークンも盗まれない。
    /// </summary>
    private string _pageToken = "";

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private HttpListener? _listener;
    private WebSocket? _socket;
    private CancellationTokenSource? _cts;
    private int _port;

    /// <summary>
    /// 認識ページの URL を新しく発行する。呼ぶたびに使い捨てトークンが更新されるため、
    /// ブラウザを起動・再起動するたびにこれを呼ぶこと。
    /// </summary>
    public string IssuePageUrl()
    {
        _pageToken = Guid.NewGuid().ToString("N");
        return $"http://127.0.0.1:{_port}/?token={_pageToken}";
    }

    /// <summary>ブラウザ(WebSocket)が接続済みかどうか。</summary>
    public bool IsConnected => _socket?.State == WebSocketState.Open;

    /// <summary>
    /// 接続が切れてからの時間（つながっていれば 0）。
    /// ページは切れても 1 秒ほどで自分からつなぎ直すため、監視はこの時間が続いたときだけ再起動する。
    /// </summary>
    public TimeSpan DisconnectedFor =>
        IsConnected ? TimeSpan.Zero : DateTime.UtcNow - new DateTime(Interlocked.Read(ref _disconnectedSinceTicks), DateTimeKind.Utc);

    private long _disconnectedSinceTicks = DateTime.UtcNow.Ticks;

    /// <summary>
    /// 実際に使われているマイクの名前（まだ録音していない場合は null）。
    /// Web Speech API にはマイクを指定する手段が無く、常に Windows の既定デバイスが使われる。
    /// どのマイクが使われているかは、録音を開始したときに初めて分かる。
    /// </summary>
    public string? CurrentMicrophone { get; private set; }

    /// <summary>認識用ブラウザから見えるマイクの一覧（まだ調べていなければ空）。</summary>
    public IReadOnlyList<MicrophoneDevice> Microphones { get; private set; } = Array.Empty<MicrophoneDevice>();

    /// <summary>マイクの一覧が届いたとき。</summary>
    public event Action<IReadOnlyList<MicrophoneDevice>>? MicrophonesReported;

    /// <summary>選んだマイクが見つからず、既定のマイクで認識しているとき（引数は選んでいたマイクの名前）。</summary>
    public event Action<string>? SelectedMicrophoneUnavailable;

    /// <summary>使用中のマイクが変わったときに発火（引数は 変更前, 変更後）。</summary>
    public event Action<string?, string>? MicrophoneChanged;

    /// <summary>確定した認識テキスト。</summary>
    public event Action<string, bool>? FinalText;

    /// <summary>暫定（認識途中）の認識テキスト。</summary>
    public event Action<string>? PartialText;

    /// <summary>音量レベル (RMS 0..1)。オーバーレイの波形用。</summary>
    public event Action<float>? LevelChanged;

    /// <summary>ブラウザが接続し、認識準備が整ったとき。</summary>
    public event Action? Ready;

    /// <summary>認識エラー（Web Speech API の error など）。</summary>
    public event Action<string>? RecognitionError;

    /// <summary>直近の認識エラー（動作チェックで表示する）。その後に認識できたら消える。</summary>
    public (string Detail, DateTime At)? LastRecognitionError { get; private set; }

    /// <summary>
    /// 実際の認識モードの通知。
    /// "local"=端末内処理 / "downloading"=言語パック取得中（今回はクラウド）
    /// / "unsupported"=ローカル非対応（クラウド） / "cloud"=クラウド指定。
    /// </summary>
    public event Action<string>? RecognitionModeReported;

    /// <summary>直近の音声入力で使った認識の方式（まだ一度も無ければ null）。設定画面で表示する。</summary>
    public string? LastRecognitionMode { get; private set; }

    /// <summary>
    /// 直近の音声入力がマイクの問題で失敗したときのエラー名（not-allowed / service-not-allowed / audio-capture）。
    /// 次に認識を始めるときに消す。
    /// </summary>
    public string? LastMicError { get; private set; }

    public void ClearMicError() => LastMicError = null;

    public SpeechBridgeServer(LogService log)
    {
        _log = log;
    }

    public void Start()
    {
        _port = FindFreePort();
        _cts = new CancellationTokenSource();

        _listener = new HttpListener();
        // 特定 IP + ポートなら管理者権限・URL 予約なしでバインドできる
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Start();
        _log.Info($"認識ブリッジを起動しました (127.0.0.1:{_port})");

        _ = AcceptLoopAsync(_cts.Token);
    }

    /// <summary>ブラウザに認識開始を指示する。</summary>
    /// <param name="processLocally">
    /// 端末内での認識（Web Speech API の processLocally）を要求するかどうか。
    /// 非対応環境や言語パック未導入の場合はブラウザ側でクラウド認識にフォールバックする。
    /// </param>
    /// <param name="lang">認識言語（例: ja-JP / en-US）。認識中に変えた場合は、その場で切り替わる。</param>
    /// <param name="micId">使うマイクの装置 ID（空なら Windows の既定）。認識中に変えた場合は、その場で切り替わる。</param>
    /// <param name="micLabel">使うマイクの名前（装置 ID が変わっていたときに名前で探し直すため）。</param>
    public Task StartRecognitionAsync(bool processLocally = false, string lang = "ja-JP",
        string micId = "", string micLabel = "")
    {
        // 言語コードは JSON にそのまま埋め込むため、英字とハイフン以外は受け付けない
        if (lang.Any(c => !(char.IsAsciiLetter(c) || c == '-'))) lang = "ja-JP";
        LastMicError = null;
        return SendCommandAsync("start",
            $",\"processLocally\":{(processLocally ? "true" : "false")},\"lang\":\"{lang}\"" +
            $",\"mic\":{JsonSerializer.Serialize(micId)},\"micLabel\":{JsonSerializer.Serialize(micLabel)}");
    }

    /// <summary>
    /// マイクの一覧を調べるよう頼む（結果は MicrophonesReported で届く）。
    /// マイクの名前はマイクを一度開かないと分からないため、ページはごく短い間だけマイクを開く。
    /// </summary>
    public Task RequestMicrophonesAsync() => SendCommandAsync("devices");

    /// <summary>ブラウザに認識停止を指示する。</summary>
    public Task StopRecognitionAsync() => SendCommandAsync("stop");

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"認識ブリッジの受付でエラー: {ex.Message}");
                continue;
            }

            _ = HandleRequestAsync(ctx, ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            if (ctx.Request.Url?.AbsolutePath == "/ws" && ctx.Request.IsWebSocketRequest)
            {
                if (ctx.Request.QueryString["token"] != _token)
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.Close();
                    return;
                }
                var wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
                // 再接続時に古い接続を残さない
                var previous = _socket;
                _socket = wsCtx.WebSocket;
                if (previous != null)
                {
                    try { previous.Abort(); previous.Dispose(); } catch { /* 無視 */ }
                }
                _log.Info("ブラウザが認識ブリッジに接続しました");
                var socket = _socket;
                await ReceiveLoopAsync(socket, ct);
                // 新しい接続に置き換わったのでなければ、ここから切れている
                if (ReferenceEquals(_socket, socket))
                    Interlocked.Exchange(ref _disconnectedSinceTicks, DateTime.UtcNow.Ticks);
            }
            else
            {
                // ページは使い捨てトークンでのみ取得できる。取得した時点で無効化する
                var pageToken = _pageToken;
                if (pageToken.Length == 0 || ctx.Request.QueryString["token"] != pageToken)
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.Close();
                    return;
                }
                _pageToken = "";

                var html = Encoding.UTF8.GetBytes(BuildPageHtml());
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = html.Length;
                await ctx.Response.OutputStream.WriteAsync(html, ct);
                ctx.Response.Close();
            }
        }
        catch (Exception ex)
        {
            _log.Error($"認識ブリッジのリクエスト処理でエラー: {ex.Message}");
            try { ctx.Response.Abort(); } catch { /* 無視 */ }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        // 分かれて届いた分は、つなげてから文字に直す（境目で 1 文字が割れると化けるため）
        using var message = new System.IO.MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                HandleMessage(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 終了時は無視
        }
        catch (Exception ex)
        {
            _log.Warn($"認識ブリッジの受信が切断されました: {ex.Message}");
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "final":
                    if (root.TryGetProperty("text", out var ft))
                    {
                        // rising: 語尾が上がった（疑問のイントネーション）とブラウザ側で判定したか
                        bool rising = root.TryGetProperty("rising", out var rv) && rv.ValueKind == JsonValueKind.True;
                        LastRecognitionError = null;
                        FinalText?.Invoke(ft.GetString() ?? "", rising);
                    }
                    break;
                case "partial":
                    if (root.TryGetProperty("text", out var pt))
                        PartialText?.Invoke(pt.GetString() ?? "");
                    break;
                case "level":
                    if (root.TryGetProperty("value", out var lv) && lv.TryGetDouble(out var d))
                        LevelChanged?.Invoke((float)d);
                    break;
                case "status":
                    var state = root.TryGetProperty("state", out var st) ? st.GetString() : "";
                    if (state == "ready") Ready?.Invoke();
                    break;
                case "mode":
                    if (root.TryGetProperty("value", out var mv))
                    {
                        LastRecognitionMode = mv.GetString() ?? "";
                        RecognitionModeReported?.Invoke(LastRecognitionMode);
                    }
                    break;
                case "mic":
                    if (root.TryGetProperty("label", out var ml))
                    {
                        var label = ml.GetString() ?? "";
                        if (label.Length > 0 && label != CurrentMicrophone)
                        {
                            var previous = CurrentMicrophone;
                            CurrentMicrophone = label;
                            MicrophoneChanged?.Invoke(previous, label);
                        }
                    }
                    break;
                case "error":
                    var detail = root.TryGetProperty("detail", out var de) ? de.GetString() : "";
                    if (detail is "not-allowed" or "service-not-allowed" or "audio-capture") LastMicError = detail;
                    // 止めたとき・無音のときに出るものは、異常ではない
                    if (detail is { Length: > 0 } and not "aborted" and not "no-speech")
                        LastRecognitionError = (detail, DateTime.Now);
                    RecognitionError?.Invoke(detail ?? "");
                    break;
                case "devices":
                    if (root.TryGetProperty("list", out var dl) && dl.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<MicrophoneDevice>();
                        foreach (var dev in dl.EnumerateArray())
                        {
                            var id = dev.TryGetProperty("id", out var di) ? di.GetString() ?? "" : "";
                            var label = dev.TryGetProperty("label", out var dlb) ? dlb.GetString() ?? "" : "";
                            // 「既定」「通信」は Windows の既定を指す特別な項目なので、選択肢には出さない
                            if (id.Length == 0 || id is "default" or "communications") continue;
                            list.Add(new MicrophoneDevice(id, label.Length > 0 ? label : "（名前の分からないマイク）"));
                        }
                        Microphones = list;
                        MicrophonesReported?.Invoke(list);
                    }
                    break;
                case "micfallback":
                    SelectedMicrophoneUnavailable?.Invoke(root.TryGetProperty("label", out var fl) ? fl.GetString() ?? "" : "");
                    break;
                case "diag":
                    // 切断の原因を調べるため、ページが見ていた状況（切断のコード・ネットワークの変化など）を残す
                    if (root.TryGetProperty("text", out var dt))
                        _log.Info($"認識用ページ: {dt.GetString()}");
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"認識ブリッジのメッセージ解析に失敗: {ex.Message}");
        }
    }

    /// <param name="extraJson">"cmd" に続けて連結する追加の JSON（先頭にカンマを含める）。</param>
    private async Task SendCommandAsync(string cmd, string extraJson = "")
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
        {
            _log.Warn($"ブラウザ未接続のため「{cmd}」を送信できませんでした");
            return;
        }

        var payload = Encoding.UTF8.GetBytes($"{{\"cmd\":\"{cmd}\"{extraJson}}}");
        await _sendLock.WaitAsync();
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(payload),
                WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Warn($"認識ブリッジへの送信に失敗: {ex.Message}");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static int FindFreePort()
    {
        // ポート 0 で一時的にバインドして OS に空きポートを割り当ててもらう
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private string BuildPageHtml()
    {
        // 認識ページ。ws の URL とトークンを埋め込む。
        return HtmlTemplate
            .Replace("__PORT__", _port.ToString())
            .Replace("__TOKEN__", _token);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* 無視 */ }
        try { _socket?.Abort(); } catch { /* 無視 */ }
        try { _listener?.Stop(); } catch { /* 無視 */ }
        try { _listener?.Close(); } catch { /* 無視 */ }
        _cts?.Dispose();
    }

    // ブラウザ側の認識ロジック。Web Speech API (webkitSpeechRecognition) を日本語・連続認識で動かし、
    // 確定/暫定テキストと音量レベルを WebSocket で本体へ送る。
    private const string HtmlTemplate = """
<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8">
<title>VoiceDock Recognizer</title>
<style>
  html,body{margin:0;background:#1b1b1f;color:#e8e8ea;font-family:'Yu Gothic UI',sans-serif;
    display:flex;align-items:center;justify-content:center;height:100vh;font-size:12px;}
</style>
</head>
<body>
<div id="s">VoiceDock recognizer</div>
<script>
  const WS_URL = "ws://127.0.0.1:__PORT__/ws?token=__TOKEN__";
  let ws, recog, shouldListen = false;
  // 認識が実際に動いているか（onstart〜onend の間）
  let recogRunning = false;
  let audioCtx, analyser, micStream, levelTimer;

  // 語尾が上がったか（疑問のイントネーションか）を調べるため、直近の声の高さを記録する。
  // 音声はこのページの中で調べるだけで、どこにも送らない。
  // v: 声が出ているか / st: 声の高さ（半音単位。声が無いときは NaN）
  let pitchFrames = [];
  let noiseFloor = 0.01;
  const PITCH_KEEP_MS = 6000;

  // 本体とのつながりが切れている間も、認識結果などの大事な知らせは取っておき、
  // つながり直したらまとめて送る（切れている間に話した内容が消えないように）。
  // 音量や認識途中の文字は、後から届いても意味がないので取っておかない。
  const KEEP_TYPES = {final:1, mic:1, mode:1, error:1};
  const pending = [];
  function send(o){
    try{
      if(ws && ws.readyState===1){ ws.send(JSON.stringify(o)); return; }
    }catch(_){}
    if(KEEP_TYPES[o.type] && pending.length < 50) pending.push(o);
  }

  // 切断の原因を調べるための記録。つながり直したときに本体のログへ送る
  let lastClose = null, netEvents = [], pageEvents = [];
  const note = (list, s) => { list.push(s); if(list.length > 5) list.shift(); };
  window.addEventListener('online',  () => note(netEvents, 'オンラインに戻った'));
  window.addEventListener('offline', () => note(netEvents, 'オフラインになった'));
  document.addEventListener('freeze', () => note(pageEvents, 'ページが凍結された'));
  document.addEventListener('resume', () => note(pageEvents, 'ページが再開された'));
  document.addEventListener('visibilitychange', () => note(pageEvents, '表示状態: ' + document.visibilityState));

  function connect(){
    ws = new WebSocket(WS_URL);
    ws.onopen = () => {
      send({type:'status', state:'ready'});
      if(lastClose){
        const gap = Date.now() - lastClose.at;
        const parts = [`前回の切断 code=${lastClose.code}${lastClose.clean ? '' : '（相手の応答なし）'}`,
                       `つながり直すまで ${gap}ms`,
                       `音声入力中=${shouldListen ? 'はい' : 'いいえ'}`,
                       `回線=${navigator.onLine ? 'オンライン' : 'オフライン'}`];
        if(netEvents.length) parts.push('回線の変化: ' + netEvents.join(' → '));
        if(pageEvents.length) parts.push('ページ: ' + pageEvents.join(' → '));
        if(pending.length) parts.push(`取っておいた知らせ ${pending.length} 件を送ります`);
        send({type:'diag', text: parts.join(' / ')});
        netEvents = []; pageEvents = []; lastClose = null;
      }
      // 送れなかったものは send が取っておき直すので、回数を決めて回す（送れないときに回り続けないように）
      for(let n = pending.length; n > 0; n--) send(pending.shift());
    };
    ws.onmessage = (e) => {
      let m; try{ m = JSON.parse(e.data); }catch(_){ return; }
      if(m.cmd === 'start') startRecog(!!m.processLocally, m.lang, m.mic, m.micLabel);
      else if(m.cmd === 'stop') stopRecog();
      else if(m.cmd === 'devices') reportDevices();
    };
    ws.onclose = (e) => {
      if(!lastClose) lastClose = {code: e.code, clean: e.wasClean, at: Date.now()};
      setTimeout(connect, 1000);
    };
    ws.onerror = () => { try{ ws.close(); }catch(_){} };
  }

  function getSR(){ return window.SpeechRecognition || window.webkitSpeechRecognition; }

  // 端末内での認識(processLocally)が使えるかを判定し、可能なら有効化する。
  // 言語パック未導入なら裏で取得を開始し、今回はクラウド認識で動かす。
  async function applyLocalMode(r, want, lang){
    if(!want){
      // 以前オンにした設定が残らないよう、明示的に戻す
      if('processLocally' in r) r.processLocally = false;
      send({type:'mode', value:'cloud'});
      return;
    }
    const SR = getSR();
    if(!('processLocally' in r)){ send({type:'mode', value:'unsupported'}); return; }
    try{
      const opts = {langs:[lang], processLocally:true};
      let st = null;
      if(typeof SR.available === 'function') st = await SR.available(opts);
      else if(typeof SR.availableOnDevice === 'function') st = await SR.availableOnDevice(lang);

      if(st === 'available'){
        r.processLocally = true;
        send({type:'mode', value:'local'});
        return;
      }
      if(st === 'downloadable' || st === 'downloading'){
        // 言語パックの導入を裏で開始（完了後の起動からローカル処理になる）
        try{
          if(typeof SR.install === 'function') SR.install({langs:[lang]}).catch(()=>{});
          else if(typeof SR.installOnDevice === 'function') SR.installOnDevice(lang);
        }catch(_){}
        send({type:'mode', value:'downloading'});
        return;
      }
    }catch(_){}
    send({type:'mode', value:'unsupported'});
  }

  function setupRecog(){
    const SR = getSR();
    if(!SR){ send({type:'error', detail:'speech-unsupported'}); return null; }
    const r = new SR();
    r.lang = 'ja-JP';
    r.continuous = true;
    r.interimResults = true;
    r.onresult = (ev) => {
      for(let i = ev.resultIndex; i < ev.results.length; i++){
        const res = ev.results[i];
        const text = res[0].transcript;
        if(res.isFinal) send({type:'final', text:text, rising: detectRising()});
        else send({type:'partial', text:text});
      }
    };
    r.onerror = (ev) => {
      if(ev.error === 'no-speech') return;
      if(ev.error !== 'aborted') failedSinceStart = true;
      // 続けても認識できないエラーは、再開を繰り返さずに止める（本体も音声入力を止めて知らせる）
      if(FATAL_ERRORS[ev.error]){ shouldListen = false; stopLevel(); }
      send({type:'error', detail:ev.error});
    };
    r.onstart = () => { recogRunning = true; };
    // 連続認識は無音などで自動終了することがあるため、継続希望なら再開する。
    // エラーで終わった場合は、間隔を空けながら再開する（オフラインのときなどに、
    // エラーと再開を高速で繰り返して重くなるのを防ぐ）
    r.onend = () => {
      recogRunning = false;
      if(!shouldListen) return;
      if(!failedSinceStart){ restartDelay = 0; startEngine(); return; }
      restartDelay = Math.min(5000, Math.max(300, restartDelay * 2));
      if(restartTimer) clearTimeout(restartTimer);
      restartTimer = setTimeout(() => { restartTimer = null; if(shouldListen && !recogRunning) startEngine(); }, restartDelay);
    };
    return r;
  }

  const FATAL_ERRORS = {'not-allowed':1, 'service-not-allowed':1, 'audio-capture':1, 'language-not-supported':1};
  let failedSinceStart = false, restartDelay = 0, restartTimer = null;

  // 使うマイク。micId は本体で選んだもの（空なら Windows の既定）、activeMicId は実際に開けたもの
  let micId = '', micLabel = '', activeMicId = '';
  function micTrack(){ return micStream ? micStream.getAudioTracks()[0] : null; }

  // 認識を始める。マイクを選んでいれば、そのマイクの音声トラックを渡す
  // （SpeechRecognition.start(audioTrack)。対応していないブラウザでは既定のマイクで認識する）
  function startEngine(){
    failedSinceStart = false;
    const t = activeMicId ? micTrack() : null;
    if(t && t.readyState === 'live'){
      try{ recog.start(t); return; }catch(_){ /* 渡せなければ既定のマイクで始める */ }
    }
    try{ recog.start(); }catch(_){ /* 既に開始済みなら無視 */ }
  }

  async function startRecog(processLocally, lang, mic, label){
    shouldListen = true;
    lang = lang || 'ja-JP';
    const micChanged = (mic || '') !== micId;
    micId = mic || ''; micLabel = label || '';
    if(!recog) recog = setupRecog();
    if(!recog) return;

    // 認識中にマイクを変えた場合は、マイクを開き直してから認識を止める（onend で新しいマイクのまま再開する）
    if(recogRunning && micChanged){
      recog.lang = lang;
      stopLevel();
      await startLevel();
      try{ recog.stop(); }catch(_){}
      return;
    }

    // まだ前の認識が動いている（停止直後にすぐ開始した・認識中に言語を変えた）場合は、
    // 言語だけ差し替えて止める。onend で新しい言語のまま自動的に再開される。
    if(recogRunning){
      if(recog.lang !== lang){ recog.lang = lang; try{ recog.stop(); }catch(_){} }
      startLevel();
      return;
    }

    recog.lang = lang;
    // ローカル処理の可否判定（非対応・未導入なら自動でクラウドにフォールバック）
    await applyLocalMode(recog, processLocally, lang);
    if(!shouldListen) return;   // 判定中に停止された場合
    // マイクを選んでいる場合は、そのマイクを開いてから認識を始める（音声トラックを渡すため）
    if(micId) await startLevel();
    if(!shouldListen) return;
    startEngine();
    send({type:'status', state:'listening'});
    startLevel();
  }

  function stopRecog(){
    shouldListen = false;
    if(restartTimer){ clearTimeout(restartTimer); restartTimer = null; }
    restartDelay = 0;
    try{ recog && recog.stop(); }catch(_){}
    stopLevel();
    send({type:'status', state:'stopped'});
  }

  // 選んだマイクを開く。装置 ID で開けなければ名前で探し直し、それでも無ければ既定のマイクにして本体へ知らせる
  async function openMic(){
    const gum = (c) => navigator.mediaDevices.getUserMedia({audio: c});
    activeMicId = '';
    if(micId){
      try{ const s = await gum({deviceId: {exact: micId}}); activeMicId = micId; return s; }catch(_){}
      if(micLabel){
        try{
          const any = await gum(true);   // 名前を読むには、いったんマイクを開く必要がある
          const list = await navigator.mediaDevices.enumerateDevices();
          const found = list.find(d => d.kind === 'audioinput' && d.label === micLabel && d.deviceId);
          if(found){
            any.getTracks().forEach(t => t.stop());
            const s = await gum({deviceId: {exact: found.deviceId}});
            activeMicId = found.deviceId;
            return s;
          }
          send({type:'micfallback', label: micLabel});
          return any;
        }catch(_){}
      }
      send({type:'micfallback', label: micLabel});
    }
    return await gum(true);
  }

  // マイクの一覧を本体へ送る。名前はマイクを開かないと分からないため、開いていなければごく短い間だけ開く
  async function reportDevices(){
    let temp = null;
    try{
      let list = await navigator.mediaDevices.enumerateDevices();
      if(!micStream && list.some(d => d.kind === 'audioinput' && !d.label)){
        temp = await navigator.mediaDevices.getUserMedia({audio:true});
        list = await navigator.mediaDevices.enumerateDevices();
      }
      send({type:'devices', list: list.filter(d => d.kind === 'audioinput').map(d => ({id: d.deviceId, label: d.label}))});
    }catch(_){
      send({type:'devices', list: []});
    }finally{
      if(temp) temp.getTracks().forEach(t => t.stop());
    }
  }

  // マイクを開くのには時間がかかる。開いている途中で止められたら、開けたマイクをすぐ閉じる
  // （閉じないと、短く押して離したときなどに、止めた後もマイクを掴んだままになる）。
  // levelGen: 止めるたびに進める番号 / levelOpening: 開いている途中の処理（重ねて開かないため）
  let levelGen = 0, levelOpening = null;
  async function startLevel(){
    while(levelOpening) await levelOpening;
    if(micStream || !shouldListen) return;
    levelOpening = openLevel(levelGen).finally(() => { levelOpening = null; });
    await levelOpening;
  }

  async function openLevel(gen){
    try{
      const s = await openMic();
      if(gen !== levelGen || !shouldListen){ s.getTracks().forEach(t => t.stop()); return; }
      micStream = s;
      reportMic();
      audioCtx = new (window.AudioContext || window.webkitAudioContext)();
      const src = audioCtx.createMediaStreamSource(micStream);
      analyser = audioCtx.createAnalyser();
      // 声の高さ（70Hz まで）を測るには 2 周期分以上が要るため、約 40ms 分を取る
      analyser.fftSize = 2048;
      src.connect(analyser);
      const buf = new Float32Array(analyser.fftSize);
      const rate = audioCtx.sampleRate;
      let tick = 0;
      pitchFrames = [];
      levelTimer = setInterval(() => {
        analyser.getFloatTimeDomainData(buf);
        let sum = 0;
        for(const x of buf) sum += x * x;
        const rms = Math.sqrt(sum / buf.length);
        // 音量表示は従来どおり約 60ms ごと
        if((tick++ & 1) === 0) send({type:'level', value: rms});
        recordPitch(buf, rate, rms);
      }, 30);
    }catch(_){ /* レベル取得失敗は致命的ではない */ }
  }

  // 1 フレーム分の声の高さを記録する。周囲の雑音の大きさを追いかけ、それより十分大きく、
  // 周期のはっきりした音だけを「声」とみなす。
  function recordPitch(buf, rate, rms){
    if(rms < noiseFloor * 2) noiseFloor = Math.max(0.002, noiseFloor * 0.95 + rms * 0.05);
    const loud = rms > Math.max(0.01, noiseFloor * 3);
    const f0 = loud ? estimatePitch(buf, rate) : 0;
    const now = performance.now();
    pitchFrames.push({t: now, v: f0 > 0, st: f0 > 0 ? 12 * Math.log2(f0 / 100) : NaN});
    while(pitchFrames.length && now - pitchFrames[0].t > PITCH_KEEP_MS) pitchFrames.shift();
  }

  // 自己相関で基本周波数（人の声の 70〜400Hz）を求める。周期がはっきりしなければ 0。
  // 計算を軽くするため、約 12kHz に間引いてから調べる。
  function estimatePitch(buf, rate){
    const step = Math.max(1, Math.round(rate / 12000));
    const n = Math.floor(buf.length / step);
    const x = new Float32Array(n);
    let mean = 0;
    for(let i = 0; i < n; i++){
      let s = 0;
      for(let k = 0; k < step; k++) s += buf[i * step + k];
      x[i] = s / step; mean += x[i];
    }
    mean /= n;
    for(let i = 0; i < n; i++) x[i] -= mean;
    const r = rate / step;
    const minLag = Math.max(2, Math.floor(r / 400));
    const maxLag = Math.min(n - 2, Math.ceil(r / 70));
    if(maxLag <= minLag + 2) return 0;
    const corr = new Float32Array(maxLag + 2);
    let maxC = 0;
    for(let lag = minLag - 1; lag <= maxLag + 1; lag++){
      let s = 0, e1 = 0, e2 = 0;
      for(let i = 0; i + lag < n; i++){ s += x[i] * x[i + lag]; e1 += x[i] * x[i]; e2 += x[i + lag] * x[i + lag]; }
      corr[lag] = s / Math.sqrt(e1 * e2 + 1e-12);
      if(lag >= minLag && lag <= maxLag && corr[lag] > maxC) maxC = corr[lag];
    }
    if(maxC < 0.6) return 0;
    // 1 オクターブ下を拾う誤りを避けるため、最大値に近い最初の山を選ぶ
    let best = 0;
    for(let lag = minLag; lag <= maxLag; lag++){
      if(corr[lag] >= maxC * 0.9 && corr[lag] >= corr[lag - 1] && corr[lag] >= corr[lag + 1]){ best = lag; break; }
    }
    if(!best) return 0;
    const a = corr[best - 1], b = corr[best], c = corr[best + 1];
    const denom = a - 2 * b + c;
    const shift = denom !== 0 ? 0.5 * (a - c) / denom : 0;
    return r / (best + Math.max(-0.5, Math.min(0.5, shift)));
  }

  function median(arr){
    const s = arr.slice().sort((p, q) => p - q);
    return s.length ? s[Math.floor(s.length / 2)] : NaN;
  }

  // 確定したばかりの発話の語尾が上がったか。語尾の約 0.12 秒と、その前の約 0.2〜0.7 秒の
  // 声の高さを比べ、2.5 半音以上上がっていれば疑問のイントネーションとみなす。
  function detectRising(){
    const f = pitchFrames;
    let i = f.length - 1;
    if(i < 0) return false;
    if(f[i].v){
      // 次の発話がもう始まっている場合は、0.25 秒以上の区切りの手前まで戻る
      let pause = 0;
      while(i > 0){
        if(f[i].v){ if(pause >= 250) break; pause = 0; }
        else pause += f[i].t - f[i - 1].t;
        i--;
      }
      if(pause < 250) return false;
    } else {
      while(i >= 0 && !f[i].v) i--;
    }
    if(i < 0) return false;
    const endT = f[i].t;
    if(performance.now() - endT > 4000) return false;
    const tail = [];   // 新しい順
    for(let j = i; j >= 0 && endT - f[j].t <= 700; j--) if(f[j].v) tail.push(f[j].st);
    if(tail.length < 10) return false;
    const rise = median(tail.slice(0, 4)) - median(tail.slice(6));
    // 大きすぎる差は高さの読み違い（倍音など）とみなす
    return rise >= 2.5 && rise <= 12;
  }

  // どのマイクが使われているかを本体へ知らせる。
  // Web Speech API はデバイスを指定できないため、実際に掴んだストリームから名前を読む。
  function reportMic(){
    try{
      const t = micStream && micStream.getAudioTracks()[0];
      if(t && t.label) send({type:'mic', label:t.label});
    }catch(_){}
  }

  // 既定マイクが差し替わったら掴み直す。
  // 録音していないときは、次に開始した時点で新しい既定マイクが使われる。
  async function onDeviceChange(){
    if(!shouldListen) return;
    stopLevel();
    await startLevel();
    // 認識のストリームも開き直す（onend で自動的に再開される）
    try{ recog && recog.stop(); }catch(_){}
  }

  try{
    let micChangeTimer = null;
    navigator.mediaDevices.addEventListener('devicechange', () => {
      // 抜き差しでは何度もまとめて発火するため、落ち着くまで待つ
      if(micChangeTimer) clearTimeout(micChangeTimer);
      micChangeTimer = setTimeout(onDeviceChange, 800);
    });
  }catch(_){ /* 対応していない環境では何もしない */ }

  function stopLevel(){
    levelGen++;
    if(levelTimer){ clearInterval(levelTimer); levelTimer = null; }
    pitchFrames = [];
    if(micStream){ micStream.getTracks().forEach(t => t.stop()); micStream = null; }
    if(audioCtx){ try{ audioCtx.close(); }catch(_){} audioCtx = null; }
  }

  connect();
</script>
</body>
</html>
""";
}
