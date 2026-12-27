using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace VoiceDock.Services.Haas;

/// <summary>ダウンロードの進み具合。</summary>
public readonly record struct HaasProgress(long Received, long Total);

/// <summary>
/// Haas のモデルファイルの置き場所・ダウンロード・削除。配布元の版（コミット）と
/// SHA256 を固定し、内容が一致したファイルだけを使う。
/// </summary>
public sealed class HaasModelStore
{
    private sealed record ModelFile(string Name, long Size, string Sha256);

    private const string Revision = "c456bae7792f550169e40c6141ce311f112795c7";

    public const string SourcePage = "https://huggingface.co/third-intelligence/Haas-ja-v1.5-ONNX";

    private static readonly ModelFile[] Files =
    {
        new("config.json", 829, "e3ccbbed7eb0e69088bfe80bf33a5daa1784875af8fda99095614c22bcd5c7b9"),
        new("vocab.json", 23661, "156c91933e9297a962ace483cf6a82af744e973c68ed6087b9b283ea0ed5c0d0"),
        new("tokenizer.json", 405686, "84b89b105a1fad5df41331da14326f3edb80ecb9970a9bda5f1892b5c278a832"),
        new("mel_window.f32", 1600, "6a66c2c694505b41b8987c4885a618e1a32612b43a4935a208a3c9c956b22d02"),
        new("mel_filterbank.f32", 131584, "eb5cf9eb93b8038062ebc849b14ec85098abe1c915bc22262be8ad336bcf563a"),
        new("decoder_joint.onnx", 7893705, "4b3e45d2570df3050f403e4394738910d6ee91c252701e2c87ff82712adfa871"),
        new("decoder_step.onnx", 25046229, "37b3ee9e7b6b122ec78921d335aac36974c71e1d189db7bc16bc3fc5013581ea"),
        new("encoder.onnx", 1046376, "b273cdd8d185dfcac1814fde5bf7065af3f0f98fd699ddc6eb796c31fbbd80a1"),
        new("encoder_weights.bin", 655100928, "5bdc29727071800d5164282b04024703d8bda5e4eeae5b8d5db9a57f3fc9072d"),
    };

    public static long TotalBytes { get; } = Files.Sum(f => f.Size);

    public string Directory { get; }

    public HaasModelStore(string root) => Directory = Path.Combine(root, "models", "haas-ja-v1.5-int8");

    /// <summary>必要なファイルがそろっているか（大きさで見る。内容はダウンロード時に確かめている）。</summary>
    public bool IsInstalled => Files.All(f => SizeOf(f.Name) == f.Size);

    private long SizeOf(string name)
    {
        var info = new FileInfo(Path.Combine(Directory, name));
        return info.Exists ? info.Length : -1;
    }

    public void Delete()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
    }

    /// <summary>足りないファイルをダウンロードする。中断しても、次は続きから取得する。</summary>
    public async Task DownloadAsync(IProgress<HaasProgress>? progress, CancellationToken ct)
    {
        System.IO.Directory.CreateDirectory(Directory);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VoiceDock");

        long done = 0;
        foreach (var file in Files)
        {
            var path = Path.Combine(Directory, file.Name);
            if (SizeOf(file.Name) != file.Size) await DownloadFileAsync(http, file, path, done, progress, ct);
            done += file.Size;
            progress?.Report(new HaasProgress(done, TotalBytes));
        }
    }

    private async Task DownloadFileAsync(HttpClient http, ModelFile file, string path, long before,
        IProgress<HaasProgress>? progress, CancellationToken ct)
    {
        var part = path + ".part";
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > file.Size) have = 0;

        if (have < file.Size)
        {
            var url = $"{SourcePage}/resolve/{Revision}/Haas-ja-v1.5-int8/{file.Name}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await SendAsync(http, request, ct);
            if (response.StatusCode != HttpStatusCode.PartialContent) have = 0;

            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None);
            var buffer = new byte[1 << 17];
            long received = have, reported = have;
            while (true)
            {
                // 通信が止まったまま待ち続けないようにする
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                int read;
                try { read = await source.ReadAsync(buffer, idle.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new HaasDownloadException("配布元からの応答が途絶えました。");
                }
                if (read == 0) break;
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                if (received - reported >= 1 << 20)
                {
                    reported = received;
                    progress?.Report(new HaasProgress(before + received, TotalBytes));
                }
            }
        }

        if (new FileInfo(part).Length < file.Size)
            throw new HaasDownloadException("ダウンロードが途中で終わりました。もう一度実行すると続きから取得します。");

        string hash;
        await using (var stream = File.OpenRead(part))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        if (hash != file.Sha256)
        {
            File.Delete(part);
            throw new HaasDownloadException($"ダウンロードした {file.Name} の内容が一致しません。もう一度実行してください。");
        }
        File.Move(part, path, overwrite: true);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(60));
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HaasDownloadException("配布元が応答しません。");
        }
        response.EnsureSuccessStatusCode();
        return response;
    }
}

/// <summary>ダウンロードの失敗。Message は、そのまま利用者に見せてよい日本語。</summary>
public sealed class HaasDownloadException(string message) : Exception(message);
