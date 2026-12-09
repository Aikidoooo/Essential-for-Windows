using Essential.Core.Features.Gzip;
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

    [Fact]
    public async Task GzipのAES256暗号化と検証およびMoTW継承がネイティブ経由で動作する()
    {
        Assert.True(EssentialNativeCore.IsAvailable);
        var engine = new EssentialGzipEngine();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"essential_gzip_sec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string srcDir = Path.Combine(tempRoot, "payload");
            Directory.CreateDirectory(srcDir);
            string filePath = Path.Combine(srcDir, "secret.txt");
            string content = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"Essential AES-256 line {i:D4}"));
            await File.WriteAllTextAsync(filePath, content);

            string zipPath = Path.Combine(tempRoot, "encrypted.zip");
            string outDir = Path.Combine(tempRoot, "unpacked");
            const string password = "Essential#AES256!Test";

            var packStats = await engine.PackManyAsync(
                [srcDir],
                zipPath,
                GzipArchiveFormat.Zip,
                GzipBackendMode.Auto,
                password: password);
            Assert.True(File.Exists(zipPath));
            Assert.True(packStats.OutputBytes > 0);

            var inspect = await engine.InspectAsync(zipPath);
            Assert.True(inspect.Encrypted);

            // パスワード無し検証・展開は拒否される
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.VerifyAsync(zipPath));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.UnpackManyAsync([zipPath], outDir));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.UnpackManyAsync([zipPath], outDir, password: "wrong-password"));

            // 正しいパスワードで検証成功
            var verifyStats = await engine.VerifyAsync(zipPath, password: password);
            Assert.True(verifyStats.InputBytes > 0);

            // NTFS Mark of the Web を付与し、展開後のファイルに継承されることを確認する
            string zoneStream = $"{zipPath}:Zone.Identifier";
            await File.WriteAllTextAsync(zoneStream, "[ZoneTransfer]\r\nZoneId=3\r\n");

            var unpackStats = await engine.UnpackManyAsync(
                [zipPath],
                outDir,
                password: password,
                scanMalware: true,
                inheritMotw: true);
            Assert.True(unpackStats.OutputBytes > 0);

            string extractedFile = Path.Combine(outDir, "secret.txt");
            Assert.True(File.Exists(extractedFile));
            Assert.Equal(content, await File.ReadAllTextAsync(extractedFile));

            string extractedZone = await File.ReadAllTextAsync($"{extractedFile}:Zone.Identifier");
            Assert.Contains("ZoneId=3", extractedZone, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
