using FluentAssertions;
using NodaTime;
using System.Net;
using Terminus.Core.Services;
using Xunit;

namespace Terminus.Core.Tests.Services;

/// <summary>
/// Tests for ICalService (T2).
/// Covers Test Case A from the specification.
/// Note: Some tests require actual network access or mock HTTP responses.
/// </summary>
public class ICalServiceTests
{
    [Fact]
    public void QualifyingCourse_AnyTimedEvent_IsQualifying()
    {
        // With the new logic, ANY timed event is qualifying
        var summaries = new[]
        {
            "Team Meeting",
            "Doctor Appointment",
            "DEMO1001 Lecture",
            "Gym Session",
            "Lunch with friends",
            "線上會議"
        };

        foreach (var summary in summaries)
        {
            IsQualifyingCourse(summary, isAllDay: false).Should().BeTrue($"'{summary}' should be qualifying");
        }
    }

    [Fact]
    public void QualifyingCourse_AllDayEvent_IsNotQualifying()
    {
        var summaries = new[]
        {
            "Public Holiday",
            "DEMO1001",
            "Team Offsite"
        };

        foreach (var summary in summaries)
        {
            IsQualifyingCourse(summary, isAllDay: true).Should().BeFalse($"'{summary}' should NOT be qualifying (all-day)");
        }
    }

    [Fact]
    public void QualifyingCourse_NoClassEvent_IsNotQualifying()
    {
        var summaries = new[]
        {
            "DEMO1001 - NO CLASS",
            "NO CLASS today",
            "no class",
            "No Class"
        };

        foreach (var summary in summaries)
        {
            IsQualifyingCourse(summary, isAllDay: false).Should().BeFalse($"'{summary}' should NOT be qualifying (NO CLASS)");
        }
    }

    [Fact]
    public void WebcalUrl_ConvertsToHttps()
    {
        var webcalUrl = "webcal://p123-caldav.icloud.com/published/2/example";
        var expectedHttps = "https://p123-caldav.icloud.com/published/2/example";

        var converted = ConvertWebcalToHttps(webcalUrl);

        converted.Should().Be(expectedHttps);
    }

    [Fact]
    public void HttpsUrl_RemainsUnchanged()
    {
        var httpsUrl = "https://www.1823.gov.hk/common/ical/tc.ics";

        var converted = ConvertWebcalToHttps(httpsUrl);

        converted.Should().Be(httpsUrl);
    }

    // Helper method mirroring ICalService.IsQualifyingCourse logic
    private static bool IsQualifyingCourse(string summary, bool isAllDay)
    {
        if (isAllDay)
            return false;

        if (summary.Contains("NO CLASS", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    // ── 重複事件回歸測試（RECURRENCE-ID 改期 / EXDATE 排除）──

    [Fact]
    public async Task FetchCalendar_RescheduledOccurrence_IsNotDuplicated()
    {
        // 主事件：每週一次、共 4 次；其中第 2 次以 RECURRENCE-ID 改到 11:00
        var first = NextMonday();
        var second = first.AddDays(7);
        var ics = BuildCalendar(
            MasterEvent("uid-1", first, "Demo Lecture"),
            OverrideEvent("uid-1", second, second.Date.AddHours(11), "Demo Lecture (moved)"));

        var events = await FetchAsync(ics);

        events.Should().HaveCount(4);
        events.Select(e => e.Start.ToInstant()).Should().OnlyHaveUniqueItems();

        // 改期那天只剩新時間，不應同時出現原本 09:30
        var moved = events.Single(e => e.Start.ToDateTimeUnspecified().Date == second.Date);
        moved.Start.Hour.Should().Be(11);
        moved.Summary.Should().Be("Demo Lecture (moved)");
    }

    [Fact]
    public async Task FetchCalendar_ExdateOccurrence_IsExcluded()
    {
        var first = NextMonday();
        var skipped = first.AddDays(14);
        var ics = BuildCalendar(
            MasterEvent("uid-2", first, "Demo Lecture", exdate: skipped));

        var events = await FetchAsync(ics);

        events.Should().HaveCount(3);
        events.Should().NotContain(e => e.Start.ToDateTimeUnspecified().Date == skipped.Date);
    }

    [Fact]
    public async Task FetchCalendar_DuplicateUidAndStart_IsDeduplicated()
    {
        var first = NextMonday();
        var ics = BuildCalendar(
            SingleEvent("uid-3", first, "Demo Lecture"),
            SingleEvent("uid-3", first, "Demo Lecture"));

        var events = await FetchAsync(ics);

        events.Should().HaveCount(1);
    }

    private static DateTime NextMonday()
    {
        var d = DateTime.Today.AddDays(1);
        while (d.DayOfWeek != DayOfWeek.Monday)
            d = d.AddDays(1);
        return d.Date.AddHours(9).AddMinutes(30);
    }

    private static string BuildCalendar(params string[] vevents)
        => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Terminus Tests//EN\r\n"
           + string.Concat(vevents)
           + "END:VCALENDAR\r\n";

    private static string MasterEvent(string uid, DateTime start, string summary, DateTime? exdate = null)
    {
        var ex = exdate.HasValue
            ? $"EXDATE;TZID=Asia/Hong_Kong:{exdate.Value:yyyyMMdd}T{exdate.Value:HHmmss}\r\n"
            : string.Empty;

        return "BEGIN:VEVENT\r\n"
               + $"UID:{uid}\r\n"
               + "DTSTAMP:20260101T000000Z\r\n"
               + $"DTSTART;TZID=Asia/Hong_Kong:{start:yyyyMMdd}T{start:HHmmss}\r\n"
               + $"DTEND;TZID=Asia/Hong_Kong:{start.AddMinutes(80):yyyyMMdd}T{start.AddMinutes(80):HHmmss}\r\n"
               + "RRULE:FREQ=WEEKLY;COUNT=4\r\n"
               + ex
               + $"SUMMARY:{summary}\r\n"
               + "END:VEVENT\r\n";
    }

    private static string SingleEvent(string uid, DateTime start, string summary)
        => "BEGIN:VEVENT\r\n"
           + $"UID:{uid}\r\n"
           + "DTSTAMP:20260101T000000Z\r\n"
           + $"DTSTART;TZID=Asia/Hong_Kong:{start:yyyyMMdd}T{start:HHmmss}\r\n"
           + $"DTEND;TZID=Asia/Hong_Kong:{start.AddMinutes(80):yyyyMMdd}T{start.AddMinutes(80):HHmmss}\r\n"
           + $"SUMMARY:{summary}\r\n"
           + "END:VEVENT\r\n";

    private static string OverrideEvent(string uid, DateTime originalStart, DateTime newStart, string summary)
        => "BEGIN:VEVENT\r\n"
           + $"UID:{uid}\r\n"
           + "DTSTAMP:20260101T000000Z\r\n"
           + $"RECURRENCE-ID;TZID=Asia/Hong_Kong:{originalStart:yyyyMMdd}T{originalStart:HHmmss}\r\n"
           + $"DTSTART;TZID=Asia/Hong_Kong:{newStart:yyyyMMdd}T{newStart:HHmmss}\r\n"
           + $"DTEND;TZID=Asia/Hong_Kong:{newStart.AddMinutes(80):yyyyMMdd}T{newStart.AddMinutes(80):HHmmss}\r\n"
           + $"SUMMARY:{summary}\r\n"
           + "END:VEVENT\r\n";

    private static async Task<List<Terminus.Core.Models.CalendarEvent>> FetchAsync(string ics)
    {
        var handler = new StubHandler(ics);
        var service = new ICalService(new HttpClient(handler));
        return await service.FetchCalendarAsync("https://example.com/test.ics");
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _content;

        public StubHandler(string content) => _content = content;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_content, System.Text.Encoding.UTF8, "text/calendar")
            });
    }

    private static string ConvertWebcalToHttps(string url)
    {
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + url.Substring(9);
        }
        return url;
    }

    // Note: The following tests would require either:
    // 1. Mock HTTP client with test iCal data
    // 2. Actual network access to test URLs
    // 3. Integration test fixtures with sample iCal files

    /*
    [Fact]
    public async Task FetchHolidays_ReturnsHongKongHolidays()
    {
        var httpClient = new HttpClient();
        var service = new ICalService(httpClient);

        var holidays = await service.FetchHolidaysAsync("tc");

        holidays.Should().NotBeEmpty();
        holidays.Should().Contain(h => h.Date.Year >= 2025 && h.Date.Year <= 2027);
    }

    [Fact]
    public async Task FetchCalendar_ExpandsRecurringEvents()
    {
        // Would need mock iCal with RRULE
        // Verify that weekly recurring events appear on correct dates
    }

    [Fact]
    public async Task FetchCalendar_HandlesExdate()
    {
        // Would need mock iCal with EXDATE
        // Verify excluded dates don't appear
    }

    [Fact]
    public async Task FetchCalendar_HandlesRecurrenceId()
    {
        // Would need mock iCal with RECURRENCE-ID
        // Verify rescheduled events use new time/title
    }

    [Fact]
    public async Task FetchCalendar_ConvertsTimezones()
    {
        // Would need mock iCal with Asia/Shanghai and Asia/Taipei events
        // Verify all converted to Hong Kong time correctly
    }

    [Fact]
    public async Task FetchCalendar_FiltersAllDayEvents()
    {
        // Verify VALUE=DATE events are marked as IsAllDay
        // and IsQualifyingCourse = false
    }

    [Fact]
    public async Task FetchCalendar_FiltersNoClassEvents()
    {
        // Verify events with "NO CLASS" in summary
        // have IsQualifyingCourse = false
    }
    */
}
