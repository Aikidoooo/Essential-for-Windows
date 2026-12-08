using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Essential.Core.Update;

/// <summary>
/// GitHub Releases によるアプリ更新のバージョン・配信元・整合性ポリシー。
/// </summary>
public static partial class UpdatePolicy
{
    public const string DefaultRepository = "Aikidoooo/Essential-for-Windows";
    public const long MaxPackageBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxMetadataBytes = 2 * 1024 * 1024;

    [GeneratedRegex(@"^v?\d+\.\d+\.\d+$")]
    private static partial Regex StableVersionRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepositorySlugRegex();

    [GeneratedRegex(@"^sha256:([a-fA-F0-9]{64})$")]
    private static partial Regex Sha256DigestRegex();

    private static readonly HashSet<string> AllowedGitHubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "release-assets.githubusercontent.com",
        "objects.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    /// <summary>
    /// 現在実行中アプリの 3 桁安定版バージョン文字列（例: "0.8.2"）を返す。
    /// </summary>
    public static string CurrentAppVersion
    {
        get
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var v = asm.GetName().Version;
            if (v is not null && v.Major >= 0 && v.Minor >= 0 && v.Build >= 0 && (v.Major > 0 || v.Minor > 0 || v.Build > 0))
            {
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
            return "0.1.0";
        }
    }

    public static bool IsValidRepositorySlug(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository)) return false;
        string trimmed = repository.Trim();
        return RepositorySlugRegex().IsMatch(trimmed) && !trimmed.Contains("..", StringComparison.Ordinal);
    }

    public static int[] ParseVersion(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !StableVersionRegex().IsMatch(value.Trim()))
        {
            throw new ArgumentException("安定版のバージョン形式ではありません");
        }
        return value.Trim().TrimStart('v').Split('.').Select(int.Parse).ToArray();
    }

    public static bool IsNewer(string remote, string current)
    {
        var a = ParseVersion(remote);
        var b = ParseVersion(current);
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] != b[i]) return a[i] > b[i];
        }
        return false;
    }

    public static string CurrentProcessArchitectureTag() =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    public static string? ChooseWindowsAsset(IEnumerable<string> assetNames, string? architecture = null)
    {
        string arch = string.IsNullOrWhiteSpace(architecture) ? CurrentProcessArchitectureTag() : architecture.ToLowerInvariant();
        var list = assetNames
            .Where(n => !string.IsNullOrWhiteSpace(n)
                && !n.Contains("debug", StringComparison.OrdinalIgnoreCase)
                && !n.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                && !n.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
                && !n.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return list.FirstOrDefault(n => n.Contains($"win-{arch}", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(n => n.Contains(arch, StringComparison.OrdinalIgnoreCase) && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(n => n.Contains($"win-{arch}", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(n => n.Contains($"win-{arch}", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".msix", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(n => n.EndsWith(".msix", StringComparison.OrdinalIgnoreCase));
    }

    public static void ValidateAssetUrl(string url, string repository)
    {
        if (!IsValidRepositorySlug(repository))
        {
            throw new ArgumentException("リポジトリ指定 (owner/repo) が不正です");
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.AbsolutePath.StartsWith($"/{repository.Trim()}/releases/download/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("配信元と異なる更新URLです");
        }
    }

    public static bool IsAllowedGitHubHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        AllowedGitHubHosts.Contains(uri.Host);

    public static string? ParseGitHubSha256Digest(string? rawDigest)
    {
        if (string.IsNullOrWhiteSpace(rawDigest) || string.Equals(rawDigest, "null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var m = Sha256DigestRegex().Match(rawDigest.Trim());
        if (!m.Success)
        {
            throw new InvalidOperationException("ハッシュ形式が不正です");
        }
        return m.Groups[1].Value.ToLowerInvariant();
    }

    /// <summary>
    /// SHA256SUMS.txt 形式のテキストから対象アセット名に一致する SHA-256（64桁16進数）を抽出する。
    /// </summary>
    public static string? ExtractSha256FromChecksumsText(string checksumsText, string assetFileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(assetFileName)) return null;
        foreach (var rawLine in checksumsText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var parts = line.Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string hash = parts[0].Trim();
            string name = Path.GetFileName(parts[^1].Trim());
            if (hash.Length == 64 &&
                hash.All(Uri.IsHexDigit) &&
                string.Equals(name, assetFileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        return null;
    }

    public static void VerifyDigest(string actualSha256Hex, string? expectedSha256Hex)
    {
        if (expectedSha256Hex is not null && !string.Equals(actualSha256Hex, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("SHA-256 が一致しません（ファイル破損または改ざんの可能性があります）");
        }
    }

    public static async Task<byte[]> ReadResponseBytesLimitedAsync(HttpContent content, int limitBytes = (int)MaxMetadataBytes, CancellationToken ct = default)
    {
        if (content.Headers.ContentLength is { } len && len > limitBytes)
        {
            throw new InvalidOperationException("更新レスポンスサイズが上限を超えています");
        }
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buf = new byte[16384];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            total += read;
            if (total > limitBytes)
            {
                throw new InvalidOperationException("更新レスポンスサイズが上限を超えています");
            }
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }
}

/// <summary>
/// GitHub Releases 最新版情報。
/// </summary>
public sealed record AppReleaseInfo(
    string TagName,
    string Version,
    string ReleaseNotes,
    string? AssetName,
    string? AssetUrl,
    long AssetSizeBytes,
    string? Sha256Digest = null);

public enum UpdateCheckStatus
{
    UpdateAvailable,
    UpToDate,
    NotPublishedYet,
    Error
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    AppReleaseInfo? Release,
    string Message);

/// <summary>
/// GitHub Releases API から最新リリースを取得・検証・ダウンロードするリポジトリ。
/// リダイレクトも GitHub 公式ホストのみ許可する。
/// </summary>
public sealed class GitHubUpdateRepository
{
    private static readonly HttpClient SafeGitHubClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private const int MaxRedirects = 6;
    private readonly HttpClient _http;
    public string Repository { get; }

    public GitHubUpdateRepository(string repository = UpdatePolicy.DefaultRepository, HttpClient? httpClient = null)
    {
        if (!string.Equals(repository?.Trim(), UpdatePolicy.DefaultRepository, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"公式配信リポジトリ ({UpdatePolicy.DefaultRepository}) 以外の指定はできません。", nameof(repository));
        }
        Repository = UpdatePolicy.DefaultRepository;
        _http = httpClient ?? SafeGitHubClient;
    }

    private async Task<HttpResponseMessage> SendSafeGitHubRequestAsync(string initialUrl, string acceptHeader, CancellationToken ct)
    {
        if (!Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri) || !UpdatePolicy.IsAllowedGitHubHost(currentUri))
        {
            throw new InvalidOperationException("許可されていない GitHub 配信ホストです");
        }

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.UserAgent.Clear();
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Essential-for-Windows", UpdatePolicy.CurrentAppVersion));
            req.Headers.TryAddWithoutValidation("Accept", acceptHeader);

            var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            int code = (int)res.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && res.Headers.Location is { } loc)
            {
                res.Dispose();
                if (hop == MaxRedirects) throw new InvalidOperationException("GitHub リダイレクト回数が上限を超えました");
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                if (!UpdatePolicy.IsAllowedGitHubHost(nextUri))
                {
                    throw new InvalidOperationException("許可されていないリダイレクト先ホストです");
                }
                currentUri = nextUri;
                continue;
            }
            return res;
        }
        throw new InvalidOperationException("GitHub リダイレクト回数が上限を超えました");
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(string? currentVersion = null, CancellationToken ct = default)
    {
        string current = string.IsNullOrWhiteSpace(currentVersion) ? UpdatePolicy.CurrentAppVersion : currentVersion.Trim();
        var url = $"https://api.github.com/repos/{Repository}/releases/latest";

        try
        {
            using var response = await SendSafeGitHubRequestAsync(url, "application/vnd.github+json", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NotPublishedYet,
                    null,
                    "公開中の GitHub Release がまだ見つかりません（リポジトリ未公開または初回リリース未作成です）。");
            }
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Error,
                    null,
                    $"更新確認に失敗しました（HTTP {(int)response.StatusCode}）。");
            }

            var bytes = await UpdatePolicy.ReadResponseBytesLimitedAsync(response.Content, 2 * 1024 * 1024, ct);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if ((root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) ||
                (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()))
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, $"最新版 (v{current}) を使用中です");
            }

            string tag = root.GetProperty("tag_name").GetString() ?? "";
            string version = tag.Trim().TrimStart('v');
            if (!UpdatePolicy.IsNewer(tag, current))
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, $"最新版 (v{current}) を使用中です");
            }

            string notes = root.TryGetProperty("body", out var body) ? (body.GetString() ?? "") : "";
            if (notes.Length > 40_000) notes = notes[..40_000];

            var assetList = new List<(string Name, string Url, long Size, string? Digest)>();
            string? checksumsUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                    string dlUrl = asset.TryGetProperty("browser_download_url", out var u) ? (u.GetString() ?? "") : "";
                    long size = asset.TryGetProperty("size", out var s) ? s.GetInt64() : 0L;
                    string? rawDigest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    string? parsedDigest = UpdatePolicy.ParseGitHubSha256Digest(rawDigest);
                    assetList.Add((name, dlUrl, size, parsedDigest));
                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(dlUrl))
                    {
                        checksumsUrl = dlUrl;
                    }
                }
            }

            var chosenName = UpdatePolicy.ChooseWindowsAsset(assetList.Select(a => a.Name));
            if (string.IsNullOrWhiteSpace(chosenName))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Error,
                    null,
                    $"新版 {tag} に Windows ({UpdatePolicy.CurrentProcessArchitectureTag()}) 用パッケージが見つかりませんでした。");
            }

            var chosen = assetList.First(a => a.Name == chosenName);
            if (chosen.Size <= 0 || chosen.Size > UpdatePolicy.MaxPackageBytes)
            {
                throw new InvalidOperationException("更新パッケージのサイズが不正です");
            }
            UpdatePolicy.ValidateAssetUrl(chosen.Url, Repository);

            string? digest = chosen.Digest;
            if (digest is null && !string.IsNullOrWhiteSpace(checksumsUrl))
            {
                try
                {
                    UpdatePolicy.ValidateAssetUrl(checksumsUrl, Repository);
                    using var csRes = await SendSafeGitHubRequestAsync(checksumsUrl, "text/plain", ct);
                    if (csRes.IsSuccessStatusCode)
                    {
                        var csBytes = await UpdatePolicy.ReadResponseBytesLimitedAsync(csRes.Content, 256 * 1024, ct);
                        digest = UpdatePolicy.ExtractSha256FromChecksumsText(Encoding.UTF8.GetString(csBytes), chosen.Name);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            var info = new AppReleaseInfo(tag, version, notes, chosen.Name, chosen.Url, chosen.Size, digest);
            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, info, $"新しいアップデート {tag} が利用可能です");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Error, null, ex.Message);
        }
    }

    public async Task<AppReleaseInfo?> FetchLatestAsync(string currentVersion, CancellationToken ct = default)
    {
        var res = await CheckForUpdateAsync(currentVersion, ct);
        return res.Status == UpdateCheckStatus.UpdateAvailable ? res.Release : null;
    }

    /// <summary>
    /// 更新パッケージを検証付きで一時領域へダウンロードし、SHA-256 と構造整合性を確認して保存パスを返す。
    /// </summary>
    public async Task<string> DownloadPackageAsync(
        AppReleaseInfo release,
        string? updatesDirectory = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.AssetName) || string.IsNullOrWhiteSpace(release.AssetUrl))
        {
            throw new InvalidOperationException("更新パッケージ URL が含まれていません");
        }
        UpdatePolicy.ValidateAssetUrl(release.AssetUrl, Repository);

        string dir = updatesDirectory ?? WindowsSelfUpdateInstaller.DefaultUpdatesDirectory;
        Directory.CreateDirectory(dir);
        string safeAssetName = Path.GetFileName(release.AssetName);
        string partPath = Path.Combine(dir, "update.part");
        string finalPath = Path.Combine(dir, safeAssetName);

        try
        {
            if (File.Exists(partPath)) File.Delete(partPath);
            using var response = await SendSafeGitHubRequestAsync(release.AssetUrl, "application/octet-stream", ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"更新ダウンロードに失敗しました（HTTP {(int)response.StatusCode}）");
            }

            long expectedSize = release.AssetSizeBytes > 0
                ? release.AssetSizeBytes
                : (response.Content.Headers.ContentLength ?? 0L);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalRead = 0;
            int lastPct = -1;

            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(partPath))
            {
                byte[] buffer = new byte[64 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    totalRead += read;
                    if (totalRead > UpdatePolicy.MaxPackageBytes || (release.AssetSizeBytes > 0 && totalRead > release.AssetSizeBytes))
                    {
                        throw new InvalidOperationException("ダウンロードサイズが公開情報と一致しません");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);

                    if (expectedSize > 0)
                    {
                        int pct = (int)(totalRead * 100L / expectedSize);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            progress?.Report(Math.Clamp((double)totalRead / expectedSize, 0.0, 1.0));
                        }
                    }
                }
            }

            if (totalRead == 0 || (release.AssetSizeBytes > 0 && totalRead != release.AssetSizeBytes))
            {
                throw new InvalidOperationException("ダウンロードが途中で中断されました");
            }

            string actualHex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            UpdatePolicy.VerifyDigest(actualHex, release.Sha256Digest);
            WindowsSelfUpdateInstaller.ValidateDownloadedPackage(partPath, safeAssetName);

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partPath, finalPath);
            progress?.Report(1.0);
            return finalPath;
        }
        finally
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
        }
    }
}

/// <summary>
/// 検証済み Windows 更新パッケージ（.zip / .exe / .msix）の安全な展開・適用スクリプト生成を行う。
/// </summary>
public static class WindowsSelfUpdateInstaller
{
    public static string DefaultUpdatesDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Essential", "updates");

    public static void ValidateDownloadedPackage(string filePath, string assetName)
    {
        if (!File.Exists(filePath) || new FileInfo(filePath).Length < 64)
        {
            throw new InvalidOperationException("更新ファイルが空または不正です");
        }

        string ext = Path.GetExtension(assetName).ToLowerInvariant();
        if (ext == ".zip")
        {
            using var zip = ZipFile.OpenRead(filePath);
            bool hasEssentialExe = false;
            string dummyRoot = @"C:\stage\";
            foreach (var entry in zip.Entries)
            {
                string full = Path.GetFullPath(Path.Combine(dummyRoot, entry.FullName));
                if (!full.StartsWith(dummyRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("ZIP 内に不正な相対パスが含まれています");
                }
                if (Path.GetFileName(entry.FullName).Equals("Essential.exe", StringComparison.OrdinalIgnoreCase))
                {
                    hasEssentialExe = true;
                }
            }
            if (!hasEssentialExe)
            {
                throw new InvalidOperationException("更新 ZIP に Essential.exe が含まれていません");
            }
        }
        else if (ext == ".exe")
        {
            using var fs = File.OpenRead(filePath);
            Span<byte> mz = stackalloc byte[2];
            if (fs.Read(mz) < 2 || mz[0] != 0x4D || mz[1] != 0x5A)
            {
                throw new InvalidOperationException("インストーラーの実行形式 (PE) が不正です");
            }
        }
        else if (ext == ".msix")
        {
            using var zip = ZipFile.OpenRead(filePath);
            if (!zip.Entries.Any(e => e.FullName.Equals("AppxManifest.xml", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("MSIX パッケージに AppxManifest.xml が含まれていません");
            }
        }
        else
        {
            throw new InvalidOperationException($"未対応の更新パッケージ形式です: {ext}");
        }
    }

    /// <summary>
    /// ZIP パッケージを ZipSlip 検査付きで展開し、Essential.exe を含むルートディレクトリを返す。
    /// </summary>
    public static string StageZipUpdate(string zipPath, string stageRootDir)
    {
        if (Directory.Exists(stageRootDir)) Directory.Delete(stageRootDir, recursive: true);
        Directory.CreateDirectory(stageRootDir);
        string baseFull = Path.GetFullPath(stageRootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            string dest = Path.GetFullPath(Path.Combine(stageRootDir, entry.FullName));
            if (!dest.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("ZIP 内にディレクトリ外への不正パスが含まれています");
            }
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(dest);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }

        string? exe = Directory.GetFiles(stageRootDir, "Essential.exe", SearchOption.AllDirectories).FirstOrDefault();
        return exe is not null
            ? Path.GetDirectoryName(exe)!
            : throw new InvalidOperationException("展開フォルダに Essential.exe が見つかりません");
    }

    public static string BuildApplyUpdatePowerShellScript(int targetPid, string stagedAppDir, string installDir, string packagePath)
    {
        static string Esc(string s) => s.Replace("'", "''");
        return $$"""
$ErrorActionPreference = 'SilentlyContinue'
$targetPid = {{targetPid}}
$stagedDir = '{{Esc(stagedAppDir)}}'
$installDir = '{{Esc(installDir)}}'
$pkgPath = '{{Esc(packagePath)}}'

$deadline = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $deadline) {
    $proc = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
    if (-not $proc) { break }
    Start-Sleep -Milliseconds 200
}

$shellDll = Join-Path $installDir 'essential_gzip_shell.dll'
if (Test-Path $shellDll) {
    $oldDll = $shellDll + '.old'
    if (Test-Path $oldDll) { Remove-Item $oldDll -Force -ErrorAction SilentlyContinue }
    try { Move-Item $shellDll $oldDll -Force -ErrorAction SilentlyContinue } catch {}
}

robocopy $stagedDir $installDir /E /R:3 /W:1 | Out-Null
$exePath = Join-Path $installDir 'Essential.exe'
if (Test-Path $exePath) {
    Start-Process -FilePath $exePath -WorkingDirectory $installDir
}

Remove-Item $stagedDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $pkgPath -Force -ErrorAction SilentlyContinue
""";
    }

    /// <summary>
    /// ダウンロード済み更新パッケージ（.zip / .exe / .msix）の適用プロセスを開始する。
    /// </summary>
    public static void LaunchUpdatePackageAndPrepareRestart(string packagePath, string? installDir = null, string? updatesDir = null)
    {
        if (!File.Exists(packagePath)) throw new FileNotFoundException("更新パッケージが見つかりません", packagePath);
        string uDir = updatesDir ?? DefaultUpdatesDirectory;
        Directory.CreateDirectory(uDir);
        try { File.WriteAllText(Path.Combine(uDir, "pending_update_reward.flag"), UpdatePolicy.CurrentAppVersion); } catch { }

        string ext = Path.GetExtension(packagePath).ToLowerInvariant();
        if (ext == ".zip")
        {
            string stageRoot = Path.Combine(uDir, "staged");
            string stagedAppDir = StageZipUpdate(packagePath, stageRoot);
            string targetInstallDir = string.IsNullOrWhiteSpace(installDir) ? AppContext.BaseDirectory.TrimEnd('\\', '/') : installDir;
            string scriptPath = Path.Combine(uDir, "apply_update.ps1");
            string scriptContent = BuildApplyUpdatePowerShellScript(Environment.ProcessId, stagedAppDir, targetInstallDir, packagePath);
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            Process.Start(psi);
        }
        else
        {
            Process.Start(new ProcessStartInfo { FileName = packagePath, UseShellExecute = true });
        }
    }

    public static bool ConsumePendingUpdateRewardFlag(string? updatesDir = null)
    {
        string uDir = updatesDir ?? DefaultUpdatesDirectory;
        string flagPath = Path.Combine(uDir, "pending_update_reward.flag");
        if (!File.Exists(flagPath)) return false;
        try { File.Delete(flagPath); } catch { }
        return true;
    }

    /// <summary>
    /// アップデート完了後の次回起動時に不要な一時ファイルや .old ファイルを掃除する。
    /// </summary>
    public static void CleanupUpdateArtifacts(string? installDir = null, string? updatesDir = null)
    {
        string targetDir = string.IsNullOrWhiteSpace(installDir) ? AppContext.BaseDirectory : installDir;
        try
        {
            foreach (var oldFile in Directory.GetFiles(targetDir, "*.old", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(oldFile); } catch { }
            }
        }
        catch { }

        string uDir = updatesDir ?? DefaultUpdatesDirectory;
        try
        {
            if (Directory.Exists(uDir))
            {
                foreach (var f in Directory.GetFiles(uDir))
                {
                    try { File.Delete(f); } catch { }
                }
                string stageRoot = Path.Combine(uDir, "staged");
                if (Directory.Exists(stageRoot))
                {
                    try { Directory.Delete(stageRoot, recursive: true); } catch { }
                }
            }
        }
        catch { }
    }
}
