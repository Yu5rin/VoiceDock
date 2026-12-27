namespace VoiceDock.Services.Haas;

/// <summary>
/// モデルのダウンロードの進行役。設定画面を閉じても続くように、画面の外で持つ。
/// UI スレッドから使うこと。
/// </summary>
public sealed class HaasInstaller
{
    private readonly LogService _log;
    private CancellationTokenSource? _cts;

    public HaasInstaller(LogService log, HaasModelStore store)
    {
        _log = log;
        Store = store;
    }

    public HaasModelStore Store { get; }
    public bool IsDownloading => _cts != null;
    public HaasProgress Progress { get; private set; }

    /// <summary>直前のダウンロードが失敗した理由（無ければ null）。</summary>
    public string? Error { get; private set; }

    /// <summary>ダウンロードできたら、認識方式を Haas に切り替えるか。</summary>
    public bool SwitchWhenDone { get; private set; }

    /// <summary>ダウンロードが終わったとき（引数は Haas に切り替えるか）。</summary>
    public event Action<bool>? Completed;

    public async void Start(bool switchWhenDone)
    {
        SwitchWhenDone |= switchWhenDone;
        if (IsDownloading) return;
        Error = null;
        var cts = _cts = new CancellationTokenSource();
        Progress = new HaasProgress(0, HaasModelStore.TotalBytes);
        _log.Info("Haas のモデルのダウンロードを始めます");
        try
        {
            var progress = new Progress<HaasProgress>(p => Progress = p);
            await Task.Run(() => Store.DownloadAsync(progress, cts.Token), cts.Token);
            _log.Info("Haas のモデルのダウンロードが終わりました");
            _cts = null;
            bool switchNow = SwitchWhenDone;
            SwitchWhenDone = false;
            Completed?.Invoke(switchNow);
        }
        catch (OperationCanceledException)
        {
            _log.Info("Haas のモデルのダウンロードを中止しました");
            SwitchWhenDone = false;
        }
        catch (Exception ex)
        {
            _log.Warn($"Haas のモデルをダウンロードできませんでした: {ex}");
            Error = ex is HaasDownloadException ? ex.Message : UserMessage.Describe(ex);
            SwitchWhenDone = false;
        }
        finally
        {
            _cts = null;
            cts.Dispose();
        }
    }

    public void Cancel() => _cts?.Cancel();
}
