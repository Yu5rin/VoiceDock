using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VoiceDock.Services;

/// <summary>動作チェックで使う、前面のアプリの情報（利用者に分かる名前と、権限の高さ）。</summary>
public static class ForegroundAppInfo
{
    /// <param name="DisplayName">製品名などの分かる名前。取れなければ空文字。</param>
    /// <param name="HigherPrivilege">
    /// VoiceDock より高い権限（管理者）で動いているか。高いと、キー入力は黙って捨てられる。分からなければ null。
    /// </param>
    public readonly record struct Result(string DisplayName, bool? HigherPrivilege);

    /// <summary>前面のアプリが、VoiceDock より高い権限で動いていると分かっているか。</summary>
    public static bool IsForegroundHigher()
    {
        int pid = TextInjector.GetForegroundProcessId();
        if (pid == 0) return false;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (process == IntPtr.Zero) return Marshal.GetLastWin32Error() == ErrorAccessDenied;
        try { return IsHigher(process) == true; }
        finally { CloseHandle(process); }
    }

    public static Result Inspect(string processName)
    {
        try
        {
            var hwnd = TextInjector.GetForegroundWindowHandle();
            if (hwnd == IntPtr.Zero) return new Result("", null);
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return new Result("", null);

            var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero)
                return new Result("", Marshal.GetLastWin32Error() == ErrorAccessDenied ? true : null);
            try
            {
                return new Result(DisplayNameOf(process, hwnd, processName), IsHigher(process));
            }
            finally
            {
                CloseHandle(process);
            }
        }
        catch
        {
            return new Result("", null);
        }
    }

    private static string DisplayNameOf(IntPtr process, IntPtr hwnd, string processName)
    {
        // ストアアプリは入れ物のプロセスになるため、ウィンドウの題名を使う
        if (string.Equals(processName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            return title.ToString().Trim();
        }
        try
        {
            var path = new StringBuilder(1024);
            int size = path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref size)) return "";
            var name = FileVersionInfo.GetVersionInfo(path.ToString()).FileDescription?.Trim() ?? "";
            return string.Equals(name, processName, StringComparison.OrdinalIgnoreCase) ? "" : name;
        }
        catch
        {
            return "";
        }
    }

    private static bool? IsHigher(IntPtr process)
    {
        var mine = IntegrityLevel(GetCurrentProcess(), out _);
        var theirs = IntegrityLevel(process, out bool denied);
        if (denied) return true;
        if (mine == null || theirs == null) return null;
        return theirs > mine;
    }

    private static uint? IntegrityLevel(IntPtr process, out bool denied)
    {
        denied = false;
        if (!OpenProcessToken(process, TokenQuery, out var token))
        {
            denied = Marshal.GetLastWin32Error() == ErrorAccessDenied;
            return null;
        }
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int length);
            if (length <= 0) return null;
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _)) return null;
                var sid = Marshal.ReadIntPtr(buffer);
                byte count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return (uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const int ErrorAccessDenied = 5;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
