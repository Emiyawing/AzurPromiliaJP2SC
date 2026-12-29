using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AzurPromiliaJP2SC.Core;
using Microsoft.Win32;

namespace AzurPromiliaJP2SC.Services;

/// <summary>
/// 游戏路径自动辨识、版本侦测、进程占用检查与哈希工具。
/// </summary>
public static class GamePathHelper
{
    public static string AppVersion
    {
        get
        {
            var attr = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (!string.IsNullOrWhiteSpace(attr?.InformationalVersion))
            {
                string raw = attr.InformationalVersion.Split('+')[0];
                return raw.StartsWith('v') ? raw : "v" + raw;
            }
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"v{v.Major}.{v.Minor}" : "v1.0";
        }
    }

    public static string WorkDir => AppContext.BaseDirectory.TrimEnd('\\', '/');
    public static string LanguagePackDir => Path.Combine(WorkDir, "LanguagePack");
    public static string BackupDir => Path.Combine(WorkDir, "Backup");
    public static string ConfigPath => Path.Combine(WorkDir, "config.json");
    public static string LogsDir => Path.Combine(WorkDir, "logs");

    /// <summary>
    /// 国服客户端文件夹：可以直接选 *_Data，也可以选它的上一层或再上一层。
    /// </summary>
    public static (string RootDir, string DataDir)? ResolveCnDataDir(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !Directory.Exists(inputPath))
            return null;

        static bool IsCandidate(string dir) =>
            Path.GetFileName(dir).EndsWith("_Data", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(dir).Equals("AzurPromiliaJP_Data", StringComparison.OrdinalIgnoreCase) &&
            IsValidDataDir(dir);

        string full = Path.GetFullPath(inputPath).TrimEnd('\\', '/');
        if (IsCandidate(full))
            return (Directory.GetParent(full)?.FullName ?? full, full);

        try
        {
            foreach (string child in Directory.GetDirectories(full))
            {
                if (IsCandidate(child)) return (full, child);
            }
            foreach (string child in Directory.GetDirectories(full))
            {
                foreach (string inner in Directory.GetDirectories(child, "*_Data"))
                    if (IsCandidate(inner)) return (child, inner);
            }
        }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// 支持用户选取日服根目录（AZUPRO_JP）或直接选取文件夹（AzurPromiliaJP_Data）。
    /// </summary>
    public static (string RootDir, string DataDir)? ResolveJpDataDir(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !Directory.Exists(inputPath))
            return null;

        string full = Path.GetFullPath(inputPath).TrimEnd('\\', '/');
        if (IsValidDataDir(full) &&
            (Path.GetFileName(full).Equals("AzurPromiliaJP_Data", StringComparison.OrdinalIgnoreCase) ||
             File.Exists(Path.Combine(Directory.GetParent(full)?.FullName ?? "", "AzurPromiliaJP.exe"))))
        {
            string parent = Directory.GetParent(full)?.FullName ?? full;
            return (parent, full);
        }

        string direct = Path.Combine(full, "AzurPromiliaJP_Data");
        if (IsValidDataDir(direct))
            return (full, direct);

        string nested = Path.Combine(full, "AZUPRO_JP", "AzurPromiliaJP_Data");
        if (IsValidDataDir(nested))
            return (Path.Combine(full, "AZUPRO_JP"), nested);

        return null;
    }

    private static bool IsValidDataDir(string dir) =>
        Directory.Exists(dir) &&
        File.Exists(Path.Combine(dir, "resources.assets")) &&
        Directory.Exists(Path.Combine(dir, ".res")) &&
        Directory.Exists(Path.Combine(dir, "StreamingAssets", ".res"));

    public static (string ResourceVersion, string BuiltinVersion) DetectGameVersions(string dataDir)
    {
        string resVer = "";
        string[] pkgs = { "raw_base_package", "raw_streaming_package", "default_package" };
        long bestRes = -1;
        foreach (string pkg in pkgs)
        {
            string? mf = YooManifest.FindLatestUpdateManifestPath(dataDir, pkg);
            if (mf == null) continue;
            var m = Regex.Match(Path.GetFileNameWithoutExtension(mf), @"_(\d+)$");
            if (m.Success && long.TryParse(m.Groups[1].Value, out long v) && v > bestRes)
            {
                bestRes = v;
                resVer = m.Groups[1].Value;
            }
        }

        string builtinVer = "";
        long bestBuiltin = -1;
        foreach (string pkg in new[] { "default_package", "static_package" })
        {
            string? mf = YooManifest.FindBuiltinManifestPath(dataDir, pkg);
            if (mf == null) continue;
            var m = Regex.Match(Path.GetFileNameWithoutExtension(mf), @"_(\d+)$");
            if (m.Success && long.TryParse(m.Groups[1].Value, out long v) && v > bestBuiltin)
            {
                bestBuiltin = v;
                builtinVer = m.Groups[1].Value;
            }
        }

        return (resVer, builtinVer);
    }

    public static string? AutoDetectJpFolder()
    {
        var roots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoot(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                string full = Path.GetFullPath(p.Trim().Trim('"')).TrimEnd('\\', '/');
                if (full.StartsWith(@"\\")) return;
                if (Directory.Exists(full) && seenRoots.Add(full))
                    roots.Add(full);
            }
            catch { }
        }

        // 1. Check sibling / parent folders of working directory
        string? parent = Directory.GetParent(WorkDir)?.FullName;
        string? grandParent = parent != null ? Directory.GetParent(parent)?.FullName : null;
        AddRoot(parent);
        AddRoot(grandParent);

        // 2. Check Windows Registry uninstall entries (read-only)
        var regMatch = new Regex(@"Azur.?Promilia|AZUPRO|蓝色星原|藍色星原|アズールプロミリア", RegexOptions.IgnoreCase);
        var hives = new (RegistryKey Root, string SubKey)[]
        {
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, subKeyPath) in hives)
        {
            try
            {
                using var key = hive.OpenSubKey(subKeyPath);
                if (key == null) continue;
                foreach (string subName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var item = key.OpenSubKey(subName);
                        if (item == null) continue;
                        string? dispName = item.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(dispName) || !regMatch.IsMatch(dispName)) continue;

                        if (item.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                        {
                            AddRoot(loc);
                            AddRoot(Directory.GetParent(loc.TrimEnd('\\', '/'))?.FullName);
                        }
                        if (item.GetValue("DisplayIcon") is string icon && !string.IsNullOrWhiteSpace(icon))
                        {
                            string exePath = icon.Split(',')[0].Trim().Trim('"');
                            string? exeDir = Path.GetDirectoryName(exePath);
                            AddRoot(exeDir);
                            AddRoot(exeDir != null ? Directory.GetParent(exeDir)?.FullName : null);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 3. Check all ready fixed drives and standard Program Files folders
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                    AddRoot(drive.RootDirectory.FullName);
            }
            catch { }
        }
        AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        string[] relatives =
        {
            "",
            "AZUPRO_JP",
            @"YostarGames\AZUPRO_JP",
            @"Games\YostarGames\AZUPRO_JP",
            @"Game\YostarGames\AZUPRO_JP",
            @"Games\AZUPRO_JP",
            @"Game\AZUPRO_JP"
        };

        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string r in roots)
        {
            foreach (string rel in relatives)
            {
                string cand = string.IsNullOrEmpty(rel) ? r : Path.Combine(r, rel);
                if (!seenCandidates.Add(cand)) continue;
                var resolved = ResolveJpDataDir(cand);
                if (resolved != null) return resolved.Value.RootDir;
            }
        }
        return null;
    }

    public static void AssertJpGameNotRunning()
    {
        foreach (string procName in new[] { "AzurPromiliaJP", "AZUPRO_JP_Gamelauncher", "AzurPromiliaJP_Gamelauncher" })
        {
            var procs = Process.GetProcessesByName(procName);
            try
            {
                if (procs.Length > 0)
                    throw new InvalidOperationException($"日服游戏或启动器还在运行（{procName}.exe）。请先退出游戏，再到右下角托盘图标里退出启动器，然后重试。");
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
    }

    public static void AssertFreeDiskSpace(string targetDir, long requiredBytes)
    {
        if (requiredBytes <= 0) return;
        string full = Path.GetFullPath(targetDir);
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return;

        var drive = new DriveInfo(root);
        long needed = requiredBytes + 64L * 1024 * 1024;
        if (drive.AvailableFreeSpace < needed)
        {
            long needMb = (long)Math.Ceiling(needed / (1024.0 * 1024.0));
            long availMb = drive.AvailableFreeSpace / (1024 * 1024);
            throw new IOException($"磁盘空间不足（{drive.Name}）：需要约 {needMb:N0} MB，目前仅剩 {availMb:N0} MB。");
        }
    }

    public static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static string ComputeBytesSha256(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string GetSafeChildPath(string rootDir, string relativePath)
    {
        string baseFull = Path.GetFullPath(rootDir).TrimEnd('\\', '/');
        string combined = Path.GetFullPath(Path.Combine(baseFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"非法相对路径：{relativePath}");
        return combined;
    }
}
