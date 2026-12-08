using Essential.Core.Native;
using Xunit;

namespace Essential.Core.Tests;

/// <summary>
/// Rust ネイティブ DLL との P/Invoke 連携テスト。
/// </summary>
public sealed class NativeCoreTests
{
    [Fact]
    public void ネイティブコアバージョンが取得できる()
    {
        Assert.True(EssentialNativeCore.IsAvailable);
        Assert.Equal(4, EssentialNativeCore.GetVersion());
    }

    [Fact]
    public void BoxBlurとPsdPackBitsがネイティブ経由で実行できる()
    {
        var pixels = new uint[16 * 16];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = 0xFF336699u;
        }
        Assert.True(EssentialNativeCore.BoxBlurArgb(pixels, 16, 16, 2));
        var psd = EssentialNativeCore.PsdEncodePackBitsPlanes(pixels, 16, 16, new[] { 0, 1, 2, -1 });
        Assert.NotNull(psd);
        Assert.True(psd!.Length > 0);
    }
}
