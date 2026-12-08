using Essential.Core.Platform;
using Xunit;

namespace Essential.Core.Tests;

/// <summary>
/// ウィンドウ位置・サイズ計算ポリシーの単体テスト。
/// </summary>
public sealed class WindowPlacementPolicyTests
{
    [Fact]
    public void ComputeCenteredRect_CentersWithinWorkArea()
    {
        var workArea = new WindowRect(0, 0, 1920, 1032);
        var centered = WindowPlacementPolicy.ComputeCenteredRect(workArea);

        Assert.Equal(1340, centered.Width);
        Assert.Equal(880, centered.Height);
        Assert.Equal((1920 - 1340) / 2, centered.X);
        Assert.Equal((1032 - 880) / 2, centered.Y);
    }

    [Fact]
    public void ComputeCenteredRect_ShrinksGracefullyOnSmallScreens()
    {
        var smallScreen = new WindowRect(100, 40, 1280, 720);
        var centered = WindowPlacementPolicy.ComputeCenteredRect(smallScreen);

        Assert.True(centered.Width <= smallScreen.Width);
        Assert.True(centered.Height <= smallScreen.Height);
        Assert.True(centered.X >= smallScreen.X);
        Assert.True(centered.Y >= smallScreen.Y);
    }

    [Fact]
    public void ClampToWorkArea_PullsOffscreenSavedWindowBackInsideScreen()
    {
        var workArea = new WindowRect(0, 0, 1920, 1040);
        // 切断されたサブモニター上の負座標・過大サイズを想定
        var offscreen = new WindowRect(-2400, -400, 2200, 1400);
        var clamped = WindowPlacementPolicy.ClampToWorkArea(offscreen, workArea);

        Assert.Equal(0, clamped.X);
        Assert.Equal(0, clamped.Y);
        Assert.Equal(1920, clamped.Width);
        Assert.Equal(1040, clamped.Height);
    }

    [Fact]
    public void ClampToWorkArea_AppliesCascadeStepWhenMultipleInstancesExist()
    {
        var workArea = new WindowRect(0, 0, 1920, 1040);
        var saved = new WindowRect(200, 100, 1340, 880);
        var cascaded = WindowPlacementPolicy.ClampToWorkArea(saved, workArea, cascadeOffsetSteps: 1);

        Assert.Equal(228, cascaded.X);
        Assert.Equal(128, cascaded.Y);
        Assert.Equal(1340, cascaded.Width);
        Assert.Equal(880, cascaded.Height);
    }
}
