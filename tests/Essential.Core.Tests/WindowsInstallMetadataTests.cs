using Essential.Shared;
using Xunit;

namespace Essential.Core.Tests;

/// <summary>
/// 単一実行ファイルによるスタートメニュー・アンインストール登録メタデータの検証テスト。
/// </summary>
public sealed class WindowsInstallMetadataTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"essential_install_meta_{Guid.NewGuid():N}");

    public WindowsInstallMetadataTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildUninstallCommand_BuildsInteractiveAndQuietCommands()
    {
        string script = @"C:\Users\Alice O'Neil\AppData\Local\Essential\uninstall.ps1";
        string interactive = WindowsInstallMetadata.BuildUninstallCommand(script, quiet: false);
        string quiet = WindowsInstallMetadata.BuildUninstallCommand(script, quiet: true);

        Assert.Contains("powershell.exe", interactive, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-WindowStyle Hidden", interactive);
        Assert.Contains($"-File \"{script}\"", interactive);
        Assert.DoesNotContain("-Quiet", interactive);
        Assert.EndsWith("-Quiet", quiet);
    }

    [Fact]
    public void BuildUninstallScript_EscapesQuotesAndIncludesCleanupTargets()
    {
        string root = @"C:\Users\O'Neil\AppData\Local\Essential";
        string appDir = Path.Combine(root, "app");
        string shortcut = @"C:\Users\O'Neil\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Essential.lnk";

        string script = WindowsInstallMetadata.BuildUninstallScript(root, appDir, shortcut);

        Assert.Contains("'C:\\Users\\O''Neil\\AppData\\Local\\Essential'", script);
        Assert.Contains("Essential.Gzip.ContextMenu", script);
        Assert.Contains(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\EssentialWindows", script);
        Assert.Contains("System.Windows.Forms.MessageBox", script);
        Assert.Contains("param(\r\n    [switch]$Quiet", script.Replace("\r\n", "\n").Replace("\n", "\r\n"));
    }

    [Fact]
    public void IsManagedAppDirectory_IgnoresTrailingSeparatorAndCase()
    {
        string expected = @"C:\Users\Test\AppData\Local\Essential\app";
        Assert.True(WindowsInstallMetadata.IsManagedAppDirectory(@"c:\users\test\appdata\local\essential\app\", expected));
        Assert.False(WindowsInstallMetadata.IsManagedAppDirectory(@"D:\Portable\Essential", expected));
    }

    [Fact]
    public void VersionParsingAndComparison_HandlesMetadataSuffixes()
    {
        Assert.True(WindowsInstallMetadata.TryParseThreePartVersion("v0.1.0+abcdef", out int[] v010));
        Assert.True(WindowsInstallMetadata.TryParseThreePartVersion("0.2.0", out int[] v020));
        Assert.True(WindowsInstallMetadata.CompareVersions(v020, v010) > 0);
        Assert.True(WindowsInstallMetadata.CompareVersions(v010, v020) < 0);
        Assert.Equal(0, WindowsInstallMetadata.CompareVersions(v010, [0, 1, 0]));
    }

    [Fact]
    public void ComputeDirectorySizeKilobytes_MeasuresFilesAccurately()
    {
        File.WriteAllBytes(Path.Combine(_tempDir, "sample.bin"), new byte[2050]);
        int kb = WindowsInstallMetadata.ComputeDirectorySizeKilobytes(_tempDir);
        Assert.Equal(3, kb);
    }
}
