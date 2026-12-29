using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurPromiliaJP2SC.Services;

namespace AzurPromiliaJP2SC;

public partial class App : Application
{
    private void App_Startup(object sender, StartupEventArgs e)
    {
        // --preview <图片路径> [状态]：不弹窗口，把界面画成图片（README 的截图就是这样来的）
        if (e.Args.Length >= 2 && e.Args[0] == "--preview")
        {
            RenderPreview(e.Args[1], e.Args.Length > 2 ? e.Args[2] : "patched");
            Shutdown();
            return;
        }
        new MainWindow().Show();
    }

    private static void RenderPreview(string pngPath, string state)
    {
        var w = new MainWindow(preview: true);
        w.TxtJpPath.Text = @"C:\Program Files\YostarGames\AZUPRO_JP";
        w.ShowPack(state == "nopack" ? null : new LanguagePackMetadata
        {
            ResourceVersion = "36293921", TotalRowCount = 183876, StaticTextCount = 3578, CreatedAt = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.FromHours(8))
        }, null);
        w.ExpLocal.IsExpanded = state == "nopack";
        bool patched = state == "patched";
        w.ShowJp(new JpInstallInspection
        {
            State = patched ? JpPatchState.Patched : JpPatchState.Original,
            HasBackup = patched,
            Summary = patched
                ? "语言包 36293921 已经装好。原版文件备份了 11 个，请不要删除 Backup 文件夹。"
                : "日服资源版本 36345835。套用前会自动备份要改动的原版文件。"
        });
        w.UpdateButtons();
        if (patched)
        {
            foreach (string line in new[]
            {
                "—— 套用简体中文 ——", "日服资源版本：36345835（内置 3075915）", "已备份 11 个原版文件（300 MB）",
                "文字表：日服有文字的 183,824 行中，183,824 行显示简体中文。", "全部 11 个文件已换成简体中文版，可以启动游戏了。"
            }) w.Log(line);
        }

        const double width = 804, height = 601, scale = 2; // 去掉窗口边框后的内容大小
        var root = w.Root;
        w.Content = null;
        var page = new System.Windows.Controls.Border { Background = (Brush)w.FindResource("PageBrush"), Child = root, Width = width, Height = height };
        System.Windows.Documents.TextElement.SetFontFamily(page, w.FontFamily);
        TextOptions.SetTextFormattingMode(page, TextFormattingMode.Ideal);
        page.Measure(new Size(width, height));
        page.Arrange(new Rect(0, 0, width, height));
        page.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(page);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(pngPath);
        enc.Save(fs);
    }
}
