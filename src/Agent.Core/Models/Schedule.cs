namespace Agent.Core.Models;

/// <summary>スケジュールの繰り返し方（Issue #32）。</summary>
public enum ScheduleRecurrence
{
    /// <summary>毎週、指定した曜日の指定時刻に発火する。</summary>
    Weekly,
    /// <summary>一回限り。発火して実行が始まったら無効化される。</summary>
    Once,
}

/// <summary>
/// 定時実行のスケジュール（Issue #32）。スケジュール1つに枠組み1つを持ち、
/// 長期ゴールは「繰り返しの仕事そのもの」、目的は毎回共通、ロードマップは
/// 実行回ごとに作り直し、報告・履歴は実行回ごとに枠組みへ積み上がる。
/// 時刻になったら常駐ループが実行キューへ入れ、作業中なら順番待ちする
/// （並列実行はしない）。今回分が達成したら次回待ちに戻り、待機中は
/// LLM を呼ばない。
/// </summary>
public sealed class GoalSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>このスケジュールが実行する枠組みの Id（スケジュール1つに枠組み1つ）。</summary>
    public string FrameworkId { get; set; } = string.Empty;

    public ScheduleRecurrence Recurrence { get; set; } = ScheduleRecurrence.Weekly;

    /// <summary>発火する曜日（毎週の場合。複数可。一回限りで日付未指定の場合も使う）。</summary>
    public List<DayOfWeek> DaysOfWeek { get; set; } = new();

    /// <summary>発火時刻（ローカル時刻の "HH:mm"）。</summary>
    public string TimeOfDay { get; set; } = "09:00";

    /// <summary>
    /// 一回限りの発火日時（日付まで指定された場合）。null の一回限りは、
    /// 曜日・時刻の直近の到来で1回だけ発火する。
    /// </summary>
    public DateTimeOffset? OnceAt { get; set; }

    /// <summary>有効かどうか。取消・一回限りの実行開始で false になる（記録は残る）。</summary>
    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>
    /// 最後に発火した「予定時刻」。寝過ごし判定の基準で、これより後の予定時刻が
    /// 現在時刻以前にあれば発火する。溜まった分は直近1回分だけ実行するため、
    /// 発火時は最新の予定時刻まで進める。
    /// </summary>
    public DateTimeOffset? LastFiredScheduledFor { get; set; }

    /// <summary>最後に発火した実時刻（表示用）。</summary>
    public DateTimeOffset? LastFiredAt { get; set; }

    /// <summary>取り消された日時（取消の場合）。</summary>
    public DateTimeOffset? CancelledAt { get; set; }
}

/// <summary>
/// 実行キューの1件（発火済みで実行待ちの定時実行）。状態に保存され、
/// 一時停止・確認待ち・他枠組みの作業中はここに溜まり、条件が解けたら
/// 先頭から順番に実行される。同じスケジュールの分は1件に集約する。
/// </summary>
public sealed class ScheduledRunQueueItem
{
    public string ScheduleId { get; set; } = string.Empty;
    public string FrameworkId { get; set; } = string.Empty;
    /// <summary>発火した予定時刻（寝過ごしの場合は本来の予定時刻）。</summary>
    public DateTimeOffset ScheduledFor { get; set; }
    /// <summary>キューへ入った実時刻。</summary>
    public DateTimeOffset EnqueuedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// スケジュールの予定時刻の計算（Issue #32）。現在時刻は引数で受け取るため、
/// テストでは任意の時刻で判定できる。時刻はローカル時刻として扱い、
/// 予定時刻のオフセットは基準時刻のオフセットを引き継ぐ。
/// </summary>
public static class ScheduleCalculator
{
    /// <summary>"HH:mm"（"H:mm" も可）を時刻として解釈する。解釈できなければ null。</summary>
    public static TimeOnly? ParseTimeOfDay(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        var parts = value.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], out var hour)
            || !int.TryParse(parts[1], out var minute)
            || hour is < 0 or > 23 || minute is < 0 or > 59)
        {
            return null;
        }
        return new TimeOnly(hour, minute);
    }

    /// <summary>
    /// 曜日指定の文字列を解釈する。日本語（月／火／水／木／金／土／日、「月曜日」
    /// 「平日」「毎日」も可）と英語（Mon／Monday 等、区切りは空白・読点・カンマ・
    /// スラッシュ）に対応する。解釈できない要素があれば null を返す。
    /// </summary>
    public static List<DayOfWeek>? ParseDaysOfWeek(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return null;
        }
        if (value.Contains("平日"))
        {
            return new List<DayOfWeek>
            {
                DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                DayOfWeek.Thursday, DayOfWeek.Friday,
            };
        }
        if (value.Contains("毎日"))
        {
            return Enum.GetValues<DayOfWeek>().ToList();
        }
        var days = new List<DayOfWeek>();
        foreach (var token in value.Split(
                     new[] { ' ', '　', '、', '・', ',', '/', '／', ';', '；' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var day = ParseDayToken(token);
            if (day is null)
            {
                return null;
            }
            if (!days.Contains(day.Value))
            {
                days.Add(day.Value);
            }
        }
        return days.Count == 0 ? null : days;
    }

    private static DayOfWeek? ParseDayToken(string token)
    {
        // 「月曜日」「月曜」→「月」に寄せる（「日曜日」→「日」）
        var normalized = token.Trim();
        if (normalized.EndsWith("曜日"))
        {
            normalized = normalized[..^2];
        }
        else if (normalized.EndsWith('曜'))
        {
            normalized = normalized[..^1];
        }
        return normalized switch
        {
            "月" => DayOfWeek.Monday,
            "火" => DayOfWeek.Tuesday,
            "水" => DayOfWeek.Wednesday,
            "木" => DayOfWeek.Thursday,
            "金" => DayOfWeek.Friday,
            "土" => DayOfWeek.Saturday,
            "日" => DayOfWeek.Sunday,
            _ => Enum.TryParse<DayOfWeek>(token, ignoreCase: true, out var parsed)
                 || TryParseEnglishAbbreviation(token, out parsed)
                ? parsed
                : null,
        };
    }

    private static bool TryParseEnglishAbbreviation(string token, out DayOfWeek day)
    {
        day = token.Trim().ToLowerInvariant() switch
        {
            "mon" => DayOfWeek.Monday,
            "tue" or "tues" => DayOfWeek.Tuesday,
            "wed" => DayOfWeek.Wednesday,
            "thu" or "thur" or "thurs" => DayOfWeek.Thursday,
            "fri" => DayOfWeek.Friday,
            "sat" => DayOfWeek.Saturday,
            "sun" => DayOfWeek.Sunday,
            _ => (DayOfWeek)(-1),
        };
        return Enum.IsDefined(day);
    }

    /// <summary>繰り返し方の文字列を解釈する（weekly／毎週／once／一回限り 等）。</summary>
    public static ScheduleRecurrence? ParseRecurrence(string? text)
    {
        var value = (text ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "" or "weekly" or "毎週" or "週次" => ScheduleRecurrence.Weekly,
            "once" or "one-time" or "onetime" or "一回限り" or "1回限り" or "一度だけ"
                or "単発" => ScheduleRecurrence.Once,
            _ => null,
        };
    }

    /// <summary>
    /// 次回の予定時刻（now より後で最も近いもの）。無効なスケジュールや、
    /// 過ぎた一回限りでは null。発火済み（LastFiredScheduledFor 以前）の
    /// 予定時刻は返さない。
    /// </summary>
    public static DateTimeOffset? NextFireAt(GoalSchedule schedule, DateTimeOffset now)
    {
        if (!schedule.Enabled)
        {
            return null;
        }
        if (schedule.OnceAt is { } onceAt)
        {
            return onceAt > now && !AlreadyFired(schedule, onceAt) ? onceAt : null;
        }
        var time = ParseTimeOfDay(schedule.TimeOfDay);
        if (time is null || schedule.DaysOfWeek.Count == 0)
        {
            return null;
        }
        // 今日から8日先まで見れば、曜日指定の次回は必ず見つかる
        for (var offset = 0; offset <= 8; offset++)
        {
            var candidate = AtTime(now.AddDays(offset), time.Value);
            if (candidate > now
                && schedule.DaysOfWeek.Contains(candidate.DayOfWeek)
                && !AlreadyFired(schedule, candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// 発火すべき予定時刻（now 以前で最も新しい、まだ発火していないもの）。
    /// アプリ停止中に複数回分が溜まっていても直近1回分だけを返す
    /// （寝過ごしは1回分だけ実行する）。登録時刻以前の予定時刻は対象外
    /// （登録直後に過去分で発火しないため）。無ければ null。
    /// </summary>
    public static DateTimeOffset? DueOccurrence(GoalSchedule schedule, DateTimeOffset now)
    {
        if (!schedule.Enabled)
        {
            return null;
        }
        if (schedule.OnceAt is { } onceAt)
        {
            return onceAt <= now && onceAt > schedule.CreatedAt
                   && !AlreadyFired(schedule, onceAt)
                ? onceAt
                : null;
        }
        var time = ParseTimeOfDay(schedule.TimeOfDay);
        if (time is null || schedule.DaysOfWeek.Count == 0)
        {
            return null;
        }
        // 今日から遡って最も新しい予定時刻を探す（曜日指定なら8日以内に必ずある）
        for (var offset = 0; offset >= -8; offset--)
        {
            var candidate = AtTime(now.AddDays(offset), time.Value);
            if (candidate <= now
                && schedule.DaysOfWeek.Contains(candidate.DayOfWeek))
            {
                return candidate > schedule.CreatedAt
                       && !AlreadyFired(schedule, candidate)
                    ? candidate
                    : null;
            }
        }
        return null;
    }

    private static bool AlreadyFired(GoalSchedule schedule, DateTimeOffset occurrence) =>
        schedule.LastFiredScheduledFor is { } last && occurrence <= last;

    private static DateTimeOffset AtTime(DateTimeOffset day, TimeOnly time) =>
        new(day.Year, day.Month, day.Day, time.Hour, time.Minute, 0, day.Offset);

    /// <summary>曜日の日本語1文字表記。</summary>
    public static string DayLabel(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "月",
        DayOfWeek.Tuesday => "火",
        DayOfWeek.Wednesday => "水",
        DayOfWeek.Thursday => "木",
        DayOfWeek.Friday => "金",
        DayOfWeek.Saturday => "土",
        DayOfWeek.Sunday => "日",
        _ => day.ToString(),
    };

    /// <summary>スケジュールの人間可読な要約（例: 毎週 月曜 09:00／一回限り 2026/12/14(月) 09:00）。</summary>
    public static string Describe(GoalSchedule schedule)
    {
        if (schedule.OnceAt is { } onceAt)
        {
            return $"一回限り {onceAt:yyyy/MM/dd}({DayLabel(onceAt.DayOfWeek)}) {onceAt:HH:mm}";
        }
        var days = string.Join("・", schedule.DaysOfWeek
            .OrderBy(d => ((int)d + 6) % 7)
            .Select(d => $"{DayLabel(d)}曜"));
        return schedule.Recurrence == ScheduleRecurrence.Once
            ? $"一回限り {days} {schedule.TimeOfDay}"
            : $"毎週 {days} {schedule.TimeOfDay}";
    }
}
