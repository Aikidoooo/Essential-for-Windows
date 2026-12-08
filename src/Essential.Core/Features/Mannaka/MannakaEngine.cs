using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Essential.Core.Storage;

namespace Essential.Core.Features.Mannaka;

public sealed record MeetingPoint(
    string Name,
    double Latitude,
    double Longitude,
    string Id = "",
    string Detail = "",
    string Category = "");

public sealed record MeetingParticipant(
    int Id,
    string Name = "",
    string WalkMinutes = "",
    string Input = "",
    MeetingPoint? Selected = null);

/// <summary>
/// 集合時間計算・予定テキスト生成・お気に入り/履歴永続化（Android 版 MeetingPlan 忠実移植）。
/// </summary>
public static class MeetingPlanLogic
{
    public static IReadOnlyList<string> DefaultCategories { get; } = ["カラオケ", "公園", "ごはん"];
    public static IReadOnlyList<string> DayLabels { get; } = ["今日", "明日", "明後日"];
    public static IReadOnlyList<int> PresetMinutes { get; } = [720, 1080, 1110, 1140, 1170, 1200];

    public static string TimeLabel(int minutes)
    {
        int m = ((minutes % 1440) + 1440) % 1440;
        return $"{m / 60:00}:{m % 60:00}";
    }

    public static int ShiftTime(int minutes, int delta) =>
        (((minutes + delta) % 1440) + 1440) % 1440;

    public static IReadOnlyList<string> EffectiveCategories(IReadOnlyList<string> categories, string custom) =>
        categories.Count == 0 && string.IsNullOrWhiteSpace(custom)
            ? DefaultCategories
            : categories;

    public static string DistanceLabel(double distanceKm) =>
        distanceKm.ToString("0.0", CultureInfo.InvariantCulture);

    public static string BuildGoogleMapsSearchUrl(MeetingPoint point, string? queryOverride = null)
    {
        string q = Uri.EscapeDataString($"{(string.IsNullOrWhiteSpace(queryOverride) ? point.Name : queryOverride)} {point.Latitude.ToString(CultureInfo.InvariantCulture)},{point.Longitude.ToString(CultureInfo.InvariantCulture)}");
        return $"https://www.google.com/maps/search/?api=1&query={q}";
    }

    public static string BuildPlanSummary(
        MeetingPoint selected,
        IReadOnlyList<MeetingParticipant> participants,
        int meetingDayOffset,
        int meetingMinutes,
        IReadOnlyList<string> categories,
        string customKeyword,
        IReadOnlyList<MeetingPoint> places)
    {
        var jstNow = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Tokyo Standard Time");
        var date = DateOnly.FromDateTime(jstNow.DateTime).AddDays(meetingDayOffset);
        var actList = EffectiveCategories(categories, customKeyword)
            .Concat(string.IsNullOrWhiteSpace(customKeyword) ? [] : [customKeyword.Trim()])
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("まんなか！");
        sb.AppendLine($"集合：{date:yyyy-MM-dd} {TimeLabel(meetingMinutes)}・{selected.Name}");
        for (int i = 0; i < participants.Count; i++)
        {
            var p = participants[i];
            string person = string.IsNullOrWhiteSpace(p.Name) ? $"{i + 1}人目" : p.Name;
            string station = p.Selected?.Name ?? p.Input;
            string walk = string.IsNullOrWhiteSpace(p.WalkMinutes) ? "" : $"（駅まで{p.WalkMinutes}分）";
            sb.AppendLine($"{person}：{station}{walk}");
        }
        sb.AppendLine($"遊び：{string.Join("、", actList)}");
        if (places.Count > 0)
        {
            sb.AppendLine($"候補：{string.Join("、", places.Take(6).Select(p => p.Name))}");
        }
        sb.Append(BuildGoogleMapsSearchUrl(selected, selected.Name));
        return sb.ToString();
    }
}

/// <summary>
/// 参加者・お気に入り・最近の予定をローカル永続化するストア。
/// </summary>
public sealed class MeetingPlanStore
{
    private readonly EssentialPreferenceStore _prefs;

    public MeetingPlanStore(string? dataRoot = null)
    {
        _prefs = EssentialPreferenceStore.Open("mannaka", dataRoot);
    }

    public IReadOnlyList<string> LoadFavorites() => LoadStringList("favorites");
    public IReadOnlyList<string> LoadHistory() => LoadStringList("history");

    public void SaveFavorite(string summary)
    {
        var updated = new[] { summary }.Concat(LoadFavorites()).Distinct().Take(20).ToList();
        _prefs.SetString("favorites", JsonSerializer.Serialize(updated));
    }

    public void SaveHistory(string summary)
    {
        var updated = new[] { summary }.Concat(LoadHistory()).Distinct().Take(10).ToList();
        _prefs.SetString("history", JsonSerializer.Serialize(updated));
    }

    public IReadOnlyList<MeetingParticipant> LoadParticipants()
    {
        string? raw = _prefs.GetString("participants");
        if (string.IsNullOrWhiteSpace(raw)) return [new(0), new(1)];
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<MeetingParticipant>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                int id = item.GetProperty("id").GetInt32();
                string name = item.TryGetProperty("name", out var nm) ? (nm.GetString() ?? "") : "";
                string walk = item.TryGetProperty("walk", out var wk) ? (wk.GetString() ?? "") : "";
                string input = item.TryGetProperty("input", out var inp) ? (inp.GetString() ?? "") : "";
                MeetingPoint? st = null;
                if (item.TryGetProperty("station", out var so) && so.ValueKind == JsonValueKind.Object)
                {
                    st = new MeetingPoint(
                        so.GetProperty("name").GetString() ?? "",
                        so.GetProperty("lat").GetDouble(),
                        so.GetProperty("lon").GetDouble(),
                        so.TryGetProperty("id", out var sid) ? (sid.GetString() ?? "") : "",
                        so.TryGetProperty("detail", out var sdt) ? (sdt.GetString() ?? "") : "");
                }
                list.Add(new MeetingParticipant(id, name, walk, input, st));
            }
            return list.Count >= 2 ? list : [new(0), new(1)];
        }
        catch
        {
            return [new(0), new(1)];
        }
    }

    public void SaveParticipants(IReadOnlyList<MeetingParticipant> participants)
    {
        var payload = participants.Select(p => new
        {
            id = p.Id,
            name = p.Name,
            walk = p.WalkMinutes,
            input = p.Input,
            station = p.Selected is null ? null : new
            {
                name = p.Selected.Name,
                lat = p.Selected.Latitude,
                lon = p.Selected.Longitude,
                id = p.Selected.Id,
                detail = p.Selected.Detail
            }
        });
        _prefs.SetString("participants", JsonSerializer.Serialize(payload));
    }

    private IReadOnlyList<string> LoadStringList(string key)
    {
        string? raw = _prefs.GetString(key);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(raw) ?? []; }
        catch { return []; }
    }
}

/// <summary>
/// 球面幾何による複数地点の重心算出・距離計算・最適集合駅ランキング。
/// </summary>
public static class MeetingGeometry
{
    public static MeetingPoint Center(IReadOnlyList<MeetingPoint> points)
    {
        if (points.Count == 0) throw new ArgumentException("少なくとも1地点が必要です");
        double x = 0, y = 0, z = 0;
        foreach (var p in points)
        {
            double lat = p.Latitude * Math.PI / 180.0;
            double lon = p.Longitude * Math.PI / 180.0;
            x += Math.Cos(lat) * Math.Cos(lon);
            y += Math.Cos(lat) * Math.Sin(lon);
            z += Math.Sin(lat);
        }
        double centerLat = Math.Atan2(z, Math.Sqrt(x * x + y * y)) * 180.0 / Math.PI;
        double centerLon = Math.Atan2(y, x) * 180.0 / Math.PI;
        return new MeetingPoint("みんなの中間地点", centerLat, centerLon);
    }

    public static double DistanceKm(MeetingPoint a, MeetingPoint b)
    {
        double dLat = (b.Latitude - a.Latitude) * Math.PI / 180.0;
        double dLon = (b.Longitude - a.Longitude) * Math.PI / 180.0;
        double lat1 = a.Latitude * Math.PI / 180.0;
        double lat2 = b.Latitude * Math.PI / 180.0;
        double h = Math.Pow(Math.Sin(dLat / 2.0), 2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Pow(Math.Sin(dLon / 2.0), 2);
        return 6371.0 * 2.0 * Math.Asin(Math.Sqrt(Math.Clamp(h, 0.0, 1.0)));
    }

    public static IReadOnlyList<MeetingPoint> RankStations(IReadOnlyList<MeetingPoint> stations, IReadOnlyList<MeetingPoint> origins)
    {
        if (origins.Count == 0) throw new ArgumentException("出発駅が必要です");
        var ranked = stations.Select(station =>
        {
            double maxDist = 0;
            double totalDist = 0;
            foreach (var origin in origins)
            {
                double d = DistanceKm(origin, station);
                if (d > maxDist) maxDist = d;
                totalDist += d;
            }
            return (Station: station, MaxDist: maxDist, AvgDist: totalDist / origins.Count);
        })
        .OrderBy(x => x.MaxDist)
        .ThenBy(x => x.AvgDist);

        var result = new List<MeetingPoint>();
        foreach (var item in ranked)
        {
            string baseName = item.Station.Name.EndsWith("駅", StringComparison.Ordinal)
                ? item.Station.Name[..^1]
                : item.Station.Name;

            bool duplicate = result.Any(existing =>
            {
                string exBase = existing.Name.EndsWith("駅", StringComparison.Ordinal)
                    ? existing.Name[..^1]
                    : existing.Name;
                return exBase == baseName && DistanceKm(existing, item.Station) < 0.2;
            });

            if (!duplicate)
            {
                result.Add(item.Station);
                if (result.Count == 3) break;
            }
        }
        return result;
    }
}

/// <summary>
/// 同梱された全国駅 TSV (`stations.tsv`) のオフライン検索インデックス。
/// </summary>
public sealed class LocalStationIndex
{
    private readonly List<MeetingPoint> _stations;
    private readonly List<string> _normalizedNames;

    public LocalStationIndex(List<MeetingPoint> stations)
    {
        _stations = stations;
        _normalizedNames = stations.Select(s => Normalize(s.Name)).ToList();
    }

    public int Count => _stations.Count;

    public IReadOnlyList<MeetingPoint> Exact(string input)
    {
        string query = Normalize(input);
        if (string.IsNullOrEmpty(query)) return [];
        return Enumerable.Range(0, _stations.Count)
            .Where(i => _normalizedNames[i] == query)
            .Take(8)
            .Select(i => _stations[i])
            .ToList();
    }

    public IReadOnlyList<MeetingPoint> Suggest(string input)
    {
        string query = Normalize(input);
        if (string.IsNullOrEmpty(query)) return [];
        return Enumerable.Range(0, _stations.Count)
            .Where(i => _normalizedNames[i].Contains(query, StringComparison.Ordinal))
            .OrderBy(i => _normalizedNames[i] != query)
            .ThenBy(i => !_normalizedNames[i].StartsWith(query, StringComparison.Ordinal))
            .ThenBy(i => _normalizedNames[i].Length)
            .ThenBy(i => _stations[i].Detail, StringComparer.Ordinal)
            .Take(8)
            .Select(i => _stations[i])
            .ToList();
    }

    public IReadOnlyList<MeetingPoint> Nearby(MeetingPoint center) =>
        _stations
            .OrderBy(s => MeetingGeometry.DistanceKm(center, s))
            .Take(128)
            .ToList();

    public static LocalStationIndex LoadFromFile(string? path = null)
    {
        string target = path ?? Path.Combine(AppContext.BaseDirectory, "Assets", "mannaka", "stations.tsv");
        if (!File.Exists(target)) throw new FileNotFoundException("駅データベース (stations.tsv) が見つかりません。", target);

        var points = new List<MeetingPoint>(10000);
        foreach (var line in File.ReadLines(target, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split('\t', 5);
            if (fields.Length != 5) continue;
            if (!double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)) continue;
            if (!double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
            if (lat < 20.0 || lat > 46.0 || lon < 122.0 || lon > 154.0) continue;

            points.Add(new MeetingPoint(fields[1] + "駅", lat, lon, "mlit/" + fields[0], fields[4], "駅"));
        }
        if (points.Count == 0) throw new InvalidOperationException("駅データが空です。");
        return new LocalStationIndex(points);
    }

    private static string Normalize(string value)
    {
        string nfkc = value.Normalize(NormalizationForm.FormKC).Trim();
        if (nfkc.EndsWith("駅", StringComparison.Ordinal)) nfkc = nfkc[..^1];
        return nfkc.ToLowerInvariant();
    }
}

/// <summary>
/// 駅検索・中間駅候補算出および Overpass API による周辺施設検索リポジトリ（Android 版準拠）。
/// </summary>
public sealed class MeetingRepository
{
    private readonly Lazy<LocalStationIndex> _index;
    private readonly Dictionary<string, IReadOnlyList<MeetingPoint>> _cache = new();
    private readonly SemaphoreSlim _semaphore = new(2, 2);
    private readonly HttpClient _http;

    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 4
    })
    {
        Timeout = TimeSpan.FromSeconds(40)
    };

    static MeetingRepository()
    {
        SharedHttpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Essential-Windows-Mannaka", "0.8.1"));
    }

    public MeetingRepository(string? stationsPath = null, HttpClient? httpClient = null)
    {
        _index = new Lazy<LocalStationIndex>(() => LocalStationIndex.LoadFromFile(stationsPath));
        _http = httpClient ?? SharedHttpClient;
    }

    public IReadOnlyList<MeetingPoint> SuggestStations(string input) => _index.Value.Suggest(input);
    public IReadOnlyList<MeetingPoint> ExactStations(string input) => _index.Value.Exact(input);
    public IReadOnlyList<MeetingPoint> NearbyStations(MeetingPoint center) => _index.Value.Nearby(center);

    public async Task<IReadOnlyList<MeetingPoint>> SearchPlacesAsync(
        MeetingPoint center,
        IReadOnlySet<string> categories,
        string customKeyword = "",
        CancellationToken ct = default)
    {
        string around = string.Create(CultureInfo.InvariantCulture, $"(around:2500,{center.Latitude},{center.Longitude})");
        var selectors = new List<string>();
        foreach (var cat in categories)
        {
            switch (cat)
            {
                case "カラオケ":
                    selectors.Add("[amenity=karaoke]");
                    selectors.Add("[leisure=karaoke]");
                    selectors.Add("[name~\"カラオケ\"]");
                    break;
                case "公園":
                    selectors.Add("[leisure=park]");
                    break;
                case "ショッピングモール":
                    selectors.Add("[shop=mall]");
                    break;
                case "ごはん":
                    selectors.Add("[amenity~\"^(restaurant|cafe|fast_food|food_court)$\"]");
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(customKeyword))
        {
            string trimmed = customKeyword.Trim();
            if (trimmed.Length > 40) trimmed = trimmed[..40];
            // 制御文字・Overpass構文記号を除去し安全にエスケープする
            var clean = new string(trimmed.Where(ch => !char.IsControl(ch) && ch is not ';' and not '[' and not ']').ToArray());
            if (!string.IsNullOrWhiteSpace(clean))
            {
                string escaped = Regex.Escape(clean).Replace("\"", "\\\"");
                selectors.Add($"[name~\"{escaped}\",i]");
            }
        }

        if (selectors.Count == 0) return [];
        string queryBody = "(" + string.Concat(selectors.Select(s => $"nwr{s}{around};")) + ");";
        var found = (await QueryOverpassAsync(queryBody, 1000, ct))
            .OrderBy(p => MeetingGeometry.DistanceKm(center, p))
            .ToList();

        var results = new List<MeetingPoint>();
        foreach (var cat in categories)
        {
            results.AddRange(found.Where(p => p.Category == cat).Take(6));
        }
        if (!string.IsNullOrWhiteSpace(customKeyword))
        {
            string kw = customKeyword.Trim();
            results.AddRange(found.Where(p => p.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)).Take(6));
        }
        return results.DistinctBy(p => p.Id).ToList();
    }

    private async Task<IReadOnlyList<MeetingPoint>> QueryOverpassAsync(string body, int limit, CancellationToken ct)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(body, out var cached)) return cached;
        }

        await _semaphore.WaitAsync(ct);
        try
        {
            lock (_cache)
            {
                if (_cache.TryGetValue(body, out var cached)) return cached;
            }

            string query = $"[out:json][timeout:25][maxsize:16777216];{body} out center tags {limit};";
            using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("data", query)]);
            using var response = await _http.PostAsync("https://overpass-api.de/api/interpreter", content, ct);

            if (!response.IsSuccessStatusCode)
            {
                throw (int)response.StatusCode switch
                {
                    429 => new InvalidOperationException("施設検索の利用回数が制限されています。時間をおいて再検索してください。"),
                    502 or 503 or 504 => new InvalidOperationException("施設検索サービスが混み合っています。中心駅はそのまま利用できます。"),
                    _ => new InvalidOperationException($"施設検索に失敗しました（HTTP {(int)response.StatusCode}）。中心駅はそのまま利用できます。")
                };
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("remark", out _))
            {
                throw new InvalidOperationException("検索を完了できませんでした。時間をおいて再検索してください。");
            }

            var list = new List<MeetingPoint>();
            if (doc.RootElement.TryGetProperty("elements", out var elements))
            {
                foreach (var el in elements.EnumerateArray())
                {
                    double? lat = null, lon = null;
                    if (el.TryGetProperty("lat", out var pLat) && el.TryGetProperty("lon", out var pLon))
                    {
                        lat = pLat.GetDouble();
                        lon = pLon.GetDouble();
                    }
                    else if (el.TryGetProperty("center", out var c))
                    {
                        lat = c.GetProperty("lat").GetDouble();
                        lon = c.GetProperty("lon").GetDouble();
                    }
                    if (lat is null || lon is null) continue;

                    if (!el.TryGetProperty("tags", out var tags)) continue;
                    string name = tags.TryGetProperty("name:ja", out var nja) ? (nja.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = tags.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                    }
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string amenity = tags.TryGetProperty("amenity", out var am) ? (am.GetString() ?? "") : "";
                    string leisure = tags.TryGetProperty("leisure", out var le) ? (le.GetString() ?? "") : "";
                    string shop = tags.TryGetProperty("shop", out var sh) ? (sh.GetString() ?? "") : "";

                    string category = amenity == "karaoke" || leisure == "karaoke" || name.Contains("カラオケ") ? "カラオケ"
                        : leisure == "park" ? "公園"
                        : shop == "mall" ? "ショッピングモール"
                        : amenity is "restaurant" or "cafe" or "fast_food" or "food_court" ? "ごはん"
                        : "その他";

                    string op = tags.TryGetProperty("operator", out var opEl) ? (opEl.GetString() ?? "") : "";
                    string prov = tags.TryGetProperty("addr:province", out var prEl) ? (prEl.GetString() ?? "") : "";
                    string city = tags.TryGetProperty("addr:city", out var ctEl) ? (ctEl.GetString() ?? "") : "";
                    string detail = string.Join("・", new[] { op, prov, city }.Where(x => !string.IsNullOrWhiteSpace(x)));

                    string id = (el.TryGetProperty("type", out var t) ? t.GetString() : "n") + "/" +
                                (el.TryGetProperty("id", out var eid) && eid.TryGetInt64(out long eidVal) ? eidVal.ToString(CultureInfo.InvariantCulture) : Guid.NewGuid().ToString("N"));
                    list.Add(new MeetingPoint(name, lat.Value, lon.Value, id, detail, category));
                }
            }

            var distinct = list.DistinctBy(p => p.Id).ToList();
            lock (_cache)
            {
                if (_cache.Count >= 32) _cache.Remove(_cache.Keys.First());
                _cache[body] = distinct;
            }
            return distinct;
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
