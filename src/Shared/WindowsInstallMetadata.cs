using System.Diagnostics;
using System.Text;

namespace Essential.Shared;

/// <summary>
/// Essential for Windows のローカル導入パス、スタートメニューショートカット、
/// および Windows アンインストールレジストリ・スクリプト定義を一元管理するヘルパー。
/// </summary>
public static class WindowsInstallMetadata
{
    public const string AppDisplayName = "Essential";
    public const string AppDescription = "Essential for Windows";
    public const string AppPublisher = "Essential";
    public const string AppAboutUrl = "https://github.com/Aikidoooo/Essential-for-Windows";
    public const string UninstallKeyName = "EssentialWindows";
    public const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EssentialWindows";
    public const string ShortcutFileName = "Essential.lnk";
    public const string ContextMenuPackageName = "Essential.Gzip.ContextMenu";

    /// <summary>
    /// 標準のユーザー別アプリケーション基底ディレクトリ（%LocalAppData%\Essential）を返す。
    /// </summary>
    public static string GetDefaultInstallRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Essential");

    /// <summary>
    /// 標準の展開済み実行ファイル配置ディレクトリ（%LocalAppData%\Essential\app）を返す。
    /// </summary>
    public static string GetDefaultAppDirectory() =>
        Path.Combine(GetDefaultInstallRoot(), "app");

    /// <summary>
    /// 現在のユーザーのスタートメニュー「プログラム」フォルダ内のショートカット配置パスを返す。
    /// </summary>
    public static string GetDefaultStartMenuShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutFileName);

    /// <summary>
    /// アンインストール用 PowerShell スクリプトの配置パスを返す。
    /// </summary>
    public static string GetUninstallScriptPath(string installRoot) =>
        Path.Combine(installRoot, "uninstall.ps1");

    /// <summary>
    /// レジストリの UninstallString / QuietUninstallString へ登録する実行コマンド文字列を組み立てる。
    /// </summary>
    public static string BuildUninstallCommand(string scriptPath, bool quiet = false)
    {
        string psExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string quietArg = quiet ? " -Quiet" : string.Empty;
        return $"\"{psExe}\" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"{quietArg}";
    }

    /// <summary>
    /// 指定された実行ディレクトリが単一ファイル展開先（%LocalAppData%\Essential\app）と一致するか判定する。
    /// </summary>
    public static bool IsManagedAppDirectory(string? baseDirectory, string? expectedAppDir = null)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory)) return false;
        string expected = string.IsNullOrWhiteSpace(expectedAppDir) ? GetDefaultAppDirectory() : expectedAppDir;
        try
        {
            string actualNorm = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string expectedNorm = Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(actualNorm, expectedNorm, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 3 桁バージョン（Major.Minor.Patch）の抽出と大小比較を行う。
    /// </summary>
    public static bool TryParseThreePartVersion(string? raw, out int[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string clean = raw.Split('+')[0].Trim().TrimStart('v', 'V');
        string[] segs = clean.Split('.');
        if (segs.Length < 3) return false;
        if (int.TryParse(segs[0], out int a) &&
            int.TryParse(segs[1], out int b) &&
            int.TryParse(segs[2], out int c))
        {
            parts = [a, b, c];
            return true;
        }
        return false;
    }

    /// <summary>
    /// 2 つの 3 桁バージョンを比較する（a &gt; b なら正、等しければ 0、a &lt; b なら負）。
    /// </summary>
    public static int CompareVersions(int[] a, int[] b)
    {
        for (int i = 0; i < 3; i++)
        {
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        }
        return 0;
    }

    /// <summary>
    /// 配置済み Essential.exe の製品バージョン文字列を取得し、取得できない場合はフォールバック値を返す。
    /// </summary>
    public static string ResolveExecutableVersion(string targetExePath, string fallbackVersion = "0.1.0")
    {
        try
        {
            if (File.Exists(targetExePath))
            {
                var info = FileVersionInfo.GetVersionInfo(targetExePath);
                string candidate = !string.IsNullOrWhiteSpace(info.ProductVersion)
                    ? info.ProductVersion
                    : (info.FileVersion ?? string.Empty);
                if (TryParseThreePartVersion(candidate, out int[] parsed))
                {
                    return $"{parsed[0]}.{parsed[1]}.{parsed[2]}";
                }
            }
        }
        catch { }

        return TryParseThreePartVersion(fallbackVersion, out int[] fb)
            ? $"{fb[0]}.{fb[1]}.{fb[2]}"
            : "0.1.0";
    }

    /// <summary>
    /// 指定ディレクトリ配下の合計ファイルサイズを KB 単位（最小 1 KB）で算出する。
    /// </summary>
    public static int ComputeDirectorySizeKilobytes(string directoryPath)
    {
        if (!Directory.Exists(directoryPath)) return 1;
        long totalBytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    totalBytes += new FileInfo(file).Length;
                }
                catch { }
            }
        }
        catch { }

        long kb = (totalBytes + 1023) / 1024;
        return (int)Math.Clamp(kb, 1, int.MaxValue);
    }

    /// <summary>
    /// PowerShell シングルクォート文字列向けにアポストロフィをエスケープする。
    /// </summary>
    public static string EscapePowerShellSingleQuoted(string value) =>
        value.Replace("'", "''");

    /// <summary>
    /// Windows「インストールされているアプリ」から呼び出されるアンインストール用 PowerShell スクリプトを生成する。
    /// UTF-8 BOM 付きで書き出すことを前提に、日本語メッセージや安全削除・右クリックメニュー解除手順を内包する。
    /// </summary>
    public static string BuildUninstallScript(
        string installRoot,
        string appDir,
        string shortcutPath,
        string uninstallRegistrySubKey = UninstallRegistrySubKey)
    {
        string escRoot = EscapePowerShellSingleQuoted(installRoot);
        string escApp = EscapePowerShellSingleQuoted(appDir);
        string escShortcut = EscapePowerShellSingleQuoted(shortcutPath);
        string escReg = EscapePowerShellSingleQuoted($@"HKCU:\{uninstallRegistrySubKey}");
        string escPkg = EscapePowerShellSingleQuoted(ContextMenuPackageName);

        var sb = new StringBuilder();
        sb.AppendLine("param(");
        sb.AppendLine("    [switch]$Quiet");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$installRoot = '{escRoot}'");
        sb.AppendLine($"$appDir = '{escApp}'");
        sb.AppendLine("$prefsDir = Join-Path $installRoot 'prefs'");
        sb.AppendLine("$updatesDir = Join-Path $installRoot 'updates'");
        sb.AppendLine($"$shortcutPath = '{escShortcut}'");
        sb.AppendLine($"$regPath = '{escReg}'");
        sb.AppendLine($"$contextPkgName = '{escPkg}'");
        sb.AppendLine();
        sb.AppendLine("$removeUserData = $false");
        sb.AppendLine("if (-not $Quiet) {");
        sb.AppendLine("    Add-Type -AssemblyName System.Windows.Forms");
        sb.AppendLine("    $confirm = [System.Windows.Forms.MessageBox]::Show(");
        sb.AppendLine("        \"Essential for Windows をアンインストールしますか？`r`n`r`nアプリ本体、スタートメニューのショートカット、およびインストール情報を削除します。\",");
        sb.AppendLine("        'Essential アンインストール',");
        sb.AppendLine("        [System.Windows.Forms.MessageBoxButtons]::YesNo,");
        sb.AppendLine("        [System.Windows.Forms.MessageBoxIcon]::Question");
        sb.AppendLine("    )");
        sb.AppendLine("    if ($confirm -ne [System.Windows.Forms.DialogResult]::Yes) {");
        sb.AppendLine("        exit 0");
        sb.AppendLine("    }");
        sb.AppendLine("    if (Test-Path -LiteralPath $prefsDir) {");
        sb.AppendLine("        $dataConfirm = [System.Windows.Forms.MessageBox]::Show(");
        sb.AppendLine("            \"設定・日課・サブスク記録などの保存データも削除しますか？`r`n（「いいえ」を選ぶとデータを残し、再インストール時に引き継げます）\",");
        sb.AppendLine("            'Essential アンインストール',");
        sb.AppendLine("            [System.Windows.Forms.MessageBoxButtons]::YesNo,");
        sb.AppendLine("            [System.Windows.Forms.MessageBoxIcon]::Question,");
        sb.AppendLine("            [System.Windows.Forms.MessageBoxDefaultButton]::Button2");
        sb.AppendLine("        )");
        sb.AppendLine("        $removeUserData = ($dataConfirm -eq [System.Windows.Forms.DialogResult]::Yes)");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("# 展開先から起動中の Essential.exe プロセスを停止する");
        sb.AppendLine("$appPrefix = $appDir.TrimEnd('\\', '/') + '\\'");
        sb.AppendLine("$running = Get-Process -Name 'Essential' -ErrorAction SilentlyContinue | Where-Object {");
        sb.AppendLine("    $_.Path -and $_.Path.StartsWith($appPrefix, [System.StringComparison]::OrdinalIgnoreCase)");
        sb.AppendLine("}");
        sb.AppendLine("foreach ($p in $running) {");
        sb.AppendLine("    try { $p.CloseMainWindow() | Out-Null } catch {}");
        sb.AppendLine("}");
        sb.AppendLine("if ($running) { Start-Sleep -Milliseconds 600 }");
        sb.AppendLine("$running = Get-Process -Name 'Essential' -ErrorAction SilentlyContinue | Where-Object {");
        sb.AppendLine("    $_.Path -and $_.Path.StartsWith($appPrefix, [System.StringComparison]::OrdinalIgnoreCase)");
        sb.AppendLine("}");
        sb.AppendLine("foreach ($p in $running) {");
        sb.AppendLine("    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}");
        sb.AppendLine("}");
        sb.AppendLine("if ($running) { Start-Sleep -Milliseconds 400 }");
        sb.AppendLine();
        sb.AppendLine("# 展開先に関連付けられた Windows 11 右クリックメニュー (Sparse MSIX) があれば解除する");
        sb.AppendLine("$pkg = Get-AppxPackage -Name $contextPkgName -ErrorAction SilentlyContinue");
        sb.AppendLine("if ($pkg -and $pkg.InstallLocation -and $pkg.InstallLocation.StartsWith($appDir.TrimEnd('\\', '/'), [System.StringComparison]::OrdinalIgnoreCase)) {");
        sb.AppendLine("    Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("# スタートメニューショートカットとアンインストールレジストリを削除する");
        sb.AppendLine("if (Test-Path -LiteralPath $shortcutPath) {");
        sb.AppendLine("    Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine("if (Test-Path -LiteralPath $regPath) {");
        sb.AppendLine("    Remove-Item -LiteralPath $regPath -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("# アプリ本体と更新キャッシュを削除する（Explorer がシェル拡張 DLL をロック中でも残余はスキップして続行）");
        sb.AppendLine("if (Test-Path -LiteralPath $updatesDir) {");
        sb.AppendLine("    Remove-Item -LiteralPath $updatesDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine("if (Test-Path -LiteralPath $appDir) {");
        sb.AppendLine("    Remove-Item -LiteralPath $appDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    if (Test-Path -LiteralPath $appDir) {");
        sb.AppendLine("        Get-ChildItem -LiteralPath $appDir -Recurse -Force -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {");
        sb.AppendLine("            Remove-Item -LiteralPath $_.FullName -Force -Recurse -ErrorAction SilentlyContinue");
        sb.AppendLine("        }");
        sb.AppendLine("        Remove-Item -LiteralPath $appDir -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if ($removeUserData -and (Test-Path -LiteralPath $prefsDir)) {");
        sb.AppendLine("    Remove-Item -LiteralPath $prefsDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if ($PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath)) {");
        sb.AppendLine("    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (Test-Path -LiteralPath $installRoot) {");
        sb.AppendLine("    $remaining = Get-ChildItem -LiteralPath $installRoot -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    if (-not $remaining) {");
        sb.AppendLine("        Remove-Item -LiteralPath $installRoot -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (-not $Quiet) {");
        sb.AppendLine("    [System.Windows.Forms.MessageBox]::Show(");
        sb.AppendLine("        'Essential for Windows のアンインストールが完了しました。',");
        sb.AppendLine("        'Essential アンインストール',");
        sb.AppendLine("        [System.Windows.Forms.MessageBoxButtons]::OK,");
        sb.AppendLine("        [System.Windows.Forms.MessageBoxIcon]::Information");
        sb.AppendLine("    ) | Out-Null");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
