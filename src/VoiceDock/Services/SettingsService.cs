using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using VoiceDock.Models;

namespace VoiceDock.Services;

/// <summary>
/// 設定の読み書き。保存先（AppPaths.Root）の settings.json に JSON で保存する。
/// 設定画面からの変更は即時反映（即時保存）とする。
///
/// 保存は SafeFile 経由で原子的に行い、破損時は .bak から復帰する。
/// 直接上書きしていた頃は、書き込み中の異常終了で設定が失われていた。
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly LogService _log;

    /// <summary>更新確認はバックグラウンドスレッドから設定を書くため、保存全体を直列化する。</summary>
    private readonly object _sync = new();

    public AppSettings Current { get; private set; } = new();

    /// <summary>読み込み時に本体が壊れていて、控え (.bak) から復帰できた場合 true。</summary>
    public bool RecoveredFromBackup { get; private set; }

    /// <summary>本体も控えも読めず、初期設定で起動した場合 true（設定が失われた状態）。</summary>
    public bool ResetBecauseUnreadable { get; private set; }

    /// <summary>設定変更時に発火（引数は変更後の設定）</summary>
    public event Action<AppSettings>? Changed;

    /// <summary>保存に失敗したときに発火（利用者へ知らせるため）。引数は理由の説明。</summary>
    public event Action<string>? SaveFailed;

    /// <summary>
    /// 初期化やバックアップからの復元で、設定が丸ごと置き換わったときに発火。
    /// ホットキーやスタートアップ登録など、実行中の状態を合わせ直すために使う。
    /// </summary>
    public event Action? Replaced;

    public SettingsService(LogService log)
    {
        _log = log;
    }

    public void Load()
    {
        lock (_sync)
        {
            // JSON として読めるかだけでなく、AppSettings へ変換できるかまで確かめる。
            // 型が合わない値が混じっている場合も「壊れている」と判定して .bak へ切り替える。
            var json = SafeFile.ReadAllText(AppPaths.SettingsFile, CanDeserialize, out bool fromBackup);
            if (json == null)
            {
                // ファイルが無い（初回起動）場合と、本体・控えとも壊れている場合がある
                if (System.IO.File.Exists(AppPaths.SettingsFile))
                {
                    _log.Error("設定ファイルが読み取れなかったため、初期設定で起動します");
                    ResetBecauseUnreadable = true;
                }
                Current = new AppSettings();
                return;
            }

            RecoveredFromBackup = fromBackup;
            if (fromBackup)
                _log.Warn("設定ファイルが壊れていたため、バックアップから復帰しました");

            try
            {
                Current = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                Normalize(Current);
            }
            catch (Exception ex)
            {
                // CanDeserialize を通っているので通常ここには来ない（保険）
                _log.Error($"設定ファイルの解釈に失敗したため、初期設定で起動します: {ex.Message}");
                Current = new AppSettings();
                RecoveredFromBackup = false;
                ResetBecauseUnreadable = true;
            }
        }
    }

    /// <summary>設定を書き換えて即時保存する。</summary>
    public void Update(Action<AppSettings> mutate)
    {
        AppSettings snapshot;
        lock (_sync)
        {
            mutate(Current);
            Normalize(Current);
            Save();
            snapshot = Current;
        }
        Changed?.Invoke(snapshot);
    }

    /// <summary>設定を初期状態に戻す（辞書・定型文は消さない）。</summary>
    public void ResetToDefaults()
    {
        AppSettings snapshot;
        lock (_sync)
        {
            Current = new AppSettings();
            Normalize(Current);
            Save();
            snapshot = Current;
        }
        _log.Info("設定を初期状態に戻しました");
        Changed?.Invoke(snapshot);
        Replaced?.Invoke();
    }

    /// <summary>現在の設定を JSON にする（バックアップ用）。</summary>
    public string ExportJson()
    {
        lock (_sync) return JsonSerializer.Serialize(Current, JsonOptions);
    }

    /// <summary>JSON を設定として解釈する。解釈できなければ null。</summary>
    public static AppSettings? TryParse(string json)
    {
        try { return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions); }
        catch { return null; }
    }

    /// <summary>
    /// バックアップから設定を丸ごと置き換える。
    /// 設定ファイルと同じく、危険な値（更新の確認先など）は補正してから適用する。
    /// </summary>
    public void Restore(AppSettings restored, string logMessage = "バックアップから設定を復元しました")
    {
        AppSettings snapshot;
        lock (_sync)
        {
            Current = restored;
            Normalize(Current);
            Save();
            snapshot = Current;
        }
        _log.Info(logMessage);
        Changed?.Invoke(snapshot);
        Replaced?.Invoke();
    }

    /// <summary>
    /// 読み込んだ値のうち、不正だと危険なものを安全側へ補正する。
    /// 特に更新の確認先は、設定ファイルを書き換えられた場合に
    /// 任意の実行ファイルを取得させられないよう、GitHub の HTTPS に限定する。
    /// </summary>
    private void Normalize(AppSettings s)
    {
        // 手で編集したファイルやバックアップに null が書かれていても、後の処理で落ちないようにする
        // （落ちると、設定がまるごと初期化されたり、復元が途中で止まったりする）
        var defaults = new AppSettings();
        s.Hotkey ??= defaults.Hotkey;
        s.UndoHotkey ??= defaults.UndoHotkey;
        s.RecognitionLanguage ??= defaults.RecognitionLanguage;
        s.UpdateApiUrl ??= defaults.UpdateApiUrl;
        s.MicrophoneDeviceId ??= "";
        s.MicrophoneLabel ??= "";
        if (!Enum.IsDefined(s.HotkeyMode)) s.HotkeyMode = defaults.HotkeyMode;
        if (!Enum.IsDefined(s.InputMethod)) s.InputMethod = defaults.InputMethod;
        if (!Enum.IsDefined(s.NewlineMode)) s.NewlineMode = defaults.NewlineMode;
        if (!Enum.IsDefined(s.Browser)) s.Browser = defaults.Browser;
        if (!Enum.IsDefined(s.CharacterWidth)) s.CharacterWidth = defaults.CharacterWidth;
        if (!Enum.IsDefined(s.UpdateCheckMode)) s.UpdateCheckMode = defaults.UpdateCheckMode;
        if (!Enum.IsDefined(s.OverlayPosition)) s.OverlayPosition = defaults.OverlayPosition;

        if (!IsAllowedUpdateUrl(s.UpdateApiUrl))
        {
            _log.Warn($"更新の確認先が許可されていない URL のため、既定値に戻しました: {s.UpdateApiUrl}");
            s.UpdateApiUrl = new AppSettings().UpdateApiUrl;
        }

        // マイクの装置 ID はブラウザへの指示に載るため、想定外の文字や長さは受け付けない（既定のマイクに戻す）
        if (s.MicrophoneDeviceId.Length > 200 || s.MicrophoneDeviceId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '_' or '-')))
        {
            s.MicrophoneDeviceId = "";
            s.MicrophoneLabel = "";
        }
        if (s.MicrophoneLabel.Length > 200) s.MicrophoneLabel = s.MicrophoneLabel[..200];

        // 選べない秒数が書かれていた場合は既定の 30 秒に戻す
        if (!AppSettings.SilenceAutoStopChoices.Contains(s.SilenceAutoStopSeconds))
            s.SilenceAutoStopSeconds = 30;

        // 対応していない言語コードが書かれていた場合は日本語に戻す
        if (!RecognitionLanguages.IsSupported(s.RecognitionLanguage))
            s.RecognitionLanguage = RecognitionLanguages.Japanese;

        // JSON から復元した辞書は、初期化子で指定した「大文字小文字を区別しない」比較を
        // 引き継がない。そのままだと Notepad と notepad が別扱いになり、
        // アプリ別の入力方式が効かなくなるため、毎回作り直す。
        s.AppInputMethods = WithIgnoreCase(s.AppInputMethods);
        s.AppNewlineModes = WithIgnoreCase(s.AppNewlineModes);
        s.WindowPlacements ??= new Dictionary<string, string>();
    }

    /// <summary>アプリ名をキーにした表を、大文字小文字を区別しない比較で作り直す（null なら空にする）。</summary>
    private static Dictionary<string, T> WithIgnoreCase<T>(Dictionary<string, T>? map)
    {
        if (map is null) return new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        return ReferenceEquals(map.Comparer, StringComparer.OrdinalIgnoreCase)
            ? map
            : new Dictionary<string, T>(map, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>更新の確認先として許可する URL か（HTTPS かつ GitHub のみ）。</summary>
    public static bool IsAllowedUpdateUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>内容が AppSettings として読み込めるか（破損判定に使う）。</summary>
    private static bool CanDeserialize(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(text, JsonOptions) != null;
        }
        catch
        {
            return false;
        }
    }

    private void Save()
    {
        try
        {
            AppPaths.EnsureDirectories();
            SafeFile.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(Current, JsonOptions));
        }
        catch (Exception ex)
        {
            // 黙って失敗すると、利用者は変更が保存されたと思い込んでしまう
            _log.Error($"設定ファイルの保存に失敗しました: {ex.Message}");
            SaveFailed?.Invoke(UserMessage.Describe(ex));
        }
    }
}
