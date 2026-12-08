using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Essential.Shared;

/// <summary>
/// スタートメニューショートカット (.lnk) の作成、アンインストールスクリプト出力、
/// および Windows「インストールされているアプリ」レジストリ登録を担う共有ヘルパー。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsShellIntegration
{
    /// <summary>
    /// 現在のインストール先に対するスタートメニューショートカットとアンインストール情報を最新化する。
    /// 既に同一バージョンかつ必要ファイル・値が揃っている場合は不要なディスク書き込みをスキップする。
    /// </summary>
    internal static void EnsureInstalledIntegration(
        string appRoot,
        string targetExePath,
        string version,
        bool forceRefresh = false)
    {
        try
        {
            if (!File.Exists(targetExePath))
            {
                return;
            }

            string? installRoot = Path.GetDirectoryName(appRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(installRoot))
            {
                installRoot = WindowsInstallMetadata.GetDefaultInstallRoot();
            }

            Directory.CreateDirectory(installRoot);
            string shortcutPath = WindowsInstallMetadata.GetDefaultStartMenuShortcutPath();
            string scriptPath = WindowsInstallMetadata.GetUninstallScriptPath(installRoot);
            string uninstallCmd = WindowsInstallMetadata.BuildUninstallCommand(scriptPath, quiet: false);
            string quietUninstallCmd = WindowsInstallMetadata.BuildUninstallCommand(scriptPath, quiet: true);
            string expectedIcon = $"{targetExePath},0";

            using RegistryKey? regKey = Registry.CurrentUser.CreateSubKey(WindowsInstallMetadata.UninstallRegistrySubKey, writable: true);
            if (regKey is null)
            {
                return;
            }

            bool shortcutExists = File.Exists(shortcutPath);
            bool scriptExists = File.Exists(scriptPath);
            string? regVersion = regKey.GetValue("DisplayVersion") as string;
            string? regLocation = regKey.GetValue("InstallLocation") as string;
            string? regUninstall = regKey.GetValue("UninstallString") as string;
            string? regIcon = regKey.GetValue("DisplayIcon") as string;

            bool needsUpdate = forceRefresh
                || !shortcutExists
                || !scriptExists
                || !string.Equals(regVersion, version, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(regLocation, appRoot, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(regUninstall, uninstallCmd, StringComparison.Ordinal)
                || !string.Equals(regIcon, expectedIcon, StringComparison.OrdinalIgnoreCase);

            if (!needsUpdate)
            {
                return;
            }

            string scriptContent = WindowsInstallMetadata.BuildUninstallScript(
                installRoot,
                appRoot,
                shortcutPath,
                WindowsInstallMetadata.UninstallRegistrySubKey);

            WriteTextIfChanged(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            CreateOrUpdateShortcut(
                shortcutPath,
                targetExePath,
                appRoot,
                WindowsInstallMetadata.AppDescription);

            int sizeKb = WindowsInstallMetadata.ComputeDirectorySizeKilobytes(appRoot);
            regKey.SetValue("DisplayName", WindowsInstallMetadata.AppDisplayName, RegistryValueKind.String);
            regKey.SetValue("DisplayVersion", version, RegistryValueKind.String);
            regKey.SetValue("Publisher", WindowsInstallMetadata.AppPublisher, RegistryValueKind.String);
            regKey.SetValue("DisplayIcon", expectedIcon, RegistryValueKind.String);
            regKey.SetValue("InstallLocation", appRoot, RegistryValueKind.String);
            regKey.SetValue("UninstallString", uninstallCmd, RegistryValueKind.String);
            regKey.SetValue("QuietUninstallString", quietUninstallCmd, RegistryValueKind.String);
            regKey.SetValue("URLInfoAbout", WindowsInstallMetadata.AppAboutUrl, RegistryValueKind.String);
            regKey.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
            regKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
            regKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);

            if (regKey.GetValue("InstallDate") is null)
            {
                regKey.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
            }
        }
        catch
        {
            // 起動自体を阻害しないため登録処理の例外は握りつぶす
        }
    }

    /// <summary>
    /// Windows「インストールされているアプリ」レジストリ登録が既に存在するか確認する。
    /// </summary>
    internal static bool HasExistingInstallRegistration()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(WindowsInstallMetadata.UninstallRegistrySubKey, writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteTextIfChanged(string path, string content, Encoding encoding)
    {
        if (File.Exists(path))
        {
            try
            {
                string current = File.ReadAllText(path, encoding);
                if (string.Equals(current, content, StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch { }
        }

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, content, encoding);
    }

    private static void CreateOrUpdateShortcut(
        string shortcutPath,
        string targetExePath,
        string workingDirectory,
        string description)
    {
        string? dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var shellLink = (IShellLinkW)new ShellLinkCoClass();
        try
        {
            shellLink.SetPath(targetExePath);
            shellLink.SetWorkingDirectory(workingDirectory);
            shellLink.SetDescription(description);
            shellLink.SetIconLocation(targetExePath, 0);

            var persistFile = (IPersistFile)shellLink;
            persistFile.Save(shortcutPath, fRemember: false);
        }
        finally
        {
            if (Marshal.IsComObject(shellLink))
            {
                Marshal.ReleaseComObject(shellLink);
            }
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, nint pfd, int fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(nint hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
