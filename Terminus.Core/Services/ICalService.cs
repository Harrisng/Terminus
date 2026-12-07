using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using NodaTime;
using Terminus.Core.Models;

namespace Terminus.Core.Services;

/// <summary>
/// Service for fetching and parsing iCal calendar data.
/// Handles course schedules and public holidays with proper timezone conversion.
/// </summary>
public partial class ICalService
{
    private static readonly DateTimeZone HongKongTimeZone = DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"];
    private readonly HttpClient _httpClient;

    public ICalService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// Fetches and parses calendar from a webcal:// or https:// URL.
    /// Expands recurring events (RRULE), handles exclusions (EXDATE), and modifications (RECURRENCE-ID).
    /// Converts all events to Hong Kong timezone.
    /// </summary>
    /// <param name="url">Calendar URL (webcal:// will be converted to https://)</param>
    /// <param name="daysAhead">If non-null, only expand occurrences within [today, today+daysAhead].
    /// Use 1 for fast startup (today+tomorrow only). Null = full 4-year range.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of calendar events with qualification status</returns>
    public async Task<List<Models.CalendarEvent>> FetchCalendarAsync(string url, int? daysAhead = null, CancellationToken cancellationToken = default)
    {
        // Convert webcal:// to https://
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url.Substring(9);
        }

        var rangeLabel = daysAhead.HasValue ? $"今天+{daysAhead.Value}天" : "完整4年範圍";
        LoggerService.Info($"ICalService: 開始抓取日曆 ({rangeLabel}), URL={url.Substring(0, Math.Min(80, url.Length))}...");

        var icalContent = await _httpClient.GetStringAsync(url, cancellationToken);

        LoggerService.Info($"ICalService: 收到回應, 長度={icalContent.Length} 字元");

        if (icalContent.Length == 0)
        {
            LoggerService.Warn("ICalService: 回應內容為空");
            return new List<Models.CalendarEvent>();
        }

        var calendar = Calendar.Load(icalContent);

        LoggerService.Info($"ICalService: 解析完成, 原始事件數={calendar.Events.Count}");

        var events = new List<Models.CalendarEvent>();

        // Use a reasonable date range instead of MinValue/MaxValue to avoid NodaTime overflow
        // When daysAhead is specified, only expand a small range for fast startup
        var rangeStart = new CalDateTime(DateTime.Today.AddDays(-1));
        var rangeEnd = daysAhead.HasValue
            ? new CalDateTime(DateTime.Today.AddDays(daysAhead.Value + 1))
            : new CalDateTime(DateTime.Today.AddYears(2));

        // 必須透過 Calendar.GetOccurrences 展開，它會把 RECURRENCE-ID 的單次改期合併
        // （覆蓋原本那次）、並套用 EXDATE 排除；若逐個 calendar.Events 展開，
        // 改期後的事件會同時出現「原本時間」與「新時間」兩筆（重複）。
        try
        {
            foreach (var occurrence in calendar.GetOccurrences(rangeStart, rangeEnd))
            {
                var source = occurrence.Source as Ical.Net.CalendarComponents.CalendarEvent;
                var summary = source?.Summary ?? string.Empty;

                var startTime = ConvertToHongKongTime(occurrence.Period.StartTime);
                var endTime = ConvertToHongKongTime(occurrence.Period.EndTime);

                var isAllDay = !occurrence.Period.StartTime.HasTime;

                events.Add(new Models.CalendarEvent
                {
                    Summary = summary,
                    Start = startTime,
                    End = endTime,
                    IsAllDay = isAllDay,
                    Uid = source?.Uid,
                    Location = source?.Location,
                    IsQualifyingCourse = IsQualifyingCourse(summary, isAllDay)
                });
            }
        }
        catch (Exception ex)
        {
            LoggerService.Warn($"ICalService: 合併展開失敗，改用逐事件展開: {ex.Message}");
            events = ExpandPerEvent(calendar, rangeStart, rangeEnd);
        }

        // 保險：同 UID 同時刻只保留一筆，避免上游行事曆本身重複發佈時產生重複。
        var beforeDedupe = events.Count;
        events = events
            .GroupBy(e => (e.Uid ?? string.Empty, e.Start.ToInstant()))
            .Select(g => g.First())
            .OrderBy(e => e.Start.ToInstant().ToUnixTimeSeconds())
            .ToList();

        if (beforeDedupe != events.Count)
            LoggerService.Info($"ICalService: 去除重複事件 {beforeDedupe - events.Count} 筆 (原 {beforeDedupe})");

        LoggerService.Info($"ICalService: 展開後總事件數={events.Count} ({rangeLabel})");
        return events;
    }

    /// <summary>
    /// 退化路徑：逐個事件展開（單一事件壞掉時只跳過該事件）。
    /// </summary>
    private static List<Models.CalendarEvent> ExpandPerEvent(
        Ical.Net.Calendar calendar,
        CalDateTime rangeStart,
        CalDateTime rangeEnd)
    {
        var events = new List<Models.CalendarEvent>();

        foreach (var calendarEvent in calendar.Events)
        {
            var summary = calendarEvent.Summary ?? string.Empty;

            try
            {
                foreach (var occurrence in calendarEvent.GetOccurrences(rangeStart, rangeEnd))
                {
                    var startTime = ConvertToHongKongTime(occurrence.Period.StartTime);
                    var endTime = ConvertToHongKongTime(occurrence.Period.EndTime);
                    var isAllDay = !occurrence.Period.StartTime.HasTime;

                    events.Add(new Models.CalendarEvent
                    {
                        Summary = summary,
                        Start = startTime,
                        End = endTime,
                        IsAllDay = isAllDay,
                        Uid = calendarEvent.Uid,
                        Location = calendarEvent.Location,
                        IsQualifyingCourse = IsQualifyingCourse(summary, isAllDay)
                    });
                }
            }
            catch (Exception ex)
            {
                LoggerService.Warn($"ICalService: 事件 '{summary}' 展開失敗, 跳過: {ex.Message}");
            }
        }

        return events;
    }

    /// <summary>
    /// Fetches Hong Kong public holidays from 1823.gov.hk.
    /// </summary>
    /// <param name="language">Language code: tc (traditional Chinese), sc (simplified), or en (English)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of public holidays</returns>
    public async Task<List<PublicHoliday>> FetchHolidaysAsync(string language = "tc", CancellationToken cancellationToken = default)
    {
        var url = $"https://www.1823.gov.hk/common/ical/{language}.ics";
        var icalContent = await _httpClient.GetStringAsync(url, cancellationToken);
        var calendar = Calendar.Load(icalContent);

        var holidays = new List<PublicHoliday>();

        foreach (var calendarEvent in calendar.Events)
        {
            // Public holidays are typically all-day events
            var occurrences = calendarEvent.GetOccurrences(
                new CalDateTime(DateTime.Today.AddYears(-2)),
                new CalDateTime(DateTime.Today.AddYears(2))
            );

            foreach (var occurrence in occurrences)
            {
                var startTime = ConvertToHongKongTime(occurrence.Period.StartTime);

                holidays.Add(new PublicHoliday
                {
                    Name = calendarEvent.Summary ?? "Unknown Holiday",
                    Date = startTime.Date,
                    Uid = calendarEvent.Uid
                });
            }
        }

        return holidays;
    }

    /// <summary>
    /// Converts CalDateTime to Hong Kong ZonedDateTime.
    /// Handles mixed timezones (Asia/Shanghai, Asia/Taipei, etc.) by converting to HK time.
    /// </summary>
    private static ZonedDateTime ConvertToHongKongTime(IDateTime calDateTime)
    {
        try
        {
            DateTime utcDt;

            // Try AsUtc first (most reliable when available)
            if (calDateTime.AsUtc != DateTime.MinValue && calDateTime.AsUtc != default)
            {
                utcDt = calDateTime.AsUtc;
            }
            else if (!string.IsNullOrEmpty(calDateTime.TzId))
            {
                // Has timezone ID - use NodaTime to convert properly
                try
                {
                    var tz = DateTimeZoneProviders.Tzdb.GetZoneOrNull(calDateTime.TzId)
                             ?? DateTimeZoneProviders.Tzdb.GetZoneOrNull("Asia/Hong_Kong")!;
                    var localDt = LocalDateTime.FromDateTime(calDateTime.Value);
                    var zoned = tz.AtLeniently(localDt);
                    utcDt = zoned.ToDateTimeUtc();
                }
                catch
                {
                    // Fallback: assume the Value is already UTC
                    utcDt = DateTime.SpecifyKind(calDateTime.Value, DateTimeKind.Utc);
                }
            }
            else
            {
                // No timezone info - assume it's already UTC
                utcDt = DateTime.SpecifyKind(calDateTime.Value, DateTimeKind.Utc);
            }

            var instant = Instant.FromDateTimeUtc(utcDt);
            var result = instant.InZone(HongKongTimeZone);
            return result;
        }
        catch (Exception ex)
        {
            LoggerService.Error($"ICalService: ConvertToHongKongTime 失敗: {ex.Message}", ex);
            // Ultimate fallback: use Value as UTC
            var instant = Instant.FromDateTimeUtc(DateTime.SpecifyKind(calDateTime.Value, DateTimeKind.Utc));
            return instant.InZone(HongKongTimeZone);
        }
    }

    /// <summary>
    /// Determines if an event qualifies as a course.
    /// Any timed (non-all-day) event counts as a qualifying course,
    /// except events whose summary contains "NO CLASS".
    /// This makes the app compatible with any calendar format, not just
    /// course-code-style timetables.
    /// </summary>
    private static bool IsQualifyingCourse(string summary, bool isAllDay)
    {
        if (isAllDay)
            return false;

        if (summary.Contains("NO CLASS", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }
}
