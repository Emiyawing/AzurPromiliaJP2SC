using System.IO;
using System.IO.Compression;
using System.Text;

namespace AzurPromiliaJP2SC.Services;

public sealed class AppConfig
{
    public string? LastCnGamePath { get; set; }
    public string? LastJpGamePath { get; set; }
}

public sealed class LanguagePackMetadata
{
    public int FormatVersion { get; set; } = 1;
    public string SourceRegion { get; set; } = "CN";
    /// <summary>语言包取自国服的哪个资源版本。</summary>
    public string ResourceVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public int LanguageTableCount { get; set; }
    public int TotalRowCount { get; set; }
    public int UniqueStringCount { get; set; }
    public int StaticTextCount { get; set; }
    public Dictionary<string, string> FileSha256 { get; set; } = new();
}

public sealed class BackupFileRecord
{
    public string RelativePath { get; set; } = "";
    public long OriginalSize { get; set; }
    public string OriginalSha256 { get; set; } = "";
    public uint? OriginalCrc32 { get; set; }
    public string PatchedSha256 { get; set; } = "";
}

public sealed class BackupManifest
{
    public int FormatVersion { get; set; } = 1;
    public string JpDataDir { get; set; } = "";
    public string JpResourceVersion { get; set; } = "";
    public string JpBuiltinVersion { get; set; } = "";
    public string AppliedPackVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool CommitCompleted { get; set; }
    public List<BackupFileRecord> Files { get; set; } = new();
}

public enum JpPatchState
{
    NotSelected,
    InvalidFolder,
    Original,
    Patched,
    PatchedDifferentPack,
    /// <summary>已经是中文，但这里没有对应的备份：装的是别的补丁，或者工具换了文件夹。</summary>
    PatchedElsewhere,
    GameUpdatedSinceBackup,
    IncompleteOrMixed
}

public sealed class JpInstallInspection
{
    public JpPatchState State { get; set; }
    public string JpRootDir { get; set; } = "";
    public string JpDataDir { get; set; } = "";
    public string ResourceVersion { get; set; } = "";
    public string BuiltinVersion { get; set; } = "";
    public bool HasBackup { get; set; }
    public string BackupJpVersion { get; set; } = "";
    public string AppliedPackVersion { get; set; } = "";
    public DateTimeOffset? BackupTime { get; set; }
    public string Summary { get; set; } = "";
}

public sealed record OperationProgress(double Percent, string Stage, string? LogLine = null);

/// <summary>套用补丁后的统计，供界面与命令行显示。</summary>
public sealed class ApplyResult
{
    public int JpTextRows { get; init; }
    public int ReplacedRows { get; init; }
    public int UntranslatedRows { get; init; }
    public int FileCount { get; init; }
}

public sealed class ExtractedTableData
{
    public List<(ulong Hash, string Text)> Strings { get; init; } = new();
    public Dictionary<string, List<(long RowId, int StringIndex)>> Tables { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 语言表的精简二进制格式（GZip）：先存不重复的文字和官方哈希，再存每张表的「行号 → 文字序号」。
/// </summary>
public static class PortableTablePackIO
{
    private const uint Magic = 0x5054434Au; // "JCTP"
    private const int Version = 1;

    public static void WriteCompressed(string filePath, ExtractedTableData data)
    {
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        using var gz = new GZipStream(fs, CompressionLevel.SmallestSize);
        using var bw = new BinaryWriter(gz, Encoding.UTF8);

        bw.Write(Magic);
        bw.Write(Version);
        bw.Write(data.Strings.Count);
        foreach (var (h, text) in data.Strings)
        {
            bw.Write(h);
            bw.Write(text);
        }

        bw.Write(data.Tables.Count);
        foreach (var (tableName, rows) in data.Tables)
        {
            bw.Write(tableName);
            bw.Write(rows.Count);
            foreach (var (rowId, strIdx) in rows)
            {
                bw.Write(rowId);
                bw.Write(strIdx);
            }
        }
    }

    public static ExtractedTableData ReadCompressed(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var br = new BinaryReader(gz, Encoding.UTF8);

        if (br.ReadUInt32() != Magic)
            throw new InvalidDataException("语言包文字表的格式不对。");
        int ver = br.ReadInt32();
        if (ver != Version)
            throw new InvalidDataException($"不支持的语言包版本：{ver}");

        int strCount = br.ReadInt32();
        var strings = new List<(ulong, string)>(strCount);
        for (int i = 0; i < strCount; i++)
        {
            ulong h = br.ReadUInt64();
            string s = br.ReadString();
            strings.Add((h, s));
        }

        int tblCount = br.ReadInt32();
        var tables = new Dictionary<string, List<(long, int)>>(tblCount, StringComparer.Ordinal);
        for (int t = 0; t < tblCount; t++)
        {
            string name = br.ReadString();
            int rc = br.ReadInt32();
            var rows = new List<(long, int)>(rc);
            for (int r = 0; r < rc; r++)
                rows.Add((br.ReadInt64(), br.ReadInt32()));
            tables[name] = rows;
        }

        return new ExtractedTableData { Strings = strings, Tables = tables };
    }
}
