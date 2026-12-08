using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Essential.Core.Storage;

/// <summary>
/// アプリ設定や各機能データをローカル JSON ファイルとして永続化するスレッドセーフなストア。
/// </summary>
public sealed class EssentialPreferenceStore
{
    private static readonly ConcurrentDictionary<string, EssentialPreferenceStore> Instances = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly object _gate = new();
    private Dictionary<string, JsonElement> _entries;

    /// <summary>
    /// 値が変更されたときに発火するイベント。
    /// </summary>
    public event Action<string>? Changed;

    private EssentialPreferenceStore(string filePath)
    {
        _filePath = filePath;
        _entries = LoadFromDisk();
    }

    /// <summary>
    /// アプリのデータ基底ディレクトリ（標準は %LocalAppData%\Essential）を取得する。
    /// </summary>
    public static string DefaultDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Essential");

    /// <summary>
    /// 名前空間に対応するストアインスタンスを取得する。
    /// </summary>
    public static EssentialPreferenceStore Open(string name, string? rootDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(rootDirectory) ? DefaultDataRoot : rootDirectory;
        var path = Path.Combine(root, "prefs", $"{SanitizeFileName(name)}.json");
        return Instances.GetOrAdd(path, p =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            return new EssentialPreferenceStore(p);
        });
    }

    /// <summary>
    /// テストや一時ディレクトリ用に独立した新規インスタンスを生成する。
    /// </summary>
    public static EssentialPreferenceStore OpenIsolated(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        return new EssentialPreferenceStore(filePath);
    }

    public string? GetString(string key, string? defaultValue = null)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var elem) && elem.ValueKind == JsonValueKind.String)
            {
                return elem.GetString() ?? defaultValue;
            }
            return defaultValue;
        }
    }

    public int GetInt(string key, int defaultValue = 0)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out var val))
            {
                return val;
            }
            return defaultValue;
        }
    }

    public long GetLong(string key, long defaultValue = 0L)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt64(out var val))
            {
                return val;
            }
            return defaultValue;
        }
    }

    public float GetFloat(string key, float defaultValue = 0f)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetSingle(out var val))
            {
                return val;
            }
            return defaultValue;
        }
    }

    public bool GetBool(string key, bool defaultValue = false)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var elem))
            {
                if (elem.ValueKind == JsonValueKind.True) return true;
                if (elem.ValueKind == JsonValueKind.False) return false;
            }
            return defaultValue;
        }
    }

    public HashSet<string> GetStringSet(string key)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var elem) && elem.ValueKind == JsonValueKind.Array)
            {
                var result = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in elem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var text = item.GetString();
                        if (text is not null) result.Add(text);
                    }
                }
                return result;
            }
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public bool Contains(string key)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(key);
        }
    }

    /// <summary>
    /// 複数の変更をトランザクション的に一括反映して保存する。
    /// </summary>
    public bool Edit(Action<PreferenceEditor> configure)
    {
        List<string> modifiedKeys;
        lock (_gate)
        {
            var copy = new Dictionary<string, JsonElement>(_entries, StringComparer.Ordinal);
            var editor = new PreferenceEditor(copy);
            configure(editor);
            if (!editor.HasChanges) return true;
            _entries = copy;
            modifiedKeys = editor.ModifiedKeys;
            SaveToDisk(copy);
        }

        foreach (var key in modifiedKeys)
        {
            Changed?.Invoke(key);
        }
        return true;
    }

    public void SetString(string key, string? value) => Edit(e => e.PutString(key, value));
    public void SetInt(string key, int value) => Edit(e => e.PutInt(key, value));
    public void SetLong(string key, long value) => Edit(e => e.PutLong(key, value));
    public void SetFloat(string key, float value) => Edit(e => e.PutFloat(key, value));
    public void SetBool(string key, bool value) => Edit(e => e.PutBool(key, value));
    public void SetStringSet(string key, IEnumerable<string> values) => Edit(e => e.PutStringSet(key, values));
    public void Remove(string key) => Edit(e => e.Remove(key));

    private Dictionary<string, JsonElement> LoadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
        try
        {
            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
            return parsed is not null
                ? new Dictionary<string, JsonElement>(parsed, StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
    }

    private void SaveToDisk(Dictionary<string, JsonElement> data)
    {
        var tempPath = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, _filePath, overwrite: true);
    }

    private static string SanitizeFileName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }

    /// <summary>
    /// ストアへの一括変更用ビルダー。
    /// </summary>
    public sealed class PreferenceEditor
    {
        private readonly Dictionary<string, JsonElement> _target;
        internal readonly List<string> ModifiedKeys = new();

        internal PreferenceEditor(Dictionary<string, JsonElement> target)
        {
            _target = target;
        }

        internal bool HasChanges => ModifiedKeys.Count > 0;

        public PreferenceEditor PutString(string key, string? value)
        {
            if (value is null) return Remove(key);
            _target[key] = JsonSerializer.SerializeToElement(value);
            ModifiedKeys.Add(key);
            return this;
        }

        public PreferenceEditor PutInt(string key, int value)
        {
            _target[key] = JsonSerializer.SerializeToElement(value);
            ModifiedKeys.Add(key);
            return this;
        }

        public PreferenceEditor PutLong(string key, long value)
        {
            _target[key] = JsonSerializer.SerializeToElement(value);
            ModifiedKeys.Add(key);
            return this;
        }

        public PreferenceEditor PutFloat(string key, float value)
        {
            _target[key] = JsonSerializer.SerializeToElement(value);
            ModifiedKeys.Add(key);
            return this;
        }

        public PreferenceEditor PutBool(string key, bool value)
        {
            _target[key] = JsonSerializer.SerializeToElement(value);
            ModifiedKeys.Add(key);
            return this;
        }

        public PreferenceEditor PutStringSet(string key, IEnumerable<string> values)
        {
            var distinct = values.Distinct(StringComparer.Ordinal).ToArray();
            _target[key] = JsonSerializer.SerializeToElement(distinct);
            ModifiedKeys.Add(key);
            return this;
        }

        public PreferenceEditor Remove(string key)
        {
            if (_target.Remove(key))
            {
                ModifiedKeys.Add(key);
            }
            return this;
        }
    }
}
