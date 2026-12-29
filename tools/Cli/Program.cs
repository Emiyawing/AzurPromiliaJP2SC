using System.Text;
using AzurPromiliaJP2SC.Core;
using AzurPromiliaJP2SC.Services;

Console.OutputEncoding = Encoding.UTF8;

const string Usage = """
    用法：
      jp2sc pack-cdn <国服资源版本> <语言包文件夹> [下载缓存文件夹]   从国服更新服务器生成语言包
      jp2sc pack-local <国服游戏文件夹> <语言包文件夹>              从本机国服客户端生成语言包
      jp2sc coverage <语言包文件夹> <日服游戏文件夹>                列出语言包还没有覆盖的日文（请在日文原版上运行）
      jp2sc inspect|apply|verify|restore <工具文件夹> <日服游戏文件夹>
        工具文件夹：放着 LanguagePack 的文件夹，备份会写到它下面的 Backup
        加 --no-process-check 可跳过「游戏是否正在运行」的检查（只用于对副本测试）
    """;

var options = args.Where(a => a.StartsWith("--")).ToHashSet();
var a = args.Where(x => !x.StartsWith("--")).ToArray();
if (a.Length < 3)
{
    Console.WriteLine(Usage);
    return 2;
}

var progress = new ConsoleProgress();
try
{
    switch (a[0])
    {
        case "pack-cdn":
        {
            string cache = a.Length > 3 ? a[3] : Path.Combine(Path.GetTempPath(), "jp2sc-cache");
            var meta = new LanguagePackService(a[2]).Build(new CdnSource(a[1], cache, Console.WriteLine), progress, default);
            Print(meta);
            return 0;
        }
        case "pack-local":
        {
            var meta = await new LanguagePackService(a[2]).BuildFromClientAsync(a[1], progress);
            Print(meta);
            return 0;
        }
        case "coverage":
            return Coverage(a[1], a[2]);
    }

    string workDir = Path.GetFullPath(a[1]);
    var packs = new LanguagePackService(Path.Combine(workDir, "LanguagePack"));
    var service = new JpPatchService(packs, Path.Combine(workDir, "Backup"), workDir);
    bool check = !options.Contains("--no-process-check");
    switch (a[0])
    {
        case "inspect":
        {
            var r = service.InspectJpInstallation(a[2]);
            Console.WriteLine($"{r.State}：{r.Summary}");
            return 0;
        }
        case "apply":
        {
            var r = await service.ApplyPatchAsync(a[2], check, progress);
            Console.WriteLine($"完成：{r.FileCount} 个文件，{r.ReplacedRows:N0} / {r.JpTextRows:N0} 行显示简体中文。");
            return 0;
        }
        case "verify":
        {
            var errors = await service.VerifyJpIntegrityAsync(a[2], progress);
            return errors.Count == 0 ? 0 : 1;
        }
        case "restore":
            await service.RestoreAsync(a[2], check, progress);
            return 0;
        default:
            Console.WriteLine(Usage);
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("错误：" + ex.Message);
    if (options.Contains("--trace")) Console.Error.WriteLine(ex);
    return 1;
}

static void Print(LanguagePackMetadata m) =>
    Console.WriteLine($"版本 {m.ResourceVersion}：{m.LanguageTableCount} 张表，{m.TotalRowCount:N0} 行，{m.UniqueStringCount:N0} 句，界面文字 {m.StaticTextCount:N0} 条");

static int Coverage(string packDir, string jpFolder)
{
    var resolved = GamePathHelper.ResolveJpDataDir(jpFolder) ?? throw new DirectoryNotFoundException("这里不是日服游戏文件夹。");
    string dataDir = resolved.DataDir;
    var packs = new LanguagePackService(packDir);
    var sc = packs.LoadTables();

    byte[] Load(string package, Func<YooManifest, YooPackEntry> pick)
    {
        var mf = YooManifest.ParseFile(YooManifest.FindLatestUpdateManifestPath(dataDir, package)!);
        return MmapCodec.DecodeFile(YooManifest.ResolvePackFilePath(dataDir, package, pick(mf).Name)!);
    }
    var pool = new VStringPool(Load("raw_base_package", mf => mf.Packs[mf.Bundles[mf.Assets.First(x => x.PathKey == 1).BundleIndex].PackId]));
    byte[] table = Load("raw_streaming_package", mf => mf.FindAssetByPath(pool, "Assets/ResourcesAssets/Config/NewTableMMap/table_data.bytes")!.Value.Pack);

    int total = 0, missing = 0;
    foreach (var (name, offset) in LanguageTableCodec.ReadIndex(table).LangTables["jp"])
    {
        var have = sc.Tables.TryGetValue(name, out var rows) ? rows.Select(r => r.RowId).ToHashSet() : new HashSet<long>();
        foreach (var r in LanguageTableCodec.ReadRows(table, offset))
        {
            string? text = pool.GetString((int)r.VStringKey);
            if (string.IsNullOrWhiteSpace(text)) continue;
            total++;
            if (have.Contains(r.Id)) continue;
            missing++;
            Console.WriteLine($"{name}\t{r.Id}\t{text.Replace("\n", "\\n")}");
        }
    }
    Console.WriteLine($"日服有文字 {total:N0} 行，缺 {missing:N0} 行。");
    return missing == 0 ? 0 : 1;
}

internal sealed class ConsoleProgress : IProgress<OperationProgress>
{
    public void Report(OperationProgress p) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {p.Percent,3:F0}% {p.LogLine ?? p.Stage}");
}
