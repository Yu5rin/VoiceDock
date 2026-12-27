// このフォルダの認識処理は、Haas-ASR（Copyright Third Intelligence, Apache License 2.0）の
// ondevice/ 以下の Python 実装を C# に移したもの。
using System.IO;

namespace VoiceDock.Services.Haas;

/// <summary>16kHz の音声を、モデルが受け取る対数メル特徴量にする。</summary>
public sealed class HaasMelFrontend
{
    public const int Mels = 128;
    private const int FftSize = 512;
    public const int Hop = 160;
    private const float Preemphasis = 0.97f;
    private const float LogGuard = 5.960464477539063e-08f;
    private const double StdEps = 1e-5;
    private const int Bins = FftSize / 2 + 1;

    private readonly float[] _window = new float[FftSize];
    private readonly float[] _filterbank;
    private readonly double[] _cos = new double[FftSize / 2];
    private readonly double[] _sin = new double[FftSize / 2];

    public HaasMelFrontend(float[] window, float[] filterbank)
    {
        if (window.Length > FftSize || filterbank.Length != Mels * Bins)
            throw new InvalidDataException("メル変換の係数の大きさが合いません。");
        window.CopyTo(_window, (FftSize - window.Length) / 2);
        _filterbank = filterbank;
        for (int i = 0; i < FftSize / 2; i++)
        {
            _cos[i] = Math.Cos(-2 * Math.PI * i / FftSize);
            _sin[i] = Math.Sin(-2 * Math.PI * i / FftSize);
        }
    }

    /// <summary>[メルの帯 × 時間] の順に並べた特徴量と、時間方向の長さを返す。</summary>
    public (float[] Data, int Frames) Compute(ReadOnlySpan<float> audio)
    {
        int frames = audio.Length / Hop;
        if (frames == 0) return (Array.Empty<float>(), 0);

        var signal = new float[audio.Length + FftSize];
        const int half = FftSize / 2;
        signal[half] = audio[0];
        for (int i = 1; i < audio.Length; i++) signal[half + i] = audio[i] - Preemphasis * audio[i - 1];

        var mel = new float[Mels * frames];
        var re = new double[FftSize];
        var im = new double[FftSize];
        var power = new float[Bins];
        for (int t = 0; t < frames; t++)
        {
            for (int i = 0; i < FftSize; i++)
            {
                re[i] = signal[t * Hop + i] * _window[i];
                im[i] = 0;
            }
            Fft(re, im);
            for (int k = 0; k < Bins; k++)
            {
                float r = (float)re[k], m = (float)im[k];
                power[k] = r * r + m * m;
            }
            for (int b = 0; b < Mels; b++)
            {
                float sum = 0;
                int offset = b * Bins;
                for (int k = 0; k < Bins; k++) sum += _filterbank[offset + k] * power[k];
                mel[b * frames + t] = MathF.Log(sum + LogGuard);
            }
        }

        // 帯ごとに、平均 0・標準偏差 1 にそろえる
        for (int b = 0; b < Mels; b++)
        {
            var row = mel.AsSpan(b * frames, frames);
            double mean = 0;
            foreach (var v in row) mean += v;
            mean /= frames;
            double variance = 0;
            foreach (var v in row) variance += (v - mean) * (v - mean);
            double std = frames > 1 ? Math.Sqrt(variance / (frames - 1)) : 0;
            for (int t = 0; t < frames; t++) row[t] = (float)((row[t] - mean) / (std + StdEps));
        }
        return (mel, frames);
    }

    private void Fft(double[] re, double[] im)
    {
        for (int i = 1, j = 0; i < FftSize; i++)
        {
            int bit = FftSize >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int step = FftSize / len;
            for (int i = 0; i < FftSize; i += len)
            {
                for (int k = 0; k < len / 2; k++)
                {
                    double wr = _cos[k * step], wi = _sin[k * step];
                    int a = i + k, b = a + len / 2;
                    double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr;
                    im[b] = im[a] - xi;
                    re[a] += xr;
                    im[a] += xi;
                }
            }
        }
    }
}
