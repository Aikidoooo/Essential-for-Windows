using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Essential.Core.Features.Downloader;

public enum DownloadMediaType { Video, Audio, Image, Gif }
public enum VideoResolution { P480 = 480, P720 = 720, P1080 = 1080, P4K = 2160, P8K = 4320 }
public enum FrameRate { Fps30 = 30, Fps60 = 60, Fps120 = 120 }
public enum VideoFormat { Mp4, Avi, Mov, Mkv, Webm }
public enum AudioQuality { Low = 64, Standard = 128, High = 192, VeryHigh = 256, Maximum = 320 }
public enum AudioFormat { Mp3, Aac, Flac, Wav, Ogg }
public enum ImageQuality { Fhd = 1920, Wqhd = 2560, P4K = 3840, P8K = 7680 }
public enum ImageFormat { Jpeg, Png, Webm }

public sealed record ImageCandidate(
    string Id,
    string Url,
    int? Width,
    int? Height,
    string Label,
    IReadOnlyList<string>? AlternateUrls = null);

public sealed record DownloaderSelection(
    string Url,
    DownloadMediaType MediaType,
    VideoResolution VideoResolution = VideoResolution.P1080,
    FrameRate FrameRate = FrameRate.Fps60,
    VideoFormat VideoFormat = VideoFormat.Mp4,
    AudioQuality AudioQuality = AudioQuality.High,
    AudioFormat AudioFormat = AudioFormat.Mp3,
    ImageQuality ImageQuality = ImageQuality.P4K,
    ImageFormat ImageFormat = ImageFormat.Png,
    IReadOnlyList<ImageCandidate>? SelectedImages = null);

public sealed record DownloadProgressInfo(
    float? Progress,
    string Message,
    double? SpeedBytesPerSec = null,
    string? SpeedText = null,
    double? EtaSeconds = null);

public sealed record DownloadHeaderSnapshot(
    string Id,
    string Title,
    double Percent,
    string SpeedText,
    bool IsRunning,
    bool IsCompletedSuccessfully,
    double? EtaSeconds,
    double ElapsedSeconds,
    double SpeedBytesPerSec,
    long SequenceOrder);

/// <summary>
/// 公開URLの安全性検証（SSRF防止：ローカルIP・プライベートアドレス・認証情報付きURL・危険リダイレクトを拒否）。
/// </summary>
public static class PublicUrlPolicy
{
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string MobileAppUserAgent = "Mozilla/5.0 (Android) Essential/1.0";

    private static readonly HttpClient SafePublicHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private const int MaxRedirects = 5;

    public static async Task<byte[]> FetchPublicBytesAsync(
        string rawUrl,
        int maxBytes = 64 * 1024 * 1024,
        HttpClient? overrideClient = null,
        CancellationToken ct = default)
    {
        var (bytes, _) = await FetchPublicContentAsync(rawUrl, maxBytes, overrideClient, ct);
        return bytes;
    }

    /// <summary>
    /// 公開URLからバイト列とレスポンスの Content-Type メディア種別を安全に取得する。
    /// </summary>
    public static async Task<(byte[] Bytes, string? MediaType)> FetchPublicContentAsync(
        string rawUrl,
        int maxBytes = 64 * 1024 * 1024,
        HttpClient? overrideClient = null,
        CancellationToken ct = default)
    {
        var currentUri = await ValidatePublicHttpUriAsync(rawUrl, ct);
        var client = overrideClient ?? SafePublicHttpClient;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            ApplySiteHeaders(req, currentUri);
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            int code = (int)res.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && res.Headers.Location is { } loc)
            {
                if (hop == MaxRedirects) throw new InvalidOperationException("リダイレクト回数が上限を超えました。");
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                currentUri = await ValidatePublicHttpUriAsync(nextUri.AbsoluteUri, ct);
                continue;
            }

            res.EnsureSuccessStatusCode();
            if (res.Content.Headers.ContentLength is { } len && len > maxBytes)
            {
                throw new InvalidOperationException($"レスポンスサイズが上限 ({maxBytes / (1024 * 1024)} MB) を超えています。");
            }

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            byte[] buf = new byte[16384];
            int total = 0;
            int read;
            while ((read = await stream.ReadAsync(buf, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidOperationException($"レスポンスサイズが上限 ({maxBytes / (1024 * 1024)} MB) を超えています。");
                }
                ms.Write(buf, 0, read);
            }
            return (ms.ToArray(), res.Content.Headers.ContentType?.MediaType);
        }

        throw new InvalidOperationException("リダイレクト回数が上限を超えました。");
    }

    /// <summary>
    /// 画像候補の主URLおよび代替URL群を順番に試行して画像バイト列を取得する。
    /// </summary>
    public static async Task<byte[]> FetchCandidateBytesAsync(
        ImageCandidate candidate,
        int maxBytes = 64 * 1024 * 1024,
        HttpClient? overrideClient = null,
        CancellationToken ct = default)
    {
        var urls = new List<string> { candidate.Url };
        if (candidate.AlternateUrls is { Count: > 0 })
        {
            foreach (var alt in candidate.AlternateUrls)
            {
                if (!string.IsNullOrWhiteSpace(alt) && !urls.Contains(alt, StringComparer.Ordinal))
                {
                    urls.Add(alt);
                }
            }
        }

        Exception? lastError = null;
        foreach (var targetUrl in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await FetchPublicBytesAsync(targetUrl, maxBytes, overrideClient, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("画像の取得に失敗しました。");
    }

    private static void ApplySiteHeaders(HttpRequestMessage req, Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        bool isInstagramHost = host == "instagram.com" || host.EndsWith(".instagram.com", StringComparison.Ordinal) || host == "instagr.am";
        bool isInstagramCdn = host.Contains("cdninstagram.com", StringComparison.Ordinal) || host.Contains("fbcdn.net", StringComparison.Ordinal);
        bool isTikTokHost = host == "tiktok.com" || host.EndsWith(".tiktok.com", StringComparison.Ordinal) || host.Contains("tiktokcdn.com", StringComparison.Ordinal);
        bool isTwitterApiHost = host == "cdn.syndication.twimg.com";

        // DefaultRequestHeaders を使うと後続リクエストの User-Agent が連結されるため、ホスト別に単一ヘッダを明示設定する
        req.Headers.UserAgent.Clear();
        string ua = (isInstagramHost || isInstagramCdn || isTikTokHost || isTwitterApiHost)
            ? MobileAppUserAgent
            : BrowserUserAgent;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);

        if (isInstagramCdn)
        {
            req.Headers.Referrer = new Uri("https://www.instagram.com/");
        }
        else if (isTikTokHost)
        {
            req.Headers.Referrer = new Uri("https://www.tiktok.com/");
        }
        else if (isInstagramHost)
        {
            req.Headers.TryAddWithoutValidation("Accept-Language", "ja-JP,ja;q=0.9,en-US;q=0.8,en;q=0.7");
        }
    }

    public static async Task<string> FetchPublicStringAsync(
        string rawUrl,
        int maxBytes = 8 * 1024 * 1024,
        HttpClient? overrideClient = null,
        CancellationToken ct = default)
    {
        byte[] bytes = await FetchPublicBytesAsync(rawUrl, maxBytes, overrideClient, ct);
        return Encoding.UTF8.GetString(bytes);
    }

    public static bool IsSafeLiteralPublicUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(uri.Host)) return false;
        var hostLower = uri.Host.ToLowerInvariant();
        if (hostLower is "localhost" or "ip6-localhost" || hostLower.EndsWith(".local", StringComparison.Ordinal) || hostLower.EndsWith(".internal", StringComparison.Ordinal))
            return false;
        if (IPAddress.TryParse(uri.Host, out var ip))
        {
            try { EnsurePublicAddress(ip); } catch { return false; }
        }
        return true;
    }
    public static async Task<Uri> ValidatePublicHttpUriAsync(string rawUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new ArgumentException("URLを入力してください");
        }
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("有効なURL形式ではありません");
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("httpまたはhttpsのURLのみ対応しています");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("認証情報を含むURLは使用できません");
        }
        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException("ホスト名が不正です");
        }
        var hostLower = uri.Host.ToLowerInvariant();
        if (hostLower is "localhost" or "ip6-localhost" || hostLower.EndsWith(".local", StringComparison.Ordinal) || hostLower.EndsWith(".internal", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ローカルまたは内部ネットワークのURLは使用できません");
        }

        if (IPAddress.TryParse(uri.Host, out var literalIp))
        {
            EnsurePublicAddress(literalIp);
            return uri;
        }

        var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
        if (addresses.Length == 0)
        {
            throw new InvalidOperationException("ホストの名前解決に失敗しました");
        }
        foreach (var addr in addresses)
        {
            EnsurePublicAddress(addr);
        }
        return uri;
    }

    public static void EnsurePublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address))
        {
            throw new InvalidOperationException("ループバックアドレスへのアクセスは拒否されました");
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            bool isPrivate =
                bytes[0] == 10 ||
                bytes[0] == 127 ||
                bytes[0] == 0 ||
                (bytes[0] == 169 && bytes[1] == 254) ||
                (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168) ||
                (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) ||
                bytes[0] >= 224;
            if (isPrivate)
            {
                throw new InvalidOperationException("プライベートまたは予約済みIPアドレスにはアクセスできません");
            }
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            bool isUniqueLocal = (bytes[0] & 0xFE) == 0xFC; // fc00::/7 (ULA)
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || isUniqueLocal || address.Equals(IPAddress.IPv6None))
            {
                throw new InvalidOperationException("非公開IPv6アドレスへのアクセスは拒否されました");
            }
        }
    }
}

/// <summary>
/// サイト別リクエスト方針と yt-dlp オプション構築。
/// </summary>
public static partial class SiteDownloadPolicy
{
    public static bool IsYouTubeUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com") || host == "youtube-nocookie.com" || host.EndsWith(".youtube-nocookie.com");
    }

    public static bool IsTikTokUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return host == "tiktok.com" || host.EndsWith(".tiktok.com");
    }

    public static bool IsTwitterOrXUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return host is "x.com" or "twitter.com" or "mobile.twitter.com" or "fxtwitter.com" or "vxtwitter.com"
            || host.EndsWith(".x.com") || host.EndsWith(".twitter.com");
    }

    public static bool IsInstagramUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return host == "instagram.com" || host.EndsWith(".instagram.com") || host == "instagr.am";
    }

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? $"essential_{DateTime.Now:yyyyMMdd_HHmmss}" : cleaned;
    }

    /// <summary>
    /// 選択条件に応じた yt-dlp コマンド引数リストを生成する。
    /// Video は H.264 優先/再エンコード固定、Audio は 5形式、GIF は最高画質ソース取得を行う。
    /// </summary>
    public static List<string> BuildYtDlpArguments(
        DownloaderSelection selection,
        string outputTemplate,
        string? ffmpegLocation = null,
        bool youtubeAndroidClientFallback = false)
    {
        var args = new List<string>
        {
            "--no-playlist",
            "--no-part",
            "--no-keep-video",
            "--no-mtime",
            "--newline",
            "--progress",
            "-o", outputTemplate,
        };

        if (!string.IsNullOrWhiteSpace(ffmpegLocation))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegLocation);
        }

        if (Uri.TryCreate(selection.Url, UriKind.Absolute, out var uri))
        {
            if (IsYouTubeUrl(uri) && youtubeAndroidClientFallback)
            {
                args.Add("--extractor-args");
                args.Add("youtube:player_client=android");
            }
            else if (IsTikTokUrl(uri))
            {
                args.Add("--extractor-args");
                args.Add("tiktok:api_hostname=api16-normal-c-useast1a.tiktokv.com");
            }
        }

        if (selection.MediaType == DownloadMediaType.Video)
        {
            int maxH = (int)selection.VideoResolution;
            string ext = selection.VideoFormat.ToString().ToLowerInvariant();
            string formatSelector = Uri.TryCreate(selection.Url, UriKind.Absolute, out var u) && IsTwitterOrXUrl(u)
                ? $"bestvideo[vcodec^=avc1][protocol=https][height<={maxH}][fps<=60]+bestaudio[ext=m4a]/best[ext=mp4][protocol=https][height<={maxH}][fps<=60]/best[height<={maxH}]/best"
                : $"bestvideo[vcodec^=avc1][height<={maxH}][fps<=60]+bestaudio/bestvideo[height<={maxH}][fps<=60]+bestaudio/best[height<={maxH}]/best";

            args.Add("-f");
            args.Add(formatSelector);
            args.Add("-S");
            args.Add($"vcodec:h264,res:{maxH},fps:60");
            args.Add("--merge-output-format");
            args.Add(ext);
            args.Add("--recode-video");
            args.Add(ext);
            if (ext is "mp4" or "mov" or "mkv" or "avi")
            {
                args.Add("--postprocessor-args");
                args.Add("VideoConvertor:-c:v libx264 -r 60 -pix_fmt yuv420p");
            }
        }
        else if (selection.MediaType == DownloadMediaType.Audio)
        {
            string ytDlpFmt = selection.AudioFormat == AudioFormat.Ogg
                ? "vorbis"
                : selection.AudioFormat.ToString().ToLowerInvariant();
            args.Add("-x");
            args.Add("--audio-format");
            args.Add(ytDlpFmt);
            args.Add("--audio-quality");
            args.Add($"{(int)selection.AudioQuality}K");
        }
        else if (selection.MediaType == DownloadMediaType.Gif)
        {
            // GIF は最高画質ソースを取得し後段 FFmpeg パレット最適化へ渡す
            args.Add("-f");
            args.Add("bestvideo*+bestaudio/best");
            args.Add("--merge-output-format");
            args.Add("mkv");
        }

        args.Add("--");
        args.Add(selection.Url);
        return args;
    }

    public static string ClassifyError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "ダウンロードに失敗しました。URLと通信状態を確認してください。";
        if (stderr.Contains("403", StringComparison.OrdinalIgnoreCase) || stderr.Contains("Sign in", StringComparison.OrdinalIgnoreCase))
            return "アクセスが拒否されました（ログイン必須または地域制限の公開外コンテンツの可能性があります）。";
        if (stderr.Contains("404", StringComparison.OrdinalIgnoreCase) || stderr.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return "指定されたURLのコンテンツが見つかりません。";
        if (stderr.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
            return "このURL形式は未対応です。";
        return "メディアの取得に失敗しました。時間を置いて再試行してください。";
    }
}

/// <summary>
/// 公開 Web ページ HTML や SNS 埋め込みメタデータから画像候補を抽出する。
/// </summary>
public static partial class ImageDiscovery
{
    private const int MaxCandidates = 40;
    private const int MaxJsonDepth = 48;

    [GeneratedRegex(@"https?://[^\s""'<>\\]+?\.(?:jpg|jpeg|png|webp|gif)(?:\?[^\s""'<>\\]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex DirectImageUrlRegex();

    [GeneratedRegex(@"^/(?:[^/]+/)?(?:p|reel|reels|tv)/([A-Za-z0-9_-]+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex InstagramShortcodeRegex();

    [GeneratedRegex(@"/status(?:es)?/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TwitterStatusIdRegex();

    [GeneratedRegex(@"""contextJSON""\s*:\s*""((?:\\.|[^""\\])*)""", RegexOptions.CultureInvariant)]
    private static partial Regex ContextJsonStringRegex();

    private static readonly string[] IgnoredAssetHosts =
    [
        "static.cdninstagram.com",
        "abs.twimg.com",
        "abs-0.twimg.com",
        "sf16-website-login.neutral.ttwstatic.com"
    ];

    private static readonly string[] IgnoredAssetMarkers =
    [
        "/rsrc.php",
        "favicon",
        "apple-touch-icon",
        "mask-icon",
        "android-chrome-",
        "mstile-",
        "/sprite",
        "sprite.",
        "/icons/",
        "/emoji/",
        "app_icon",
        "app-icon",
        "brand-logo",
        "site-logo",
        "/assets/logo",
        "/images/logo",
        "blank.gif",
        "spacer.gif",
        "1x1.",
        "t51.2885-19"
    ];

    /// <summary>
    /// 公開 Web ページや SNS URL（Instagram / X / TikTok 等）から保存可能な画像候補を抽出する。
    /// アプリアイコン・スプライト・UI スクリプト資産を除外して本文メディアを優先抽出する。
    /// </summary>
    public static async Task<IReadOnlyList<ImageCandidate>> DiscoverImagesAsync(string rawUrl, HttpClient? httpClient = null, CancellationToken ct = default)
    {
        var uri = await PublicUrlPolicy.ValidatePublicHttpUriAsync(rawUrl, ct);

        if (SiteDownloadPolicy.IsInstagramUrl(uri))
        {
            var instagramItems = await DiscoverInstagramImagesAsync(uri, httpClient, ct);
            if (instagramItems.Count > 0) return instagramItems;
        }
        else if (SiteDownloadPolicy.IsTwitterOrXUrl(uri))
        {
            var twitterItems = await DiscoverTwitterImagesAsync(uri, httpClient, ct);
            if (twitterItems.Count > 0) return twitterItems;
        }
        else if (SiteDownloadPolicy.IsTikTokUrl(uri))
        {
            var tikTokItems = await DiscoverTikTokImagesAsync(uri, httpClient, ct);
            if (tikTokItems.Count > 0) return tikTokItems;
        }

        if (IsDirectImageExtension(uri.AbsolutePath))
        {
            return [new ImageCandidate("img_1", uri.AbsoluteUri, null, null, "直接画像URL")];
        }

        var (bytes, mediaType) = await PublicUrlPolicy.FetchPublicContentAsync(uri.AbsoluteUri, 8 * 1024 * 1024, httpClient, ct);
        if (!string.IsNullOrWhiteSpace(mediaType) &&
            mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase))
        {
            return [new ImageCandidate("img_1", uri.AbsoluteUri, null, null, "直接画像")];
        }

        var html = Encoding.UTF8.GetString(bytes);
        var htmlItems = ParseHtmlImages(html, uri);
        if (htmlItems.Count > 0) return htmlItems;

        if (httpClient is null)
        {
            var ytDlpItems = await TryDiscoverWithYtDlpAsync(uri.AbsoluteUri, ct);
            if (ytDlpItems.Count > 0) return ytDlpItems;
        }

        return [];
    }

    private static async Task<IReadOnlyList<ImageCandidate>> DiscoverInstagramImagesAsync(Uri uri, HttpClient? httpClient, CancellationToken ct)
    {
        var match = InstagramShortcodeRegex().Match(uri.AbsolutePath);
        if (match.Success)
        {
            string shortcode = match.Groups[1].Value;
            string embedUrl = $"https://www.instagram.com/p/{shortcode}/embed/captioned/";
            try
            {
                string embedHtml = await PublicUrlPolicy.FetchPublicStringAsync(embedUrl, 8 * 1024 * 1024, httpClient, ct);
                var extracted = ParseInstagramEmbedHtml(embedHtml, shortcode, new Uri(embedUrl));
                if (extracted.Count > 0) return extracted;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 埋め込みエンドポイント取得失敗時は通常ページや yt-dlp フォールバックへ継続
            }

            if (httpClient is null)
            {
                string cleanPostUrl = $"https://www.instagram.com/p/{shortcode}/";
                var ytItems = await TryDiscoverWithYtDlpAsync(cleanPostUrl, ct);
                if (ytItems.Count > 0) return ytItems;
            }
            return [];
        }

        try
        {
            string html = await PublicUrlPolicy.FetchPublicStringAsync(uri.AbsoluteUri, 8 * 1024 * 1024, httpClient, ct);
            var extracted = ParseInstagramEmbedHtml(html, "", uri);
            if (extracted.Count > 0) return extracted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        if (httpClient is null)
        {
            return await TryDiscoverWithYtDlpAsync(uri.AbsoluteUri, ct);
        }
        return [];
    }

    /// <summary>
    /// Instagram の embed/captioned HTML から投稿画像（単体/カルーセル）を抽出する。
    /// </summary>
    public static IReadOnlyList<ImageCandidate> ParseInstagramEmbedHtml(string html, string shortcode, Uri? baseUri = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var candidates = new List<ImageCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddMediaNode(JsonElement mediaNode)
        {
            var urlsWithSize = CollectInstagramMediaUrls(mediaNode);
            if (urlsWithSize.Count == 0) return;

            var primary = urlsWithSize[0];
            if (!seen.Add(primary.Url)) return;

            var alternates = urlsWithSize.Skip(1).Select(x => x.Url).Distinct(StringComparer.Ordinal).ToList();
            candidates.Add(new ImageCandidate(
                $"ig_{candidates.Count + 1}",
                primary.Url,
                primary.Width,
                primary.Height,
                $"Instagram 写真 {candidates.Count + 1}",
                alternates.Count > 0 ? alternates : null));
        }

        void ProcessJsonRoot(JsonElement root)
        {
            var matchedNode = !string.IsNullOrWhiteSpace(shortcode)
                ? FindInstagramMediaNode(root, shortcode, 0)
                : FindFirstInstagramMediaNode(root, 0);

            if (matchedNode is not { } media) return;

            if (media.TryGetProperty("edge_sidecar_to_children", out var sidecar) &&
                sidecar.ValueKind == JsonValueKind.Object &&
                sidecar.TryGetProperty("edges", out var edges) &&
                edges.ValueKind == JsonValueKind.Array)
            {
                foreach (var edge in edges.EnumerateArray())
                {
                    if (edge.ValueKind == JsonValueKind.Object &&
                        edge.TryGetProperty("node", out var childNode) &&
                        childNode.ValueKind == JsonValueKind.Object)
                    {
                        AddMediaNode(childNode);
                    }
                }
            }

            if (candidates.Count == 0)
            {
                AddMediaNode(media);
            }
        }

        foreach (var script in doc.DocumentNode.SelectNodes("//script") ?? Enumerable.Empty<HtmlNode>())
        {
            string scriptText = script.InnerText;
            if (string.IsNullOrWhiteSpace(scriptText)) continue;

            string scriptType = script.GetAttributeValue("type", "");
            if (scriptType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var jsonDoc = JsonDocument.Parse(scriptText);
                    ProcessJsonRoot(jsonDoc.RootElement);
                    if (candidates.Count > 0) return candidates;
                }
                catch
                {
                }
            }

            foreach (Match m in ContextJsonStringRegex().Matches(scriptText))
            {
                try
                {
                    string? unescaped = JsonSerializer.Deserialize<string>($"\"{m.Groups[1].Value}\"");
                    if (string.IsNullOrWhiteSpace(unescaped)) continue;
                    using var jsonDoc = JsonDocument.Parse(unescaped);
                    ProcessJsonRoot(jsonDoc.RootElement);
                    if (candidates.Count > 0) return candidates;
                }
                catch
                {
                }
            }
        }

        // JSON に埋め込まれていない旧形式/簡易 embed 向けに EmbeddedMediaImage 等を抽出（アイコン・プロフィール画像は除外）
        var resolveBase = baseUri ?? new Uri("https://www.instagram.com/");
        foreach (var img in doc.DocumentNode.SelectNodes("//img") ?? Enumerable.Empty<HtmlNode>())
        {
            string cls = img.GetAttributeValue("class", "");
            string rawSrc = img.GetAttributeValue("data-src", "") is { Length: > 0 } ds
                ? ds
                : img.GetAttributeValue("src", "");
            rawSrc = HtmlEntity.DeEntitize(rawSrc).Trim();
            if (string.IsNullOrWhiteSpace(rawSrc)) continue;
            if (!Uri.TryCreate(resolveBase, rawSrc, out var resolved)) continue;
            if (!IsSafeCandidateImageUri(resolved, img)) continue;

            bool isEmbedPhoto = cls.Contains("EmbeddedMediaImage", StringComparison.OrdinalIgnoreCase)
                || resolved.Host.Contains("cdninstagram.com", StringComparison.OrdinalIgnoreCase)
                || resolved.Host.Contains("fbcdn.net", StringComparison.OrdinalIgnoreCase);
            if (!isEmbedPhoto) continue;
            if (!seen.Add(resolved.AbsoluteUri)) continue;

            candidates.Add(new ImageCandidate(
                $"ig_{candidates.Count + 1}",
                resolved.AbsoluteUri,
                ParseOptionalDimension(img.GetAttributeValue("width", "")),
                ParseOptionalDimension(img.GetAttributeValue("height", "")),
                $"Instagram 画像 {candidates.Count + 1}"));
            if (candidates.Count >= MaxCandidates) break;
        }

        return candidates;
    }

    private static JsonElement? FindInstagramMediaNode(JsonElement element, string targetShortcode, int depth)
    {
        if (depth > MaxJsonDepth) return null;

        if (element.ValueKind == JsonValueKind.Object)
        {
            string? sc = null;
            if (element.TryGetProperty("shortcode", out var scProp) && scProp.ValueKind == JsonValueKind.String)
                sc = scProp.GetString();
            else if (element.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String)
                sc = codeProp.GetString();

            bool hasMedia = element.TryGetProperty("display_url", out _)
                || element.TryGetProperty("display_resources", out _)
                || element.TryGetProperty("edge_sidecar_to_children", out _);

            if (hasMedia && string.Equals(sc, targetShortcode, StringComparison.Ordinal))
            {
                return element;
            }

            foreach (var prop in element.EnumerateObject())
            {
                var found = FindInstagramMediaNode(prop.Value, targetShortcode, depth + 1);
                if (found is not null) return found;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindInstagramMediaNode(item, targetShortcode, depth + 1);
                if (found is not null) return found;
            }
        }

        return null;
    }

    private static JsonElement? FindFirstInstagramMediaNode(JsonElement element, int depth)
    {
        if (depth > MaxJsonDepth) return null;

        if (element.ValueKind == JsonValueKind.Object)
        {
            bool hasMedia = element.TryGetProperty("display_url", out _)
                || element.TryGetProperty("edge_sidecar_to_children", out _);
            if (hasMedia) return element;

            foreach (var prop in element.EnumerateObject())
            {
                var found = FindFirstInstagramMediaNode(prop.Value, depth + 1);
                if (found is not null) return found;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindFirstInstagramMediaNode(item, depth + 1);
                if (found is not null) return found;
            }
        }

        return null;
    }

    private static List<(string Url, int? Width, int? Height)> CollectInstagramMediaUrls(JsonElement node)
    {
        var results = new List<(string Url, int? Width, int? Height)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void TryAdd(string? raw, int? w, int? h)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u)) return;
            if (u.Scheme != Uri.UriSchemeHttps) return;
            if (!IsSafeCandidateImageUri(u, null)) return;
            if (seen.Add(u.AbsoluteUri)) results.Add((u.AbsoluteUri, w, h));
        }

        if (node.TryGetProperty("display_resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            var ranked = new List<(string? Src, int? W, int? H, long Pixels)>();
            foreach (var res in resources.EnumerateArray())
            {
                if (res.ValueKind != JsonValueKind.Object) continue;
                string? src = res.TryGetProperty("src", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() : null;
                int? w = res.TryGetProperty("config_width", out var wProp) && wProp.TryGetInt32(out var wv) ? wv : null;
                int? h = res.TryGetProperty("config_height", out var hProp) && hProp.TryGetInt32(out var hv) ? hv : null;
                long pixels = (long)(w ?? 0) * (h ?? 0);
                ranked.Add((src, w, h, pixels));
            }
            foreach (var item in ranked.OrderByDescending(x => x.Pixels))
            {
                TryAdd(item.Src, item.W, item.H);
            }
        }

        if (node.TryGetProperty("display_url", out var displayUrl) && displayUrl.ValueKind == JsonValueKind.String)
        {
            int? w = null;
            int? h = null;
            if (node.TryGetProperty("dimensions", out var dims) && dims.ValueKind == JsonValueKind.Object)
            {
                if (dims.TryGetProperty("width", out var dw) && dw.TryGetInt32(out var dwv)) w = dwv;
                if (dims.TryGetProperty("height", out var dh) && dh.TryGetInt32(out var dhv)) h = dhv;
            }
            TryAdd(displayUrl.GetString(), w, h);
        }

        return results;
    }

    private static async Task<IReadOnlyList<ImageCandidate>> DiscoverTwitterImagesAsync(Uri uri, HttpClient? httpClient, CancellationToken ct)
    {
        var match = TwitterStatusIdRegex().Match(uri.AbsolutePath);
        if (match.Success)
        {
            string tweetId = match.Groups[1].Value;
            string apiUrl = $"https://cdn.syndication.twimg.com/tweet-result?id={tweetId}&lang=ja&token=0";
            try
            {
                string json = await PublicUrlPolicy.FetchPublicStringAsync(apiUrl, 4 * 1024 * 1024, httpClient, ct);
                var parsed = ParseTwitterJson(json);
                if (parsed.Count > 0) return parsed;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        if (httpClient is null)
        {
            return await TryDiscoverWithYtDlpAsync(uri.AbsoluteUri, ct);
        }
        return [];
    }

    /// <summary>
    /// X / Twitter syndication API レスポンス JSON から投稿画像URLを抽出する。
    /// </summary>
    public static IReadOnlyList<ImageCandidate> ParseTwitterJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var candidates = new List<ImageCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddTwitterImage(string? rawUrl, int? w, int? h)
            {
                if (string.IsNullOrWhiteSpace(rawUrl)) return;
                if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var u)) return;
                string normalized = RewriteTwitterOrigUrl(u);
                if (!Uri.TryCreate(normalized, UriKind.Absolute, out var safeUri)) return;
                if (!IsSafeCandidateImageUri(safeUri, null)) return;
                if (!seen.Add(safeUri.AbsoluteUri)) return;

                var alternates = !string.Equals(safeUri.AbsoluteUri, u.AbsoluteUri, StringComparison.Ordinal)
                    ? new[] { u.AbsoluteUri }
                    : null;
                candidates.Add(new ImageCandidate(
                    $"x_{candidates.Count + 1}",
                    safeUri.AbsoluteUri,
                    w,
                    h,
                    $"X 画像 {candidates.Count + 1}",
                    alternates));
            }

            if (root.TryGetProperty("mediaDetails", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in details.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? url = item.TryGetProperty("media_url_https", out var mu) && mu.ValueKind == JsonValueKind.String
                        ? mu.GetString()
                        : null;
                    int? w = null;
                    int? h = null;
                    if (item.TryGetProperty("original_info", out var orig) && orig.ValueKind == JsonValueKind.Object)
                    {
                        if (orig.TryGetProperty("width", out var ow) && ow.TryGetInt32(out var owv)) w = owv;
                        if (orig.TryGetProperty("height", out var oh) && oh.TryGetInt32(out var ohv)) h = ohv;
                    }
                    TryAddTwitterImage(url, w, h);
                }
            }

            if (root.TryGetProperty("photos", out var photos) && photos.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in photos.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? url = item.TryGetProperty("url", out var pu) && pu.ValueKind == JsonValueKind.String ? pu.GetString() : null;
                    int? w = item.TryGetProperty("width", out var pw) && pw.TryGetInt32(out var pwv) ? pwv : null;
                    int? h = item.TryGetProperty("height", out var ph) && ph.TryGetInt32(out var phv) ? phv : null;
                    TryAddTwitterImage(url, w, h);
                }
            }

            return candidates;
        }
        catch
        {
            return [];
        }
    }

    private static string RewriteTwitterOrigUrl(Uri uri)
    {
        if (!uri.Host.Equals("pbs.twimg.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri;
        }
        var builder = new UriBuilder(uri);
        var query = builder.Query.TrimStart('?');
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        pairs.Add("name=orig");
        builder.Query = string.Join("&", pairs);
        return builder.Uri.AbsoluteUri;
    }

    private static async Task<IReadOnlyList<ImageCandidate>> DiscoverTikTokImagesAsync(Uri uri, HttpClient? httpClient, CancellationToken ct)
    {
        try
        {
            string html = await PublicUrlPolicy.FetchPublicStringAsync(uri.AbsoluteUri, 8 * 1024 * 1024, httpClient, ct);
            var parsed = ParseTikTokHtml(html);
            if (parsed.Count > 0) return parsed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        if (httpClient is null)
        {
            return await TryDiscoverWithYtDlpAsync(uri.AbsoluteUri, ct);
        }
        return [];
    }

    /// <summary>
    /// TikTok ページの __UNIVERSAL_DATA_FOR_REHYDRATION__ から写真投稿・サムネイルを抽出する。
    /// </summary>
    public static IReadOnlyList<ImageCandidate> ParseTikTokHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var scriptNode = doc.DocumentNode.SelectSingleNode("//script[@id='__UNIVERSAL_DATA_FOR_REHYDRATION__']");
        if (scriptNode is null || string.IsNullOrWhiteSpace(scriptNode.InnerText)) return [];

        try
        {
            using var jsonDoc = JsonDocument.Parse(scriptNode.InnerText);
            if (!jsonDoc.RootElement.TryGetProperty("__DEFAULT_SCOPE__", out var scope) || scope.ValueKind != JsonValueKind.Object)
                return [];

            JsonElement detail = default;
            if (!scope.TryGetProperty("webapp.reflow.video.detail", out detail) &&
                !scope.TryGetProperty("webapp.video-detail", out detail))
                return [];

            if (!detail.TryGetProperty("itemInfo", out var itemInfo) ||
                !itemInfo.TryGetProperty("itemStruct", out var itemStruct))
                return [];

            var candidates = new List<ImageCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (itemStruct.TryGetProperty("imagePost", out var imagePost) &&
                imagePost.TryGetProperty("images", out var images) &&
                images.ValueKind == JsonValueKind.Array)
            {
                foreach (var imgObj in images.EnumerateArray())
                {
                    if (!imgObj.TryGetProperty("imageURL", out var imageUrlObj) ||
                        !imageUrlObj.TryGetProperty("urlList", out var urlList) ||
                        urlList.ValueKind != JsonValueKind.Array) continue;

                    var validUrls = new List<string>();
                    foreach (var uElem in urlList.EnumerateArray())
                    {
                        string? raw = uElem.GetString();
                        if (Uri.TryCreate(raw, UriKind.Absolute, out var u) && IsSafeCandidateImageUri(u, null))
                        {
                            validUrls.Add(u.AbsoluteUri);
                        }
                    }
                    if (validUrls.Count == 0 || !seen.Add(validUrls[0])) continue;
                    candidates.Add(new ImageCandidate(
                        $"tt_{candidates.Count + 1}",
                        validUrls[0],
                        null,
                        null,
                        $"TikTok 画像 {candidates.Count + 1}",
                        validUrls.Count > 1 ? validUrls.Skip(1).ToList() : null));
                }
            }

            if (candidates.Count == 0 && itemStruct.TryGetProperty("video", out var videoObj))
            {
                foreach (var propName in new[] { "originCover", "cover", "dynamicCover" })
                {
                    if (videoObj.TryGetProperty(propName, out var coverProp) && coverProp.ValueKind == JsonValueKind.String)
                    {
                        string? raw = coverProp.GetString();
                        if (Uri.TryCreate(raw, UriKind.Absolute, out var u) && IsSafeCandidateImageUri(u, null) && seen.Add(u.AbsoluteUri))
                        {
                            candidates.Add(new ImageCandidate($"tt_{candidates.Count + 1}", u.AbsoluteUri, null, null, "TikTok サムネイル"));
                            break;
                        }
                    }
                }
            }

            return candidates;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 一般 HTML ページから OGP メタ画像・&lt;picture&gt;/&lt;img&gt; を抽出し、UIアイコンやスクリプト内文字列を除外する。
    /// </summary>
    public static IReadOnlyList<ImageCandidate> ParseHtmlImages(string html, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var candidates = new List<ImageCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string rawUrl, string label, HtmlNode? imgNode = null)
        {
            if (candidates.Count >= MaxCandidates) return;
            string decoded = HtmlEntity.DeEntitize(rawUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(decoded) || decoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
            if (!Uri.TryCreate(baseUri, decoded, out var resolved)) return;
            if (!IsSafeCandidateImageUri(resolved, imgNode)) return;
            if (!seen.Add(resolved.AbsoluteUri)) return;

            candidates.Add(new ImageCandidate(
                $"img_{candidates.Count + 1}",
                resolved.AbsoluteUri,
                ParseOptionalDimension(imgNode?.GetAttributeValue("width", "")),
                ParseOptionalDimension(imgNode?.GetAttributeValue("height", "")),
                label));
        }

        foreach (var img in doc.DocumentNode.SelectNodes("//img") ?? Enumerable.Empty<HtmlNode>())
        {
            string? bestSrcSet = PickBestSrcSetUrl(img.GetAttributeValue("data-srcset", ""))
                ?? PickBestSrcSetUrl(img.GetAttributeValue("srcset", ""));
            string src = bestSrcSet
                ?? FirstNonEmpty(
                    img.GetAttributeValue("data-original", ""),
                    img.GetAttributeValue("data-lazy-src", ""),
                    img.GetAttributeValue("data-src", ""),
                    img.GetAttributeValue("src", ""));
            string alt = HtmlEntity.DeEntitize(img.GetAttributeValue("alt", "")).Trim();
            AddCandidate(src, string.IsNullOrWhiteSpace(alt) ? $"画像 {candidates.Count + 1}" : alt, img);
        }

        foreach (var source in doc.DocumentNode.SelectNodes("//picture/source[@srcset or @data-srcset]") ?? Enumerable.Empty<HtmlNode>())
        {
            string? best = PickBestSrcSetUrl(source.GetAttributeValue("data-srcset", ""))
                ?? PickBestSrcSetUrl(source.GetAttributeValue("srcset", ""));
            if (!string.IsNullOrWhiteSpace(best))
            {
                AddCandidate(best, $"画像 {candidates.Count + 1}");
            }
        }

        foreach (var meta in doc.DocumentNode.SelectNodes("//meta[@property or @name]") ?? Enumerable.Empty<HtmlNode>())
        {
            var prop = (meta.GetAttributeValue("property", "") + " " + meta.GetAttributeValue("name", "")).Trim();
            if (prop.Equals("og:image", StringComparison.OrdinalIgnoreCase) ||
                prop.Equals("og:image:secure_url", StringComparison.OrdinalIgnoreCase) ||
                prop.Equals("twitter:image", StringComparison.OrdinalIgnoreCase) ||
                prop.Equals("twitter:image:src", StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(meta.GetAttributeValue("content", ""), "OGP画像");
            }
        }

        // 構造化タグから見つからない場合のみ、script/style を除いた本文から直接画像URLを検出する
        if (candidates.Count == 0)
        {
            foreach (var noise in (doc.DocumentNode.SelectNodes("//script|//style|//noscript|//svg") ?? Enumerable.Empty<HtmlNode>()).ToList())
            {
                noise.Remove();
            }
            string visibleMarkup = doc.DocumentNode.OuterHtml;
            foreach (Match match in DirectImageUrlRegex().Matches(visibleMarkup))
            {
                AddCandidate(match.Value, $"検出画像 {candidates.Count + 1}");
                if (candidates.Count >= MaxCandidates) break;
            }
        }

        return candidates;
    }

    private static async Task<IReadOnlyList<ImageCandidate>> TryDiscoverWithYtDlpAsync(string targetUrl, CancellationToken ct)
    {
        string? ytDlp = YtDlpDownloadEngine.FindExecutable("yt-dlp.exe");
        if (ytDlp is null) return [];

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        var psi = new ProcessStartInfo(ytDlp)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--dump-single-json");
        psi.ArgumentList.Add("--skip-download");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(targetUrl);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return [];
            using var reg = timeoutCts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

            using var jsonDoc = JsonDocument.Parse(stdout);
            var candidates = new List<ImageCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectFromEntry(JsonElement entry)
            {
                var urls = new List<(string Url, int? W, int? H, long Pixels)>();
                if (entry.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var th in thumbs.EnumerateArray())
                    {
                        if (th.ValueKind != JsonValueKind.Object) continue;
                        string? raw = th.TryGetProperty("url", out var uProp) && uProp.ValueKind == JsonValueKind.String ? uProp.GetString() : null;
                        int? w = th.TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out var wv) ? wv : null;
                        int? h = th.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var hv) ? hv : null;
                        if (Uri.TryCreate(raw, UriKind.Absolute, out var u) && IsSafeCandidateImageUri(u, null))
                        {
                            urls.Add((u.AbsoluteUri, w, h, (long)(w ?? 0) * (h ?? 0)));
                        }
                    }
                }
                if (entry.TryGetProperty("thumbnail", out var singleThumb) && singleThumb.ValueKind == JsonValueKind.String)
                {
                    string? raw = singleThumb.GetString();
                    if (Uri.TryCreate(raw, UriKind.Absolute, out var u) && IsSafeCandidateImageUri(u, null))
                    {
                        urls.Add((u.AbsoluteUri, null, null, 0));
                    }
                }

                var ordered = urls.OrderByDescending(x => x.Pixels).ToList();
                if (ordered.Count == 0) return;
                if (!seen.Add(ordered[0].Url)) return;
                var alts = ordered.Skip(1).Select(x => x.Url).Distinct(StringComparer.Ordinal).ToList();
                candidates.Add(new ImageCandidate(
                    $"yt_{candidates.Count + 1}",
                    ordered[0].Url,
                    ordered[0].W,
                    ordered[0].H,
                    $"メディア画像 {candidates.Count + 1}",
                    alts.Count > 0 ? alts : null));
            }

            if (jsonDoc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object) CollectFromEntry(entry);
                    if (candidates.Count >= MaxCandidates) break;
                }
            }
            if (candidates.Count == 0)
            {
                CollectFromEntry(jsonDoc.RootElement);
            }
            return candidates;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private static bool IsSafeCandidateImageUri(Uri resolved, HtmlNode? imgNode)
    {
        if (!PublicUrlPolicy.IsSafeLiteralPublicUri(resolved)) return false;

        string host = resolved.Host.ToLowerInvariant();
        if (IgnoredAssetHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal)))
        {
            return false;
        }

        string absLower = resolved.AbsoluteUri.ToLowerInvariant();
        if (IgnoredAssetMarkers.Any(m => absLower.Contains(m, StringComparison.Ordinal)))
        {
            return false;
        }

        if (absLower.EndsWith(".svg", StringComparison.Ordinal) || absLower.Contains(".svg?", StringComparison.Ordinal))
        {
            return false;
        }

        if (imgNode is not null)
        {
            if (imgNode.GetAttributeValue("aria-hidden", "").Equals("true", StringComparison.OrdinalIgnoreCase) ||
                imgNode.GetAttributeValue("role", "").Equals("presentation", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            int? w = ParseOptionalDimension(imgNode.GetAttributeValue("width", ""));
            int? h = ParseOptionalDimension(imgNode.GetAttributeValue("height", ""));
            if ((w is > 0 and < 48) || (h is > 0 and < 48))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDirectImageExtension(string path)
    {
        return path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ParseOptionalDimension(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string digits = value.Trim().TrimEnd('p', 'x', 'P', 'X');
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }

    private static string? PickBestSrcSetUrl(string? srcSet)
    {
        if (string.IsNullOrWhiteSpace(srcSet)) return null;
        string decoded = HtmlEntity.DeEntitize(srcSet);
        string? bestUrl = null;
        double bestScore = -1;

        foreach (var entry in decoded.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            string url = parts[0];
            double score = 1;
            if (parts.Length >= 2)
            {
                string desc = parts[1].Trim().ToLowerInvariant();
                if (desc.EndsWith('w') && double.TryParse(desc[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
                    score = w;
                else if (desc.EndsWith('x') && double.TryParse(desc[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    score = d * 1000;
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = url;
            }
        }
        return bestUrl;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }
        return "";
    }
}

/// <summary>
/// 同時ダウンロード数（最大 6 件）を排他的に管理する軽量スレッドセーフ制御器。
/// </summary>
public sealed class ConcurrentDownloadLimiter
{
    private readonly object _gate = new();
    private int _activeCount;

    public ConcurrentDownloadLimiter(int maxConcurrent = YtDlpDownloadEngine.MaxConcurrentDownloads)
    {
        if (maxConcurrent <= 0) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        MaxConcurrent = maxConcurrent;
    }

    public int MaxConcurrent { get; }

    public int ActiveCount
    {
        get { lock (_gate) return _activeCount; }
    }

    public int RemainingSlots
    {
        get { lock (_gate) return Math.Max(0, MaxConcurrent - _activeCount); }
    }

    public bool TryAcquire(int count = 1)
    {
        if (count <= 0) return false;
        lock (_gate)
        {
            if (_activeCount + count > MaxConcurrent) return false;
            _activeCount += count;
            return true;
        }
    }

    public void Release(int count = 1)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            _activeCount = Math.Max(0, _activeCount - count);
        }
    }
}

/// <summary>
/// yt-dlp.exe と ffmpeg.exe を呼び出して動画・音声・画像・GIF をダウンロードするエンジン。
/// </summary>
public sealed class YtDlpDownloadEngine
{
    /// <summary>
    /// 同時実行可能なダウンロード作業の最大数。
    /// </summary>
    public const int MaxConcurrentDownloads = 6;

    private static readonly object DestinationLock = new();
    private static readonly Regex ProgressPercentRegex = new(@"\[download\]\s+(\d+(?:\.\d+)?)%", RegexOptions.Compiled);
    private static readonly Regex ProgressSpeedRegex = new(@"\bat\s+(?:~\s*)?(\d+(?:\.\d+)?)\s*(KiB|MiB|GiB|KB|MB|GB|B)/s", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ProgressEtaRegex = new(@"\bETA\s+(?:(\d+):)?(\d{1,2}):(\d{2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// yt-dlp 標準出力の進捗行から割合・ダウンロード速度・残り時間（秒）を抽出する。
    /// </summary>
    public static DownloadProgressInfo? ParseYtDlpProgressLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        float? ratio = null;
        var pm = ProgressPercentRegex.Match(line);
        if (pm.Success && float.TryParse(pm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
        {
            ratio = Math.Clamp(pct / 100f, 0f, 0.94f);
        }

        double? speedBps = null;
        string? speedText = null;
        var sm = ProgressSpeedRegex.Match(line);
        if (sm.Success && double.TryParse(sm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv))
        {
            string unit = sm.Groups[2].Value;
            double mult = unit.ToLowerInvariant() switch
            {
                "kib" => 1024d,
                "kb" => 1000d,
                "mib" => 1024d * 1024d,
                "mb" => 1000d * 1000d,
                "gib" => 1024d * 1024d * 1024d,
                "gb" => 1000d * 1000d * 1000d,
                _ => 1d
            };
            speedBps = sv * mult;
            speedText = $"{sv.ToString(sv >= 100 ? "F0" : "F2", CultureInfo.InvariantCulture)} {unit}/s";
        }

        double? etaSec = null;
        var em = ProgressEtaRegex.Match(line);
        if (em.Success &&
            int.TryParse(em.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins) &&
            int.TryParse(em.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs))
        {
            int hours = em.Groups[1].Success && int.TryParse(em.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : 0;
            etaSec = hours * 3600d + mins * 60d + secs;
        }

        return new DownloadProgressInfo(ratio, line, speedBps, speedText, etaSec);
    }

    /// <summary>
    /// バイト毎秒を読みやすい速度表記文字列へ整形する。
    /// </summary>
    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec <= 0 || double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec))
        {
            return "--";
        }
        if (bytesPerSec >= 1024d * 1024d * 1024d)
            return $"{bytesPerSec / (1024d * 1024d * 1024d):F2} GiB/s";
        if (bytesPerSec >= 1024d * 1024d)
            return $"{bytesPerSec / (1024d * 1024d):F2} MiB/s";
        if (bytesPerSec >= 1024d)
            return $"{bytesPerSec / 1024d:F0} KiB/s";
        return $"{bytesPerSec:F0} B/s";
    }

    /// <summary>
    /// 完了が速い順（実行中は残り時間推定の短い順、完了済は所要時間の短い順）で最大 maxCount 件を選択する。
    /// </summary>
    public static IReadOnlyList<DownloadHeaderSnapshot> SelectTopFastestHeaderJobs(
        IEnumerable<DownloadHeaderSnapshot> jobs,
        int maxCount = 2)
    {
        if (maxCount <= 0) return [];

        static double EstimateRemainingSeconds(DownloadHeaderSnapshot j)
        {
            if (j.EtaSeconds is { } eta and >= 0) return eta;
            if (j.Percent > 1.0 && j.ElapsedSeconds > 0)
            {
                return Math.Max(0.1, j.ElapsedSeconds * (100.0 - j.Percent) / j.Percent);
            }
            return double.MaxValue / 2;
        }

        return jobs
            .Where(j => j.IsRunning || j.IsCompletedSuccessfully)
            .OrderBy(j => j.IsRunning ? 0 : 1)
            .ThenBy(j => j.IsRunning ? EstimateRemainingSeconds(j) : j.ElapsedSeconds)
            .ThenByDescending(j => j.Percent)
            .ThenByDescending(j => j.SpeedBytesPerSec)
            .ThenBy(j => j.SequenceOrder)
            .Take(maxCount)
            .ToList();
    }

    public static string DefaultOutputDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>
    /// ダウンロード設定に対応する最終成果物の期待拡張子（ドットなし小文字）を返す。
    /// </summary>
    public static string GetExpectedExtension(DownloaderSelection selection) => selection.MediaType switch
    {
        DownloadMediaType.Video => selection.VideoFormat.ToString().ToLowerInvariant(),
        DownloadMediaType.Audio => selection.AudioFormat.ToString().ToLowerInvariant(),
        DownloadMediaType.Gif => "gif",
        DownloadMediaType.Image => selection.ImageFormat == ImageFormat.Webm
            ? "webm"
            : (selection.ImageFormat == ImageFormat.Png ? "png" : "jpeg"),
        _ => "mp4"
    };

    /// <summary>
    /// ステージングディレクトリから .part や中間ファイルを除外し、指定形式に合致する完成ファイルのみ抽出する。
    /// </summary>
    public static IReadOnlyList<string> SelectFinalOutputFiles(string stagingDir, string expectedExtension)
    {
        if (!Directory.Exists(stagingDir))
        {
            return [];
        }

        string normalizedExt = "." + expectedExtension.TrimStart('.').ToLowerInvariant();
        var candidates = Directory.GetFiles(stagingDir, "*", SearchOption.TopDirectoryOnly)
            .Where(path =>
            {
                string name = Path.GetFileName(path);
                string ext = Path.GetExtension(path);
                if (IsTemporaryOrAuxiliaryFile(name, ext, normalizedExt))
                {
                    return false;
                }
                return new FileInfo(path).Length > 0;
            })
            .ToList();

        var exactMatches = candidates
            .Where(path => string.Equals(Path.GetExtension(path), normalizedExt, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return exactMatches.Count > 0 ? exactMatches : candidates;
    }

    private static bool IsTemporaryOrAuxiliaryFile(string fileName, string ext, string expectedExtWithDot)
    {
        if (fileName.Contains(".part", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".part", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ytdl", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".temp", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".aria2", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!ext.Equals(expectedExtWithDot, StringComparison.OrdinalIgnoreCase) &&
            (ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".description", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".lrc", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".png", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ReserveUniqueDestinationPath(string destDir, string fileName)
    {
        lock (DestinationLock)
        {
            string candidate = GetUniqueDestinationPath(destDir, fileName);
            using (File.Open(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
            return candidate;
        }
    }

    private static string MoveToUniqueDestinationPath(string stagedPath, string destDir, string fileName, DateTime timestamp)
    {
        lock (DestinationLock)
        {
            string finalDest = GetUniqueDestinationPath(destDir, fileName);
            File.Move(stagedPath, finalDest);
            File.SetCreationTime(finalDest, timestamp);
            File.SetLastWriteTime(finalDest, timestamp);
            return finalDest;
        }
    }

    private static string GetUniqueDestinationPath(string destDir, string fileName)
    {
        string baseFullDir = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string cleanName = SiteDownloadPolicy.SanitizeFileName(Path.GetFileName(fileName));
        string stem = Path.GetFileNameWithoutExtension(cleanName);
        string ext = Path.GetExtension(cleanName);
        if (ReservedDeviceNames.Contains(stem))
        {
            stem = "_" + stem;
            cleanName = stem + ext;
        }

        string destPath = Path.GetFullPath(Path.Combine(destDir, cleanName));
        if (!destPath.StartsWith(baseFullDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("無効な出力先パスが指定されました。");
        }
        if (!File.Exists(destPath))
        {
            return destPath;
        }

        for (int index = 1; index < 10000; index++)
        {
            string candidate = Path.GetFullPath(Path.Combine(destDir, $"{stem} ({index}){ext}"));
            if (candidate.StartsWith(baseFullDir, StringComparison.OrdinalIgnoreCase) && !File.Exists(candidate))
            {
                return candidate;
            }
        }
        return Path.Combine(destDir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    public static string? FindExecutable(string exeName)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", exeName);
        if (File.Exists(bundled)) return bundled;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(full)) return full;
        }

        var commonCandidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python\Python313\Scripts", exeName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python\Python312\Scripts", exeName),
            @"C:\ffmpeg\bin\" + exeName,
        };
        return commonCandidates.FirstOrDefault(File.Exists);
    }

    public async Task<IReadOnlyList<string>> DownloadAsync(
        DownloaderSelection selection,
        IProgress<DownloadProgressInfo>? progress = null,
        string? outputDirectory = null,
        CancellationToken ct = default)
    {
        var targetUri = await PublicUrlPolicy.ValidatePublicHttpUriAsync(selection.Url, ct);
        string destDir = string.IsNullOrWhiteSpace(outputDirectory) ? DefaultOutputDirectory : outputDirectory;
        Directory.CreateDirectory(destDir);

        if (selection.MediaType == DownloadMediaType.Image)
        {
            return await DownloadImagesAsync(selection, targetUri, destDir, progress, ct);
        }

        string? ytDlp = FindExecutable("yt-dlp.exe");
        if (ytDlp is null)
        {
            throw new FileNotFoundException("yt-dlp.exe が見つかりません。PATH または tools フォルダへ配置してください。");
        }
        string? ffmpeg = FindExecutable("ffmpeg.exe");
        if (selection.MediaType == DownloadMediaType.Gif && ffmpeg is null)
        {
            throw new FileNotFoundException("GIF への最高画質変換には ffmpeg.exe が必要です。");
        }
        string stagingDir = Path.Combine(Path.GetTempPath(), $"essential_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            string template = Path.Combine(stagingDir, "%(title).120B_%(id)s.%(ext)s");

            try
            {
                await RunYtDlpProcessAsync(ytDlp, SiteDownloadPolicy.BuildYtDlpArguments(selection, template, ffmpeg, false), progress, ct);
            }
            catch (Exception ex) when (SiteDownloadPolicy.IsYouTubeUrl(targetUri) && ex is not OperationCanceledException)
            {
                // 初回取得で残った中間・不完全ファイルを掃除してから別クライアントで再試行する
                CleanDirectoryFiles(stagingDir);
                progress?.Report(new DownloadProgressInfo(null, "別クライアント形式で再試行中..."));
                await RunYtDlpProcessAsync(ytDlp, SiteDownloadPolicy.BuildYtDlpArguments(selection, template, ffmpeg, true), progress, ct);
            }

            string expectedExt = GetExpectedExtension(selection);
            List<string> finalStagedFiles;

            if (selection.MediaType == DownloadMediaType.Gif && ffmpeg is not null)
            {
                var sourceVideos = SelectFinalOutputFiles(stagingDir, "mkv");
                finalStagedFiles = [];
                foreach (var srcPath in sourceVideos)
                {
                    string gifPath = Path.ChangeExtension(srcPath, ".gif");
                    progress?.Report(new DownloadProgressInfo(0.95f, "最高画質パレットで GIF を生成中..."));
                    await RunFfmpegProcessAsync(ffmpeg,
                    [
                        "-y", "-i", srcPath,
                        "-vf", "fps=15,split[s0][s1];[s0]palettegen=max_colors=256:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3",
                        gifPath
                    ], ct);
                    if (File.Exists(gifPath) && !string.Equals(srcPath, gifPath, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(srcPath);
                    }
                    if (File.Exists(gifPath))
                    {
                        finalStagedFiles.Add(gifPath);
                    }
                }
            }
            else
            {
                finalStagedFiles = SelectFinalOutputFiles(stagingDir, expectedExt).ToList();
                // 指定拡張子と異なるコンテナ1件のみが生成された場合は FFmpeg があれば指定形式へ変換する
                if (finalStagedFiles.Count == 1 &&
                    !string.Equals(Path.GetExtension(finalStagedFiles[0]), "." + expectedExt, StringComparison.OrdinalIgnoreCase) &&
                    ffmpeg is not null)
                {
                    string src = finalStagedFiles[0];
                    string converted = Path.ChangeExtension(src, "." + expectedExt);
                    progress?.Report(new DownloadProgressInfo(0.95f, $"{expectedExt.ToUpperInvariant()} 形式へ仕上げ中..."));
                    await RunFfmpegProcessAsync(ffmpeg, ["-y", "-i", src, converted], ct);
                    if (File.Exists(converted))
                    {
                        finalStagedFiles = [converted];
                    }
                }
            }

            var movedNames = new List<string>();
            var now = DateTime.Now;
            foreach (var staged in finalStagedFiles)
            {
                if (!File.Exists(staged)) continue;
                string fileName = Path.GetFileName(staged);
                string finalDest = MoveToUniqueDestinationPath(staged, destDir, fileName, now);
                movedNames.Add(Path.GetFileName(finalDest));
            }

            progress?.Report(new DownloadProgressInfo(1f, "完了しました"));
            return movedNames.Count > 0 ? movedNames : [$"保存先: {destDir}"];
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
            }
            catch { }
        }
    }

    private static void CleanDirectoryFiles(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.GetFiles(dir))
        {
            try { File.Delete(file); } catch { }
        }
    }

    public async Task<string> UpdateYtDlpAsync(CancellationToken ct = default)
    {
        string? ytDlp = FindExecutable("yt-dlp.exe") ?? throw new FileNotFoundException("yt-dlp.exe が見つかりません。");
        var psi = new ProcessStartInfo(ytDlp, "-U")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("yt-dlp を起動できませんでした");
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
    }

    private static async Task<IReadOnlyList<string>> DownloadImagesAsync(
        DownloaderSelection selection,
        Uri baseUri,
        string destDir,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken ct)
    {
        var targets = selection.SelectedImages is { Count: > 0 }
            ? selection.SelectedImages
            : throw new InvalidOperationException("先に「公開画像を探索」を実行して画像を選択してください。");

        string? ffmpeg = selection.ImageFormat == ImageFormat.Webm ? FindExecutable("ffmpeg.exe") : null;
        if (selection.ImageFormat == ImageFormat.Webm && ffmpeg is null)
        {
            throw new FileNotFoundException("WebM 形式での保存には ffmpeg.exe が必要です。");
        }

        var saved = new List<string>();
        string ext = selection.ImageFormat switch
        {
            ImageFormat.Png => "png",
            ImageFormat.Webm => "webm",
            _ => "jpeg"
        };

        var batchWatch = Stopwatch.StartNew();
        long totalBytes = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = targets[i];
            double curElapsed = Math.Max(0.05, batchWatch.Elapsed.TotalSeconds);
            double curSpeed = totalBytes > 0 ? totalBytes / curElapsed : 0;
            progress?.Report(new DownloadProgressInfo(
                (float)i / targets.Count,
                $"画像を保存中 ({i + 1}/{targets.Count})",
                curSpeed > 0 ? curSpeed : null,
                curSpeed > 0 ? FormatSpeed(curSpeed) : null,
                i > 0 ? (targets.Count - i) * (curElapsed / i) : null));
            var bytes = await PublicUrlPolicy.FetchCandidateBytesAsync(item, 64 * 1024 * 1024, null, ct);
            totalBytes += bytes.Length;
            double afterElapsed = Math.Max(0.05, batchWatch.Elapsed.TotalSeconds);
            double afterSpeed = totalBytes / afterElapsed;
            progress?.Report(new DownloadProgressInfo(
                (float)(i + 0.5f) / targets.Count,
                $"画像を変換・書き込み中 ({i + 1}/{targets.Count})",
                afterSpeed,
                FormatSpeed(afterSpeed),
                (targets.Count - (i + 0.5)) * (afterElapsed / (i + 1))));
            using var decoded = SkiaSharp.SKBitmap.Decode(bytes);
            if (decoded is null) continue;

            int maxEdge = (int)selection.ImageQuality;
            SkiaSharp.SKBitmap finalBmp = decoded;
            if (Math.Max(decoded.Width, decoded.Height) > maxEdge)
            {
                float scale = (float)maxEdge / Math.Max(decoded.Width, decoded.Height);
                finalBmp = decoded.Resize(new SkiaSharp.SKImageInfo((int)(decoded.Width * scale), (int)(decoded.Height * scale)), SkiaSharp.SKFilterQuality.High);
            }

            string? reservedPath = null;
            try
            {
                string fileName = $"Essential_{DateTime.Now:yyyyMMdd_HHmmss}_{i + 1}.{ext}";
                reservedPath = ReserveUniqueDestinationPath(destDir, fileName);
                using var img = SkiaSharp.SKImage.FromBitmap(finalBmp);

                if (selection.ImageFormat == ImageFormat.Webm && ffmpeg is not null)
                {
                    string tmpPng = Path.Combine(Path.GetTempPath(), $"essential_img_{Guid.NewGuid():N}.png");
                    try
                    {
                        using var pngData = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                        await File.WriteAllBytesAsync(tmpPng, pngData.ToArray(), ct);
                        await RunFfmpegProcessAsync(ffmpeg,
                        [
                            "-y", "-loop", "1", "-i", tmpPng,
                            "-frames:v", "1", "-c:v", "libvpx-vp9", "-lossless", "1",
                            reservedPath
                        ], ct);
                    }
                    finally
                    {
                        if (File.Exists(tmpPng)) File.Delete(tmpPng);
                    }
                }
                else
                {
                    using var data = img.Encode(selection.ImageFormat == ImageFormat.Png ? SkiaSharp.SKEncodedImageFormat.Png : SkiaSharp.SKEncodedImageFormat.Jpeg, 95);
                    await File.WriteAllBytesAsync(reservedPath, data.ToArray(), ct);
                }
                saved.Add(Path.GetFileName(reservedPath));
            }
            catch
            {
                if (reservedPath is not null)
                {
                    try { if (File.Exists(reservedPath) && new FileInfo(reservedPath).Length == 0) File.Delete(reservedPath); } catch { }
                }
                throw;
            }
            finally
            {
                if (!ReferenceEquals(finalBmp, decoded)) finalBmp.Dispose();
            }
        }
        progress?.Report(new DownloadProgressInfo(1f, "画像の保存が完了しました"));
        return saved;
    }

    private static async Task RunFfmpegProcessAsync(string ffmpegPath, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg の起動に失敗しました");
        var stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"FFmpeg 変換に失敗しました: {stderr.Split('\n').LastOrDefault()}");
        }
    }

    private static async Task RunYtDlpProcessAsync(
        string exePath,
        IReadOnlyList<string> args,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("yt-dlp の起動に失敗しました");
        var stderrBuilder = new StringBuilder();

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var errTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync(ct) is { } line)
            {
                stderrBuilder.AppendLine(line);
            }
        }, ct);

        while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            if (ParseYtDlpProgressLine(line) is { } parsed)
            {
                progress?.Report(parsed);
            }
        }

        await errTask;
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(SiteDownloadPolicy.ClassifyError(stderrBuilder.ToString()));
        }
    }
}
