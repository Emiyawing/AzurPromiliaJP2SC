using System.IO;
using System.Text;
using System.Text.Json;
using AzurPromiliaJP2SC.Core;

namespace AzurPromiliaJP2SC.Services;

/// <summary>
/// 对日服游戏文件夹做备份、简体中文替换、还原与完整性检查。
/// 所有改动都保持文件大小和 CRC32 与日服原版一致，不碰清单文件和程序文件。
/// </summary>
public sealed class JpPatchService
{
    public const string BackupManifestFileName = "backup_manifest.json";

    private const string TableDataPath = "Assets/ResourcesAssets/Config/NewTableMMap/table_data.bytes";
    private const string UiRoot = "Assets/ResourcesLang/jp/UI/";
    private const string JpStaticText = UiRoot + "StaticText/ast_staticTextKeyConfig.asset";
    private static readonly string[] FontsA = { UiRoot + "Font/a00.otf", UiRoot + "Font/a00_jp_input_noheight.otf" };
    private static readonly string[] FontsB = { UiRoot + "Font/b00.otf", UiRoot + "Font/b00_jp_input_noheight.otf" };
    private static readonly string[] FontsC = { UiRoot + "Font/c00.otf" };
    private static readonly string[] SdfAssets =
    {
        UiRoot + "FontAsset/sdf_a00.asset", UiRoot + "FontAsset/sdf_b00.asset", UiRoot + "FontAsset/sdf_c00.asset"
    };

    /// <summary>只有简体字体才有的常用字，用来确认游戏自带的简体字体还在。</summary>
    private const string PatchedElsewhereMessage =
        "游戏里已经装着汉化，但这个工具文件夹里没有它的备份。请先用当初装汉化的那个工具（连同它的 Backup 文件夹）还原成日文原版，再来套用本补丁。";
    private const string SimplifiedProbe = "这说们国为来时会对经发动让给东车书门问";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed record SegmentTask(string AssetPath, YooBundleEntry Bundle, YooManifest Manifest);

    private readonly LanguagePackService _packService;
    private readonly string _backupDir;
    private readonly string _workDir;

    public JpPatchService(LanguagePackService packService, string? backupDir = null, string? workDir = null)
    {
        _packService = packService;
        _workDir = workDir ?? GamePathHelper.WorkDir;
        _backupDir = backupDir ?? GamePathHelper.BackupDir;
    }

    public string BackupDirectory => _backupDir;

    public BackupManifest? TryLoadBackupManifest()
    {
        string path = Path.Combine(_backupDir, BackupManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }

    // ==================== 状态检查 ====================

    public JpInstallInspection InspectJpInstallation(string? jpSelectedFolder)
    {
        if (string.IsNullOrWhiteSpace(jpSelectedFolder))
            return new JpInstallInspection { State = JpPatchState.NotSelected, Summary = "还没有选择日服游戏文件夹。" };

        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder);
        if (resolved == null)
        {
            return new JpInstallInspection
            {
                State = JpPatchState.InvalidFolder,
                Summary = "这里不是日服游戏文件夹（找不到 AzurPromiliaJP_Data 或必要的资源文件）。"
            };
        }

        var (rootDir, dataDir) = resolved.Value;
        var (resVer, builtinVer) = GamePathHelper.DetectGameVersions(dataDir);
        var backup = TryLoadBackupManifest();
        var pack = _packService.TryLoadMetadata(out _);

        if (backup == null || backup.Files.Count == 0)
        {
            bool elsewhere = LooksPatchedElsewhere(dataDir);
            return new JpInstallInspection
            {
                State = elsewhere ? JpPatchState.PatchedElsewhere : JpPatchState.Original,
                JpRootDir = rootDir,
                JpDataDir = dataDir,
                ResourceVersion = resVer,
                BuiltinVersion = builtinVer,
                Summary = elsewhere ? PatchedElsewhereMessage : $"日服资源版本 {resVer}。套用前会自动备份要改动的原版文件。"
            };
        }

        int patched = 0, original = 0, other = 0;
        foreach (var rec in backup.Files)
        {
            string live = GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath);
            if (!File.Exists(live)) { other++; continue; }
            string sha = GamePathHelper.ComputeFileSha256(live);
            if (rec.PatchedSha256.Length > 0 && sha.Equals(rec.PatchedSha256, StringComparison.OrdinalIgnoreCase)) patched++;
            else if (sha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase)) original++;
            else other++;
        }

        JpPatchState state;
        string summary;
        if (patched == backup.Files.Count)
        {
            bool newer = pack != null && !string.Equals(pack.ResourceVersion, backup.AppliedPackVersion, StringComparison.OrdinalIgnoreCase);
            state = newer ? JpPatchState.PatchedDifferentPack : JpPatchState.Patched;
            summary = newer
                ? $"现在用的是语言包 {backup.AppliedPackVersion}，本机有另一个版本 {pack!.ResourceVersion}。点「套用简体中文」会先自动还原，再套用这个版本。"
                : $"语言包 {backup.AppliedPackVersion} 已经装好。原版文件备份了 {backup.Files.Count} 个，请不要删除 Backup 文件夹。";
        }
        else if (original == backup.Files.Count)
        {
            state = JpPatchState.Original;
            summary = $"日服资源版本 {resVer}。Backup 文件夹里还留着之前的备份。";
        }
        else if (!string.Equals(resVer, backup.JpResourceVersion, StringComparison.OrdinalIgnoreCase))
        {
            state = JpPatchState.GameUpdatedSinceBackup;
            summary = $"现在是 {resVer}，上次套用时是 {backup.JpResourceVersion}。再点一次「套用简体中文」即可。";
        }
        else
        {
            state = JpPatchState.IncompleteOrMixed;
            summary = $"文件状态不一致（已汉化 {patched}、原版 {original}、其他 {other}）。请先点「还原日文原版」，再重新套用。";
        }

        return new JpInstallInspection
        {
            State = state,
            JpRootDir = rootDir,
            JpDataDir = dataDir,
            ResourceVersion = resVer,
            BuiltinVersion = builtinVer,
            HasBackup = true,
            BackupJpVersion = backup.JpResourceVersion,
            AppliedPackVersion = backup.AppliedPackVersion,
            BackupTime = backup.CreatedAt,
            Summary = summary
        };
    }

    /// <summary>只看启动文案，读一个文件就能判断；套用时还会按全部文字再查一次。</summary>
    private static bool LooksPatchedElsewhere(string dataDir)
    {
        var doc = SerializedFileDoc.Parse(File.ReadAllBytes(Path.Combine(dataDir, "resources.assets")));
        var csv = doc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "builtInLangString");
        return csv != null && SerializedFileDoc.JapaneseShare(SerializedFileDoc.ReadTextAssetScript(csv.Data)) < 0.3;
    }

    // ==================== 套用 ====================

    public Task<ApplyResult> ApplyPatchAsync(
        string jpSelectedFolder,
        bool checkRunningProcess = true,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.Run(() => ApplyPatchCore(jpSelectedFolder, checkRunningProcess, progress, ct), ct);

    private ApplyResult ApplyPatchCore(string jpSelectedFolder, bool checkRunningProcess, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) => progress?.Report(new OperationProgress(pct, stage, log));

        if (checkRunningProcess)
            GamePathHelper.AssertJpGameNotRunning();

        // 1. 语言包
        var packMeta = _packService.TryLoadMetadata(out string? packErr)
            ?? throw new InvalidOperationException(packErr ?? "没有找到语言包。请下载带语言包的压缩包，并把 LanguagePack 文件夹和程序放在一起。");
        Report(3, "正在校验语言包…", $"语言包版本：{packMeta.ResourceVersion}");
        _packService.VerifyLocalPackFiles(packMeta);

        // 2. 日服文件夹
        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder)
            ?? throw new DirectoryNotFoundException("这里不是日服游戏文件夹（找不到 AzurPromiliaJP_Data）。");
        string dataDir = resolved.DataDir;
        var (jpResVer, jpBuiltinVer) = GamePathHelper.DetectGameVersions(dataDir);

        // 3. 处理旧备份
        PrepareExistingBackup(jpSelectedFolder, dataDir, jpResVer, packMeta, Report, ct);
        ct.ThrowIfCancellationRequested();

        // 4. 解析日服资源清单并定位要改的文件
        Report(10, "正在读取日服资源清单…", $"日服资源版本：{jpResVer}（内置 {jpBuiltinVer}）");
        YooManifest LoadUpdate(string pkg) => YooManifest.ParseFile(YooManifest.FindLatestUpdateManifestPath(dataDir, pkg)
            ?? throw new FileNotFoundException($"找不到日服 {pkg} 清单文件。请先用启动器把游戏更新完整。"));

        var poolMf = LoadUpdate("raw_base_package");
        var tableMf = LoadUpdate("raw_streaming_package");
        var uiMf = LoadUpdate("default_package");
        string? uiBuiltinPath = YooManifest.FindBuiltinManifestPath(dataDir, "default_package");
        var uiBuiltinMf = uiBuiltinPath != null ? YooManifest.ParseFile(uiBuiltinPath) : null;
        var staticMf = YooManifest.ParseFile(YooManifest.FindBuiltinManifestPath(dataDir, "static_package")
            ?? throw new FileNotFoundException("找不到日服 static_package 清单文件。"));

        void AssertOriginal(YooManifest mf, string path, string what)
        {
            var errors = mf.VerifyPackFile(path);
            if (errors.Count > 0)
                throw new InvalidDataException($"{what}和官方清单对不上，请先用启动器修复游戏：" + string.Join("; ", errors));
        }

        var poolAsset = poolMf.Assets.FirstOrDefault(a => a.PathKey == 1)
            ?? throw new InvalidDataException("日服清单里找不到 vstring.bytes。");
        var poolPack = poolMf.Packs[poolMf.Bundles[poolAsset.BundleIndex].PackId];
        string poolPath = YooManifest.ResolvePackFilePath(dataDir, "raw_base_package", poolPack.Name)
            ?? throw new FileNotFoundException($"找不到日服字符串池：{poolPack.Name}");
        AssertOriginal(poolMf, poolPath, "日服字符串池");
        byte[] poolEnc = File.ReadAllBytes(poolPath);
        var pool = new VStringPool(MmapCodec.Decode(poolEnc));

        var tableInfo = tableMf.FindAssetByPath(pool, TableDataPath)
            ?? throw new InvalidDataException("日服清单里找不到 table_data.bytes。");
        string tablePath = YooManifest.ResolvePackFilePath(dataDir, "raw_streaming_package", tableInfo.Pack.Name)
            ?? throw new FileNotFoundException($"找不到日服文字表：{tableInfo.Pack.Name}");
        AssertOriginal(tableMf, tablePath, "日服文字表");
        byte[] tableEnc = File.ReadAllBytes(tablePath);
        byte[] tablePlain = MmapCodec.Decode(tableEnc);
        if (!LanguageTableCodec.ReadIndex(tablePlain).LangTables.TryGetValue("jp", out var jpTables))
            throw new InvalidDataException("日服文字表里找不到日文（jp）。");

        // 5. 对照语言包，算出每一行要换成哪句
        Report(18, "正在对照文字表…");
        var plan = BuildTextPlan(pool, tablePlain, jpTables, _packService.LoadTables());
        if (plan.JpTextRows > 0 && plan.KanaRows * 100L < plan.JpTextRows * 30L)
            throw new InvalidOperationException(PatchedElsewhereMessage);
        ct.ThrowIfCancellationRequested();

        // 6. 界面资源分段
        Report(24, "正在定位字体与界面文字…");
        string[] uiTargets = FontsA.Concat(FontsB).Concat(FontsC).Concat(SdfAssets).Append(JpStaticText).ToArray();
        var packPlans = new SortedDictionary<string, List<SegmentTask>>(StringComparer.OrdinalIgnoreCase);
        void Register(YooManifest mf, bool preferUpdate)
        {
            foreach (var (assetPath, info) in mf.FindAssetsByPaths(pool, uiTargets))
            {
                string? full = YooManifest.ResolvePackFilePath(dataDir, "default_package", info.Pack.Name, preferUpdate);
                if (full == null) continue;
                string rel = Path.GetRelativePath(dataDir, full).Replace('\\', '/');
                if (!packPlans.TryGetValue(rel, out var list)) packPlans[rel] = list = new List<SegmentTask>();
                if (!list.Any(x => x.Bundle.Offset == info.Bundle.Offset && x.Bundle.Size == info.Bundle.Size))
                    list.Add(new SegmentTask(assetPath, info.Bundle, mf));
            }
        }
        Register(uiMf, preferUpdate: true);
        if (uiBuiltinMf != null) Register(uiBuiltinMf, preferUpdate: false);

        var staticPack = staticMf.Packs.OrderByDescending(p => p.Size).First();
        string staticPath = YooManifest.ResolvePackFilePath(dataDir, "static_package", staticPack.Name, preferUpdate: false)
            ?? throw new FileNotFoundException($"找不到日服静态资源包：{staticPack.Name}");
        byte[] staticRaw = File.ReadAllBytes(staticPath);
        var staticBundle = UnityBundleCodec.Unpack(staticRaw);
        var staticDoc = SerializedFileDoc.Parse(staticBundle.Nodes[0].Data);
        var clientFonts = ReadClientFonts(staticDoc);

        string Rel(string full) => Path.GetRelativePath(dataDir, full).Replace('\\', '/');
        string relPool = Rel(poolPath), relTable = Rel(tablePath), relStatic = Rel(staticPath);
        const string RelResources = "resources.assets";
        var targets = new[] { relPool, relTable, RelResources, relStatic }.Concat(packPlans.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 7. 先备份，再动手
        long totalBytes = targets.Sum(r => new FileInfo(GamePathHelper.GetSafeChildPath(dataDir, r)).Length);
        GamePathHelper.AssertFreeDiskSpace(_workDir, totalBytes * 2);
        GamePathHelper.AssertFreeDiskSpace(dataDir, targets.Max(r => new FileInfo(GamePathHelper.GetSafeChildPath(dataDir, r)).Length));
        Report(28, $"正在备份 {targets.Count} 个原版文件…");
        var backup = CreateBackup(dataDir, targets, jpResVer, jpBuiltinVer, packMeta.ResourceVersion, ct);
        Report(36, "备份完成，正在生成简体中文文件…", $"已备份 {backup.Files.Count} 个原版文件（{totalBytes / 1048576.0:F0} MB）到 {_backupDir}");

        string stageDir = Path.Combine(_workDir, ".patch-stage-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stageDir);
        try
        {
            var staged = new Dictionary<string, (string Path, string Sha256)>(StringComparer.OrdinalIgnoreCase);
            void Stage(string rel, byte[] bytes, params YooManifest[] manifests)
            {
                string sp = GamePathHelper.GetSafeChildPath(stageDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(sp)!);
                File.WriteAllBytes(sp, bytes);
                foreach (var mf in manifests)
                {
                    var errors = mf.VerifyPackFile(sp);
                    if (errors.Count > 0) throw new InvalidOperationException($"生成的文件没有通过校验（{rel}）：" + string.Join("; ", errors));
                }
                staged[rel] = (sp, GamePathHelper.ComputeBytesSha256(bytes));
            }

            // (1) 字符串池 + 文字表
            var poolResult = VStringPoolRebuilder.RebuildFixedSize(poolEnc, pool, plan.Additions);
            Stage(relPool, poolResult.EncryptedBytes, poolMf);
            Report(50, "正在写入文字表…", $"字符串池：新增 {poolResult.AddedStringCount:N0} 句简体文字，大小与 CRC32 不变。");
            ct.ThrowIfCancellationRequested();

            var tableResult = LanguageTableCodec.PatchTableWithCrc(tableEnc, tablePlain, plan.Replacements, "jp");
            Stage(relTable, tableResult.EncryptedBytes, tableMf);
            Report(58, "正在处理启动文案…",
                $"文字表：日服有文字的 {plan.JpTextRows:N0} 行中，{plan.CoveredRows:N0} 行显示简体中文" +
                (plan.JpTextRows > plan.CoveredRows ? $"，{plan.JpTextRows - plan.CoveredRows:N0} 行语言包里还没有，仍是日文。" : "。"));
            ct.ThrowIfCancellationRequested();

            // (2) resources.assets：启动文案
            byte[] resRaw = File.ReadAllBytes(Path.Combine(dataDir, RelResources));
            var resDoc = SerializedFileDoc.Parse(resRaw);
            var builtInObj = resDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "builtInLangString")
                ?? throw new InvalidDataException("日服 resources.assets 里找不到启动文案。");
            string builtInCsv = SerializedFileDoc.ReadTextAssetScript(builtInObj.Data);
            var (newBuiltIn, biTotal, biReplaced) = SerializedFileDoc.PatchBuiltInLangCsv(builtInCsv);
            builtInObj.Data = SerializedFileDoc.BuildTextAsset(builtInObj.Name, newBuiltIn);
            Stage(RelResources, resDoc.TrySaveInPlace() ?? resDoc.Save(padToExactSize: resRaw.Length));
            Report(62, "正在准备简体字体…", $"启动文案：替换 {biReplaced} / {biTotal} 条。");
            ct.ThrowIfCancellationRequested();

            // (3) 字体：用游戏自带的简体字体，放不下就裁掉最不常用的字
            var staticText = _packService.LoadStaticText();
            var textChars = CollectChars(plan.UsedTexts.Concat(staticText.Values).Concat(SerializedFileDoc.ReadBuiltInSimplifiedTexts(builtInCsv)));
            var fonts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (label, assets) in new[] { ("a00", FontsA), ("b00", FontsB), ("c00", FontsC) })
            {
                var fit = FitFont(dataDir, packPlans, assets, clientFonts[label], textChars);
                foreach (string a in assets) fonts[a] = fit.Font;
                var missing = textChars.Where(cp => cp > 0x20 && !fit.KeptChars.Contains(cp)).OrderBy(cp => cp).ToList();
                Report(68, "正在准备简体字体…",
                    $"字体 {label}：" + (fit.DroppedChars > 0 ? $"保留 {fit.TotalChars - fit.DroppedChars:N0} 字，{fit.DroppedChars:N0} 个生僻字改由备用字体显示" : $"完整保留 {fit.TotalChars:N0} 字") +
                    (missing.Count > 0 ? $"；{missing.Count} 个符号（{string.Join(" ", missing.Take(8).Select(char.ConvertFromUtf32))}）由游戏的备用字体显示" : "") + "。");
                ct.ThrowIfCancellationRequested();
            }

            // (4) 静态资源包：启动文案 + 启动界面直接使用的日文字体
            var updObj = staticDoc.Objects.FirstOrDefault(o => o.ClassId == 49 && o.Name == "updatableBuiltInLangString");
            if (updObj != null)
            {
                var (newUpd, _, _) = SerializedFileDoc.PatchBuiltInLangCsv(SerializedFileDoc.ReadTextAssetScript(updObj.Data));
                updObj.Data = SerializedFileDoc.BuildTextAsset(updObj.Name, newUpd);
            }
            void SaveStatic() => staticBundle.Nodes[0] = staticBundle.Nodes[0] with { Data = staticDoc.TrySaveInPlace() ?? staticDoc.Save() };
            foreach (var (name, label) in new[] { ("a00_origin", "a00"), ("b00_origin", "b00") })
            {
                var f = staticDoc.Objects.FirstOrDefault(o => o.ClassId == 128 && o.Name == name);
                if (f == null) continue;
                byte[] original = f.Data;
                // 新字体不能比原来的长，这样其余对象的位置不变，没改动的压缩块可以原样沿用
                var fit = FontSlotFitter.Fit(clientFonts[label], textChars, staticRaw.Length, candidate =>
                {
                    f.Data = SerializedFileDoc.ReplaceFontData(original, candidate);
                    SaveStatic();
                    return UnityBundleCodec.MeasurePackedSize(staticBundle);
                }, SerializedFileDoc.ExtractFontData(original).Length);
                f.Data = SerializedFileDoc.ReplaceFontData(original, fit.Font);
                Report(72, "正在准备简体字体…", $"启动界面字体 {label}：保留 {fit.KeptChars.Count:N0} 字。");
                ct.ThrowIfCancellationRequested();
            }
            SaveStatic();
            Stage(relStatic, UnityBundleCodec.RepackFixedSlot(staticBundle, staticRaw), staticMf);
            Report(76, "正在写入字体与界面文字…", "启动界面资源包：完成。");
            ct.ThrowIfCancellationRequested();

            // (5) 界面资源包：字体、SDF、静态文字
            int done = 0;
            foreach (var (rel, tasks) in packPlans)
            {
                ct.ThrowIfCancellationRequested();
                byte[] packBytes = File.ReadAllBytes(GamePathHelper.GetSafeChildPath(dataDir, rel));
                byte[] output = (byte[])packBytes.Clone();
                foreach (var task in tasks)
                {
                    byte[] newSeg = PatchUiSegment(packBytes.AsSpan((int)task.Bundle.Offset, (int)task.Bundle.Size), task.AssetPath, fonts, staticText);
                    Buffer.BlockCopy(newSeg, 0, output, (int)task.Bundle.Offset, newSeg.Length);
                }
                Stage(rel, output, tasks.Select(t => t.Manifest).Distinct().ToArray());
                done++;
                Report(76 + 16.0 * done / packPlans.Count, $"正在写入字体与界面文字（{done}/{packPlans.Count}）…", $"界面资源包 {done}/{packPlans.Count}：改动 {tasks.Count} 处，大小与 CRC32 不变。");
            }

            // 8. 写入游戏文件夹，中途出错会自动回滚
            Report(94, "正在写入游戏文件夹…");
            Commit(dataDir, backup, staged);
            Report(100, "简体中文套用完成！", $"全部 {backup.Files.Count} 个文件已换成简体中文版，可以启动游戏了。");
            return new ApplyResult
            {
                JpTextRows = plan.JpTextRows,
                ReplacedRows = plan.CoveredRows,
                UntranslatedRows = plan.JpTextRows - plan.CoveredRows,
                FileCount = backup.Files.Count
            };
        }
        finally
        {
            SafeDeleteDirectory(stageDir);
        }
    }

    private void PrepareExistingBackup(string jpFolder, string dataDir, string jpResVer, LanguagePackMetadata packMeta, Action<double, string, string?> report, CancellationToken ct)
    {
        var old = TryLoadBackupManifest();
        if (old == null || old.Files.Count == 0) return;

        bool LiveMatches(BackupFileRecord f, string sha)
        {
            string lp = GamePathHelper.GetSafeChildPath(dataDir, f.RelativePath);
            return sha.Length > 0 && File.Exists(lp) && GamePathHelper.ComputeFileSha256(lp).Equals(sha, StringComparison.OrdinalIgnoreCase);
        }

        bool sameVersion = string.Equals(old.JpResourceVersion, jpResVer, StringComparison.OrdinalIgnoreCase);
        if (sameVersion && old.Files.All(f => LiveMatches(f, f.PatchedSha256)))
        {
            report(6, "已经套用过补丁，正在先还原成原版…", $"先还原日文原版，再套用语言包 {packMeta.ResourceVersion}。");
            RestoreCore(jpFolder, checkRunningProcess: false, progress: null, ct: ct);
        }
        else if (!sameVersion)
        {
            // 游戏更新后，没被更新动过的文件里还是补丁内容：先换回真正的原版，再丢掉旧备份
            string filesRoot = Path.Combine(_backupDir, "files");
            int restored = 0;
            foreach (var rec in old.Files)
            {
                ct.ThrowIfCancellationRequested();
                string bak = GamePathHelper.GetSafeChildPath(filesRoot, rec.RelativePath);
                if (!File.Exists(bak) || !LiveMatches(rec, rec.PatchedSha256)) continue;
                if (!GamePathHelper.ComputeFileSha256(bak).Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase)) continue;
                AtomicReplaceFile(bak, GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath), rec.OriginalSha256);
                restored++;
            }
            report(6, "游戏更新过了，正在重新建立备份…", $"日服已从 {old.JpResourceVersion} 更新到 {jpResVer}；没变动的 {restored} 个文件已先换回原版。");
            SafeDeleteDirectory(_backupDir);
        }
        else
        {
            if (!old.Files.All(f => LiveMatches(f, f.OriginalSha256)))
                throw new InvalidOperationException("Backup 文件夹里有备份，但游戏文件的状态不一致。请先点「还原日文原版」，再重新套用。");
            SafeDeleteDirectory(_backupDir);
        }
    }

    private sealed class TextPlan
    {
        public List<(string Text, ulong Hash)> Additions { get; } = new();
        public Dictionary<string, Dictionary<long, uint>> Replacements { get; } = new(StringComparer.Ordinal);
        public HashSet<string> UsedTexts { get; } = new(StringComparer.Ordinal);
        public int JpTextRows { get; set; }
        public int KanaRows { get; set; }
        public int CoveredRows { get; set; }
    }

    /// <summary>逐行对照：日服留空的行不动；语言包里有的行换成简体；没有的行保留日文。</summary>
    private static TextPlan BuildTextPlan(VStringPool pool, byte[] tablePlain, Dictionary<string, uint> jpTables, ExtractedTableData sc)
    {
        var plan = new TextPlan();
        var keyOf = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var (table, offset) in jpTables)
        {
            var scRows = new Dictionary<long, int>();
            if (sc.Tables.TryGetValue(table, out var list))
                foreach (var (id, idx) in list) scRows[id] = idx;

            var repl = new Dictionary<long, uint>();
            foreach (var row in LanguageTableCodec.ReadRows(tablePlain, offset))
            {
                string? jpText = pool.GetString((int)row.VStringKey);
                if (string.IsNullOrWhiteSpace(jpText)) continue;
                plan.JpTextRows++;
                if (jpText.Any(c => c is >= '\u3041' and <= '\u30FA')) plan.KanaRows++;
                if (!scRows.TryGetValue(row.Id, out int idx) || idx < 0) continue;

                var (hash, text) = sc.Strings[idx];
                plan.CoveredRows++;
                plan.UsedTexts.Add(text);
                if (text == jpText) continue;
                if (!keyOf.TryGetValue(text, out uint key))
                {
                    int? existing = pool.Lookup(hash, text);
                    if (existing.HasValue) key = (uint)existing.Value;
                    else
                    {
                        key = (uint)(pool.Count + plan.Additions.Count);
                        plan.Additions.Add((text, hash));
                    }
                    keyOf[text] = key;
                }
                repl[row.Id] = key;
            }
            if (repl.Count > 0) plan.Replacements[table] = repl;
        }
        return plan;
    }

    /// <summary>日服客户端的静态资源包里本来就带着国服的简体字体（a00 / b00 / c00）。</summary>
    private static Dictionary<string, byte[]> ReadClientFonts(SerializedFileDoc staticDoc)
    {
        var fonts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string name in new[] { "a00", "b00", "c00" })
        {
            var obj = staticDoc.Objects.FirstOrDefault(o => o.ClassId == 128 && o.Name == name)
                ?? throw new InvalidDataException($"日服客户端里找不到自带的简体字体 {name}，这个游戏版本需要更新工具后才能使用。");
            byte[] font = SerializedFileDoc.ExtractFontData(obj.Data);
            var map = OtfFont.Parse(font).CharToGlyph;
            if (SimplifiedProbe.Any(c => !map.ContainsKey(c)))
                throw new InvalidOperationException(PatchedElsewhereMessage);
            fonts[name] = font;
        }
        return fonts;
    }

    private static FontFitResult FitFont(
        string dataDir, SortedDictionary<string, List<SegmentTask>> plans, string[] assets, byte[] font, IReadOnlySet<int> textChars)
    {
        // 同一套字体会放进好几个槽位，按最小的那个来裁
        var slot = plans.SelectMany(kv => kv.Value.Select(t => (Rel: kv.Key, Task: t)))
            .Where(x => assets.Contains(x.Task.AssetPath, StringComparer.OrdinalIgnoreCase))
            .OrderBy(x => x.Task.Bundle.Size)
            .Select(x => ((string Rel, SegmentTask Task)?)x)
            .FirstOrDefault() ?? throw new InvalidDataException($"日服清单里找不到字体资源：{assets[0]}");

        byte[] seg = new byte[slot.Task.Bundle.Size];
        using (var fs = File.OpenRead(GamePathHelper.GetSafeChildPath(dataDir, slot.Rel)))
        {
            fs.Position = slot.Task.Bundle.Offset;
            fs.ReadExactly(seg);
        }
        var bundle = UnityBundleCodec.Unpack(seg);
        var doc = SerializedFileDoc.Parse(bundle.Nodes[0].Data);
        var obj = doc.Objects.First(o => o.ClassId == 128);
        byte[] original = obj.Data;
        return FontSlotFitter.Fit(font, textChars, seg.Length, candidate =>
        {
            obj.Data = SerializedFileDoc.ReplaceFontData(original, candidate);
            bundle.Nodes[0] = bundle.Nodes[0] with { Data = doc.Save() };
            return UnityBundleCodec.MeasurePackedSize(bundle);
        });
    }

    private static byte[] PatchUiSegment(ReadOnlySpan<byte> origSeg, string assetPath, Dictionary<string, byte[]> fonts, Dictionary<string, string> staticText)
    {
        var bundle = UnityBundleCodec.Unpack(origSeg);
        var doc = SerializedFileDoc.Parse(bundle.Nodes[0].Data);
        if (fonts.TryGetValue(assetPath, out byte[]? font))
        {
            var f = doc.Objects.First(o => o.ClassId == 128);
            f.Data = SerializedFileDoc.ReplaceFontData(f.Data, font);
        }
        else if (SdfAssets.Contains(assetPath, StringComparer.OrdinalIgnoreCase))
        {
            var sdf = doc.Objects.First(o => o.ClassId == 114);
            sdf.Data = SerializedFileDoc.ClearTmpCharacterTable(sdf.Data);
        }
        else
        {
            var st = doc.Objects.First(o => o.ClassId == 114);
            st.Data = SerializedFileDoc.PatchStaticTextPairs(st.Data, staticText).NewData;
        }
        bundle.Nodes[0] = bundle.Nodes[0] with { Data = doc.Save() };
        return UnityBundleCodec.RepackFixedSlot(bundle, origSeg);
    }

    private static HashSet<int> CollectChars(IEnumerable<string> texts)
    {
        var set = new HashSet<int>();
        foreach (string s in texts)
            foreach (Rune r in s.EnumerateRunes()) set.Add(r.Value);
        return set;
    }

    private BackupManifest CreateBackup(string dataDir, List<string> targets, string jpResVer, string jpBuiltinVer, string packVersion, CancellationToken ct)
    {
        string filesRoot = Path.Combine(_backupDir, "files");
        Directory.CreateDirectory(filesRoot);
        var manifest = new BackupManifest
        {
            JpDataDir = dataDir,
            JpResourceVersion = jpResVer,
            JpBuiltinVersion = jpBuiltinVer,
            AppliedPackVersion = packVersion,
            CreatedAt = DateTimeOffset.Now
        };
        foreach (string rel in targets)
        {
            ct.ThrowIfCancellationRequested();
            string src = GamePathHelper.GetSafeChildPath(dataDir, rel);
            string dst = GamePathHelper.GetSafeChildPath(filesRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
            string sha = GamePathHelper.ComputeFileSha256(src);
            if (!sha.Equals(GamePathHelper.ComputeFileSha256(dst), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"备份校验失败：{rel}");
            manifest.Files.Add(new BackupFileRecord
            {
                RelativePath = rel,
                OriginalSize = new FileInfo(src).Length,
                OriginalSha256 = sha,
                OriginalCrc32 = rel.EndsWith(".r", StringComparison.OrdinalIgnoreCase) ? Crc32Util.ComputeFile(src) : null
            });
        }
        SaveBackupManifest(manifest);
        return manifest;
    }

    private void Commit(string dataDir, BackupManifest backup, Dictionary<string, (string Path, string Sha256)> staged)
    {
        string filesRoot = Path.Combine(_backupDir, "files");
        var committed = new List<BackupFileRecord>();
        try
        {
            // 先把目标哈希写进备份记录：即使中途断电，也能认出哪些文件已经换过
            foreach (var rec in backup.Files) rec.PatchedSha256 = staged[rec.RelativePath].Sha256;
            SaveBackupManifest(backup);
            foreach (var rec in backup.Files)
            {
                AtomicReplaceFile(staged[rec.RelativePath].Path, GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath), rec.PatchedSha256);
                committed.Add(rec);
            }
            backup.CommitCompleted = true;
            SaveBackupManifest(backup);
        }
        catch
        {
            foreach (var rec in committed)
            {
                try
                {
                    AtomicReplaceFile(GamePathHelper.GetSafeChildPath(filesRoot, rec.RelativePath), GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath), rec.OriginalSha256);
                }
                catch { }
            }
            throw;
        }
    }

    // ==================== 还原 ====================

    public Task RestoreAsync(
        string jpSelectedFolder,
        bool checkRunningProcess = true,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.Run(() => RestoreCore(jpSelectedFolder, checkRunningProcess, progress, ct), ct);

    private void RestoreCore(string jpSelectedFolder, bool checkRunningProcess, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) => progress?.Report(new OperationProgress(pct, stage, log));

        if (checkRunningProcess)
            GamePathHelper.AssertJpGameNotRunning();

        var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder)
            ?? throw new DirectoryNotFoundException("这里不是日服游戏文件夹。");
        string dataDir = resolved.DataDir;
        var backup = TryLoadBackupManifest()
            ?? throw new FileNotFoundException("找不到备份记录（Backup/backup_manifest.json），无法还原。");

        // 游戏更新后，旧版本的备份不能盖回去
        var (resVer, _) = GamePathHelper.DetectGameVersions(dataDir);
        bool sameVersion = string.Equals(resVer, backup.JpResourceVersion, StringComparison.OrdinalIgnoreCase);

        string filesRoot = Path.Combine(_backupDir, "files");
        Report(10, "正在校验备份…", $"备份来自日服 {backup.JpResourceVersion}，共 {backup.Files.Count} 个文件。");
        foreach (var rec in backup.Files)
        {
            ct.ThrowIfCancellationRequested();
            string bak = GamePathHelper.GetSafeChildPath(filesRoot, rec.RelativePath);
            if (!File.Exists(bak))
                throw new FileNotFoundException($"备份文件缺失，已停止还原：{rec.RelativePath}");
            if (!GamePathHelper.ComputeFileSha256(bak).Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"备份文件损坏，已停止还原：{rec.RelativePath}");
        }

        Report(35, "备份完好，正在还原…");
        var restored = new List<BackupFileRecord>();
        for (int i = 0; i < backup.Files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rec = backup.Files[i];
            string target = GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath);
            if (!sameVersion)
            {
                bool stillPatched = File.Exists(target) && rec.PatchedSha256.Length > 0 &&
                    GamePathHelper.ComputeFileSha256(target).Equals(rec.PatchedSha256, StringComparison.OrdinalIgnoreCase);
                if (!stillPatched)
                {
                    Report(35 + 55.0 * (i + 1) / backup.Files.Count, $"正在还原（{i + 1}/{backup.Files.Count}）…", $"跳过（游戏更新时已换新）：{rec.RelativePath}");
                    continue;
                }
            }
            AtomicReplaceFile(GamePathHelper.GetSafeChildPath(filesRoot, rec.RelativePath), target, rec.OriginalSha256);
            restored.Add(rec);
            Report(35 + 55.0 * (i + 1) / backup.Files.Count, $"正在还原（{i + 1}/{backup.Files.Count}）…", $"已还原：{rec.RelativePath}");
        }

        Report(95, "正在核对还原结果…");
        foreach (var rec in restored)
        {
            string sha = GamePathHelper.ComputeFileSha256(GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath));
            if (!sha.Equals(rec.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"还原后核对失败：{rec.RelativePath}");
        }

        SafeDeleteDirectory(_backupDir);
        Report(100, "已还原成日文原版。", $"{restored.Count} 个文件已还原并核对无误，备份已清除。");
    }

    // ==================== 完整性检查 ====================

    public Task<List<string>> VerifyJpIntegrityAsync(
        string jpSelectedFolder,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.Run(() =>
        {
            void Report(double pct, string stage, string? log = null) => progress?.Report(new OperationProgress(pct, stage, log));

            var resolved = GamePathHelper.ResolveJpDataDir(jpSelectedFolder)
                ?? throw new DirectoryNotFoundException("这里不是日服游戏文件夹。");
            string dataDir = resolved.DataDir;
            var backup = TryLoadBackupManifest();
            var errors = new List<string>();
            if (backup == null || backup.Files.Count == 0)
            {
                Report(100, "还没有套用补丁，不需要检查。", "还没有套用补丁（没有备份记录）。");
                return errors;
            }

            var manifests = new List<YooManifest>();
            foreach (string? path in new[]
            {
                YooManifest.FindLatestUpdateManifestPath(dataDir, "raw_base_package"),
                YooManifest.FindLatestUpdateManifestPath(dataDir, "raw_streaming_package"),
                YooManifest.FindLatestUpdateManifestPath(dataDir, "default_package"),
                YooManifest.FindBuiltinManifestPath(dataDir, "default_package"),
                YooManifest.FindBuiltinManifestPath(dataDir, "static_package")
            })
            {
                if (path != null) manifests.Add(YooManifest.ParseFile(path));
            }

            for (int i = 0; i < backup.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var rec = backup.Files[i];
                string live = GamePathHelper.GetSafeChildPath(dataDir, rec.RelativePath);
                if (!File.Exists(live))
                {
                    errors.Add($"文件缺失：{rec.RelativePath}");
                    continue;
                }
                long length = new FileInfo(live).Length;
                if (length != rec.OriginalSize)
                    errors.Add($"文件大小不符：{rec.RelativePath}（{length} != {rec.OriginalSize}）");
                if (rec.RelativePath.EndsWith(".r", StringComparison.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(live);
                    foreach (var mf in manifests.Where(m => m.FindPackIndex(name) >= 0))
                        errors.AddRange(mf.VerifyPackFile(live).Select(e => $"{rec.RelativePath}：{e}"));
                }
                if (!GamePathHelper.ComputeFileSha256(live).Equals(rec.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"内容不是本补丁写入的版本：{rec.RelativePath}");
                Report(100.0 * (i + 1) / backup.Files.Count, $"正在检查（{i + 1}/{backup.Files.Count}）…", $"已检查：{rec.RelativePath}");
            }

            if (errors.Count == 0)
                Report(100, "检查通过。", $"全部 {backup.Files.Count} 个文件的大小、整包与分段 CRC32 都和官方清单一致。");
            else
                Report(100, $"发现 {errors.Count} 处异常。", string.Join(Environment.NewLine, errors));
            return errors;
        }, ct);

    // ==================== 工具 ====================

    private void SaveBackupManifest(BackupManifest manifest)
    {
        Directory.CreateDirectory(_backupDir);
        string path = Path.Combine(_backupDir, BackupManifestFileName);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void AtomicReplaceFile(string sourcePath, string targetPath, string expectedSha256)
    {
        string tempPath = targetPath + ".jp2sc-tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            if (!GamePathHelper.ComputeFileSha256(tempPath).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"写入校验失败：{targetPath}");
            if (File.Exists(targetPath))
                File.Replace(tempPath, targetPath, destinationBackupFileName: null);
            else
                File.Move(tempPath, targetPath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static void SafeDeleteDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
