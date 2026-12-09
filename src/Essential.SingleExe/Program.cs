using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Essential.Shared;

namespace Essential.SingleExe;

/// <summary>
/// Essential for Windows 単一ファイル実行ランチャー。
/// 埋め込まれた圧縮済みアプリ一式を %LocalAppData%\Essential\app へ整合性検証付きで展開し、
/// スタートメニューショートカットとアンインストール情報を登録した上で本体 Essential.exe を即座に起動する。
/// 既に GitHub 自動更新等で新しい版が導入済みの場合は上書き（ダウングレード）を行わない。
/// </summary>
internal static class Program
{
    private const string DefaultAppVersion = "0.1.1";
    private const string MutexName = "Global\\Essential_SingleExe_Bootstrap_v1";

    [STAThread]
    private static int Main(string[] args)
    {
        string embeddedVersion = ResolveEmbeddedVersion();
        string appRoot = WindowsInstallMetadata.GetDefaultAppDirectory();
        string targetExe = Path.Combine(appRoot, "Essential.exe");
        string hashMarker = Path.Combine(appRoot, ".payload.sha256");

        var asm = Assembly.GetExecutingAssembly();
        string? embeddedHash = ReadEmbeddedSha256(asm);

        // 高速起動パス: 既に同一ペイロードから展開済みなら Mutex や 151MB ZIP 参照をスキップし、先に本体プロセスを起動する
        if (!string.IsNullOrEmpty(embeddedHash) &&
            File.Exists(targetExe) &&
            File.Exists(hashMarker) &&
            string.Equals(File.ReadAllText(hashMarker, Encoding.UTF8).Trim(), embeddedHash, StringComparison.OrdinalIgnoreCase))
        {
            StartTargetExecutable(appRoot, targetExe, args);
            string installedVer = WindowsInstallMetadata.ResolveExecutableVersion(targetExe, embeddedVersion);
            WindowsShellIntegration.EnsureInstalledIntegration(appRoot, targetExe, installedVer, forceRefresh: false);
            return 0;
        }

        bool extracted = EnsureRuntimeExtracted(asm, appRoot, targetExe, hashMarker, embeddedHash, embeddedVersion);
        if (!File.Exists(targetExe))
        {
            return 1;
        }

        string resolvedVersion = WindowsInstallMetadata.ResolveExecutableVersion(targetExe, embeddedVersion);
        WindowsShellIntegration.EnsureInstalledIntegration(appRoot, targetExe, resolvedVersion, forceRefresh: extracted);
        StartTargetExecutable(appRoot, targetExe, args);
        return 0;
    }

    private static void StartTargetExecutable(string appRoot, string targetExe, string[] args)
    {
        var psi = new ProcessStartInfo(targetExe)
        {
            WorkingDirectory = appRoot,
            UseShellExecute = false
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        Process.Start(psi);
    }

    private static string? ReadEmbeddedSha256(Assembly asm)
    {
        using Stream? shaStream = asm.GetManifestResourceStream("Essential.Payload.sha256");
        if (shaStream is null) return null;
        using var reader = new StreamReader(shaStream, Encoding.UTF8);
        return reader.ReadToEnd().Trim();
    }

    private static string ResolveEmbeddedVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (WindowsInstallMetadata.TryParseThreePartVersion(infoVer, out int[] parsed))
        {
            return $"{parsed[0]}.{parsed[1]}.{parsed[2]}";
        }
        var asmVer = asm.GetName().Version;
        if (asmVer is not null && (asmVer.Major > 0 || asmVer.Minor > 0 || asmVer.Build > 0))
        {
            return $"{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}";
        }
        return DefaultAppVersion;
    }

    private static bool EnsureRuntimeExtracted(
        Assembly asm,
        string appRoot,
        string targetExe,
        string hashMarker,
        string? embeddedHash,
        string embeddedVersion)
    {
        if (string.IsNullOrEmpty(embeddedHash))
        {
            return false;
        }

        using var bootstrapMutex = new Mutex(false, MutexName);
        bootstrapMutex.WaitOne(TimeSpan.FromSeconds(45));
        try
        {
            if (IsReadyWithoutExtraction(targetExe, hashMarker, embeddedHash, embeddedVersion))
            {
                return false;
            }

            using Stream? zipStream = asm.GetManifestResourceStream("Essential.Payload.zip");
            if (zipStream is null)
            {
                return false;
            }

            Directory.CreateDirectory(appRoot);
            string stageDir = Path.Combine(Path.GetDirectoryName(appRoot)!, $"app.stage.{Guid.NewGuid():N}");
            Directory.CreateDirectory(stageDir);

            try
            {
                ExtractZipSafely(zipStream, stageDir);
                SyncStageDirectory(stageDir, appRoot);
                File.WriteAllText(hashMarker, embeddedHash, Encoding.UTF8);
                return true;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stageDir))
                    {
                        Directory.Delete(stageDir, recursive: true);
                    }
                }
                catch { }
            }
        }
        finally
        {
            try { bootstrapMutex.ReleaseMutex(); } catch { }
        }
    }

    private static bool IsReadyWithoutExtraction(
        string targetExe,
        string hashMarker,
        string embeddedHash,
        string embeddedVersion)
    {
        if (!File.Exists(targetExe)) return false;

        try
        {
            string installedRaw = WindowsInstallMetadata.ResolveExecutableVersion(targetExe, "0.0.0");
            if (WindowsInstallMetadata.TryParseThreePartVersion(installedRaw, out var existingVer) &&
                WindowsInstallMetadata.TryParseThreePartVersion(embeddedVersion, out var embeddedVer))
            {
                int cmp = WindowsInstallMetadata.CompareVersions(existingVer, embeddedVer);
                // 既に GitHub 自動更新等で新しい版が入っている場合は上書き（ダウングレード）しない
                if (cmp > 0) return true;
                if (cmp == 0 && File.Exists(hashMarker))
                {
                    string installedHash = File.ReadAllText(hashMarker, Encoding.UTF8).Trim();
                    return string.Equals(installedHash, embeddedHash, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { }

        return false;
    }

    private static void ExtractZipSafely(Stream zipStream, string destinationDir)
    {
        string baseFull = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            string targetPath = Path.GetFullPath(Path.Combine(destinationDir, entry.FullName));
            if (!targetPath.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("パッケージ内に不正なパスが含まれています。");
            }
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static void SyncStageDirectory(string stageDir, string targetDir)
    {
        foreach (string srcDir in Directory.GetDirectories(stageDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(stageDir, srcDir);
            Directory.CreateDirectory(Path.Combine(targetDir, rel));
        }

        foreach (string srcFile in Directory.GetFiles(stageDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(stageDir, srcFile);
            string destFile = Path.Combine(targetDir, rel);
            try
            {
                File.Copy(srcFile, destFile, overwrite: true);
            }
            catch (IOException) when (Path.GetFileName(destFile).Equals("essential_gzip_shell.dll", StringComparison.OrdinalIgnoreCase))
            {
                // Explorer がシェル拡張 DLL をロック中の場合は .old へ退避して新 DLL 配置を試みる
                try
                {
                    string oldPath = destFile + ".old";
                    if (File.Exists(oldPath)) File.Delete(oldPath);
                    File.Move(destFile, oldPath);
                    File.Copy(srcFile, destFile, overwrite: true);
                }
                catch { }
            }
        }
    }

}
