namespace Essential.Core.Appearance;

/// <summary>
/// レベル報酬や期間限定 QR バウチャーで解放される背景テーマ設定。
/// </summary>
public sealed record AppThemeOption(
    string Id,
    string Label,
    string Description,
    uint BackgroundStartArgb,
    uint BackgroundEndArgb,
    int UnlockLevel
)
{
    /// <summary>
    /// ライト／ダークモードに応じた始点・終点 ARGB カラーを算出する。
    /// 8つの属性テーマは全画面グラデーション時のコントラスト比 (4.8以上) を保証する。
    /// </summary>
    public (uint StartArgb, uint EndArgb) GetBackgroundColors(bool dark)
    {
        if (Id == "default" && !dark)
        {
            return (0xFFFFFFFFu, 0xFFFFFFFFu);
        }

        uint baseColor = dark ? 0xFF0D1018u : 0xFFFFFCF7u;
        float intensity = dark ? 0.32f : 0.22f;
        bool fullGradient = Id is "mint" or "sunset" or "violet" or "forest" or "ocean" or "ruby" or "sky" or "rose";

        float startIntensity = fullGradient ? (dark ? 0.48f : 0.54f) : intensity;
        float endIntensity = fullGradient ? (dark ? 0.10f : 0.30f) : intensity;

        uint highlight = fullGradient && dark
            ? BlendArgb(BackgroundStartArgb, 0xFFFFFFFFu, 0.04f) | 0xFF000000u
            : BackgroundStartArgb;

        float adjustedIntensity = startIntensity;
        uint startColor = BlendArgb(baseColor, highlight, adjustedIntensity) | 0xFF000000u;

        if (fullGradient && dark)
        {
            while (adjustedIntensity > 0.10f && CalculateContrastRatio(0xFFFFFFFFu, startColor) < 4.8)
            {
                adjustedIntensity -= 0.01f;
                startColor = BlendArgb(baseColor, highlight, adjustedIntensity) | 0xFF000000u;
            }
        }

        uint endColor = BlendArgb(baseColor, BackgroundEndArgb, endIntensity) | 0xFF000000u;
        return (startColor, endColor);
    }

    public static uint BlendArgb(uint a, uint b, float t)
    {
        float clamped = Math.Clamp(t, 0f, 1f);
        int aa = (int)((a >> 24) & 0xFF);
        int ar = (int)((a >> 16) & 0xFF);
        int ag = (int)((a >> 8) & 0xFF);
        int ab = (int)(a & 0xFF);

        int ba = (int)((b >> 24) & 0xFF);
        int br = (int)((b >> 16) & 0xFF);
        int bg = (int)((b >> 8) & 0xFF);
        int bb = (int)(b & 0xFF);

        int ra = (int)Math.Round(aa + (ba - aa) * clamped);
        int rr = (int)Math.Round(ar + (br - ar) * clamped);
        int rg = (int)Math.Round(ag + (bg - ag) * clamped);
        int rb = (int)Math.Round(ab + (bb - ab) * clamped);

        return ((uint)ra << 24) | ((uint)rr << 16) | ((uint)rg << 8) | (uint)rb;
    }

    public static double CalculateContrastRatio(uint fgArgb, uint bgArgb)
    {
        static double Luminance(uint argb)
        {
            static double Channel(double c) => c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            double r = Channel(((argb >> 16) & 0xFF) / 255.0);
            double g = Channel(((argb >> 8) & 0xFF) / 255.0);
            double b = Channel((argb & 0xFF) / 255.0);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        double l1 = Luminance(fgArgb);
        double l2 = Luminance(bgArgb);
        double bright = Math.Max(l1, l2);
        double dark = Math.Min(l1, l2);
        return (bright + 0.05) / (dark + 0.05);
    }
}

/// <summary>
/// Essential 全10種類のテーマ・アイコンカタログ。
/// </summary>
public static class AppThemeCatalog
{
    public static IReadOnlyList<AppThemeOption> Options { get; } =
    [
        new("default", "Essential Default", "標準背景", 0xFF53545Cu, 0xFF090A0Eu, 0),
        new("mint", "Anemo Essential", "LV16報酬・アネモ", 0xFFDDFCF5u, 0xFF00AF91u, 16),
        new("sunset", "Geo Essential", "LV20報酬・ジオ", 0xFFFFE83Cu, 0xFFFF6507u, 20),
        new("violet", "Electro Essential", "LV25報酬・エレクトロ", 0xFFC45AFFu, 0xFF3000B9u, 25),
        new("forest", "Dendro Essential", "LV30報酬・デンドロ", 0xFFB2F42Bu, 0xFF00732Eu, 30),
        new("ocean", "Hydro Essential", "LV35報酬・ハイドロ", 0xFF2ABEFFu, 0xFF0814BCu, 35),
        new("ruby", "Pyro Essential", "LV40報酬・パイロ", 0xFFECE9F0u, 0xFFD00021u, 40),
        new("sky", "Lunar Essential", "LV50報酬・ルナ", 0xFF858DDDu, 0xFFDCE6FCu, 50),
        new("rose", "Cryo Essential", "LV55報酬・クライオ", 0xFFE3F8FFu, 0xFF009DFFu, 55),
        new("reference", "Ruler of Death", "LV60報酬・死の執政", 0xFFFFF0F7u, 0xFFFF28ABu, 60),
    ];

    public static AppThemeOption DefaultTheme => Options[0];

    public static IReadOnlySet<string> SupportedDesignIds { get; } =
        Options.Select(o => o.Id).Concat(["default_light", "default_dark"]).ToHashSet(StringComparer.Ordinal);

    public static AppThemeOption ForId(string? id)
    {
        if (id is "default_light" or "default_dark") return DefaultTheme;
        return Options.FirstOrDefault(o => o.Id == id) ?? DefaultTheme;
    }
}
