namespace VoiceDock.Services.Haas;

/// <summary>
/// 届き続ける音声を無音の切れ目で区切り、区切りごとに認識する（Haas-ASR の「下書き」方式）。
/// 話している途中は、開いている区切り全体を約 1 秒ごとに読み直して下書きを出す。
/// 声が途切れたら先に読んでおき、そのまま無音が続けば、読み直さずにその文章で確定する
/// （確定してから読むと、表示から入力までの待ち時間が延びるため）。
/// </summary>
public sealed class HaasLiveSession
{
    private const int SampleRate = 16000;
    private const int FrameSize = SampleRate / 10;
    private const int PauseSamples = SampleRate * 7 / 10;   // 0.7 秒の無音で区切る
    private const int EarlyReadSilence = SampleRate * 3 / 10; // この無音で、確定に備えて先に読む
    private const int MaxSamples = 14 * SampleRate;         // 区切りの上限
    private const int CutSearchSamples = 3 * SampleRate;    // 上限で切るときに静かな所を探す幅
    private const int MinAudioSamples = SampleRate * 8 / 10;
    private const int MinSpeechSamples = SampleRate * 3 / 10;
    private const int DraftInterval = SampleRate;
    private const int FloorFrames = 100;                    // 雑音の大きさは直近 10 秒の最小で見る
    private const double FloorMarginDb = 6;
    private static readonly double LoudDb = 20 * Math.Log10(0.012); // これより大きければ常に声
    private const double QuietDb = -70;                             // これより小さければ常に無音

    private readonly Func<float[], string> _read;
    private readonly Action<string> _final;
    private readonly Action<string> _draft;

    private readonly List<float> _phrase = new();
    private readonly List<float> _input = new();
    private readonly Queue<double> _levels = new();
    private readonly Queue<(float[] Audio, string? Text)> _ended = new();
    private int _speech, _silence, _readLength;
    private string _readText = "";

    public HaasLiveSession(Func<float[], string> read, Action<string> final, Action<string> draft)
    {
        _read = read;
        _final = final;
        _draft = draft;
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        foreach (var s in samples) _input.Add(s);
        int whole = _input.Count - _input.Count % FrameSize;
        for (int start = 0; start < whole; start += FrameSize)
            PushFrame(_input.GetRange(start, FrameSize).ToArray());
        _input.RemoveRange(0, whole);
    }

    /// <summary>次の仕事（終わった区切りの確定、または下書きの読み直し）を 1 つ行う。</summary>
    public bool Step()
    {
        if (_ended.Count > 0)
        {
            Commit(_ended.Dequeue());
            return true;
        }
        if (!Readable || AlreadyRead) return false;
        if (_silence < EarlyReadSilence && _phrase.Count - _readLength < DraftInterval) return false;
        _readLength = _phrase.Count;
        _readText = _read(_phrase.ToArray());
        _draft(_readText);
        return true;
    }

    /// <summary>残りをすべて確定する。</summary>
    public void Flush()
    {
        if (_input.Count > 0)
        {
            PushFrame(_input.ToArray());
            _input.Clear();
        }
        while (_speech > 0) _ended.Enqueue(TakePhrase());
        while (_ended.Count > 0) Commit(_ended.Dequeue());
        Reset();
    }

    /// <summary>最後の声のあと、少し間を置いた所まで読み終えているか（もう読み直さなくてよいか）。</summary>
    private bool AlreadyRead => _silence >= EarlyReadSilence && _readLength >= _phrase.Count - _silence + EarlyReadSilence;

    private void Commit((float[] Audio, string? Text) phrase)
    {
        var text = phrase.Text ?? _read(phrase.Audio);
        if (text.Length > 0) _final(text);
    }

    private bool Readable => _phrase.Count >= MinAudioSamples && _speech >= MinSpeechSamples;

    private void PushFrame(float[] frame)
    {
        bool silent = IsSilent(frame);
        if (silent && _speech == 0) return; // 話し始める前の無音は持たない

        _phrase.AddRange(frame);
        if (silent)
        {
            _silence += frame.Length;
            // 短い物音のあとに無音が続いたものは、区切りにしない
            if (_silence >= PauseSamples && !Readable) Reset();
        }
        else
        {
            _silence = 0;
            _speech += frame.Length;
        }

        if (_phrase.Count >= MaxSamples || (Readable && _silence >= PauseSamples))
        {
            _ended.Enqueue(TakePhrase());
        }
    }

    private (float[] Audio, string? Text) TakePhrase()
    {
        var audio = _phrase.ToArray();
        if (audio.Length < MaxSamples)
        {
            var known = AlreadyRead ? _readText : null;
            Reset();
            return (audio, known);
        }
        int cut = QuietestCut(audio);
        var head = audio[..cut];
        int rest = audio.Length - cut, silence = _silence;
        Reset();
        if (rest > silence)
        {
            _phrase.AddRange(audio[cut..]);
            _silence = Math.Min(silence, rest);
            _speech = rest - _silence;
        }
        return (head, null);
    }

    private static int QuietestCut(float[] audio)
    {
        const int window = SampleRate / 10;
        int limit = Math.Min(audio.Length, MaxSamples);
        int first = Math.Max(0, limit - CutSearchSamples);
        if (limit - first <= window) return limit;

        double energy = 0;
        for (int i = first; i < first + window; i++) energy += audio[i] * (double)audio[i];
        double best = energy;
        int bestStart = first;
        for (int start = first + 1; start + window <= limit; start++)
        {
            energy += audio[start + window - 1] * (double)audio[start + window - 1]
                      - audio[start - 1] * (double)audio[start - 1];
            if (energy < best)
            {
                best = energy;
                bestStart = start;
            }
        }
        return bestStart + window / 2;
    }

    private bool IsSilent(float[] frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += s * (double)s;
        double level = 20 * Math.Log10(Math.Max(Math.Sqrt(sum / Math.Max(1, frame.Length)), 1e-10));
        _levels.Enqueue(level);
        while (_levels.Count > FloorFrames) _levels.Dequeue();
        double threshold = Math.Min(Math.Max(_levels.Min() + FloorMarginDb, QuietDb), LoudDb);
        return level < threshold;
    }

    private void Reset()
    {
        _phrase.Clear();
        _speech = _silence = _readLength = 0;
    }
}
