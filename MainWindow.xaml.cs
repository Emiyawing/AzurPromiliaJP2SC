using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AzurPromiliaJP2SC.Services;
using Microsoft.Win32;

namespace AzurPromiliaJP2SC;

public partial class MainWindow : Window
{
    private const string HomePage = "https://github.com/Emiyawing/AzurPromiliaJP2SC";

    private readonly LanguagePackService _packs = new();
    private readonly JpPatchService _patcher;
    private readonly bool _preview;
    private LanguagePackMetadata? _pack;
    private JpInstallInspection _jp = new();
    private bool _busy;
    private bool _loading;
    private int _inspectId;

    public MainWindow() : this(preview: false) { }

    /// <param name="preview">只为生成截图而创建：不读配置，也不检测本机。</param>
    internal MainWindow(bool preview)
    {
        _preview = preview;
        _patcher = new JpPatchService(_packs);
        InitializeComponent();
        TxtVersion.Text = GamePathHelper.AppVersion;
        if (preview) return;

        LoadConfig();
        RefreshPack();
        RefreshJp();
        Log($"工具文件夹：{GamePathHelper.WorkDir}");
    }

    // ==================== 状态 ====================

    private void LoadConfig()
    {
        _loading = true;
        try
        {
            AppConfig? cfg = null;
            try
            {
                if (File.Exists(GamePathHelper.ConfigPath))
                    cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(GamePathHelper.ConfigPath, Encoding.UTF8));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Log($"配置文件读不出来，已忽略：{ex.Message}");
            }

            string? jp = cfg?.LastJpGamePath;
            if (GamePathHelper.ResolveJpDataDir(jp) == null) jp = GamePathHelper.AutoDetectJpFolder();
            TxtJpPath.Text = jp ?? "";
            TxtCnPath.Text = cfg?.LastCnGamePath ?? "";
        }
        finally
        {
            _loading = false;
        }
    }

    private void SaveConfig()
    {
        try
        {
            var cfg = new AppConfig { LastCnGamePath = TxtCnPath.Text.Trim(), LastJpGamePath = TxtJpPath.Text.Trim() };
            File.WriteAllText(GamePathHelper.ConfigPath,
                JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"配置没有保存：{ex.Message}");
        }
    }

    private void RefreshPack()
    {
        _pack = _packs.TryLoadMetadata(out string? error);
        ShowPack(_pack, error);
        UpdateButtons();
    }

    internal void ShowPack(LanguagePackMetadata? pack, string? error)
    {
        if (pack != null)
        {
            TxtPackTitle.Text = $"语言包 {pack.ResourceVersion}";
            TxtPackDetail.Text = $"{pack.TotalRowCount:N0} 行游戏文字，{pack.StaticTextCount:N0} 条界面文字，取自国服官方简体中文，制作于 {pack.CreatedAt.ToLocalTime():yyyy 年 M 月 d 日}。";
        }
        else
        {
            TxtPackTitle.Text = error == null ? "没有找到语言包" : "语言包不能用";
            TxtPackDetail.Text = error ?? "请到项目主页下载带语言包的压缩包（文件名里有 Full），解压后让 LanguagePack 文件夹和本程序放在一起，再点「重新检测」。";
        }
    }

    private async void RefreshJp()
    {
        string path = TxtJpPath.Text.Trim();
        int id = ++_inspectId;
        TxtStatus.Text = "正在检查游戏文件…";
        TxtDetail.Text = "";
        var result = await Task.Run(() =>
        {
            try { return _patcher.InspectJpInstallation(path); }
            catch (Exception ex) { return new JpInstallInspection { State = JpPatchState.InvalidFolder, Summary = $"读取失败：{ex.Message}" }; }
        });
        if (id != _inspectId) return; // 期间又改了路径，以最后一次为准
        ShowJp(result);
        UpdateButtons();
    }

    internal void ShowJp(JpInstallInspection jp)
    {
        _jp = jp;
        TxtStatus.Text = jp.State switch
        {
            JpPatchState.NotSelected => "先选日服游戏文件夹",
            JpPatchState.InvalidFolder => "这个文件夹里没有日服游戏",
            JpPatchState.Original => "现在是日文原版",
            JpPatchState.Patched => "已经是简体中文",
            JpPatchState.PatchedDifferentPack => "可以换成新的语言包",
            JpPatchState.PatchedElsewhere => "已经装着别的汉化补丁",
            JpPatchState.GameUpdatedSinceBackup => "游戏更新过了，请重新套用",
            _ => "文件状态不一致，请先还原"
        };
        TxtDetail.Text = jp.Summary;
    }

    internal void UpdateButtons()
    {
        bool idle = !_busy;
        bool valid = _jp.State is not (JpPatchState.NotSelected or JpPatchState.InvalidFolder);
        TxtJpPath.IsEnabled = BtnBrowseJp.IsEnabled = BtnRefresh.IsEnabled = idle;
        TxtCnPath.IsEnabled = BtnBrowseCn.IsEnabled = BtnBuildPack.IsEnabled = idle;
        BtnApply.IsEnabled = idle && valid && (_pack != null || _preview);
        BtnRestore.IsEnabled = BtnVerify.IsEnabled = idle && valid && _jp.HasBackup;
    }

    // ==================== 运行 ====================

    private void ShowProgress(double percent, string? stage)
    {
        BarFill.Width = BarTrack.ActualWidth * Math.Clamp(percent, 0, 100) / 100;
        if (stage != null) TxtStage.Text = stage;
    }

    internal void Log(string message)
    {
        TxtLog.AppendText($"{(TxtLog.Text.Length > 0 ? Environment.NewLine : "")}{DateTime.Now:HH:mm:ss}  {message}");
        TxtLog.ScrollToEnd();
    }

    /// <summary>执行一项操作：禁用按钮、显示进度、写运行记录；失败时用对话框说明原因。</summary>
    private async Task RunAsync(string name, string logName, Func<IProgress<OperationProgress>, Task<(string Title, string Body, bool Ok)>> work)
    {
        SaveConfig();
        _busy = true;
        UpdateButtons();
        Log($"—— {name} ——");
        var progress = new Progress<OperationProgress>(p =>
        {
            if (!_busy) return;
            ShowProgress(p.Percent, p.Stage);
            if (!string.IsNullOrWhiteSpace(p.LogLine)) Log(p.LogLine);
        });

        (string Title, string Body, bool Ok) result;
        try
        {
            result = await work(progress);
        }
        catch (Exception ex)
        {
            result = ($"{name}没有完成", ex.Message, false);
        }

        // 让已经排队的进度消息先显示完
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        _busy = false;
        ShowProgress(result.Ok ? 100 : 0, result.Title);
        Log(result.Ok ? result.Title : $"{result.Title}：{result.Body}");
        SaveLog(logName);
        RefreshPack();
        RefreshJp();
        MessageBox.Show(this, result.Body, result.Title, MessageBoxButton.OK, result.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        ShowProgress(0, "运行记录");
    }

    private void SaveLog(string name)
    {
        try
        {
            Directory.CreateDirectory(GamePathHelper.LogsDir);
            File.WriteAllText(Path.Combine(GamePathHelper.LogsDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{name}.log"), TxtLog.Text, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"运行记录没有保存成文件：{ex.Message}");
        }
    }

    private bool Confirm(string title, string body) =>
        MessageBox.Show(this, body, title, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    private async void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtJpPath.Text.Trim();
        if (!Confirm("套用简体中文", $"将把这个文件夹里的日服换成简体中文：\n{path}\n\n要改动的原版文件会先备份到工具文件夹的 Backup 里。\n游戏和启动器都退出了吗？"))
            return;
        await RunAsync("套用简体中文", "apply", async progress =>
        {
            var r = await _patcher.ApplyPatchAsync(path, checkRunningProcess: true, progress);
            string left = r.UntranslatedRows > 0 ? $"\n有 {r.UntranslatedRows:N0} 行是日服新增的内容，语言包里还没有，仍显示日文。" : "";
            return ("已经换成简体中文", $"{r.ReplacedRows:N0} 行文字显示简体中文，{r.FileCount} 个文件都通过了校验。{left}\n\n请保留 Backup 文件夹，还原日文原版时要用。", true);
        });
    }

    private async void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtJpPath.Text.Trim();
        if (!Confirm("还原日文原版", $"将用备份把这个文件夹还原成日文原版：\n{path}\n\n游戏和启动器都退出了吗？"))
            return;
        await RunAsync("还原日文原版", "restore", async progress =>
        {
            await _patcher.RestoreAsync(path, checkRunningProcess: true, progress);
            return ("已经还原成日文原版", "所有改动过的文件都换回了原版，并核对无误。", true);
        });
    }

    private async void BtnVerify_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtJpPath.Text.Trim();
        await RunAsync("检查文件", "verify", async progress =>
        {
            var errors = await _patcher.VerifyJpIntegrityAsync(path, progress);
            return errors.Count == 0
                ? ("文件没有问题", "改动过的文件都在，大小和校验值与官方清单一致。", true)
                : ($"有 {errors.Count} 处不对", string.Join("\n", errors.Take(10)), false);
        });
    }

    private async void BtnBuildPack_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtCnPath.Text.Trim();
        if (_pack != null && !Confirm("生成语言包", $"会用国服客户端里的文字生成新的语言包，替换现在的 {_pack.ResourceVersion}。\n国服文件只读取，不会改动。"))
            return;
        await RunAsync("生成语言包", "build-pack", async progress =>
        {
            var m = await _packs.BuildFromClientAsync(path, progress);
            return ("语言包已经生成", $"版本 {m.ResourceVersion}，共 {m.TotalRowCount:N0} 行游戏文字、{m.StaticTextCount:N0} 条界面文字。\n现在可以点「套用简体中文」。", true);
        });
    }

    // ==================== 其他按钮 ====================

    private void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"打不开 {target}：{ex.Message}");
        }
    }

    private void BtnHome_Click(object sender, RoutedEventArgs e) => Open(HomePage);
    private void BtnOpenWorkDir_Click(object sender, RoutedEventArgs e) => Open(GamePathHelper.WorkDir);

    private void Browse(TextBox box, string title)
    {
        var dlg = new OpenFolderDialog { Title = title };
        if (Directory.Exists(box.Text)) dlg.InitialDirectory = box.Text;
        if (dlg.ShowDialog(this) != true) return;
        box.Text = dlg.FolderName;
        SaveConfig();
    }

    private void BtnBrowseJp_Click(object sender, RoutedEventArgs e) => Browse(TxtJpPath, "选择日服游戏文件夹（AZUPRO_JP）");
    private void BtnBrowseCn_Click(object sender, RoutedEventArgs e) => Browse(TxtCnPath, "选择国服游戏文件夹");

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshPack();
        RefreshJp();
    }

    private void TxtJpPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading && !_busy && !_preview) RefreshJp();
    }

    private void PathBox_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void PathBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files || !Directory.Exists(files[0])) return;
        ((TextBox)sender).Text = files[0];
        SaveConfig();
    }

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (TxtLog.Text.Length == 0) return;
        try { Clipboard.SetText(TxtLog.Text); }
        catch (System.Runtime.InteropServices.COMException) { Log("剪贴板正被别的程序占用，请再点一次。"); }
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

    /// <summary>正在写游戏文件时不让关窗口，免得只换了一半。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            Log("还在处理，等这一步做完再关窗口。");
        }
        base.OnClosing(e);
    }
}
