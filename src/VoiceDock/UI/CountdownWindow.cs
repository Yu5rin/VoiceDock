using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace VoiceDock.UI;

/// <summary>
/// 動作チェックの残り秒数を、作業中のモニターの上端中央に出す小さな表示。
/// 通知と同じく、フォーカスを奪わない。クリックは後ろのアプリへ通す。
/// </summary>
public sealed class CountdownWindow : Window
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap };

    public CountdownWindow()
    {
        Title = "VoiceDock Countdown";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxWidth = 440;
        FontSize = 13;
        SetResourceReference(FontFamilyProperty, "AppFont");

        _text.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 10, 16, 10),
            Child = _text,
        };
        border.SetResourceReference(Border.BackgroundProperty, "ToastBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        double scale = WindowBehavior.TextScale();
        if (scale > 1)
        {
            border.LayoutTransform = new ScaleTransform(scale, scale);
            MaxWidth *= scale;
        }
        Content = border;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE,
                GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
        };
    }

    public void ShowText(string text)
    {
        _text.Text = text;
        if (!IsVisible) Show();
        UpdateLayout();

        // 途中でモニターを移ることがあるため、毎回置き直す（ピクセル単位）
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(hwnd, out var rect)) return;
        var area = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        SetWindowPos(hwnd, IntPtr.Zero, area.Left + (area.Width - (rect.right - rect.left)) / 2, area.Top + 16, 0, 0,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
