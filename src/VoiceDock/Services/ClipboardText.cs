using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace VoiceDock.Services;

/// <summary>
/// 文字をクリップボードへ入れる。UI スレッドから呼ぶこと。
///
/// WPF の Clipboard.SetDataObject(文字, true) は、クリップボードを続けて 2 回開く（中身の予約と、中身の書き出し）。
/// 1 回目で「変わった」という知らせがほかのソフトへ届くため、クリップボードの履歴をとるソフトが
/// 動いていると、2 回目とぶつかって失敗しやすい。しかも、相手が予約中の中身を読もうとすると
/// VoiceDock の返事を待ち、VoiceDock は相手が閉じるのを待つので、待っても空かない。
/// そこで、1 回開いた間に中身まで入れ終える。ほかのソフトが使っているときは、空くまで少し待つ。
/// </summary>
public static class ClipboardText
{
    private const int MaxAttempts = 20;
    private const int RetryDelayMs = 50;

    /// <summary>失敗の原因を残すログ（App が設定する）。</summary>
    public static LogService? Log { get; set; }

    /// <summary>クリップボードの持ち主にする、画面に出ないウィンドウ（持ち主が無いと中身を入れられない）。</summary>
    private static HwndSource? _owner;

    /// <summary>文字を入れる。できなかったときは、利用者に見せる理由を返す（できたときは null）。</summary>
    public static string? TrySet(string text)
    {
        try
        {
            _owner ??= new HwndSource(new HwndSourceParameters("VoiceDock Clipboard") { ParentWindow = HWND_MESSAGE });
            string holder = "";
            int error = 0;
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                if (attempt > 0) Thread.Sleep(RetryDelayMs);
                if (OpenClipboard(_owner.Handle))
                {
                    try
                    {
                        Write(text);
                        return null;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                error = Marshal.GetLastWin32Error();
                var name = HolderName();
                if (name.Length > 0) holder = name;
            }

            Log?.Error($"クリップボードを開けませんでした (エラー {error}、使っているアプリ: {(holder.Length > 0 ? holder : "不明")})");
            return holder.Length > 0
                ? $"ほかのアプリ（{holder}）がクリップボードを使っています。少し待ってからもう一度お試しください。"
                : "ほかのアプリがクリップボードを使っています。少し待ってからもう一度お試しください。";
        }
        catch (Exception ex)
        {
            Log?.Error($"クリップボードに文字を入れられませんでした: {ex}");
            return UserMessage.Describe(ex);
        }
    }

    /// <summary>開いたクリップボードを空にして、文字を入れる。</summary>
    private static void Write(string text)
    {
        // 末尾の 0 を含めた UTF-16 の並びを渡す。渡した後のメモリは Windows が持つ
        var chars = (text + '\0').ToCharArray();
        var memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)((ulong)chars.Length * sizeof(char)));
        if (memory == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        bool handedOver = false;
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            Marshal.Copy(chars, 0, pointer, chars.Length);
            GlobalUnlock(memory);

            if (!EmptyClipboard()) throw new System.ComponentModel.Win32Exception();
            if (SetClipboardData(CF_UNICODETEXT, memory) == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            handedOver = true;
        }
        finally
        {
            if (!handedOver) GlobalFree(memory);
        }
    }

    /// <summary>いまクリップボードを開いているアプリの名前。分からなければ空文字。</summary>
    private static string HolderName()
    {
        try
        {
            var hwnd = GetOpenClipboardWindow();
            if (hwnd == IntPtr.Zero) return "";
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return "";
        }
    }

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("user32.dll")]
    private static extern IntPtr GetOpenClipboardWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
