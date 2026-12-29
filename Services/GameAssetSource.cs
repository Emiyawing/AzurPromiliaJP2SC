using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AzurPromiliaJP2SC.Core;

namespace AzurPromiliaJP2SC.Services;

/// <summary>国服资源的来源：本机客户端，或国服的公开更新服务器。</summary>
public interface IGameAssetSource
{
    string Description { get; }
    YooManifest LoadManifest(string packageName);
    byte[] ReadPack(YooManifest manifest, YooPackEntry pack);
    byte[] ReadSegment(YooManifest manifest, YooPackEntry pack, YooBundleEntry bundle);
}

/// <summary>从本机安装好的国服客户端读取（只读，不改动国服文件）。</summary>
public sealed class LocalClientSource : IGameAssetSource
{
    private readonly string _dataDir;

    public LocalClientSource(string dataDir) => _dataDir = dataDir;

    public string Description => $"国服客户端：{_dataDir}";

    public YooManifest LoadManifest(string packageName)
    {
        string path = YooManifest.FindLatestUpdateManifestPath(_dataDir, packageName)
            ?? YooManifest.FindBuiltinManifestPath(_dataDir, packageName)
            ?? throw new FileNotFoundException($"在国服客户端里找不到 {packageName} 的清单文件。");
        return YooManifest.ParseFile(path);
    }

    private string PackPath(YooManifest manifest, YooPackEntry pack) =>
        YooManifest.ResolvePackFilePath(_dataDir, manifest.PackageName, pack.Name)
        ?? throw new FileNotFoundException($"在国服客户端里找不到资源包：{pack.Name}");

    public byte[] ReadPack(YooManifest manifest, YooPackEntry pack)
    {
        string path = PackPath(manifest, pack);
        var errors = manifest.VerifyPackFile(path);
        if (errors.Count > 0) throw new InvalidDataException("国服资源包校验失败：" + string.Join("; ", errors));
        return File.ReadAllBytes(path);
    }

    public byte[] ReadSegment(YooManifest manifest, YooPackEntry pack, YooBundleEntry bundle)
    {
        using var fs = new FileStream(PackPath(manifest, pack), FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Position = bundle.Offset;
        byte[] seg = new byte[bundle.Size];
        fs.ReadExactly(seg);
        return seg;
    }
}

/// <summary>从国服的公开更新服务器读取指定版本。下载过的文件会放进缓存文件夹。</summary>
public sealed class CdnSource : IGameAssetSource
{
    private const string Root = "https://prod-patch-all-p3-cn.manjuu.com/project-3/chs/windows/";
    private const string Prefix = "00";

    private static readonly HttpClient Http = CreateClient();

    private readonly string _version;
    private readonly string _cacheDir;
    private readonly Action<string>? _log;

    public CdnSource(string version, string cacheDir, Action<string>? log = null)
    {
        if (version.Length == 0 || !version.All(char.IsAsciiDigit))
            throw new ArgumentException("资源版本号只能是数字。", nameof(version));
        _version = version;
        _cacheDir = cacheDir;
        _log = log;
        Directory.CreateDirectory(cacheDir);
    }

    public string Description => $"国服更新服务器，资源版本 {_version}";

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AzurPromiliaJP2SC", "1.0"));
        return c;
    }

    public YooManifest LoadManifest(string packageName)
    {
        string baseName = $"{Prefix}_{packageName}_{_version}";
        string hashPath = Path.Combine(_cacheDir, baseName + ".hash");
        string cachePath = Path.Combine(_cacheDir, baseName + ".bytes");
        if (!File.Exists(hashPath)) File.WriteAllBytes(hashPath, Download(baseName + ".hash"));
        string expectedMd5 = File.ReadAllText(hashPath).Trim();

        bool Matches(byte[] raw) =>
            Convert.ToHexString(MD5.HashData(YooManifest.Decompress(raw))).Equals(expectedMd5, StringComparison.OrdinalIgnoreCase);
        if (File.Exists(cachePath) && Matches(File.ReadAllBytes(cachePath)))
            return YooManifest.ParseFile(cachePath);

        _log?.Invoke($"下载 {baseName}.bytes");
        byte[] fresh = Download(baseName + ".bytes");
        if (!Matches(fresh)) throw new InvalidDataException($"{packageName} 清单校验失败，请重试。");
        File.WriteAllBytes(cachePath, fresh);
        return YooManifest.ParseFile(cachePath);
    }

    public byte[] ReadPack(YooManifest manifest, YooPackEntry pack)
    {
        string path = Path.Combine(_cacheDir, pack.Name);
        if (!File.Exists(path) || new FileInfo(path).Length != pack.Size)
        {
            _log?.Invoke($"下载 {pack.Name}（{pack.Size / 1048576.0:F1} MB）");
            using var resp = Http.GetAsync(Root + pack.Name, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();
            using (var fs = new FileStream(path + ".part", FileMode.Create, FileAccess.Write))
                resp.Content.CopyToAsync(fs).GetAwaiter().GetResult();
            File.Move(path + ".part", path, overwrite: true);
        }
        var errors = manifest.VerifyPackFile(path);
        if (errors.Count > 0)
        {
            File.Delete(path);
            throw new InvalidDataException("下载的资源包校验失败：" + string.Join("; ", errors));
        }
        return File.ReadAllBytes(path);
    }

    public byte[] ReadSegment(YooManifest manifest, YooPackEntry pack, YooBundleEntry bundle)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Root + pack.Name);
        req.Headers.Range = new RangeHeaderValue(bundle.Offset, bundle.Offset + bundle.Size - 1);
        using var resp = Http.Send(req);
        resp.EnsureSuccessStatusCode();
        byte[] seg = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if (seg.Length != bundle.Size) throw new InvalidDataException($"分段下载长度不符：{seg.Length} != {bundle.Size}");
        return seg;
    }

    private static byte[] Download(string name)
    {
        using var resp = Http.GetAsync(Root + name).GetAwaiter().GetResult();
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new FileNotFoundException($"国服更新服务器上没有这个版本：{name}");
        resp.EnsureSuccessStatusCode();
        return resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
    }
}
