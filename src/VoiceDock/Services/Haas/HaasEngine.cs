using System.Collections.Concurrent;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VoiceDock.Services.Haas;

/// <summary>
/// この PC の中で認識する実行役。マイクの録音とモデルの実行を行う。
/// 重い処理は専用のスレッド 1 本に順番に積むため、認識が重なることはない。
/// 通知はそのスレッドや録音のスレッドから届く。
/// </summary>
public sealed class HaasEngine : ISpeechEngine, IDisposable
{
    private readonly LogService _log;
    private readonly SettingsService _settings;
    private readonly HaasModelStore _store;
    private readonly DictionaryService _dictionary;
    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _worker;

    private volatile HaasTranscriber? _transcriber;
    private Recording? _recording;          // 作業スレッドだけが触る
    private (HaasTranscriber Model, int Version, HaasHints? Hints)? _hints; // 作業スレッドだけが触る
    private volatile bool _disposed;

    /// <summary>モデルを読み込めなかったか。</summary>
    public bool LoadFailed { get; private set; }

    /// <summary>
    /// モデルの実行に要る Visual C++ ランタイムが、この PC に入っていないか。
    /// ONNX Runtime が使うもので、exe には含められていない。
    /// </summary>
    public static bool RuntimeMissing { get; } = OperatingSystem.IsWindows() &&
        new[] { "msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll" }
            .Any(name => !File.Exists(Path.Combine(Environment.SystemDirectory, name)));

    /// <summary>1 回分の録音。止めた後に届く音声も、この回の区切りに入れる。</summary>
    private sealed class Recording
    {
        public required WaveInEvent Input { get; init; }
        public required HaasLiveSession Session { get; init; }
        public required string Microphone { get; init; }
        public required HaasTranscriber Model { get; init; }
        /// <summary>最初の音声が届いたか。</summary>
        public ManualResetEventSlim Started { get; } = new();
        public bool Failed;
        public bool Finished;
    }

    public HaasEngine(LogService log, SettingsService settings, HaasModelStore store, DictionaryService dictionary)
    {
        _log = log;
        _settings = settings;
        _store = store;
        _dictionary = dictionary;
        _worker = new Thread(() =>
        {
            foreach (var job in _work.GetConsumingEnumerable())
            {
                try { job(); }
                catch (Exception ex)
                {
                    _log.Error($"Haas の認識でエラー: {ex}");
                    Report("haas-failed");
                }
            }
        }) { IsBackground = true, Name = "Haas", Priority = ThreadPriority.AboveNormal };
        _worker.Start();
    }

    private void Post(Action job)
    {
        if (_disposed) return;
        try { _work.Add(job); }
        catch (InvalidOperationException) { /* 終了中 */ }
    }

    /// <summary>モデルを読み込む（数秒かかる）。読み込めたら <see cref="Ready"/> を通知する。</summary>
    public void Load() => Post(() =>
    {
        if (_transcriber != null) { Ready?.Invoke(); return; }
        LoadFailed = false;
        try
        {
            if (!_store.IsInstalled) throw new FileNotFoundException("モデルのファイルがそろっていません。");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var transcriber = new HaasTranscriber(_store.Directory, Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            transcriber.Transcribe(new float[16000]); // 最初の認識で待たせないよう、一度動かしておく
            _transcriber = transcriber;
            _log.Info($"Haas のモデルを読み込みました（{watch.Elapsed.TotalSeconds:F1} 秒）");
            Ready?.Invoke();
        }
        catch (Exception ex)
        {
            LoadFailed = true;
            _log.Error($"Haas のモデルを読み込めませんでした: {ex}");
            Report(RuntimeMissing ? "haas-runtime" : "haas-load");
        }
    });

    /// <summary>モデルをメモリから下ろす（認識方式を切り替えたとき、削除するとき）。</summary>
    public Task UnloadAsync()
    {
        var done = new TaskCompletionSource();
        Post(() =>
        {
            // 失敗しても、待っている側を止めたままにしない
            try
            {
                StopRecording();
                var transcriber = _transcriber;
                _transcriber = null;
                _hints = null;
                transcriber?.Dispose();
            }
            finally
            {
                done.TrySetResult();
            }
        });
        if (_disposed) done.TrySetResult();
        return done.Task;
    }

    public bool IsConnected => _transcriber != null;
    public TimeSpan FinalGrace => TimeSpan.FromSeconds(30);
    public string? CurrentMicrophone { get; private set; }
    public IReadOnlyList<MicrophoneDevice> Microphones { get; private set; } = Array.Empty<MicrophoneDevice>();
    public (string Detail, DateTime At)? LastRecognitionError { get; private set; }
    public string? LastRecognitionMode { get; private set; }
    public string? LastMicError { get; private set; }
    public void ClearMicError() => LastMicError = null;

    public event Action<IReadOnlyList<MicrophoneDevice>>? MicrophonesReported;
    public event Action<string>? SelectedMicrophoneUnavailable;
    public event Action<string?, string>? MicrophoneChanged;
    public event Action<string, bool>? FinalText;
    public event Action<string>? PartialText;
    public event Action<float>? LevelChanged;
    public event Action? Ready;
    public event Action<string>? RecognitionError;
    public event Action<string>? RecognitionModeReported;

    private void Report(string detail)
    {
        LastRecognitionError = (detail, DateTime.Now);
        RecognitionError?.Invoke(detail);
    }

    public Task RequestMicrophonesAsync()
    {
        Post(() =>
        {
            try
            {
                using var devices = new MMDeviceEnumerator();
                var list = new List<MicrophoneDevice>();
                foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    using (device) list.Add(new MicrophoneDevice(device.FriendlyName, device.FriendlyName));
                }
                Microphones = list;
                MicrophonesReported?.Invoke(list);
            }
            catch (Exception ex)
            {
                _log.Warn($"マイクの一覧を調べられませんでした: {ex.Message}");
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>選んだマイクの番号。名前は 31 文字で切れるため、前から一致するかで探す。</summary>
    private int FindDevice(string label)
    {
        if (label.Length == 0) return -1; // Windows の既定
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var name = WaveInEvent.GetCapabilities(i).ProductName;
            if (name.Length > 0 && label.Contains(name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        SelectedMicrophoneUnavailable?.Invoke(label);
        return -1;
    }

    public Task StartRecognitionAsync(bool processLocally, string lang, string micId, string micLabel)
    {
        LastMicError = null;
        Post(() =>
        {
            if (_transcriber is not { } transcriber) return;
            if (_recording != null && _recording.Microphone == micLabel) return;
            StopRecording();

            WaveInEvent? input = null;
            try
            {
                if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("マイクがありません。");
                int device = FindDevice(micLabel);
                input = new WaveInEvent { DeviceNumber = device, WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };
                var session = new HaasLiveSession(
                    audio => transcriber.Transcribe(audio, _settings.Current.RemoveFillers, HintsFor(transcriber)),
                    text => FinalText?.Invoke(text, false),
                    draft => PartialText?.Invoke(draft));
                var recording = new Recording { Input = input, Session = session, Microphone = micLabel, Model = transcriber };
                input.DataAvailable += (_, e) => OnAudio(recording, e.Buffer, e.BytesRecorded);
                // 録音を止めると、残りの音声を届けた後にこれが呼ばれる
                input.RecordingStopped += (_, e) => Post(() => Finish(recording, e.Exception));
                input.StartRecording();
                _recording = recording;
                LastRecognitionMode = "local";
                RecognitionModeReported?.Invoke("local");

                var name = device < 0 ? "Windows の既定のマイク" : micLabel;
                if (name != CurrentMicrophone)
                {
                    var previous = CurrentMicrophone;
                    CurrentMicrophone = name;
                    MicrophoneChanged?.Invoke(previous, name);
                }
            }
            catch (Exception ex)
            {
                input?.Dispose();
                _log.Warn($"マイクを開けませんでした: {ex.Message}");
                LastMicError = "audio-capture";
                Report("audio-capture");
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>辞書の言葉を、認識の前に伝える形にしたもの。辞書が変わったときだけ作り直す。</summary>
    private HaasHints? HintsFor(HaasTranscriber transcriber)
    {
        int version = _dictionary.Version;
        if (_hints is { } current && current.Model == transcriber && current.Version == version) return current.Hints;
        HaasHints? hints = null;
        try
        {
            hints = transcriber.CreateHints(_dictionary.HintWords().Select(w => new HaasWord(w.Written, w.Reading)));
            if (hints != null) _log.Info($"辞書の言葉を認識の前に伝えます（{hints.Vocabulary.Count} 語）");
        }
        catch (Exception ex)
        {
            // 伝えられなくても認識はでき、辞書の置き換えも働く
            _log.Warn($"辞書の言葉を認識の前に伝えられませんでした: {ex.Message}");
        }
        _hints = (transcriber, version, hints);
        return hints;
    }

    public Task StopRecognitionAsync()
    {
        Post(StopRecording);
        return Task.CompletedTask;
    }

    private void StopRecording()
    {
        var recording = _recording;
        if (recording == null) return;
        _recording = null;
        // 録音が動き出す前に止めると、停止が上書きされて録音し続けることがあるため、動き出すのを待つ
        recording.Started.Wait(TimeSpan.FromMilliseconds(500));
        try
        {
            recording.Input.StopRecording();
        }
        catch (Exception ex)
        {
            // マイクが抜かれたときなど。それまでの音声は認識する
            _log.Warn($"録音を止められませんでした: {ex.Message}");
            Finish(recording, null);
        }
    }

    private void OnAudio(Recording recording, byte[] buffer, int bytes)
    {
        recording.Started.Set();
        var samples = new float[bytes / 2];
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            sum += samples[i] * (double)samples[i];
        }
        LevelChanged?.Invoke((float)Math.Sqrt(sum / Math.Max(1, samples.Length)));

        Post(() =>
        {
            // モデルを下ろした後に届いた音声は捨てる
            if (recording.Failed || recording.Model != _transcriber) return;
            try
            {
                recording.Session.Push(samples);
                // 音声がたまっているときは、先に取り込む（下書きの読み直しで遅れを増やさない）
                while (_work.Count == 0 && recording.Session.Step()) { }
            }
            catch
            {
                recording.Failed = true;
                throw;
            }
        });
    }

    private void Finish(Recording recording, Exception? error)
    {
        if (recording.Finished) return;
        recording.Finished = true;
        recording.Input.Dispose();
        if (error != null)
        {
            _log.Warn($"録音が中断しました: {error.Message}");
            LastMicError = "audio-capture";
            if (_recording == recording) _recording = null;
            Report("audio-capture");
        }
        if (!recording.Failed && recording.Model == _transcriber) recording.Session.Flush();
    }

    public void Dispose()
    {
        if (_disposed) return;
        var unload = UnloadAsync();
        unload.Wait(TimeSpan.FromSeconds(3));
        _disposed = true;
        _work.CompleteAdding();
    }
}
