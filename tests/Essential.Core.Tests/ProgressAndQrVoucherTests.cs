using System.Security.Cryptography;
using System.Text;
using Essential.Core.Appearance;
using Essential.Core.Design;
using Essential.Core.Productivity;
using Essential.Core.Profile;
using Essential.Core.Qr;
using Essential.Core.Storage;
using Xunit;

namespace Essential.Core.Tests;

public sealed class ProgressAndQrVoucherTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"essential_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    [Fact]
    public void アプリレベル計算と最大LV60境界が仕様どおり動作する()
    {
        Assert.Equal(50, AppLevelCalculator.RequiredAppXp(1));
        Assert.Equal(0, AppLevelCalculator.RequiredAppXp(60));
        Assert.Equal(0, AppLevelCalculator.RequiredAppXp(0));

        var lv1 = AppLevelCalculator.CalculateAppLevel(0);
        Assert.Equal(1, lv1.Level);
        Assert.Equal(0, lv1.PointsInLevel);

        var lv60 = AppLevelCalculator.CalculateAppLevel(AppLevelCalculator.MaxAppLevelMinXp + 100);
        Assert.Equal(60, lv60.Level);
        Assert.Equal(1f, lv60.Progress);
    }

    [Fact]
    public void マインスイーパーのXP換算が一致する()
    {
        Assert.Equal(35, AppLevelCalculator.MinesweeperXp(8, 8));
        Assert.Equal(42, AppLevelCalculator.MinesweeperXp(9, 9));
        Assert.Equal(50, AppLevelCalculator.MinesweeperXp(12, 12));
        Assert.Equal(100, AppLevelCalculator.MinesweeperXp(12, 24));
        Assert.Equal(100, AppLevelCalculator.MinesweeperXp(24, 12));
    }

    [Fact]
    public void RSA3072署名付きXPとデザインバウチャーが検証および改ざん拒否できる()
    {
        using var rsa = RSA.Create(3072);
        var pub = rsa.ExportParameters(false);
        string modulusBase64 = Convert.ToBase64String(pub.Modulus!);

        string uuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        long now = 1_800_000_000L;
        string xpPayloadStr = $"1|jp.essential.app|{uuid}|1200|{now}|{now + 86400}";
        byte[] xpPayload = Encoding.ASCII.GetBytes(xpPayloadStr);
        byte[] xpSig = rsa.SignData(xpPayload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        string xpQr = XpVoucher.Prefix + ToBase64Url(xpPayload) + "." + ToBase64Url(xpSig);

        var grant = XpVoucher.Verify(xpQr, modulusBase64, now + 10);
        Assert.Equal(1200, grant.Points);
        Assert.Equal(uuid, grant.Id);

        // 期限切れを拒否
        Assert.Throws<ArgumentException>(() => XpVoucher.Verify(xpQr, modulusBase64, now + 90000));

        // 改ざんを拒否
        string tampered = xpQr[..^4] + "AAAA";
        Assert.Throws<ArgumentException>(() => XpVoucher.Verify(tampered, modulusBase64, now + 10));

        // デザインQRテスト
        string dUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string dPayloadStr = $"1|jp.essential.app|app-design|{dUuid}|mint|{now}|{now}|{now + 86400}";
        byte[] dPayload = Encoding.ASCII.GetBytes(dPayloadStr);
        byte[] dSig = rsa.SignData(dPayload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        string designQr = DesignVoucher.Prefix + ToBase64Url(dPayload) + "." + ToBase64Url(dSig);

        var dGrant = DesignVoucher.Verify(designQr, modulusBase64, AppThemeCatalog.SupportedDesignIds, now + 10);
        Assert.Equal("mint", dGrant.DesignId);
    }

    [Fact]
    public void TaskXpの二重付与が防止され生産性フローが計算される()
    {
        Directory.CreateDirectory(_tempDir);
        var pPrefs = EssentialPreferenceStore.OpenIsolated(Path.Combine(_tempDir, "prog.json"));
        var rPrefs = EssentialPreferenceStore.OpenIsolated(Path.Combine(_tempDir, "routine.json"));
        var dPrefs = EssentialPreferenceStore.OpenIsolated(Path.Combine(_tempDir, "design.json"));
        var designStore = new AppDesignAccessStore(dPrefs, pPrefs);
        var store = new AppProgressStore(pPrefs, rPrefs, designStore);

        Assert.True(store.AwardTaskXp("t1:2026-12-06", 50));
        Assert.False(store.AwardTaskXp("t1:2026-12-06", 50));
        Assert.Equal(50, store.LoadXp());

        var snap = ProductivityFlowEngine.Compute(3, 4, 6500, 50, 1, 0.5f, 1980, 2);
        Assert.InRange(snap.EnergyScore, 1, 100);
        Assert.InRange(snap.ProductivityPercent, 1, 100);
        Assert.InRange(snap.FlowIndex, 1, 100);
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
