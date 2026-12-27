namespace VoiceDock.Services;

/// <summary>
/// いま使っている認識の実行役へ取り次ぐ。設定で認識方式を切り替えても、
/// 利用側（音声入力の制御・設定画面）はつなぎ直さなくてよい。
/// </summary>
public sealed class SpeechEngineRouter : ISpeechEngine
{
    public SpeechEngineRouter(ISpeechEngine initial, params ISpeechEngine[] others)
    {
        Active = initial;
        foreach (var engine in others.Prepend(initial)) Forward(engine);
    }

    public ISpeechEngine Active { get; set; }

    private void Forward(ISpeechEngine e)
    {
        // 切り替えた後に、前の実行役から届いたものは捨てる（確定テキストは止めた直後に届くため通す）
        e.MicrophonesReported += x => { if (e == Active) MicrophonesReported?.Invoke(x); };
        e.SelectedMicrophoneUnavailable += x => { if (e == Active) SelectedMicrophoneUnavailable?.Invoke(x); };
        e.MicrophoneChanged += (a, b) => { if (e == Active) MicrophoneChanged?.Invoke(a, b); };
        e.FinalText += (a, b) => FinalText?.Invoke(a, b);
        e.PartialText += x => { if (e == Active) PartialText?.Invoke(x); };
        e.LevelChanged += x => { if (e == Active) LevelChanged?.Invoke(x); };
        e.Ready += () => { if (e == Active) Ready?.Invoke(); };
        e.RecognitionError += x => { if (e == Active) RecognitionError?.Invoke(x); };
        e.RecognitionModeReported += x => { if (e == Active) RecognitionModeReported?.Invoke(x); };
    }

    public bool IsConnected => Active.IsConnected;
    public TimeSpan FinalGrace => Active.FinalGrace;
    public string? CurrentMicrophone => Active.CurrentMicrophone;
    public IReadOnlyList<MicrophoneDevice> Microphones => Active.Microphones;
    public (string Detail, DateTime At)? LastRecognitionError => Active.LastRecognitionError;
    public string? LastRecognitionMode => Active.LastRecognitionMode;
    public string? LastMicError => Active.LastMicError;
    public void ClearMicError() => Active.ClearMicError();

    public event Action<IReadOnlyList<MicrophoneDevice>>? MicrophonesReported;
    public event Action<string>? SelectedMicrophoneUnavailable;
    public event Action<string?, string>? MicrophoneChanged;
    public event Action<string, bool>? FinalText;
    public event Action<string>? PartialText;
    public event Action<float>? LevelChanged;
    public event Action? Ready;
    public event Action<string>? RecognitionError;
    public event Action<string>? RecognitionModeReported;

    public Task StartRecognitionAsync(bool processLocally, string lang, string micId, string micLabel) =>
        Active.StartRecognitionAsync(processLocally, lang, micId, micLabel);
    public Task StopRecognitionAsync() => Active.StopRecognitionAsync();
    public Task RequestMicrophonesAsync() => Active.RequestMicrophonesAsync();
}
