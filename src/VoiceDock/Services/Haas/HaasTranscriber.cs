using System.IO;
using Microsoft.ML.OnnxRuntime;

namespace VoiceDock.Services.Haas;

/// <summary>Haas-ja-v1.5（ONNX int8）で、ひと区切りの音声を文章にする。同時には呼ばないこと。</summary>
public sealed class HaasTranscriber : IDisposable
{
    private const int StateSize = 48640;
    private const int JointDim = 640;
    private const int Blank = 3072;
    private const int MaxSymbols = 10;
    private const int SpeakerDim = 192;
    private static readonly int[] Durations = { 0, 1, 2, 3, 4 };

    private readonly InferenceSession _encoder;
    private readonly InferenceSession _step;
    private readonly InferenceSession _joint;
    private readonly HaasMelFrontend _frontend;
    private readonly HaasTokenizer _tokenizer;
    private readonly RunOptions _run = new();

    public HaasTranscriber(string directory, int threads)
    {
        // Windows 版の ONNX Runtime は利用状況の記録が既定で有効なため、止める
        OrtEnv.Instance().DisableTelemetryEvents();
        _frontend = new HaasMelFrontend(
            ReadFloats(Path.Combine(directory, "mel_window.f32")),
            ReadFloats(Path.Combine(directory, "mel_filterbank.f32")));
        _tokenizer = new HaasTokenizer(directory);

        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
        };
        InferenceSession Load(string name) => new(Path.Combine(directory, name), options);
        try
        {
            _encoder = Load("encoder.onnx");
            _step = Load("decoder_step.onnx");
            _joint = Load("decoder_joint.onnx");
        }
        catch
        {
            _encoder?.Dispose();
            _step?.Dispose();
            throw;
        }
    }

    /// <param name="audio">16kHz・モノラルの音声</param>
    /// <param name="removeFillers">「えー」や言い直しを省いた書き方にする</param>
    public string Transcribe(ReadOnlySpan<float> audio, bool removeFillers = false)
    {
        var (mel, frames) = _frontend.Compute(audio);
        if (frames < 2) return "";

        using var melValue = OrtValue.CreateTensorValueFromMemory(mel, new long[] { 1, HaasMelFrontend.Mels, frames });
        using var speaker = OrtValue.CreateTensorValueFromMemory(new float[SpeakerDim], new long[] { 1, SpeakerDim });
        using var speakerWeight = OrtValue.CreateTensorValueFromMemory(new float[1], new long[] { 1 });
        using var outputs = _encoder.Run(_run,
            new[] { "mel", "speaker_embedding", "speaker_weight" },
            new[] { melValue, speaker, speakerWeight },
            new[] { "encoded_projected", "encoded_length" });

        int length = (int)Scalar(outputs[1]);
        var projected = outputs[0].GetTensorDataAsSpan<float>()[..(length * JointDim)].ToArray();
        return _tokenizer.Decode(Decode(projected, length, removeFillers ? 1 : 0));
    }

    /// <summary>TDT の貪欲法。1 文字出すたびに、次の文字まで何コマ進むかもモデルが答える。</summary>
    private List<int> Decode(float[] projected, int frames, int mode)
    {
        var labels = new List<int>();
        if (frames <= 0) return labels;

        var state = new float[StateSize];
        var predicted = new float[JointDim];
        var modeArray = new[] { mode };

        ReadOnlyMemory<float> FrameAt(int t) => projected.AsMemory(t * JointDim, JointDim);

        (int Token, int Duration) Pick(IReadOnlyList<OrtValue> outputs, int tokenIndex)
        {
            int token = (int)Scalar(outputs[tokenIndex]);
            int duration = Durations[(int)Scalar(outputs[tokenIndex + 1])];
            if (token == Blank && duration == 0) duration = 1;
            return (token, duration);
        }

        // 直前の文字を予測側に入れてから、そのコマで次を選ぶ
        (int, int) Step(int label, int t)
        {
            using var labelValue = OrtValue.CreateTensorValueFromMemory(new[] { label }, new long[] { 1 });
            using var stateValue = OrtValue.CreateTensorValueFromMemory(state, new long[] { 1, StateSize });
            using var modeValue = OrtValue.CreateTensorValueFromMemory(modeArray, new long[] { 1 });
            using var frameValue = OrtValue.CreateTensorValueFromMemory(FrameAt(t).ToArray(), new long[] { 1, JointDim });
            using var outputs = _step.Run(_run,
                new[] { "label", "decoder_state", "mode", "encoded_projected" },
                new[] { labelValue, stateValue, modeValue, frameValue },
                new[] { "decoder_projected", "next_decoder_state", "token", "duration" });
            outputs[0].GetTensorDataAsSpan<float>().CopyTo(predicted);
            outputs[1].GetTensorDataAsSpan<float>().CopyTo(state);
            return Pick(outputs.ToList(), 2);
        }

        (int, int) Joint(int t)
        {
            using var frameValue = OrtValue.CreateTensorValueFromMemory(FrameAt(t).ToArray(), new long[] { 1, JointDim });
            using var predictedValue = OrtValue.CreateTensorValueFromMemory(predicted, new long[] { 1, JointDim });
            using var outputs = _joint.Run(_run,
                new[] { "encoded_projected", "decoder_projected" },
                new[] { frameValue, predictedValue },
                new[] { "token", "duration" });
            return Pick(outputs.ToList(), 0);
        }

        (int Token, int Duration)? pending = Step(Blank, 0);
        int time = 0, lastTime = -1, repeats = 0;
        while (time < frames)
        {
            int labelTime = time;
            var (token, duration) = pending ?? Joint(time);
            time += duration;
            while (token == Blank && time < frames)
            {
                labelTime = time;
                (token, duration) = Joint(time);
                time += duration;
            }
            if (token == Blank) break;

            labels.Add(token);
            repeats = lastTime == labelTime ? repeats + 1 : 1;
            lastTime = labelTime;
            if (time < frames && repeats >= MaxSymbols && lastTime == time) time++;
            pending = Step(token, Math.Min(time, frames - 1));
        }
        return labels;
    }

    private static long Scalar(OrtValue value) =>
        value.GetTensorTypeAndShape().ElementDataType == Microsoft.ML.OnnxRuntime.Tensors.TensorElementType.Int64
            ? value.GetTensorDataAsSpan<long>()[0]
            : value.GetTensorDataAsSpan<int>()[0];

    private static float[] ReadFloats(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var result = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, result, 0, result.Length * sizeof(float));
        return result;
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _step.Dispose();
        _joint.Dispose();
        _run.Dispose();
    }
}
