using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace VoiceDock.UI;

public enum TrayState { Idle, Recording, Error, Preparing }

/// <summary>
/// タスクトレイ用アイコンを実行時に描画生成する。
/// 待機中: モノクロ / 準備中: 薄いモノクロ / 録音中: アクセントカラー(赤系) / エラー: 警告色(オレンジ系)。
/// 色だけに頼らないよう、録音中は右下に塗りの丸、エラーは「!」の印を重ねる。
/// 図形は exe のアプリアイコン (app.ico) と同一意匠。変更時は tools/generate_app_icon.py
/// の座標も合わせて更新すること。
/// </summary>
public static class IconFactory
{
    private static readonly Dictionary<(TrayState, bool, int), Icon> Cache = new();

    /// <summary>
    /// タスクバーが明るい配色か（Windows の「既定の Windows モード」がライト）。
    /// 待機中の白っぽいアイコンは明るいタスクバーでは見えないため、濃い色で描き分ける。
    /// </summary>
    private static bool IsLightTaskbar()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch
        {
            return false;
        }
    }

    public static Icon Get(TrayState state)
    {
        bool light = IsLightTaskbar();
        // 通知領域の実際の大きさで描く（大きく描いて縮めると、線がぼやける）
        int size = Math.Max(16, System.Windows.Forms.SystemInformation.SmallIconSize.Width);
        if (Cache.TryGetValue((state, light, size), out var cached)) return cached;

        var mono = light ? Color.FromArgb(58, 58, 66) : Color.FromArgb(200, 200, 205);   // タスクバーの明暗に合わせる
        var color = state switch
        {
            TrayState.Recording => Color.FromArgb(229, 72, 77),   // 赤系アクセント
            // 明るいタスクバーでは、橙を濃くしないと見えにくい
            TrayState.Error => light ? Color.FromArgb(178, 106, 0) : Color.FromArgb(229, 163, 59),
            TrayState.Preparing => Color.FromArgb(120, mono),
            _ => mono,
        };

        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.ScaleTransform(size / 32f, size / 32f);   // 図形は 32×32 の座標で書く

            using var brush = new SolidBrush(color);
            using var pen = new Pen(color, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };

            // マイク本体（カプセル形）
            using (var body = new GraphicsPath())
            {
                var rect = new RectangleF(11, 3, 10, 16);
                body.AddArc(rect.X, rect.Y, rect.Width, rect.Width, 180, 180);
                body.AddArc(rect.X, rect.Bottom - rect.Width, rect.Width, rect.Width, 0, 180);
                body.CloseFigure();
                g.FillPath(brush, body);
            }

            // マイクスタンド（アーチ＋支柱＋台座）
            g.DrawArc(pen, 7f, 8f, 18f, 16f, 20f, 140f);
            g.DrawLine(pen, 16f, 24f, 16f, 28f);
            g.DrawLine(pen, 11f, 28f, 21f, 28f);

            if (state is TrayState.Recording or TrayState.Error)
            {
                // 印のまわりを透明に抜いて、マイクと重なっても形が分かるようにする
                g.CompositingMode = CompositingMode.SourceCopy;
                using var clear = new SolidBrush(Color.Transparent);
                if (state == TrayState.Recording) g.FillEllipse(clear, 17f, 17f, 16f, 16f);
                else g.FillRectangle(clear, 20f, 13f, 12f, 19f);
                g.CompositingMode = CompositingMode.SourceOver;

                if (state == TrayState.Recording)
                {
                    g.FillEllipse(brush, 19f, 19f, 13f, 13f);
                }
                else
                {
                    g.FillRectangle(brush, 23f, 15f, 6f, 10f);
                    g.FillRectangle(brush, 23f, 27f, 6f, 5f);
                }
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            // Icon.FromHandle はハンドルを所有しないため複製してから解放する
            using var tmp = Icon.FromHandle(hIcon);
            var icon = (Icon)tmp.Clone();
            Cache[(state, light, size)] = icon;
            return icon;
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
