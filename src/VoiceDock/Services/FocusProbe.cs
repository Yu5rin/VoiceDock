using System.Diagnostics;
using System.Windows.Automation;

namespace VoiceDock.Services;

/// <summary>
/// いまキー入力の行き先になっている部品を、UI Automation で調べる。
///
/// Edge・Chrome・Electron 製のアプリでは、ページのどこを押してもウィンドウとしてはキー入力の行き先が残るため、
/// 入力欄から外れたことが GetGUIThreadInfo では分からない。
/// 相手のアプリが答えないこともあるので、別のスレッドで調べ、待つ時間を区切る。
/// ふだんは数ミリ秒。ブラウザへの初めての問い合わせだけ 0.5 秒ほどかかる（実測 454ms）ため、先に WarmUp しておく。
/// </summary>
public static class FocusProbe
{
    /// <summary>文字を入れる前に待つ上限。超えたら「分からない」として、これまでどおり送る。</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// 入力待ちの文章があるときに待つ上限。ブラウザへの初めての問い合わせも待ち、話した順や「送信」が前後しないようにする。
    /// </summary>
    private static readonly TimeSpan PatientLimit = TimeSpan.FromMilliseconds(600);

    /// <summary>これより長く返らない問い合わせは、相手が固まっているとみなして待たない。</summary>
    private const long StuckMs = 1000;

    private static readonly object Sync = new();
    private static Task<FocusSnapshot>? _running;
    private static long _startedAtTick;

    /// <summary>結果は使わずに問い合わせておく（初めての問い合わせの遅れを、話している間に済ませる）。</summary>
    public static void WarmUp()
    {
        if (!IsSelfForeground()) _ = Start(out _);
    }

    /// <summary>調べる。問い合わせ中なら、その答えを待つ。時間内に分からなければ Obtained が false。</summary>
    public static FocusSnapshot Probe(bool patient = false)
    {
        // 自分の画面を調べると、答える側の UI スレッドを自分で止めてしまう
        if (IsSelfForeground()) return default;
        var task = Start(out bool stuck);
        if (stuck) return default;
        return task.Wait(patient ? PatientLimit : Limit) ? task.Result : default;
    }

    public static Task<FocusSnapshot> ProbeAsync() =>
        IsSelfForeground() ? Task.FromResult(default(FocusSnapshot)) : Start(out _);

    public static bool IsSelfForeground() => TextInjector.GetForegroundProcessId() == Environment.ProcessId;

    private static Task<FocusSnapshot> Start(out bool stuck)
    {
        lock (Sync)
        {
            stuck = false;
            if (_running is { IsCompleted: false })
            {
                stuck = Environment.TickCount64 - _startedAtTick > StuckMs;
                return _running;
            }
            _startedAtTick = Environment.TickCount64;
            return _running = Task.Run(Read);
        }
    }

    private static FocusSnapshot Read()
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var element = AutomationElement.FocusedElement;
            if (element == null) return default;
            var current = element.Current;
            bool hasValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out var value);
            return new FocusSnapshot(true,
                current.ControlType.ProgrammaticName.Replace("ControlType.", ""),
                current.FrameworkId ?? "",
                current.IsPassword,
                current.IsEnabled,
                hasValue,
                hasValue && ((ValuePattern)value).Current.IsReadOnly,
                element.TryGetCurrentPattern(TextPattern.Pattern, out _),
                string.Join(".", element.GetRuntimeId() ?? Array.Empty<int>()),
                (int)watch.ElapsedMilliseconds);
        }
        catch
        {
            // 調べている間に部品が消えた、相手が答えない等。分からない扱いにする
            return default;
        }
    }
}
