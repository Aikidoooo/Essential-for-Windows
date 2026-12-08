using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Essential.App.UI.Platform;

/// <summary>
/// WinUI 3 ウィンドウハンドル (HWND) に紐づくファイル/フォルダ選択および SkiaSharp 変換ヘルパー。
/// </summary>
public static class Win32PlatformHelper
{
    public static IntPtr MainWindowHwnd { get; set; }

    public static async Task<string?> PickSingleFileAsync(params string[] extensions)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        if (extensions.Length == 0)
        {
            picker.FileTypeFilter.Add("*");
        }
        else
        {
            foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        }
        InitializeWithWindow.Initialize(picker, MainWindowHwnd);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public static async Task<IReadOnlyList<string>> PickMultipleFilesAsync(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        if (extensions.Length == 0) picker.FileTypeFilter.Add("*");
        else foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, MainWindowHwnd);
        var files = await picker.PickMultipleFilesAsync();
        return files.Select(f => f.Path).ToList();
    }

    public static async Task<string?> PickSaveFileAsync(string suggestedFileName, string description, params string[] extensions)
    {
        var picker = new FileSavePicker
        {
            SuggestedFileName = suggestedFileName,
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeChoices.Add(description, extensions.ToList());
        InitializeWithWindow.Initialize(picker, MainWindowHwnd);
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, MainWindowHwnd);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    /// <summary>
    /// SkiaSharp の SKBitmap を WinUI 3 の WriteableBitmap へ高速変換する。
    /// </summary>
    public static WriteableBitmap ToWriteableBitmap(SKBitmap source)
    {
        using var bgra = source.ColorType == SKColorType.Bgra8888 ? null : source.Copy(SKColorType.Bgra8888);
        var target = bgra ?? source;
        var wb = new WriteableBitmap(target.Width, target.Height);
        using var stream = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(wb.PixelBuffer);
        var bytes = target.GetPixelSpan().ToArray();
        stream.Write(bytes, 0, bytes.Length);
        wb.Invalidate();
        return wb;
    }
}
