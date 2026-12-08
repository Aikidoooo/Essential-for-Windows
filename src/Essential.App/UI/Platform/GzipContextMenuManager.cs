using System.Diagnostics;
using Windows.Management.Deployment;

namespace Essential.App.UI.Platform;

/// <summary>
/// Windows 11 エクスプローラー モダンコンテキストメニュー (Sparse MSIX: Essential.Gzip.ContextMenu) の
/// 登録状態確認・登録・解除を管理するヘルパー。
/// </summary>
public static class GzipContextMenuManager
{
    public const string SparsePackageName = "Essential.Gzip.ContextMenu";

    public static bool IsRegistered()
    {
        try
        {
            var pm = new PackageManager();
            return pm.FindPackagesForUser(string.Empty)
                .Any(p => string.Equals(p.Id.Name, SparsePackageName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static bool HasRequiredPackageArtifacts()
    {
        string dir = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(dir, "Essential.Gzip.ContextMenu.msix"))
            && File.Exists(Path.Combine(dir, "essential_gzip_shell.dll"))
            && File.Exists(Path.Combine(dir, "Register-ContextMenu.ps1"));
    }

    /// <summary>
    /// Windows 11 エクスプローラー第1階層メニューへ Essential Gzip を登録する。
    /// 証明書信頼が必要な環境では UAC 昇格で Register-ContextMenu.ps1 を正規実行する。
    /// </summary>
    public static async Task<bool> RegisterAsync()
    {
        string dir = AppContext.BaseDirectory;
        string msix = Path.Combine(dir, "Essential.Gzip.ContextMenu.msix");
        string script = Path.Combine(dir, "Register-ContextMenu.ps1");

        if (!File.Exists(msix))
        {
            throw new FileNotFoundException("コンテキストメニュー拡張パッケージ (Essential.Gzip.ContextMenu.msix) が見つかりません。", msix);
        }

        // 1. まず現在のユーザーセッションのまま WinRT PackageManager で非昇格登録を試みる（開発者モード・証明書信頼済み環境向け）
        string? firstErrText = null;
        int firstHResult = 0;
        try
        {
            var pm = new PackageManager();
            var options = new AddPackageOptions
            {
                ExternalLocationUri = new Uri(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar),
                ForceUpdateFromAnyVersion = true
            };
            var res = await pm.AddPackageByUriAsync(new Uri(msix), options);
            if (res.IsRegistered)
            {
                return true;
            }
            firstErrText = res.ErrorText;
            firstHResult = res.ExtendedErrorCode?.HResult ?? 0;
        }
        catch (Exception ex)
        {
            firstErrText = ex.Message;
            firstHResult = ex.HResult;
        }

        // 証明書信頼不足 (0x800B0109 / 0x80073CF0) 以外のエラーはそのまま報告する
        bool looksLikeTrustError =
            firstHResult == unchecked((int)0x800B0109) ||
            firstHResult == unchecked((int)0x80073CF0) ||
            (!string.IsNullOrEmpty(firstErrText) &&
             (firstErrText.Contains("0x800B0109", StringComparison.OrdinalIgnoreCase) ||
              firstErrText.Contains("信頼", StringComparison.OrdinalIgnoreCase) ||
              firstErrText.Contains("trust", StringComparison.OrdinalIgnoreCase)));

        if (!looksLikeTrustError)
        {
            throw new InvalidOperationException($"右クリックメニュー登録エラー (0x{firstHResult:X8}): {firstErrText}");
        }

        if (!File.Exists(script))
        {
            throw new FileNotFoundException("登録スクリプト (Register-ContextMenu.ps1) が見つかりません。", script);
        }

        // 2. 管理者承認（UAC）で公開鍵証明書の信頼ストア登録を実行
        await RunElevatedScriptAsync(script, "-CertOnly");

        // 3. 証明書信頼後、現在のユーザーセッションへ Sparse Package を登録
        var pmAfter = new PackageManager();
        var optAfter = new AddPackageOptions
        {
            ExternalLocationUri = new Uri(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar),
            ForceUpdateFromAnyVersion = true
        };
        var finalRes = await pmAfter.AddPackageByUriAsync(new Uri(msix), optAfter);
        if (!finalRes.IsRegistered)
        {
            throw new InvalidOperationException($"右クリックメニュー登録に失敗しました: {finalRes.ErrorText}");
        }
        return IsRegistered();
    }

    /// <summary>
    /// Windows 11 エクスプローラー右クリックメニューから Essential Gzip を解除する。
    /// </summary>
    public static async Task<bool> UnregisterAsync()
    {
        var pm = new PackageManager();
        var packages = pm.FindPackagesForUser(string.Empty)
            .Where(p => string.Equals(p.Id.Name, SparsePackageName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var pkg in packages)
        {
            await pm.RemovePackageAsync(pkg.Id.FullName);
        }
        return IsRegistered();
    }

    private static Task RunElevatedScriptAsync(string scriptPath, string extraArg) => Task.Run(() =>
    {
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullScript = Path.GetFullPath(scriptPath);
        if (!fullScript.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullScript))
        {
            throw new InvalidOperationException("無効なスクリプトパスが検出されました。");
        }

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(fullScript);
        if (!string.IsNullOrWhiteSpace(extraArg)) psi.ArgumentList.Add(extraArg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("管理者権限スクリプトの起動に失敗しました。");
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"証明書登録スクリプトが終了コード {proc.ExitCode} で中断されました。");
        }
    });
}
