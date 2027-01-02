using System.Globalization;

namespace Agent.Core.Models;

/// <summary>登録時点で検証した定義。保存するのは従来どおり GoalSchedule のみ。</summary>
internal sealed class ScheduleDefinition
{
    private readonly GoalSchedule _schedule;
    public DateTimeOffset NextFireAt { get; }

    private ScheduleDefinition(GoalSchedule schedule)
    {
        _schedule = schedule;
        NextFireAt = ScheduleCalculator.NextFireAt(schedule, schedule.CreatedAt)
            ?? throw new ArgumentException("次回の実行時刻を決定できません。");
    }

    public GoalSchedule BuildSchedule() => new()
    {
        Recurrence = _schedule.Recurrence,
        DaysOfWeek = [.. _schedule.DaysOfWeek],
        TimeOfDay = _schedule.TimeOfDay,
        OnceAt = _schedule.OnceAt,
        CreatedAt = _schedule.CreatedAt,
    };

    // 窓口の文字列を型付きの入力に変換する。日時は現在と同じオフセットの壁時計。
    public static ScheduleDefinition Parse(string? daysOfWeek, string? timeOfDay,
        string? recurrence, string? onceAt, DateTimeOffset now)
    {
        DateTimeOffset? at = null;
        if (!string.IsNullOrWhiteSpace(onceAt))
        {
            if (!DateTime.TryParseExact(onceAt.Trim(), ["yyyy-M-d H:mm", "yyyy/M/d H:mm", "yyyy-M-d'T'H:mm"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallClock))
            {
                throw new ArgumentException($"一回限りの発火日時を解釈できませんでした: {onceAt}。" +
                    "\"2026-12-14 09:00\" のような形式で指定してください。登録していません。");
            }
            at = new DateTimeOffset(wallClock, now.Offset);
        }
        var repeat = at.HasValue && string.IsNullOrWhiteSpace(recurrence)
            ? ScheduleRecurrence.Once
            : ScheduleCalculator.ParseRecurrence(recurrence)
              ?? throw new ArgumentException($"繰り返し方を解釈できませんでした: {recurrence}。" +
                  "weekly（毎週）または once（一回限り）で指定してください。登録していません。");
        List<DayOfWeek> days = string.IsNullOrWhiteSpace(daysOfWeek) ? []
            : ScheduleCalculator.ParseDaysOfWeek(daysOfWeek)
              ?? throw new ArgumentException($"発火する曜日を解釈できませんでした: {daysOfWeek}。" +
                  "「月」「月・水・金」「平日」のような形式で指定してください。登録していません。");
        return Create(repeat, days, timeOfDay, at, now);
    }

    // 直接呼び出しと窓口で共通の登録条件。
    public static ScheduleDefinition Create(ScheduleRecurrence recurrence,
        IReadOnlyList<DayOfWeek> daysOfWeek, string? timeOfDay, DateTimeOffset? onceAt,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(daysOfWeek);
        if (!Enum.IsDefined(recurrence))
            throw new ArgumentException("繰り返し方が不正です。");
        var days = daysOfWeek.Distinct().ToList();
        TimeOnly time;
        if (onceAt is { } at)
        {
            if (recurrence != ScheduleRecurrence.Once || days.Count != 0 || !string.IsNullOrWhiteSpace(timeOfDay))
                throw new ArgumentException("一回限りの発火日時には毎週・曜日・時刻を併記できません。");
            if (at <= now)
                throw new ArgumentException($"一回限りの発火日時 {at:yyyy/MM/dd HH:mm} は既に過ぎているため、登録しませんでした。未来の日時を指定してください。");
            time = TimeOnly.FromDateTime(at.DateTime);
        }
        else
        {
            if (days.Count == 0 || days.Any(day => !Enum.IsDefined(day)))
                throw new ArgumentException("有効な発火曜日を指定してください。");
            time = ScheduleCalculator.ParseTimeOfDay(timeOfDay)
                ?? throw new ArgumentException($"発火時刻を解釈できませんでした: {timeOfDay}。" +
                    "\"09:00\" のような形式で指定してください。登録していません。");
        }
        return new ScheduleDefinition(new GoalSchedule
        {
            Recurrence = recurrence,
            DaysOfWeek = days,
            TimeOfDay = time.ToString("HH:mm", CultureInfo.InvariantCulture),
            OnceAt = onceAt,
            CreatedAt = now,
        });
    }
}
