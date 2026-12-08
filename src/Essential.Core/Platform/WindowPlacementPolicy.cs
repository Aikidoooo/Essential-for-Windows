namespace Essential.Core.Platform;

/// <summary>
/// ウィンドウの論理/ピクセル矩形を表す軽量値型。
/// </summary>
public readonly record struct WindowRect(int X, int Y, int Width, int Height);

/// <summary>
/// 永続化されたウィンドウ位置・サイズ・最大化状態のスナップショット。
/// </summary>
public readonly record struct SavedWindowPlacement(
    int X,
    int Y,
    int Width,
    int Height,
    bool IsMaximized);

/// <summary>
/// Windows の初回中央配置・前回位置復元・マルチディスプレイ境界クランプ・多重起動カスケードを計算するポリシー。
/// </summary>
public static class WindowPlacementPolicy
{
    public const int DefaultWidth = 1340;
    public const int DefaultHeight = 880;
    public const int MinWidth = 720;
    public const int MinHeight = 520;
    public const int CascadeStepPixels = 28;

    /// <summary>
    /// 指定された作業領域 (WorkArea) 内に収まるようサイズを調整し、中央座標を計算する（初回起動向け）。
    /// </summary>
    public static WindowRect ComputeCenteredRect(
        WindowRect workArea,
        int desiredWidth = DefaultWidth,
        int desiredHeight = DefaultHeight)
    {
        int maxW = Math.Max(MinWidth, workArea.Width - 32);
        int maxH = Math.Max(MinHeight, workArea.Height - 32);
        int width = Math.Clamp(desiredWidth, Math.Min(MinWidth, workArea.Width), Math.Min(workArea.Width, maxW));
        int height = Math.Clamp(desiredHeight, Math.Min(MinHeight, workArea.Height), Math.Min(workArea.Height, maxH));

        int x = workArea.X + Math.Max(0, (workArea.Width - width) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - height) / 2);
        return new WindowRect(x, y, width, height);
    }

    /// <summary>
    /// 保存済みウィンドウ矩形を現在の作業領域 (WorkArea) 内へ安全にクランプし、必要なら多重起動カスケードを適用する。
    /// モニター構成変更や解像度縮小後でもウィンドウが画面外へ消えないように保証する。
    /// </summary>
    public static WindowRect ClampToWorkArea(
        WindowRect requested,
        WindowRect workArea,
        int cascadeOffsetSteps = 0)
    {
        int minW = Math.Min(MinWidth, workArea.Width);
        int minH = Math.Min(MinHeight, workArea.Height);
        int width = Math.Clamp(requested.Width, minW, workArea.Width);
        int height = Math.Clamp(requested.Height, minH, workArea.Height);

        int offset = Math.Max(0, cascadeOffsetSteps) * CascadeStepPixels;
        int maxX = workArea.X + Math.Max(0, workArea.Width - width);
        int maxY = workArea.Y + Math.Max(0, workArea.Height - height);

        int x = Math.Clamp(requested.X + offset, workArea.X, maxX);
        int y = Math.Clamp(requested.Y + offset, workArea.Y, maxY);
        return new WindowRect(x, y, width, height);
    }
}
