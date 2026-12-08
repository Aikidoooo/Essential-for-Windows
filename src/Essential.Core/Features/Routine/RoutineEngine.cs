using System.Text.Json;
using Essential.Core.Profile;
using Essential.Core.Storage;

namespace Essential.Core.Features.Routine;

public enum TaskRepeat
{
    None,
    Daily,
    Weekdays,
    Weekly,
    Monthly,
    Yearly,
    Custom
}

public enum TaskStatus
{
    Pending,
    Completed,
    Expired
}

public sealed record ScheduledTask(
    string Id,
    string Title,
    string Memo,
    DateTime Start,
    DateTime End,
    bool AllDay = false,
    TaskRepeat Repeat = TaskRepeat.None,
    int RepeatDays = 1,
    DateOnly? RepeatUntil = null,
    bool NotificationEnabled = false,
    int ReminderMinutes = 0,
    int Xp = 30,
    IReadOnlySet<string>? CompletedDates = null)
{
    private static readonly IReadOnlySet<string> EmptyDates = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> Completed => CompletedDates ?? EmptyDates;
}

public sealed record TaskOccurrence(ScheduledTask Task, DateTime Start, DateTime End)
{
    public string DateKey => DateOnly.FromDateTime(Start).ToString("yyyy-MM-dd");
    public string RewardId => $"{Task.Id}:{DateKey}";

    public TaskStatus GetStatus(DateTime now)
    {
        if (Task.Completed.Contains(DateKey)) return TaskStatus.Completed;
        if (End <= now) return TaskStatus.Expired;
        return TaskStatus.Pending;
    }
}

/// <summary>
/// 日課の繰り返し発生・月末閏日補正・一覧並べ替えロジック。
/// </summary>
public static class TaskSchedule
{
    public static bool OccursOn(ScheduledTask task, DateOnly date)
    {
        var anchor = DateOnly.FromDateTime(task.Start);
        if (date < anchor) return false;
        if (task.RepeatUntil is { } until && date > until) return false;

        return task.Repeat switch
        {
            TaskRepeat.None => date == anchor,
            TaskRepeat.Daily => true,
            TaskRepeat.Weekdays => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
            TaskRepeat.Weekly => date.DayOfWeek == anchor.DayOfWeek,
            TaskRepeat.Monthly => date.Day == Math.Min(anchor.Day, DateTime.DaysInMonth(date.Year, date.Month)),
            TaskRepeat.Yearly => date.Month == anchor.Month && date.Day == Math.Min(anchor.Day, DateTime.DaysInMonth(date.Year, date.Month)),
            TaskRepeat.Custom => (date.DayNumber - anchor.DayNumber) % Math.Clamp(task.RepeatDays, 1, 365) == 0,
            _ => false
        };
    }

    public static TaskOccurrence? OccurrenceStartingOn(ScheduledTask task, DateOnly date)
    {
        if (!OccursOn(task, date)) return null;
        var start = date.ToDateTime(TimeOnly.FromDateTime(task.Start));
        var duration = task.End - task.Start;
        return new TaskOccurrence(task, start, start + duration);
    }

    public static IReadOnlyList<TaskOccurrence> OccurrencesOn(ScheduledTask task, DateOnly date)
    {
        var dayStart = date.ToDateTime(TimeOnly.MinValue);
        var dayEnd = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
        if (task.Repeat == TaskRepeat.None)
        {
            return task.Start < dayEnd && task.End > dayStart
                ? [new TaskOccurrence(task, task.Start, task.End)]
                : [];
        }

        int durationDays = Math.Max(1, (int)(task.End - task.Start).TotalDays + 1);
        var anchor = DateOnly.FromDateTime(task.Start);
        var first = date.AddDays(-durationDays) > anchor ? date.AddDays(-durationDays) : anchor;

        var list = new List<TaskOccurrence>();
        for (var cur = first; cur <= date; cur = cur.AddDays(1))
        {
            var occ = OccurrenceStartingOn(task, cur);
            if (occ is not null && occ.Start < dayEnd && occ.End > dayStart)
            {
                list.Add(occ);
            }
        }
        return list;
    }

    public static TaskOccurrence? NextOccurrence(ScheduledTask task, DateOnly from)
    {
        var anchor = DateOnly.FromDateTime(task.Start);
        var date = from > anchor ? from : anchor;
        var limit = date.AddYears(2);
        while (date <= limit && (task.RepeatUntil is null || date <= task.RepeatUntil.Value))
        {
            var occ = OccurrenceStartingOn(task, date);
            if (occ is not null) return occ;
            if (task.Repeat == TaskRepeat.None && date >= anchor) return null;
            date = date.AddDays(1);
        }
        return null;
    }

    public static TaskOccurrence? ListOccurrence(ScheduledTask task, DateTime now)
    {
        if (task.Repeat == TaskRepeat.None) return new TaskOccurrence(task, task.Start, task.End);
        var today = OccurrencesOn(task, DateOnly.FromDateTime(now));
        if (today.Count > 0) return today.MinBy(o => o.End);
        var next = NextOccurrence(task, DateOnly.FromDateTime(now));
        if (next is not null) return next;
        if (task.RepeatUntil is { } until)
        {
            var anchor = DateOnly.FromDateTime(task.Start);
            for (var d = until; d >= anchor && d >= until.AddYears(-1); d = d.AddDays(-1))
            {
                var occ = OccurrenceStartingOn(task, d);
                if (occ is not null) return occ;
            }
        }
        return null;
    }

    /// <summary>
    /// 本日未完了の残りタスク件数と、デイリーを最優先にした先頭プレビュー項目（最大 maxPreview 件）を返す。
    /// </summary>
    public static RemainingTasksSummary SelectRemainingTasks(IEnumerable<ScheduledTask> tasks, DateOnly today, int maxPreview = 2)
    {
        string todayKey = today.ToString("yyyy-MM-dd");
        var ordered = tasks
            .Where(t => !t.Completed.Contains(todayKey))
            .OrderBy(t => t.Repeat == TaskRepeat.Daily ? 0 : 1)
            .ThenBy(t => OccursOn(t, today) ? 0 : 1)
            .ThenBy(t => t.Repeat != TaskRepeat.None ? 0 : 1)
            .ThenBy(t => TimeOnly.FromDateTime(t.Start))
            .ToList();

        return new RemainingTasksSummary(
            ordered.Count,
            maxPreview > 0 ? ordered.Take(maxPreview).ToList() : []);
    }
}

public sealed record RemainingTasksSummary(int RemainingCount, IReadOnlyList<ScheduledTask> TopTasks);

/// <summary>
/// 日課タスクの永続化と完了時 XP 付与を行うストア。
/// </summary>
public sealed class TaskStore
{
    private readonly EssentialPreferenceStore _preferences;

    public TaskStore(string? dataRoot = null)
    {
        _preferences = EssentialPreferenceStore.Open("routine", dataRoot);
    }

    public List<ScheduledTask> Load()
    {
        var raw = _preferences.GetString("tasks_v2", "[]") ?? "[]";
        try
        {
            var list = JsonSerializer.Deserialize<List<ScheduledTaskDto>>(raw);
            return list?.Select(d => d.ToModel()).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void Save(IEnumerable<ScheduledTask> tasks)
    {
        var dtos = tasks.Select(ScheduledTaskDto.FromModel).ToList();
        _preferences.SetString("tasks_v2", JsonSerializer.Serialize(dtos));
    }

    public (List<ScheduledTask> Tasks, bool XpAwarded) ToggleCompleted(ScheduledTask target, DateOnly date, AppProgressStore progressStore)
    {
        var key = date.ToString("yyyy-MM-dd");
        var tasks = Load();
        var index = tasks.FindIndex(t => t.Id == target.Id);
        if (index < 0) return (tasks, false);

        var current = tasks[index];
        var nextCompleted = new HashSet<string>(current.Completed, StringComparer.Ordinal);
        bool xpAwarded = false;
        if (!nextCompleted.Remove(key))
        {
            nextCompleted.Add(key);
            xpAwarded = progressStore.AwardTaskXp($"{current.Id}:{key}", Math.Clamp(current.Xp, 1, 300));
        }
        tasks[index] = current with { CompletedDates = nextCompleted };
        Save(tasks);
        return (tasks, xpAwarded);
    }

    private sealed class ScheduledTaskDto
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Memo { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public bool AllDay { get; set; }
        public TaskRepeat Repeat { get; set; }
        public int RepeatDays { get; set; } = 1;
        public string? RepeatUntil { get; set; }
        public bool NotificationEnabled { get; set; }
        public int ReminderMinutes { get; set; }
        public int Xp { get; set; } = 30;
        public List<string> Completed { get; set; } = [];

        public ScheduledTask ToModel() => new(
            Id, Title, Memo, Start, End, AllDay, Repeat, RepeatDays,
            DateOnly.TryParse(RepeatUntil, out var u) ? u : null,
            NotificationEnabled, ReminderMinutes, Xp,
            Completed.ToHashSet(StringComparer.Ordinal));

        public static ScheduledTaskDto FromModel(ScheduledTask m) => new()
        {
            Id = m.Id,
            Title = m.Title,
            Memo = m.Memo,
            Start = m.Start,
            End = m.End,
            AllDay = m.AllDay,
            Repeat = m.Repeat,
            RepeatDays = m.RepeatDays,
            RepeatUntil = m.RepeatUntil?.ToString("yyyy-MM-dd"),
            NotificationEnabled = m.NotificationEnabled,
            ReminderMinutes = m.ReminderMinutes,
            Xp = m.Xp,
            Completed = m.Completed.ToList()
        };
    }
}
