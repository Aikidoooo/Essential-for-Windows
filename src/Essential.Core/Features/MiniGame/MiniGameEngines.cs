using Essential.Core.Profile;
using Essential.Core.Storage;

namespace Essential.Core.Features.MiniGame;

#region マインスイーパー (PC版 24×12 固定)

public enum MinesweeperState { Playing, Won, Lost }

public sealed class MinesweeperCell
{
    public bool IsMine { get; set; }
    public bool IsRevealed { get; set; }
    public bool IsFlagged { get; set; }
    public int AdjacentMines { get; set; }
}

/// <summary>
/// PC版 24列×12行（地雷40個）固定のマインスイーパーゲームロジック。
/// 初回クリック位置と周囲3×3を安全地帯として地雷を配置し、コード開示（両クリック/数字クリック周囲開示）に対応する。
/// </summary>
public sealed class MinesweeperGame
{
    public const int DefaultColumns = 24;
    public const int DefaultRows = 12;
    public const int DefaultMines = 40;

    public int Columns { get; }
    public int Rows { get; }
    public int MineCount { get; }
    public MinesweeperState State { get; private set; } = MinesweeperState.Playing;
    public MinesweeperCell[,] Grid { get; }
    public bool HasStarted => _minesPlaced;

    private bool _minesPlaced;
    private readonly Random _random;

    public MinesweeperGame(int columns = DefaultColumns, int rows = DefaultRows, int mines = DefaultMines, Random? random = null)
    {
        Columns = columns;
        Rows = rows;
        MineCount = Math.Clamp(mines, 1, Math.Max(1, columns * rows - 9));
        _random = random ?? Random.Shared;
        Grid = new MinesweeperCell[rows, columns];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < columns; c++)
                Grid[r, c] = new MinesweeperCell();
    }

    public int FlagCount
    {
        get
        {
            int count = 0;
            for (int r = 0; r < Rows; r++)
                for (int c = 0; c < Columns; c++)
                    if (Grid[r, c].IsFlagged) count++;
            return count;
        }
    }

    public int RemainingMines => MineCount - FlagCount;

    public int RevealedSafeCount
    {
        get
        {
            int count = 0;
            for (int r = 0; r < Rows; r++)
                for (int c = 0; c < Columns; c++)
                    if (Grid[r, c].IsRevealed && !Grid[r, c].IsMine) count++;
            return count;
        }
    }

    public int TotalSafeCells => Columns * Rows - MineCount;

    public void ToggleFlag(int row, int col)
    {
        if (State != MinesweeperState.Playing || !InBounds(row, col)) return;
        var cell = Grid[row, col];
        if (cell.IsRevealed) return;
        if (!cell.IsFlagged && FlagCount >= MineCount) return;
        cell.IsFlagged = !cell.IsFlagged;
    }

    public void Reveal(int row, int col)
    {
        if (State != MinesweeperState.Playing || !InBounds(row, col)) return;
        var cell = Grid[row, col];
        if (cell.IsFlagged) return;

        if (cell.IsRevealed)
        {
            ChordReveal(row, col);
            return;
        }

        if (!_minesPlaced)
        {
            PlaceMines(row, col);
            _minesPlaced = true;
        }

        if (cell.IsMine)
        {
            cell.IsRevealed = true;
            RevealAllMines();
            State = MinesweeperState.Lost;
            return;
        }

        FloodReveal(row, col);
        if (IsCleared()) State = MinesweeperState.Won;
    }

    /// <summary>
    /// 既に開かれた数字マスに対し、周囲の旗数と数字が一致する場合に未開かつ旗なしの隣接マスを一括開示する。
    /// </summary>
    public void ChordReveal(int row, int col)
    {
        if (State != MinesweeperState.Playing || !InBounds(row, col)) return;
        var center = Grid[row, col];
        if (!center.IsRevealed || center.AdjacentMines <= 0) return;

        int adjFlags = 0;
        for (int dr = -1; dr <= 1; dr++)
        {
            for (int dc = -1; dc <= 1; dc++)
            {
                if (dr == 0 && dc == 0) continue;
                int nr = row + dr, nc = col + dc;
                if (InBounds(nr, nc) && Grid[nr, nc].IsFlagged) adjFlags++;
            }
        }
        if (adjFlags != center.AdjacentMines) return;

        for (int dr = -1; dr <= 1; dr++)
        {
            for (int dc = -1; dc <= 1; dc++)
            {
                if (dr == 0 && dc == 0) continue;
                int nr = row + dr, nc = col + dc;
                if (!InBounds(nr, nc)) continue;
                var n = Grid[nr, nc];
                if (n.IsRevealed || n.IsFlagged) continue;
                if (n.IsMine)
                {
                    n.IsRevealed = true;
                    RevealAllMines();
                    State = MinesweeperState.Lost;
                    return;
                }
                FloodReveal(nr, nc);
            }
        }

        if (IsCleared()) State = MinesweeperState.Won;
    }

    private void FloodReveal(int startRow, int startCol)
    {
        var queue = new Queue<(int R, int C)>();
        queue.Enqueue((startRow, startCol));
        while (queue.Count > 0)
        {
            var (cr, cc) = queue.Dequeue();
            var cur = Grid[cr, cc];
            if (cur.IsRevealed || cur.IsFlagged || cur.IsMine) continue;
            cur.IsRevealed = true;
            if (cur.AdjacentMines == 0)
            {
                for (int dr = -1; dr <= 1; dr++)
                {
                    for (int dc = -1; dc <= 1; dc++)
                    {
                        int nr = cr + dr, nc = cc + dc;
                        if (InBounds(nr, nc) && !Grid[nr, nc].IsRevealed && !Grid[nr, nc].IsMine && !Grid[nr, nc].IsFlagged)
                            queue.Enqueue((nr, nc));
                    }
                }
            }
        }
    }

    private void PlaceMines(int safeRow, int safeCol)
    {
        var safeZone = new HashSet<(int R, int C)>();
        for (int dr = -1; dr <= 1; dr++)
            for (int dc = -1; dc <= 1; dc++)
                if (InBounds(safeRow + dr, safeCol + dc))
                    safeZone.Add((safeRow + dr, safeCol + dc));

        var candidates = new List<(int R, int C)>();
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Columns; c++)
                if (!safeZone.Contains((r, c))) candidates.Add((r, c));

        for (int i = 0; i < MineCount && candidates.Count > 0; i++)
        {
            int idx = _random.Next(candidates.Count);
            var (mr, mc) = candidates[idx];
            candidates.RemoveAt(idx);
            Grid[mr, mc].IsMine = true;
        }

        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Columns; c++)
            {
                if (Grid[r, c].IsMine) continue;
                int count = 0;
                for (int dr = -1; dr <= 1; dr++)
                    for (int dc = -1; dc <= 1; dc++)
                        if (InBounds(r + dr, c + dc) && Grid[r + dr, c + dc].IsMine) count++;
                Grid[r, c].AdjacentMines = count;
            }
        }
    }

    private void RevealAllMines()
    {
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Columns; c++)
                if (Grid[r, c].IsMine) Grid[r, c].IsRevealed = true;
    }

    private bool IsCleared()
    {
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Columns; c++)
                if (!Grid[r, c].IsMine && !Grid[r, c].IsRevealed) return false;
        return true;
    }

    private bool InBounds(int r, int c) => r >= 0 && r < Rows && c >= 0 && c < Columns;
}

#endregion

#region プレイ時間XP集計 (どすこいオンライン)

/// <summary>
/// ミニゲームのアクティブ時間 (30秒単位) に応じてアプリ XP を付与するトラッカー。
/// </summary>
public sealed class GamePlayXpTracker
{
    private readonly string _gameId;
    private readonly int _pointsPerInterval;
    private readonly EssentialPreferenceStore _prefs;
    private readonly AppProgressStore _progress;
    private long _remainingMs;
    private DateTimeOffset? _lastTick;

    public GamePlayXpTracker(string gameId, int pointsPer30Seconds, string? dataRoot = null)
    {
        _gameId = gameId;
        _pointsPerInterval = pointsPer30Seconds;
        _prefs = EssentialPreferenceStore.Open("game_play_xp", dataRoot);
        _progress = new AppProgressStore(dataRoot);
        _remainingMs = Math.Clamp(_prefs.GetLong(_gameId, 0L), 0L, 29999L);
    }

    public int Tick(bool active)
    {
        var now = DateTimeOffset.UtcNow;
        if (!active)
        {
            _lastTick = null;
            return 0;
        }
        if (_lastTick is null)
        {
            _lastTick = now;
            return 0;
        }
        long elapsed = Math.Max(0L, (long)(now - _lastTick.Value).TotalMilliseconds);
        _lastTick = now;
        _remainingMs += elapsed;
        long intervals = _remainingMs / 30_000L;
        int awarded = 0;
        if (intervals > 0)
        {
            awarded = (int)(intervals * _pointsPerInterval);
            _progress.AddXp(awarded);
        }
        _remainingMs %= 30_000L;
        _prefs.SetLong(_gameId, _remainingMs);
        return awarded;
    }
}

#endregion
