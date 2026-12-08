using System.Buffers;
using Essential.Core.Storage;
using NAudio.Wave;

namespace Essential.Core.Features.Tuning;

public sealed record TuningPreset(string Name, IReadOnlyList<int> MidiNotes);

/// <summary>
/// YIN アルゴリズムによる楽器ピッチ検出と7種プリセット定義。
/// </summary>
public static class PitchDetector
{
    private static readonly string[] NoteNames = ["C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B"];

    public static IReadOnlyList<TuningPreset> Presets { get; } =
    [
        new("ギター・標準", [40, 45, 50, 55, 59, 64]),
        new("ギター・Drop D", [38, 45, 50, 55, 59, 64]),
        new("ギター・半音下げ", [39, 44, 49, 54, 58, 63]),
        new("ウクレレ・High G", [67, 60, 64, 69]),
        new("ウクレレ・Low G", [55, 60, 64, 69]),
        new("ベース・4弦", [28, 33, 38, 43]),
        new("バイオリン", [55, 62, 69, 76]),
    ];

    public static string NoteLabel(int midi)
    {
        int mod = ((midi % 12) + 12) % 12;
        return NoteNames[mod] + (midi / 12 - 1);
    }

    public static double NoteFrequency(int midi, int referenceHz = 440) =>
        referenceHz * Math.Pow(2.0, (midi - 69) / 12.0);

    public static double CentsFrom(double frequency, double target) =>
        1200.0 * Math.Log(frequency / target) / Math.Log(2.0);

    /// <summary>
    /// YIN の正規化累積平均差分で基本周波数を推定する。無音・非周期入力時は null を返す。
    /// </summary>
    public static double? DetectPitch(ReadOnlySpan<short> samples, int sampleRate)
    {
        if (samples.Length < 2048) return null;

        double sum = 0;
        for (int i = 0; i < samples.Length; i++) sum += samples[i];
        double mean = sum / samples.Length;

        double sqSum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double d = samples[i] - mean;
            sqSum += d * d;
        }
        double rms = Math.Sqrt(sqSum / samples.Length);
        if (rms < 120.0) return null;

        int minLag = Math.Max(2, sampleRate / 1400);
        int maxLag = Math.Min(sampleRate / 35, samples.Length / 2 - 1);
        int window = samples.Length - maxLag;

        double[] normalized = ArrayPool<double>.Shared.Rent(maxLag + 1);
        try
        {
            double cumulative = 0.0;
            for (int lag = 1; lag <= maxLag; lag++)
            {
                double diff = 0.0;
                for (int i = 0; i < window; i++)
                {
                    double delta = samples[i] - (double)samples[i + lag];
                    diff += delta * delta;
                }
                cumulative += diff;
                normalized[lag] = cumulative > 0 ? diff * lag / cumulative : 1.0;
            }

            int candidate = minLag;
            while (candidate < maxLag)
            {
                if (normalized[candidate] < 0.15)
                {
                    while (candidate < maxLag && normalized[candidate + 1] < normalized[candidate])
                    {
                        candidate++;
                    }
                    break;
                }
                candidate++;
            }

            if (candidate == maxLag || normalized[candidate] > 0.25) return null;

            double left = normalized[candidate - 1];
            double middle = normalized[candidate];
            double right = candidate + 1 <= maxLag ? normalized[candidate + 1] : middle;
            double divisor = 2.0 * (2.0 * middle - right - left);
            double adjusted = candidate + (Math.Abs(divisor) > 1e-12 ? (right - left) / divisor : 0.0);

            double freq = sampleRate / adjusted;
            return double.IsFinite(freq) && freq >= 35.0 && freq <= 1400.0 ? freq : null;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(normalized);
        }
    }
}

/// <summary>
/// Windows マイク入力からリアルタイム PCM を取得し、YIN 周波数を通知するチューナーセッション。
/// 音声はメモリ上でのみ解析し、保存や外部送信は一切行わない。
/// </summary>
public sealed class MicrophoneTunerSession : IDisposable
{
    private const int SampleRate = 22050;
    private readonly short[] _window = new short[4096];
    private readonly Queue<double> _recent = new();
    private int _filled;
    private WaveInEvent? _waveIn;

    public event Action<double?>? FrequencyDetected;
    public event Action<string>? ErrorOccurred;

    public int PresetIndex
    {
        get => EssentialPreferenceStore.Open("tuning").GetInt("preset", 0);
        set => EssentialPreferenceStore.Open("tuning").SetInt("preset", Math.Clamp(value, 0, PitchDetector.Presets.Count - 1));
    }

    public int ReferenceHz
    {
        get => Math.Clamp(EssentialPreferenceStore.Open("tuning").GetInt("reference", 440), 400, 480);
        set => EssentialPreferenceStore.Open("tuning").SetInt("reference", Math.Clamp(value, 400, 480));
    }

    public void Start()
    {
        Stop();
        try
        {
            if (WaveInEvent.DeviceCount <= 0)
            {
                ErrorOccurred?.Invoke("利用可能なマイクデバイスが見つかりません。");
                return;
            }
            _waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 46
            };
            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null) ErrorOccurred?.Invoke("マイク入力が中断されました。");
            };
            _waveIn.StartRecording();
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"マイクを開始できませんでした: {ex.Message}");
            Stop();
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        int sampleCount = e.BytesRecorded / 2;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BitConverter.ToInt16(e.Buffer, i * 2);
            _window[_filled++] = sample;
            if (_filled == _window.Length)
            {
                var pitch = PitchDetector.DetectPitch(_window, SampleRate);
                if (pitch is null)
                {
                    _recent.Clear();
                }
                else
                {
                    if (_recent.Count > 0 && Math.Abs(PitchDetector.CentsFrom(pitch.Value, _recent.Last())) > 100)
                    {
                        _recent.Clear();
                    }
                    _recent.Enqueue(pitch.Value);
                    if (_recent.Count > 3) _recent.Dequeue();
                }

                double? stable = _recent.Count == 0
                    ? null
                    : _recent.OrderBy(x => x).ElementAt(_recent.Count / 2);

                FrequencyDetected?.Invoke(stable);
                _filled = 0;
            }
        }
    }

    public void Stop()
    {
        if (_waveIn is not null)
        {
            try { _waveIn.StopRecording(); } catch { }
            _waveIn.Dispose();
            _waveIn = null;
        }
        _filled = 0;
        _recent.Clear();
        FrequencyDetected?.Invoke(null);
    }

    public void Dispose() => Stop();
}
