using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AzurPromiliaJP2SC.Core;

namespace AzurPromiliaJP2SC.Services;

/// <summary>
/// 简体中文语言包：读取、校验，以及从国服资源生成（只含文字，不含任何字体文件）。
/// </summary>
public sealed class LanguagePackService
{
    public const string MetaFileName = "pack_meta.json";
    public const string TablesFileName = "chs_tables.bin.gz";
    public const string StaticTextFileName = "static_text.json";

    private const string TableDataPath = "Assets/ResourcesAssets/Config/NewTableMMap/table_data.bytes";
    private const string StaticTextPath = "Assets/ResourcesLang/chs/UI/StaticText/ast_staticTextKeyConfig.asset";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _packDir;

    public LanguagePackService(string? packDir = null)
    {
        _packDir = packDir ?? GamePathHelper.LanguagePackDir;
    }

    public string PackDirectory => _packDir;

    public LanguagePackMetadata? TryLoadMetadata(out string? errorReason)
    {
        errorReason = null;
        string metaPath = Path.Combine(_packDir, MetaFileName);
        if (!File.Exists(metaPath)) return null;

        try
        {
            var meta = JsonSerializer.Deserialize<LanguagePackMetadata>(File.ReadAllText(metaPath, Encoding.UTF8));
            if (meta == null)
            {
                errorReason = "语言包描述文件内容为空。";
                return null;
            }
            if (!string.Equals(meta.SourceRegion, "CN", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(_packDir, TablesFileName)))
            {
                errorReason = "LanguagePack 文件夹里不是本工具的简体中文语言包。";
                return null;
            }
            return meta;
        }
        catch (Exception ex)
        {
            errorReason = $"读取语言包失败：{ex.Message}";
            return null;
        }
    }

    public void VerifyLocalPackFiles(LanguagePackMetadata meta)
    {
        foreach (var (rel, expectedSha) in meta.FileSha256)
        {
            string full = GamePathHelper.GetSafeChildPath(_packDir, rel);
            if (!File.Exists(full))
                throw new FileNotFoundException($"语言包文件缺失：{rel}");
            string actual = GamePathHelper.ComputeFileSha256(full);
            if (!string.Equals(actual, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"语言包文件校验失败（可能已损坏，请重新下载）：{rel}");
        }
    }

    public ExtractedTableData LoadTables() => PortableTablePackIO.ReadCompressed(Path.Combine(_packDir, TablesFileName));

    public Dictionary<string, string> LoadStaticText() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(_packDir, StaticTextFileName), Encoding.UTF8))
        ?? new Dictionary<string, string>();

    /// <summary>从本机国服客户端生成语言包。</summary>
    public Task<LanguagePackMetadata> BuildFromClientAsync(string cnFolder, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var resolved = GamePathHelper.ResolveCnDataDir(cnFolder)
                ?? throw new DirectoryNotFoundException("这里不是国服游戏文件夹（里面应该有以 _Data 结尾的文件夹）。");
            return Build(new LocalClientSource(resolved.DataDir), progress, ct);
        }, ct);

    /// <summary>国服文本里混进来的几个特殊字符，简体字体没有对应的字形，换成正常写法。</summary>
    private static readonly (string From, string To)[] CharFixes =
    {
        ("\u2F0A", "入"), // 康熙部首
        ("\u2002", " "),  // 半角空铅
        ("\u200B", ""),   // 零宽空格
        ("\u30FB", "·"),  // 日文中点
        ("\uFF65", "·")   // 日文半角中点
    };

    private static string Normalize(string text)
    {
        foreach (var (from, to) in CharFixes)
            if (text.Contains(from, StringComparison.Ordinal)) text = text.Replace(from, to, StringComparison.Ordinal);
        return text;
    }

    public LanguagePackMetadata Build(IGameAssetSource source, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        void Report(double pct, string stage, string? log = null) => progress?.Report(new OperationProgress(pct, stage, log));

        Report(3, "正在读取国服资源清单…", source.Description);
        var poolMf = source.LoadManifest("raw_base_package");
        var tableMf = source.LoadManifest("raw_streaming_package");
        var uiMf = source.LoadManifest("default_package");
        ct.ThrowIfCancellationRequested();

        // 1. 字符串池（路径键固定为 1）
        Report(8, "正在读取国服字符串池…", $"国服资源版本：{poolMf.Version}");
        var poolAsset = poolMf.Assets.FirstOrDefault(a => a.PathKey == 1)
            ?? throw new InvalidDataException("国服 raw_base_package 清单里找不到 vstring.bytes。");
        var poolPack = poolMf.Packs[poolMf.Bundles[poolAsset.BundleIndex].PackId];
        var pool = new VStringPool(MmapCodec.Decode(source.ReadPack(poolMf, poolPack)));
        if (pool.GetString(1)?.EndsWith("vstring.bytes", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidDataException("国服字符串池校验失败。");
        ct.ThrowIfCancellationRequested();

        // 2. 语言表
        Report(35, "正在读取国服文字表…");
        var tableInfo = tableMf.FindAssetByPath(pool, TableDataPath)
            ?? throw new InvalidDataException("国服 raw_streaming_package 清单里找不到 table_data.bytes。");
        byte[] tablePlain = MmapCodec.Decode(source.ReadPack(tableMf, tableInfo.Pack));
        if (!LanguageTableCodec.ReadIndex(tablePlain).LangTables.TryGetValue("chs", out var scTables))
            throw new InvalidDataException("文字表里没有简体中文（chs），请确认选的是国服客户端。");

        var supplement = SupplementText.Load();
        var keyToHash = pool.BuildKeyToHashMap();
        var extracted = new ExtractedTableData();
        var stringIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        int AddString(string text, ulong hash)
        {
            if (!stringIndex.TryGetValue(text, out int idx))
            {
                idx = extracted.Strings.Count;
                extracted.Strings.Add((hash, text));
                stringIndex[text] = idx;
            }
            return idx;
        }

        int totalRows = 0;
        foreach (var (tableName, offset) in scTables)
        {
            supplement.Tables.TryGetValue(tableName, out var extra);
            var rows = new List<(long, int)>();
            foreach (var r in LanguageTableCodec.ReadRows(tablePlain, offset))
            {
                if (extra != null && extra.ContainsKey(r.Id.ToString())) continue;
                string? text = pool.GetString((int)r.VStringKey);
                if (string.IsNullOrEmpty(text)) continue; // 国服也没有文字的行不需要存
                if (!keyToHash.TryGetValue((int)r.VStringKey, out ulong hash))
                    throw new InvalidDataException($"字符串 {r.VStringKey} 缺少哈希值。");
                // 补充词条的编号由本工具计算，所以先确认算法和游戏一致
                if (hash != SpookyHash.HashString(text))
                    throw new InvalidDataException("游戏的字符串编号算法已经改变，请等待补丁更新。");
                string clean = Normalize(text);
                if (clean.Length == 0) continue;
                if (clean != text) (text, hash) = (clean, SpookyHash.HashString(clean));
                rows.Add((r.Id, AddString(text, hash)));
            }
            if (extra != null)
                foreach (var (id, text) in extra)
                    rows.Add((long.Parse(id), AddString(text, SpookyHash.HashString(text))));
            if (rows.Count == 0) continue;
            extracted.Tables[tableName] = rows;
            totalRows += rows.Count;
        }
        foreach (var (tableName, extra) in supplement.Tables)
        {
            if (scTables.ContainsKey(tableName) || extra.Count == 0) continue;
            extracted.Tables[tableName] = extra.Select(e => (long.Parse(e.Key), AddString(e.Value, SpookyHash.HashString(e.Value)))).ToList();
            totalRows += extra.Count;
        }
        Report(60, "正在读取国服界面文字…", $"文字表：{extracted.Tables.Count} 张，{totalRows:N0} 行，{extracted.Strings.Count:N0} 句不重复文字。");
        ct.ThrowIfCancellationRequested();

        // 3. 界面静态文字
        if (!uiMf.FindAssetsByPaths(pool, new[] { StaticTextPath }).TryGetValue(StaticTextPath, out var st))
            throw new InvalidDataException("国服 default_package 清单里找不到界面文字资源。");
        var stBundle = UnityBundleCodec.Unpack(source.ReadSegment(uiMf, st.Pack, st.Bundle));
        var stObj = SerializedFileDoc.Parse(stBundle.Nodes[0].Data).Objects.First(o => o.ClassId == 114);
        var staticText = SerializedFileDoc.ReadStaticTextPairs(stObj.Data);
        foreach (var (k, v) in supplement.StaticText) staticText[k] = v;
        foreach (string k in staticText.Keys.ToList()) staticText[k] = Normalize(staticText[k]);
        Report(75, "正在写入语言包…", $"界面文字：{staticText.Count:N0} 条。");

        return WritePack(extracted, staticText, poolMf.Version, totalRows, Report);
    }

    private LanguagePackMetadata WritePack(
        ExtractedTableData tables, Dictionary<string, string> staticText, string version, int totalRows, Action<double, string, string?> report)
    {
        string staging = _packDir + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);
        try
        {
            string tablesOut = Path.Combine(staging, TablesFileName);
            PortableTablePackIO.WriteCompressed(tablesOut, tables);
            string staticOut = Path.Combine(staging, StaticTextFileName);
            var sorted = new SortedDictionary<string, string>(staticText, StringComparer.Ordinal);
            File.WriteAllText(staticOut, JsonSerializer.Serialize(sorted, JsonOpts), new UTF8Encoding(false));

            var meta = new LanguagePackMetadata
            {
                ResourceVersion = version,
                CreatedAt = DateTimeOffset.UtcNow,
                LanguageTableCount = tables.Tables.Count,
                TotalRowCount = totalRows,
                UniqueStringCount = tables.Strings.Count,
                StaticTextCount = staticText.Count,
                FileSha256 = new Dictionary<string, string>
                {
                    [TablesFileName] = GamePathHelper.ComputeFileSha256(tablesOut),
                    [StaticTextFileName] = GamePathHelper.ComputeFileSha256(staticOut)
                }
            };
            File.WriteAllText(Path.Combine(staging, MetaFileName), JsonSerializer.Serialize(meta, JsonOpts), new UTF8Encoding(false));

            string oldDir = _packDir + ".old-" + Guid.NewGuid().ToString("N")[..8];
            if (Directory.Exists(_packDir)) Directory.Move(_packDir, oldDir);
            try
            {
                Directory.Move(staging, _packDir);
            }
            catch
            {
                if (Directory.Exists(oldDir) && !Directory.Exists(_packDir)) Directory.Move(oldDir, _packDir);
                throw;
            }
            if (Directory.Exists(oldDir))
            {
                try { Directory.Delete(oldDir, recursive: true); } catch { }
            }

            report(100, "简体中文语言包已生成。", $"语言包已保存到：{_packDir}（版本 {version}）。");
            return meta;
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch { }
            }
            throw;
        }
    }
}
