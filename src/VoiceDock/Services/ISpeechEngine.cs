namespace VoiceDock.Services;

/// <summary>認識の実行役（ブラウザの Web Speech API、またはこの PC の中の Haas）。</summary>
public interface ISpeechEngine
{
    /// <summary>音声入力を始められる状態か。</summary>
    bool IsConnected { get; }

    /// <summary>停止したあと、最後の確定テキストが届くまで待つ時間。</summary>
    TimeSpan FinalGrace { get; }

    string? CurrentMicrophone { get; }
    IReadOnlyList<MicrophoneDevice> Microphones { get; }
    (string Detail, DateTime At)? LastRecognitionError { get; }
    string? LastRecognitionMode { get; }
    string? LastMicError { get; }
    void ClearMicError();

    event Action<IReadOnlyList<MicrophoneDevice>>? MicrophonesReported;
    event Action<string>? SelectedMicrophoneUnavailable;
    event Action<string?, string>? MicrophoneChanged;
    event Action<string, bool>? FinalText;
    event Action<string>? PartialText;
    event Action<float>? LevelChanged;
    event Action? Ready;
    event Action<string>? RecognitionError;
    event Action<string>? RecognitionModeReported;

    Task StartRecognitionAsync(bool processLocally, string lang, string micId, string micLabel);
    Task StopRecognitionAsync();
    Task RequestMicrophonesAsync();
}
