using VoiceDock.Models;
using VoiceDock.Services;
using VoiceDock.Services.Haas;

namespace VoiceDock.UI;

/// <summary>設定画面に表示する、いまの実際の状態。</summary>
/// <param name="HotkeyRegistered">音声入力のホットキーが使える状態か</param>
/// <param name="UndoHotkeyRegistered">取り消しのホットキーが使える状態か</param>
/// <param name="BrowserName">認識に使っているブラウザ（起動していなければ null）</param>
/// <param name="EngineFailed">認識用ブラウザを起動できていないか</param>
/// <param name="Restarting">認識用ブラウザを起動し直している最中か</param>
public sealed record SettingsStatus(bool HotkeyRegistered, bool UndoHotkeyRegistered, string? BrowserName,
    bool EngineFailed, bool Restarting);

/// <summary>設定画面がアプリ本体に頼む操作。</summary>
public sealed class SettingsHost
{
    public required Func<HotkeySpec, bool> ApplyHotkey { get; init; }
    public required Func<HotkeySpec, bool> ApplyUndoHotkey { get; init; }
    public required Action<bool> SetHotkeyCapture { get; init; }
    public required Func<SettingsStatus> GetStatus { get; init; }
    public required Action OpenDictionary { get; init; }
    public required Action OpenSnippets { get; init; }
    public required Action OpenAppRules { get; init; }
    public required Action OpenDiagnostics { get; init; }
    public required Action OpenHelp { get; init; }
    public required Action OpenLog { get; init; }
    public required Action OpenDataFolder { get; init; }
    public required Action CheckUpdate { get; init; }
    public required Action RestartBrowser { get; init; }
    public required Func<bool> CloseRelatedWindows { get; init; }
    public required Func<BackupContents, bool> RestoreBackup { get; init; }
    public required Action Reopen { get; init; }
    public required HaasInstaller Installer { get; init; }
    public required Action DeleteModel { get; init; }
}
