namespace Essential.Core.Productivity;

/// <summary>
/// ホーム画面の Liquid Glass ヒーローへ表示するエネルギー・生産性・フロー指標スナップショット。
/// </summary>
public sealed record EnergyFlowSnapshot(
    int EnergyScore,
    int ProductivityPercent,
    int FlowIndex,
    int RoutineCompletedToday,
    int RoutineTotalToday,
    int TodaySteps,
    double MonthlySubscriptionYen,
    int AppLevel,
    float LevelProgress,
    string FlowStatusLabel
);

/// <summary>
/// 日課・Run歩数・XP・サブスク状態からエネルギー生産性とフロー状態を一貫計算するエンジン。
/// </summary>
public static class ProductivityFlowEngine
{
    /// <summary>
    /// 現在の活動スナップショットからエネルギー(0-100)、生産性%(0-100)、フロー指数(0-100)を算出する。
    /// </summary>
    public static EnergyFlowSnapshot Compute(
        int routineCompletedToday,
        int routineTotalToday,
        int todaySteps,
        int totalXp,
        int appLevel,
        float levelProgress,
        double monthlySubscriptionYen,
        int recentCreativeSessions)
    {
        double routineRatio = routineTotalToday > 0
            ? Math.Clamp((double)routineCompletedToday / routineTotalToday, 0.0, 1.0)
            : 0.65;

        double stepRatio = Math.Clamp(todaySteps / 8000.0, 0.0, 1.0);
        double creativeRatio = Math.Clamp(recentCreativeSessions / 4.0, 0.0, 1.0);
        double xpMomentum = Math.Clamp(levelProgress, 0.05f, 1.0f);

        int energy = (int)Math.Round(Math.Clamp(32.0 + stepRatio * 42.0 + routineRatio * 26.0, 0.0, 100.0));
        int productivity = (int)Math.Round(Math.Clamp(routineRatio * 68.0 + creativeRatio * 22.0 + xpMomentum * 10.0, 0.0, 100.0));
        int flow = (int)Math.Round(Math.Clamp(energy * 0.40 + productivity * 0.45 + creativeRatio * 15.0, 0.0, 100.0));

        string flowLabel = flow switch
        {
            >= 82 => "Deep Flow",
            >= 60 => "Steady Flow",
            >= 35 => "Warmup",
            _ => "Rest",
        };

        return new EnergyFlowSnapshot(
            EnergyScore: energy,
            ProductivityPercent: productivity,
            FlowIndex: flow,
            RoutineCompletedToday: routineCompletedToday,
            RoutineTotalToday: routineTotalToday,
            TodaySteps: todaySteps,
            MonthlySubscriptionYen: monthlySubscriptionYen,
            AppLevel: appLevel,
            LevelProgress: levelProgress,
            FlowStatusLabel: flowLabel
        );
    }
}
