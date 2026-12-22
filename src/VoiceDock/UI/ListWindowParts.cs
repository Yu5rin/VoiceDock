using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VoiceDock.UI;

/// <summary>辞書と定型文の画面（上にフォーム、下に一覧）で共通の小さな部品。</summary>
internal static class ListWindowParts
{
    /// <summary>操作の結果を表示し、読み上げにも知らせる。入力の誤りや失敗は色を変え、印を付ける。</summary>
    public static void Report(TextBlock block, string text, bool error = false)
    {
        block.Text = error && text.Length > 0 ? "⚠ " + text : text;
        block.Foreground = (Brush)block.FindResource(error ? "DangerBrush" : "SubFgBrush");
        Announce(block);
    }

    /// <summary>内容が変わったことを読み上げに知らせる（LiveSetting を付けた文字に使う）。</summary>
    public static void Announce(TextBlock block)
    {
        if (block.Text.Length == 0) return;
        UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>
    /// 画面に収まるときは一覧が余りの高さを使い、収まらないときは一覧の最低の高さを保って画面全体を縦にスクロールする。
    /// </summary>
    public static void FitToViewport(ScrollViewer scroller, Grid root, RowDefinition listRow)
    {
        root.LayoutUpdated += (_, _) =>
        {
            double margin = root.Margin.Top + root.Margin.Bottom;
            double needed = root.RowDefinitions.Where(r => r != listRow).Sum(r => r.ActualHeight)
                            + listRow.MinHeight + margin;
            double height = Math.Max(scroller.ViewportHeight, needed) - margin;
            if (height > 0 && Math.Abs(root.Height - height) > 0.5) root.Height = height;
        };
    }

    /// <summary>
    /// 一覧の中で Tab を押したら、セルを順にたどらず一覧の外へ移る（行の移動は矢印キー）。
    /// 表は Tab をセルの移動に使うため、ここで先に受け取る。
    /// </summary>
    public static bool LeaveGridByTab(KeyEventArgs e)
    {
        if (e.Key != Key.Tab || (Keyboard.Modifiers & ~ModifierKeys.Shift) != 0) return false;
        if (Keyboard.FocusedElement is not UIElement focused) return false;
        e.Handled = true;
        focused.MoveFocus(new TraversalRequest(Keyboard.Modifiers == ModifierKeys.Shift
            ? FocusNavigationDirection.Previous
            : FocusNavigationDirection.Next));
        return true;
    }
}
