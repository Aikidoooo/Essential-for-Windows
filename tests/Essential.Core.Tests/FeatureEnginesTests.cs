using Essential.Core.Features.Downloader;
using Essential.Core.Features.Gzip;
using Essential.Core.Features.LovePdf;
using Essential.Core.Features.Mannaka;
using Essential.Core.Features.MiniGame;
using Essential.Core.Features.Routine;
using Essential.Core.Features.Scanner;
using Essential.Core.Features.Schedule;
using Essential.Core.Features.Subscriptions;
using Essential.Core.Features.Tuning;
using SkiaSharp;
using Xunit;

namespace Essential.Core.Tests;

public sealed class FeatureEnginesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"essential_feat_{Guid.NewGuid():N}");

    public FeatureEnginesTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task PublicUrlPolicyがプライベートIPとローカルホストを遮断する()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublicUrlPolicy.ValidatePublicHttpUriAsync("http://localhost/test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublicUrlPolicy.ValidatePublicHttpUriAsync("http://127.0.0.1/test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublicUrlPolicy.ValidatePublicHttpUriAsync("http://192.168.1.1/test"));
        await Assert.ThrowsAsync<ArgumentException>(() => PublicUrlPolicy.ValidatePublicHttpUriAsync("file:///C:/Windows/System32"));
    }

    [Fact]
    public void Qrコードの生成と画像デコードが往復できる()
    {
        using var bmp = QrCodeService.GenerateQrBitmap("https://essential.example.jp/test?id=42", 320);
        var decoded = QrCodeService.DecodeQrFromBitmap(bmp);
        Assert.Equal("https://essential.example.jp/test?id=42", decoded);
    }

    [Fact]
    public void 日課の繰り返しと月末補正と完了XPが正しく計算される()
    {
        var task = new ScheduledTask(
            "m1", "月末確認", "",
            new DateTime(2026, 1, 31, 9, 0, 0),
            new DateTime(2026, 1, 31, 10, 0, 0),
            Repeat: TaskRepeat.Monthly,
            Xp: 40);

        Assert.True(TaskSchedule.OccursOn(task, new DateOnly(2026, 2, 28)));
        Assert.False(TaskSchedule.OccursOn(task, new DateOnly(2026, 2, 27)));
        Assert.True(TaskSchedule.OccursOn(task, new DateOnly(2026, 3, 31)));

        var tStore = new TaskStore(_tempDir);
        tStore.Save([task]);
        var pPrefs = Essential.Core.Storage.EssentialPreferenceStore.OpenIsolated(Path.Combine(_tempDir, "p.json"));
        var rPrefs = Essential.Core.Storage.EssentialPreferenceStore.OpenIsolated(Path.Combine(_tempDir, "r.json"));
        var dPrefs = Essential.Core.Storage.EssentialPreferenceStore.OpenIsolated(Path.Combine(_tempDir, "d.json"));
        var pStore = new Essential.Core.Profile.AppProgressStore(pPrefs, rPrefs, new Essential.Core.Design.AppDesignAccessStore(dPrefs, pPrefs));

        var (tasksAfter, awarded) = tStore.ToggleCompleted(task, new DateOnly(2026, 2, 28), pStore);
        Assert.True(awarded);
        Assert.Contains("2026-02-28", tasksAfter[0].Completed);
        Assert.Equal(40, pStore.LoadXp());
    }

    [Fact]
    public void サブスクリプションの月末補正と月間合計が正しい()
    {
        var sub = new Subscription("s1", "クラウド", 1200, 31, new DateOnly(2026, 1, 1));
        Assert.Equal(new DateOnly(2026, 2, 28), sub.PaymentInMonth(2026, 2));
        Assert.Equal("¥1,200", Subscription.FormatYen(1200));
    }

    [Fact]
    public void YINピッチ検出が440Hzサイン波を正確に検出する()
    {
        const int sr = 22050;
        var samples = new short[4096];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sr) * 16000.0);
        }
        var detected = PitchDetector.DetectPitch(samples, sr);
        Assert.NotNull(detected);
        Assert.InRange(detected!.Value, 438.5, 441.5);
    }

    [Fact]
    public void まんなか駅インデックス検索と忠実移植された予定ロジックが動作する()
    {
        string stationsPath = Path.Combine(
            @"D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Assets\mannaka\stations.tsv");
        var index = LocalStationIndex.LoadFromFile(stationsPath);
        Assert.True(index.Count > 5000);

        var shinjuku = index.Suggest("新宿").First();
        var tokyo = index.Suggest("東京").First();
        var center = MeetingGeometry.Center([shinjuku, tokyo]);
        var ranked = MeetingGeometry.RankStations(index.Nearby(center), [shinjuku, tokyo]);
        Assert.NotEmpty(ranked);

        Assert.Equal(1140, MeetingPlanLogic.ShiftTime(0, -300));
        Assert.Equal("19:00", MeetingPlanLogic.TimeLabel(1140));
        Assert.Equal(["カラオケ", "公園", "ごはん"], MeetingPlanLogic.EffectiveCategories([], ""));

        var planStore = new MeetingPlanStore(_tempDir);
        List<MeetingParticipant> ps = [new(0, "田中", "8", shinjuku.Name, shinjuku), new(1, "佐藤", "12", tokyo.Name, tokyo)];
        planStore.SaveParticipants(ps);
        Assert.Equal(2, planStore.LoadParticipants().Count);

        string summaryCustom = MeetingPlanLogic.BuildPlanSummary(ranked[0], ps, 0, 1140, [], "カフェ", []);
        Assert.Contains("田中：新宿駅（駅まで8分）", summaryCustom);
        Assert.Contains("遊び：カフェ", summaryCustom);

        string summaryDefault = MeetingPlanLogic.BuildPlanSummary(ranked[0], ps, 0, 1140, [], "", []);
        Assert.Contains("遊び：カラオケ、公園、ごはん", summaryDefault);
    }

    [Fact]
    public void マインスイーパー24x12の安全初回展開とコード開示が動作する()
    {
        var ms = new MinesweeperGame(MinesweeperGame.DefaultColumns, MinesweeperGame.DefaultRows, MinesweeperGame.DefaultMines, new Random(1));
        Assert.Equal(24, ms.Columns);
        Assert.Equal(12, ms.Rows);
        Assert.Equal(40, ms.MineCount);

        ms.ToggleFlag(0, 0);
        Assert.Equal(1, ms.FlagCount);
        ms.ToggleFlag(0, 0);
        Assert.Equal(0, ms.FlagCount);

        ms.Reveal(6, 12);
        Assert.True(ms.Grid[6, 12].IsRevealed);
        Assert.False(ms.Grid[6, 12].IsMine);
        Assert.Equal(MinesweeperState.Playing, ms.State);

        // 周囲の地雷数と旗数が一致した数字セルで ChordReveal が安全周囲マスを開く
        var chordGame = new MinesweeperGame(4, 4, 1, new Random(1));
        chordGame.Reveal(0, 0);
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                if (chordGame.Grid[r, c].IsMine) chordGame.ToggleFlag(r, c);
            }
        }
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                if (chordGame.Grid[r, c].IsRevealed && chordGame.Grid[r, c].AdjacentMines > 0)
                    chordGame.ChordReveal(r, c);
            }
        }
        Assert.Equal(MinesweeperState.Won, chordGame.State);
    }

    [Fact]
    public async Task 画像目標サイズ圧縮とFilesEngineの変換引数が正しく動作する()
    {
        string srcImg = Path.Combine(_tempDir, "noise.png");
        string dstImg = Path.Combine(_tempDir, "compressed.jpg");
        using (var bmp = new SKBitmap(640, 480))
        {
            var rnd = new Random(42);
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0; x < bmp.Width; x++)
                    bmp.SetPixel(x, y, new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(srcImg, data.ToArray());
        }

        await Essential.Core.Features.Files.MediaFileEngine.CompressImageToTargetBytesAsync(srcImg, dstImg, 120 * 1024);
        Assert.True(File.Exists(dstImg));
        Assert.True(new FileInfo(dstImg).Length <= 120 * 1024);

        var hevcArgs = Essential.Core.Features.Files.FfmpegRunner.BuildConvertArguments(
            "in.mov", "out.mkv",
            Essential.Core.Features.Files.VideoContainerFormat.Mkv,
            Essential.Core.Features.Files.OutputVideoCodec.H265);
        Assert.Contains("libx265", hevcArgs);
        Assert.Contains("out.mkv", hevcArgs);

        var opusArgs = Essential.Core.Features.Files.FfmpegRunner.BuildConvertArguments(
            "in.mp4", "out.opus",
            Essential.Core.Features.Files.VideoContainerFormat.Opus);
        Assert.Contains("-vn", opusArgs);
        Assert.Contains("libopus", opusArgs);

        var dvArgs = Essential.Core.Features.Files.FfmpegRunner.BuildDolbyVisionRemovalArguments(
            "dv.mp4", "sdr.mp4",
            Essential.Core.Features.Files.VideoContainerFormat.Mp4,
            Essential.Core.Features.Files.OutputVideoCodec.H264,
            "format=yuv420p");
        Assert.Contains("-map_metadata", dvArgs);
        Assert.Contains("bt709", dvArgs);

        string keyFilter = Essential.Core.Features.Files.FfmpegRunner.BuildAudioKeyFilter(4);
        Assert.Contains("asetrate=", keyFilter);
        Assert.Contains("atempo=", keyFilter);
    }

    [Fact]
    public void ScheduleとLovePdfとOOXMLとScanProが実ファイルを生成できる()
    {
        var schedData = new ScheduleData("テスト行程", "視察", "東京駅", "2026-12-06", "2026-12-07", ["田中"], "メモ");
        string txt = Path.Combine(_tempDir, "s.txt");
        string png = Path.Combine(_tempDir, "s.png");
        string pdf1 = Path.Combine(_tempDir, "s1.pdf");
        string pdf2 = Path.Combine(_tempDir, "s2.pdf");
        string merged = Path.Combine(_tempDir, "merged.pdf");

        ScheduleDocumentGenerator.WriteText(txt, schedData);
        ScheduleDocumentGenerator.WriteImage(png, schedData);
        ScheduleDocumentGenerator.WritePdf(pdf1, schedData);
        LovePdfEngine.ImagesToPdf([png], pdf2);
        var mergeRes = LovePdfEngine.MergePdfs([pdf1, pdf2], merged);
        Assert.Equal(2, mergeRes.PageCount);
        Assert.True(File.Exists(merged));

        string docx = Path.Combine(_tempDir, "out.docx");
        OoxmlDocumentEngine.WriteDocx(["テストページ1"], docx);
        Assert.True(new FileInfo(docx).Length > 100);

        using var scanSrc = new SKBitmap(160, 200);
        using (var canvas = new SKCanvas(scanSrc))
        {
            canvas.Clear(new SKColor(235, 225, 220));
            canvas.DrawRect(20, 20, 120, 160, new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 3 });
        }
        var quad = PdfScanProEngine.DetectDocumentQuad(scanSrc);
        using var warped = PdfScanProEngine.WarpPerspective(scanSrc, quad);
        using var norm = PdfScanProEngine.NormalizeDocumentLighting(warped);
        string scanPdf = Path.Combine(_tempDir, "scan.pdf");
        var scanRes = PdfScanProEngine.ExportScanToPdf(norm, [], scanPdf);
        Assert.Equal(1, scanRes.PageCount);
    }

    [Fact]
    public void Downloader仕様のVideo60fps_H264_Audio_GIF引数が正しく構築される()
    {
        var videoArgs = SiteDownloadPolicy.BuildYtDlpArguments(
            new DownloaderSelection("https://example.com/v", DownloadMediaType.Video, VideoResolution.P8K, VideoFormat: VideoFormat.Avi),
            "out.%(ext)s");
        Assert.Contains("--no-part", videoArgs);
        Assert.Contains("--no-keep-video", videoArgs);
        Assert.Contains("vcodec:h264,res:4320,fps:60", videoArgs);
        Assert.Contains("avi", videoArgs);
        Assert.Contains("VideoConvertor:-c:v libx264 -r 60 -pix_fmt yuv420p", videoArgs);

        var audioArgs = SiteDownloadPolicy.BuildYtDlpArguments(
            new DownloaderSelection("https://example.com/a", DownloadMediaType.Audio, AudioFormat: AudioFormat.Ogg),
            "out.%(ext)s");
        Assert.Contains("--no-part", audioArgs);
        Assert.Contains("vorbis", audioArgs);

        var gifArgs = SiteDownloadPolicy.BuildYtDlpArguments(
            new DownloaderSelection("https://example.com/g", DownloadMediaType.Gif),
            "out.%(ext)s");
        Assert.Contains("--no-part", gifArgs);
        Assert.Contains("bestvideo*+bestaudio/best", gifArgs);
    }

    [Fact]
    public void Downloader保存先はDownloads直下でPARTや中間ファイルを除外し指定形式のみ抽出する()
    {
        var defaultDir = YtDlpDownloadEngine.DefaultOutputDirectory;
        Assert.Equal("Downloads", Path.GetFileName(defaultDir));

        string staging = Path.Combine(_tempDir, "dl_staging");
        Directory.CreateDirectory(staging);

        File.WriteAllText(Path.Combine(staging, "sample_123.mp4.part"), "partial");
        File.WriteAllText(Path.Combine(staging, "sample_123.mp4.part-Frag1"), "frag");
        File.WriteAllText(Path.Combine(staging, "sample_123.ytdl"), "ytdl");
        File.WriteAllText(Path.Combine(staging, "sample_123.info.json"), "{}");
        File.WriteAllText(Path.Combine(staging, "sample_123.webm"), "intermediate");
        File.WriteAllText(Path.Combine(staging, "sample_123.mp4"), "final_video_payload");

        var selected = YtDlpDownloadEngine.SelectFinalOutputFiles(staging, "mp4");
        Assert.Single(selected);
        Assert.Equal("sample_123.mp4", Path.GetFileName(selected[0]));
    }

    [Fact]
    public async Task オリジナルGzipのプロフィールON_OFF切替およびCGA1圧縮検査展開が一致する()
    {
        // 1. プロフィール OFF 時は Auto -> Cpu にフォールバックし、Gpu 明示は拒否する
        Assert.Equal(GzipBackendMode.Cpu, EssentialGzipEngine.ResolveEffectiveBackend(GzipBackendMode.Auto, gpuEnabledInProfile: false));
        Assert.Throws<InvalidOperationException>(() =>
            EssentialGzipEngine.ResolveEffectiveBackend(GzipBackendMode.Gpu, gpuEnabledInProfile: false));
        Assert.Equal(GzipBackendMode.Auto, EssentialGzipEngine.ResolveEffectiveBackend(GzipBackendMode.Auto, gpuEnabledInProfile: true));

        // 2. Rust P/Invoke 経由の GPU プローブ + CGA1 圧縮/検査/検証/展開往復
        Assert.True(Essential.Core.Native.EssentialNativeCore.GetVersion() >= 4);
        var engine = new EssentialGzipEngine();
        var gpu = await engine.ProbeGpuAsync();
        Assert.False(string.IsNullOrWhiteSpace(gpu.AdapterName));

        string sampleFile = Path.Combine(_tempDir, "gzip_sample.txt");
        string cgaFile = Path.Combine(_tempDir, "gzip_sample.cga");
        string restoredFile = Path.Combine(_tempDir, "gzip_restored.txt");

        string content = string.Concat(Enumerable.Repeat("Essential GPU Gzip CGA1 Test Payload 0123456789!\n", 400));
        await File.WriteAllTextAsync(sampleFile, content);

        var packStats = await engine.PackAsync(sampleFile, cgaFile, GzipArchiveFormat.Cga, GzipBackendMode.Auto, 1 * 1024 * 1024, gpuEnabledInProfile: true);
        Assert.Equal("CGA1", packStats.Format);
        Assert.True(packStats.OutputBytes < packStats.InputBytes);

        var inspectInfo = await engine.InspectAsync(cgaFile);
        Assert.Equal("Cga", inspectInfo.Kind);
        Assert.Equal(packStats.InputBytes, inspectInfo.DeclaredUncompressedBytes);

        var verifyStats = await engine.VerifyAsync(cgaFile, GzipBackendMode.Auto, gpuEnabledInProfile: true);
        Assert.Equal(packStats.Crc32, verifyStats.Crc32);

        var unpackStats = await engine.UnpackAsync(cgaFile, restoredFile, GzipBackendMode.Auto, gpuEnabledInProfile: true);
        Assert.Equal(packStats.InputBytes, unpackStats.OutputBytes);
        Assert.Equal(content, await File.ReadAllTextAsync(restoredFile));

        // 3. 複数ファイルを 1 つの ZIP に圧縮し、進捗コールバックを受け取り、二重フォルダ化せずに 1 まとめ展開する
        string mf1 = Path.Combine(_tempDir, "multi_a.txt");
        string mf2 = Path.Combine(_tempDir, "multi_b.txt");
        await File.WriteAllTextAsync(mf1, string.Concat(Enumerable.Repeat("Multi File A ", 500)));
        await File.WriteAllTextAsync(mf2, string.Concat(Enumerable.Repeat("Multi File B ", 500)));

        string bundleZip = Path.Combine(_tempDir, "bundle.zip");
        var progressEvents = new List<GzipProgressUpdate>();
        var syncProg = new Progress<GzipProgressUpdate>(u => progressEvents.Add(u));

        var multiPackStats = await engine.PackManyAsync(
            [mf1, mf2],
            bundleZip,
            GzipArchiveFormat.Zip,
            GzipBackendMode.Cpu,
            progress: syncProg);
        Assert.True(File.Exists(bundleZip));
        Assert.Equal(2, multiPackStats.ChunkCount);

        string unpackDir = Path.Combine(_tempDir, "bundle_restored");
        var multiUnpackStats = await engine.UnpackManyAsync(
            [bundleZip, cgaFile],
            unpackDir,
            GzipBackendMode.Auto,
            gpuEnabledInProfile: true,
            progress: syncProg);
        Assert.True(File.Exists(Path.Combine(unpackDir, "multi_a.txt")));
        Assert.True(File.Exists(Path.Combine(unpackDir, "multi_b.txt")));
        Assert.True(File.Exists(Path.Combine(unpackDir, "gzip_sample")));
        Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(unpackDir, "gzip_sample")));
        Assert.True(multiUnpackStats.OutputBytes > 0);
    }

    private sealed class MockRedirectHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var res = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
            res.Headers.Location = new Uri("http://127.0.0.1/internal-secret");
            return Task.FromResult(res);
        }
    }

    [Fact]
    public async Task セキュリティ対策_XXE拒否_リダイレクトSSRF遮断_安全URI判定が機能する()
    {
        // 1. OOXML XXE (DTD) 拒否
        string xxeDocx = Path.Combine(_tempDir, "xxe.docx");
        using (var fs = File.Create(xxeDocx))
        using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("""
                <?xml version="1.0"?>
                <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini"> ]>
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p><w:r><w:t>&xxe;</w:t></w:r></w:p></w:body>
                </w:document>
                """);
        }
        Assert.Throws<System.Xml.XmlException>(() =>
            OoxmlDocumentEngine.ConvertOoxmlToPdf(xxeDocx, Path.Combine(_tempDir, "xxe.pdf")));

        // 2. リテラル公開 URI 検証と yt-dlp 引数区切り
        Assert.False(PublicUrlPolicy.IsSafeLiteralPublicUri(new Uri("http://127.0.0.1/admin")));
        Assert.False(PublicUrlPolicy.IsSafeLiteralPublicUri(new Uri("http://169.254.169.254/latest/meta-data")));
        Assert.False(PublicUrlPolicy.IsSafeLiteralPublicUri(new Uri("http://localhost/test")));
        Assert.False(PublicUrlPolicy.IsSafeLiteralPublicUri(new Uri("file:///C:/Windows/System32")));
        Assert.True(PublicUrlPolicy.IsSafeLiteralPublicUri(new Uri("https://1.1.1.1/image.png")));

        var dlArgs = SiteDownloadPolicy.BuildYtDlpArguments(
            new DownloaderSelection("https://example.com/video", DownloadMediaType.Video),
            "out.%(ext)s");
        int dashIdx = dlArgs.IndexOf("--");
        Assert.True(dashIdx >= 0 && dashIdx == dlArgs.Count - 2);

        // 3. リダイレクト先でのローカル IP (SSRF) 遮断
        using var mockClient = new HttpClient(new MockRedirectHandler());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PublicUrlPolicy.FetchPublicBytesAsync("https://1.1.1.1/redirect", overrideClient: mockClient));
    }

    private sealed class MockImageRouterHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task 画像探索_Instagram投稿からアプリアイコンを除外し投稿写真と代替URLを抽出する()
    {
        const string instagramEmbedHtml = """
            <!DOCTYPE html>
            <html>
            <head>
              <link rel="icon" href="https://static.cdninstagram.com/rsrc.php/v4/yI/r/VsNE-OHk_8a.png" />
            </head>
            <body>
              <img src="https://static.cdninstagram.com/rsrc.php/v4/y4/r/app_icon_192.png" class="app-icon" />
              <img src="https://scontent.cdninstagram.com/v/t51.2885-19/profile_150.jpg" width="44" height="44" />
              <script type="application/json">
              {
                "contextJSON": "{\"context\":{\"media\":{\"shortcode\":\"DftBA0GkhAz\",\"display_url\":\"https://scontent.cdninstagram.com/v/t51.29350-15/slide1_640.jpg?ig_cache_key=1\",\"edge_sidecar_to_children\":{\"edges\":[{\"node\":{\"display_url\":\"https://scontent.cdninstagram.com/v/t51.29350-15/slide1_640.jpg?ig_cache_key=1\",\"display_resources\":[{\"src\":\"https://scontent.cdninstagram.com/v/t51.29350-15/slide1_640.jpg\",\"config_width\":640,\"config_height\":640},{\"src\":\"https://scontent.cdninstagram.com/v/t51.29350-15/slide1_1080.jpg\",\"config_width\":1080,\"config_height\":1080}]}},{\"node\":{\"display_url\":\"https://scontent.cdninstagram.com/v/t51.29350-15/slide2_640.jpg\",\"display_resources\":[{\"src\":\"https://scontent.cdninstagram.com/v/t51.29350-15/slide2_1440.jpg\",\"config_width\":1440,\"config_height\":1440}]}}]}}}}"
              }
              </script>
            </body>
            </html>
            """;

        // 1. 直接パーサー検証（オフライン環境でも独立動作）
        var parsed = ImageDiscovery.ParseInstagramEmbedHtml(instagramEmbedHtml, "DftBA0GkhAz");
        Assert.Equal(2, parsed.Count);
        Assert.Equal("https://scontent.cdninstagram.com/v/t51.29350-15/slide1_1080.jpg", parsed[0].Url);
        Assert.Equal(1080, parsed[0].Width);
        Assert.Contains("https://scontent.cdninstagram.com/v/t51.29350-15/slide1_640.jpg", parsed[0].AlternateUrls!);
        Assert.Equal("https://scontent.cdninstagram.com/v/t51.29350-15/slide2_1440.jpg", parsed[1].Url);
        Assert.DoesNotContain(parsed, c => c.Url.Contains("rsrc.php", StringComparison.OrdinalIgnoreCase) || c.Url.Contains("t51.2885-19", StringComparison.OrdinalIgnoreCase));

        // 2. ?img_index=2&jplx=... 付き URL でも embed/captioned エンドポイントへ変換されること & CDN Referer/代替URLフォールバック検証
        string? requestedEmbedUrl = null;
        string? observedReferrer = null;
        string? observedEmbedUa = null;
        using var client = new HttpClient(new MockImageRouterHandler(req =>
        {
            var uriStr = req.RequestUri!.AbsoluteUri;
            if (uriStr.Contains("/embed/captioned/", StringComparison.Ordinal))
            {
                requestedEmbedUrl = uriStr;
                observedEmbedUa = req.Headers.UserAgent.ToString();
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(instagramEmbedHtml, System.Text.Encoding.UTF8, "text/html")
                };
            }
            if (uriStr.Contains("slide1_1080.jpg", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
            }
            if (uriStr.Contains("slide1_640.jpg", StringComparison.Ordinal))
            {
                observedReferrer = req.Headers.Referrer?.AbsoluteUri;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9])
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }));

        var discovered = await ImageDiscovery.DiscoverImagesAsync(
            "https://www.instagram.com/p/DftBA0GkhAz/?img_index=2&jplx=a3JxZTVybm1xdXVy",
            client);
        Assert.Equal("https://www.instagram.com/p/DftBA0GkhAz/embed/captioned/", requestedEmbedUrl);
        Assert.Contains("Essential/1.0", observedEmbedUa);
        Assert.DoesNotContain("Chrome/", observedEmbedUa);
        Assert.Equal(2, discovered.Count);

        byte[] fetched = await PublicUrlPolicy.FetchCandidateBytesAsync(discovered[0], overrideClient: client);
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xD9], fetched);
        Assert.Equal("https://www.instagram.com/", observedReferrer);

        // 3. X/Twitter および一般HTML のノイズ除外検証
        const string twitterJson = """
            {
              "mediaDetails": [
                {
                  "media_url_https": "https://pbs.twimg.com/media/AbCdEfG.jpg?format=jpg&name=large",
                  "original_info": { "width": 2048, "height": 1536 }
                }
              ]
            }
            """;
        var xItems = ImageDiscovery.ParseTwitterJson(twitterJson);
        Assert.Single(xItems);
        Assert.Contains("name=orig", xItems[0].Url);
        Assert.NotNull(xItems[0].AlternateUrls);

        const string noisyHtml = """
            <html>
            <head>
              <meta property="og:image" content="https://static.cdninstagram.com/rsrc.php/v4/yI/r/VsNE-OHk_8a.png" />
              <meta property="og:image:secure_url" content="https://93.184.216.34/photos/hero.jpg" />
            </head>
            <body>
              <script>var icon = "https://93.184.216.34/assets/app_icon_512.png";</script>
              <img src="https://93.184.216.34/favicon.png" />
              <img src="https://93.184.216.34/ui/close.png" width="24" height="24" />
              <img srcset="https://93.184.216.34/photos/photo_640.jpg 640w, https://93.184.216.34/photos/photo_1920.jpg 1920w" alt="Sample" />
            </body>
            </html>
            """;
        var htmlItems = ImageDiscovery.ParseHtmlImages(noisyHtml, new Uri("https://93.184.216.34/post"));
        Assert.Equal(2, htmlItems.Count);
        Assert.Equal("https://93.184.216.34/photos/photo_1920.jpg", htmlItems[0].Url);
        Assert.Equal("https://93.184.216.34/photos/hero.jpg", htmlItems[1].Url);
    }

    [Fact]
    public async Task ダウンローダー並列制限制御は最大6件まで許可し保存先予約が競合しない()
    {
        Assert.Equal(6, YtDlpDownloadEngine.MaxConcurrentDownloads);

        var limiter = new ConcurrentDownloadLimiter();
        Assert.Equal(6, limiter.RemainingSlots);

        // 2URL同時開始 × 3回 (= 計6件) は許可され、7件目は拒否される
        Assert.True(limiter.TryAcquire(2));
        Assert.True(limiter.TryAcquire(2));
        Assert.Equal(4, limiter.ActiveCount);
        Assert.Equal(2, limiter.RemainingSlots);
        Assert.False(limiter.TryAcquire(3)); // 4 + 3 = 7 > 6 のため拒否
        Assert.True(limiter.TryAcquire(2));  // 4 + 2 = 6 は許可
        Assert.Equal(6, limiter.ActiveCount);
        Assert.Equal(0, limiter.RemainingSlots);
        Assert.False(limiter.TryAcquire(1)); // 7件目は拒否

        limiter.Release(2);
        Assert.Equal(4, limiter.ActiveCount);
        Assert.True(limiter.TryAcquire(1));
        limiter.Release(5);
        Assert.Equal(0, limiter.ActiveCount);

        // 6並列で同名ファイルを予約してもすべて一意パスへ確保され競合しない
        string concurrentDir = Path.Combine(_tempDir, "concurrent_dest");
        Directory.CreateDirectory(concurrentDir);
        var tasks = Enumerable.Range(0, 6)
            .Select(_ => Task.Run(() => YtDlpDownloadEngine.ReserveUniqueDestinationPath(concurrentDir, "Essential_parallel.png")))
            .ToArray();
        var paths = await Task.WhenAll(tasks);

        Assert.Equal(6, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(paths, p => Assert.True(File.Exists(p)));
    }

    [Fact]
    public void ダウンローダー進捗解析は速度とETAを抽出し完了が速い順で最大2件を返す()
    {
        var p1 = YtDlpDownloadEngine.ParseYtDlpProgressLine("[download]  42.3% of   15.40MiB at    3.25MiB/s ETA 00:02");
        Assert.NotNull(p1);
        Assert.Equal(0.423f, p1!.Progress!.Value, 3);
        Assert.Equal("3.25 MiB/s", p1.SpeedText);
        Assert.Equal(2.0, p1.EtaSeconds);

        var p2 = YtDlpDownloadEngine.ParseYtDlpProgressLine("[download]  12.0% of ~ 50.00MiB at  850.12KiB/s ETA 01:02:05 (frag 3/10)");
        Assert.NotNull(p2);
        Assert.Equal("850 KiB/s", p2!.SpeedText);
        Assert.Equal(3725.0, p2.EtaSeconds);

        var jobs = new[]
        {
            new DownloadHeaderSnapshot("slow", "slow.com", 20, "1.10 MiB/s", true, false, 25.0, 5.0, 1_100_000, 1),
            new DownloadHeaderSnapshot("fast_eta", "fast.com", 82, "8.40 MiB/s", true, false, 2.0, 9.0, 8_400_000, 2),
            new DownloadHeaderSnapshot("medium_est", "med.com", 75, "4.20 MiB/s", true, false, null, 12.0, 4_200_000, 3), // 推定残 = 12 * 25 / 75 = 4.0s
            new DownloadHeaderSnapshot("failed", "err.com", 10, "--", false, false, null, 2.0, 0, 4),
            new DownloadHeaderSnapshot("done_quick", "done.com", 100, "9.00 MiB/s", false, true, 0, 1.5, 9_000_000, 5),
        };

        // 実行中ジョブがある間は残り完了推定が速い順に最大2件 (fast_eta 2s -> medium_est ~4s)
        var topRunning = YtDlpDownloadEngine.SelectTopFastestHeaderJobs(jobs, 2);
        Assert.Equal(2, topRunning.Count);
        Assert.Equal("fast_eta", topRunning[0].Id);
        Assert.Equal("medium_est", topRunning[1].Id);

        // 全件完了後は経過時間が短い順（最も速く完了した順）に最大2件
        var completedOnly = new[]
        {
            new DownloadHeaderSnapshot("c_slow", "a.com", 100, "2.00 MiB/s", false, true, 0, 14.0, 2_000_000, 1),
            new DownloadHeaderSnapshot("c_fast", "b.com", 100, "12.00 MiB/s", false, true, 0, 1.8, 12_000_000, 2),
            new DownloadHeaderSnapshot("c_mid", "c.com", 100, "5.00 MiB/s", false, true, 0, 4.5, 5_000_000, 3),
        };
        var topDone = YtDlpDownloadEngine.SelectTopFastestHeaderJobs(completedOnly, 2);
        Assert.Equal(2, topDone.Count);
        Assert.Equal("c_fast", topDone[0].Id);
        Assert.Equal("c_mid", topDone[1].Id);
    }

    [Fact]
    public async Task GitHub自動更新は署名SHA256と配布元とZipSlipを検証して安全に更新取得できる()
    {
        Assert.True(Essential.Core.Update.UpdatePolicy.IsValidRepositorySlug("Aikidoooo/Essential-for-Windows"));
        Assert.False(Essential.Core.Update.UpdatePolicy.IsValidRepositorySlug("../evil/repo"));
        Assert.True(Essential.Core.Update.UpdatePolicy.IsNewer("v0.2.0", "0.1.0"));
        Assert.False(Essential.Core.Update.UpdatePolicy.IsNewer("0.1.0", "0.1.0"));

        string? pickedX64 = Essential.Core.Update.UpdatePolicy.ChooseWindowsAsset(
            ["SHA256SUMS.txt", "Essential-0.2.0-win-arm64.zip", "Essential-0.2.0-win-x64.zip", "Essential-0.2.0.pdb"],
            "x64");
        Assert.Equal("Essential-0.2.0-win-x64.zip", pickedX64);

        // テスト用更新 ZIP を作成（1024B超になるようダミーリソース含む）
        string sampleZip = Path.Combine(_tempDir, "Essential-0.2.0-win-x64.zip");
        using (var fs = File.Create(sampleZip))
        using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
        {
            var exeEntry = zip.CreateEntry("Essential-win-x64/Essential.exe");
            using var bw = new BinaryWriter(exeEntry.Open());
            bw.Write([0x4D, 0x5A]); // MZ
            byte[] payload = new byte[2048];
            Random.Shared.NextBytes(payload);
            bw.Write(payload);
        }
        byte[] zipBytes = await File.ReadAllBytesAsync(sampleZip);
        string zipSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zipBytes)).ToLowerInvariant();

        // 1. 404 (未公開) の場合はエラー終了せず NotPublishedYet を返す
        using var notPubClient = new HttpClient(new MockImageRouterHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));
        var notPubRepo = new Essential.Core.Update.GitHubUpdateRepository("Aikidoooo/Essential-for-Windows", notPubClient);
        var notPubRes = await notPubRepo.CheckForUpdateAsync("0.1.0");
        Assert.Equal(Essential.Core.Update.UpdateCheckStatus.NotPublishedYet, notPubRes.Status);

        // 2. 新版 JSON 取得 -> github.com から objects.githubusercontent.com への正規リダイレクト -> SHA-256検証付き取得 -> 展開
        string releaseJson = $$"""
            {
              "tag_name": "v0.2.0",
              "draft": false,
              "prerelease": false,
              "body": "## 変更点\n- テストリリース",
              "assets": [
                {
                  "name": "Essential-0.2.0-win-x64.zip",
                  "browser_download_url": "https://github.com/Aikidoooo/Essential-for-Windows/releases/download/v0.2.0/Essential-0.2.0-win-x64.zip",
                  "size": {{zipBytes.Length}},
                  "digest": "sha256:{{zipSha256}}"
                }
              ]
            }
            """;

        using var okClient = new HttpClient(new MockImageRouterHandler(req =>
        {
            string u = req.RequestUri!.AbsoluteUri;
            if (u == "https://api.github.com/repos/Aikidoooo/Essential-for-Windows/releases/latest")
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (u.StartsWith("https://github.com/Aikidoooo/Essential-for-Windows/releases/download/", StringComparison.Ordinal))
            {
                var redir = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
                redir.Headers.Location = new Uri("https://objects.githubusercontent.com/essential/Essential-0.2.0-win-x64.zip");
                return redir;
            }
            if (u == "https://objects.githubusercontent.com/essential/Essential-0.2.0-win-x64.zip")
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes)
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }));

        var repo = new Essential.Core.Update.GitHubUpdateRepository("Aikidoooo/Essential-for-Windows", okClient);
        var checkRes = await repo.CheckForUpdateAsync("0.1.0");
        Assert.Equal(Essential.Core.Update.UpdateCheckStatus.UpdateAvailable, checkRes.Status);
        Assert.NotNull(checkRes.Release);
        Assert.Equal(zipSha256, checkRes.Release!.Sha256Digest);

        string updatesDir = Path.Combine(_tempDir, "upd_cache");
        string downloadedZip = await repo.DownloadPackageAsync(checkRes.Release, updatesDir);
        Assert.True(File.Exists(downloadedZip));

        string stagedRoot = Essential.Core.Update.WindowsSelfUpdateInstaller.StageZipUpdate(downloadedZip, Path.Combine(updatesDir, "staged"));
        Assert.True(File.Exists(Path.Combine(stagedRoot, "Essential.exe")));

        // 3. ZipSlip を含む不正 ZIP と SHA-256 改ざんを拒否する
        string evilZip = Path.Combine(_tempDir, "evil.zip");
        using (var fs = File.Create(evilZip))
        using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
        {
            var badEntry = zip.CreateEntry("../../outside.txt");
            using var bw = new BinaryWriter(badEntry.Open());
            byte[] badPayload = new byte[1500];
            Random.Shared.NextBytes(badPayload);
            bw.Write(badPayload);
        }
        Assert.Throws<InvalidOperationException>(() =>
            Essential.Core.Update.WindowsSelfUpdateInstaller.ValidateDownloadedPackage(evilZip, "evil.zip"));

        var tampered = checkRes.Release with { Sha256Digest = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.DownloadPackageAsync(tampered, updatesDir));

        // 4. 公式リポジトリ以外の指定を拒否する
        Assert.Throws<ArgumentException>(() =>
            new Essential.Core.Update.GitHubUpdateRepository("someone-else/forked-essential", okClient));

        // 5. アップデート時は 1,200 XP を重複なく配布する
        string xpRoot = Path.Combine(_tempDir, "upd_xp");
        var progressStore = new Essential.Core.Profile.AppProgressStore(xpRoot);
        Assert.False(progressStore.AwardSemanticAppUpdate("0.1.0", updatedInstallation: false));
        Assert.Equal(0, progressStore.LoadXp());

        Assert.True(progressStore.AwardSemanticAppUpdate("0.2.0"));
        Assert.Equal(1200, progressStore.LoadXp());

        // 同バージョン再起動時は重複配布しない
        Assert.False(progressStore.AwardSemanticAppUpdate("0.2.0"));
        Assert.Equal(1200, progressStore.LoadXp());
    }

    [Fact]
    public void ホーム残タスク抽出は未完了数とデイリー優先最大2件を返す()
    {
        var today = new DateOnly(2026, 12, 8);
        string todayKey = today.ToString("yyyy-MM-dd");
        var completedSet = new HashSet<string>(StringComparer.Ordinal) { todayKey };

        var tasks = new[]
        {
            new ScheduledTask("done", "完了済デイリー", "", today.ToDateTime(new TimeOnly(7, 0)), today.ToDateTime(new TimeOnly(8, 0)), Repeat: TaskRepeat.Daily, CompletedDates: completedSet),
            new ScheduledTask("none_early", "単発タスク", "", today.ToDateTime(new TimeOnly(8, 0)), today.ToDateTime(new TimeOnly(9, 0)), Repeat: TaskRepeat.None),
            new ScheduledTask("daily_b", "英語単語", "", today.ToDateTime(new TimeOnly(20, 0)), today.ToDateTime(new TimeOnly(21, 0)), Repeat: TaskRepeat.Daily),
            new ScheduledTask("daily_a", "朝の読書", "", today.ToDateTime(new TimeOnly(9, 0)), today.ToDateTime(new TimeOnly(10, 0)), Repeat: TaskRepeat.Daily),
            new ScheduledTask("weekly", "週次掃除", "", today.ToDateTime(new TimeOnly(11, 0)), today.ToDateTime(new TimeOnly(12, 0)), Repeat: TaskRepeat.Weekly)
        };

        var summary = TaskSchedule.SelectRemainingTasks(tasks, today, maxPreview: 2);
        Assert.Equal(4, summary.RemainingCount);
        Assert.Equal(2, summary.TopTasks.Count);
        Assert.Equal("daily_a", summary.TopTasks[0].Id);
        Assert.Equal("daily_b", summary.TopTasks[1].Id);
    }
}
