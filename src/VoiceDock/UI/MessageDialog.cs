using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VoiceDock.UI;

public enum MessageDialogKind
{
    /// <summary>お知らせ</summary>
    Info,
    /// <summary>注意して選んでほしい確認</summary>
    Warning,
    /// <summary>消す・置き換えるなど、取り消せない操作の確認</summary>
    Danger,
}

public enum MessageDialogResult { Primary, Secondary, Cancel }

/// <summary>
/// 確認やお知らせのダイアログ。
/// Windows 標準のメッセージボックスは白い画面で、ダークテーマの中で浮いて見えるうえ、
/// ボタンが「OK／キャンセル」「はい／いいえ」に限られ、何が起きるのかがボタンから読み取れない。
/// テーマに合わせ、ボタンには「削除する」「保存して閉じる」のように、押すと起きることを書く。
/// </summary>
public static class MessageDialog
{
    /// <summary>
    /// 確認を出す。主ボタンを押したら true。
    /// <paramref name="cancelText"/> が null ならボタンは 1 つ（お知らせ）。
    /// </summary>
    public static bool Show(Window? owner, string title, string message, MessageDialogKind kind,
        string primaryText = "OK", string? cancelText = null) =>
        ShowChoice(owner, title, message, kind, primaryText, null, cancelText) == MessageDialogResult.Primary;

    /// <summary>
    /// 3 つまでの選択肢を出す（例:「保存して閉じる」「保存せずに閉じる」「キャンセル」）。
    /// Esc や × で閉じたときは Cancel。
    /// </summary>
    public static MessageDialogResult ShowChoice(Window? owner, string title, string message, MessageDialogKind kind,
        string primaryText, string? secondaryText, string? cancelText)
    {
        var result = MessageDialogResult.Cancel;
        // 他の画面と同じく、Windows の「テキストのサイズ」に合わせて中身を拡大する
        double scale = WindowBehavior.TextScale();
        double maxWidth = Math.Min(560 * scale, SystemParameters.WorkArea.Width);
        var window = new Window
        {
            Title = title,
            Style = (Style)Application.Current.FindResource("WindowStyle"),
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = owner == null,
            MinWidth = Math.Min(380 * scale, maxWidth),
            MaxWidth = maxWidth,
            MaxHeight = SystemParameters.WorkArea.Height,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        if (owner is { IsLoaded: true }) window.Owner = owner;
        AppTheme.ApplyToWindow(window);

        // 長い本文は中だけを縦に送り、見出しとボタンは常に見えるようにする
        var root = new DockPanel { Margin = new Thickness(24, 22, 24, 18) };
        if (scale > 1) root.LayoutTransform = new ScaleTransform(scale, scale);

        var heading = new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.FindResource("SectionTitle"),
            Margin = new Thickness(0, 0, 0, 10),
        };
        if (kind == MessageDialogKind.Danger) heading.Foreground = (Brush)Application.Current.FindResource("DangerBrush");
        else if (kind == MessageDialogKind.Warning) heading.Foreground = (Brush)Application.Current.FindResource("WarnBrush");
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);

        var body = new TextBox
        {
            // 保存先のパスなどを写せるよう、選択できる文字にする（見た目は普通の文章）
            Text = message,
            IsReadOnly = true,
            IsTabStop = false,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 500,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var scroller = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        };
        // 本文の欄がホイールを受け取ってしまうため、外側で送る
        scroller.PreviewMouseWheel += (_, e) =>
        {
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        };

        // ボタンが横に入りきらないときは折り返す
        var buttons = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };

        Button Make(string text, MessageDialogResult value, string? styleKey)
        {
            var button = new Button { Content = text, MinWidth = 96, Margin = new Thickness(8, 8, 0, 0) };
            if (styleKey != null) button.Style = (Style)Application.Current.FindResource(styleKey);
            // フォーカスのあるボタンを Enter で押せるようにする（付けないと、Enter は常に既定のボタンへ行く）
            System.Windows.Input.KeyboardNavigation.SetAcceptsReturn(button, true);
            button.Click += (_, _) => { result = value; window.Close(); };
            return button;
        }

        // 取り消せない操作では、主ボタンを Enter で押せないようにする（うっかり Enter を押して消さないため）
        bool danger = kind == MessageDialogKind.Danger;
        var primary = Make(primaryText, MessageDialogResult.Primary, danger ? "DangerButton" : "PrimaryButton");
        primary.IsDefault = !danger;

        Button? secondary = secondaryText != null ? Make(secondaryText, MessageDialogResult.Secondary, null) : null;
        Button? cancel = cancelText != null ? Make(cancelText, MessageDialogResult.Cancel, null) : null;
        if (cancel != null)
        {
            cancel.IsCancel = true;
            if (danger) cancel.IsDefault = true;
        }
        else
        {
            primary.IsCancel = true;   // ボタンが 1 つなら、Esc でも閉じる
        }

        // 並びは Windows の慣例どおり、主な操作を左、キャンセルを右に置く
        buttons.Children.Add(primary);
        if (secondary != null) buttons.Children.Add(secondary);
        if (cancel != null) buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(scroller);   // 最後に足したものが、残りの高さを使う

        window.Content = root;
        window.Loaded += (_, _) =>
        {
            // 本文が入りきらないときは、キーボードでも送れるようにする
            scroller.Focusable = scroller.ScrollableHeight > 0;
            (danger && cancel != null ? cancel : primary).Focus();
        };
        window.ShowDialog();
        return result;
    }
}
