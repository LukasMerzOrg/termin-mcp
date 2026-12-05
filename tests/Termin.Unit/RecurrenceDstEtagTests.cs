using System.Net;
using System.Text;
using Termin.CalDav;
using Termin.Calendar;
using Termin.Server.Services;

namespace Termin.Unit;

/// <summary>
/// Edge cases with the highest risk of silent data corruption: DST gaps and
/// overlaps, RDATE, splitting UNTIL-bounded series, and the ETag guards on writes.
/// </summary>
public class RecurrenceDstEtagTests
{
    private static readonly TimeZoneInfo Zurich = TimeRules.ResolveZone("Europe/Zurich");

    private static DateTimeOffset T(string iso) =>
        DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    private static List<EventDto> Read(string ics, string from, string to) =>
        EventReader
            .Expand(Ics.Parse(ics), T(from), T(to), Zurich)
            .Select(o => EventReader.ToDto(o, Zurich, "cal", "\"e1\""))
            .OrderBy(e => e.SortKey)
            .ToList();

    // --- DST ---------------------------------------------------------------

    [Fact]
    public void Local_time_in_spring_forward_gap_moves_forward()
    {
        // 29 Mar 2026: 02:00 CET jumps to 03:00 CEST, so 02:30 does not exist.
        Assert.Equal(
            T("2026-03-29T03:30:00+02:00"),
            TimeRules.ParseInstant("2026-03-29T02:30:00", "Europe/Zurich")
        );
        Assert.Equal(
            T("2026-03-29T03:30:00+02:00"),
            TimeRules.ParseInstant("2026-03-29T02:30[Europe/Zurich]", null)
        );
    }

    [Fact]
    public void Ambiguous_local_time_in_fall_back_overlap_takes_the_first_occurrence()
    {
        // 25 Oct 2026: 03:00 CEST falls back to 02:00 CET, so 02:30 happens twice.
        Assert.Equal(
            T("2026-10-25T02:30:00+02:00"),
            TimeRules.ParseInstant("2026-10-25T02:30:00", "Europe/Zurich")
        );
    }

    [Fact]
    public void Explicit_offset_wins_over_zone_rules()
    {
        // The second 02:30 (CET) is reachable with an explicit offset.
        Assert.Equal(
            T("2026-10-25T01:30:00Z"),
            TimeRules.ParseInstant("2026-10-25T02:30:00+01:00", null)
        );
    }

    [Fact]
    public void Daily_series_keeps_wall_time_across_spring_forward()
    {
        var cal = EventWriter.BuildEvent(
            new NewEvent
            {
                Summary = "Run",
                Start = "2026-03-28T07:00:00+01:00",
                End = "2026-03-28T07:45:00+01:00",
                Rrule = "FREQ=DAILY;COUNT=3",
            },
            Zurich,
            out _
        );
        var events = Read(Ics.Serialize(cal), "2026-03-27T00:00:00Z", "2026-04-01T00:00:00Z");

        Assert.Equal(
            ["2026-03-28T07:00:00+01:00", "2026-03-29T07:00:00+02:00", "2026-03-30T07:00:00+02:00"],
            events.Select(e => e.Start!).ToArray()
        );
        Assert.Equal(
            ["2026-03-28T07:45:00+01:00", "2026-03-29T07:45:00+02:00", "2026-03-30T07:45:00+02:00"],
            events.Select(e => e.End!).ToArray()
        );
    }

    [Fact]
    public void Occurrence_edit_after_dst_switch_uses_local_recurrence_id()
    {
        var built = EventWriter.BuildEvent(
            new NewEvent
            {
                Summary = "Run",
                Start = "2026-03-28T07:00:00+01:00",
                End = "2026-03-28T07:45:00+01:00",
                Rrule = "FREQ=DAILY;COUNT=3",
            },
            Zurich,
            out _
        );
        var cal = Ics.Parse(Ics.Serialize(built)); // writes always patch the resource as stored on the server
        EventWriter.Update(
            cal,
            new EventPatch { Summary = "Long run" },
            EditScope.This,
            "2026-03-29T07:00:00+02:00",
            Zurich
        );
        var text = Ics.Serialize(cal);

        Assert.Contains("RECURRENCE-ID;TZID=Europe/Zurich:20260329T070000", text);
        var events = Read(text, "2026-03-27T00:00:00Z", "2026-04-01T00:00:00Z");
        Assert.Equal(["Run", "Long run", "Run"], events.Select(e => e.Summary!).ToArray());
    }

    // --- RDATE / UNTIL -----------------------------------------------------

    private const string WithRdate = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Termin tests//EN
        BEGIN:VEVENT
        UID:rdate-1
        DTSTAMP:20261001T080000Z
        DTSTART;TZID=Europe/Zurich:20261005T180000
        DTEND;TZID=Europe/Zurich:20261005T190000
        RRULE:FREQ=WEEKLY;COUNT=3
        RDATE;TZID=Europe/Zurich:20261008T180000
        EXDATE;TZID=Europe/Zurich:20261012T180000
        SUMMARY:Choir
        END:VEVENT
        END:VCALENDAR
        """;

    [Fact]
    public void Rdate_adds_and_exdate_removes_occurrences()
    {
        var events = Read(WithRdate, "2026-10-01T00:00:00Z", "2026-11-01T00:00:00Z");
        Assert.Equal(
            ["2026-10-05T18:00:00+02:00", "2026-10-08T18:00:00+02:00", "2026-10-19T18:00:00+02:00"],
            events.Select(e => e.Start!).ToArray()
        );
        Assert.All(events, e => Assert.True(e.Recurring));
    }

    private const string WeeklyUntil = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Termin tests//EN
        BEGIN:VEVENT
        UID:until-weekly-1
        DTSTAMP:20261001T080000Z
        DTSTART;TZID=Europe/Zurich:20261005T080000
        DTEND;TZID=Europe/Zurich:20261005T083000
        RRULE:FREQ=WEEKLY;UNTIL=20261102T070000Z
        SUMMARY:Sync
        END:VEVENT
        END:VCALENDAR
        """;

    [Fact]
    public void Split_of_until_bounded_series_keeps_the_original_end()
    {
        // 5, 12, 19, 26 Oct (CEST) and 2 Nov (CET, 07:00Z = UNTIL).
        Assert.Equal(5, Read(WeeklyUntil, "2026-10-01T00:00:00Z", "2027-01-01T00:00:00Z").Count);

        var split = EventWriter.Split(
            Ics.Parse(WeeklyUntil),
            "2026-10-19T08:00:00+02:00",
            new EventPatch { Summary = "Sync (new room)" },
            Zurich
        );
        Assert.NotNull(split.NewSeries);

        var original = Read(
            Ics.Serialize(split.Original),
            "2026-10-01T00:00:00Z",
            "2027-01-01T00:00:00Z"
        );
        var next = Read(
            Ics.Serialize(split.NewSeries!),
            "2026-10-01T00:00:00Z",
            "2027-01-01T00:00:00Z"
        );

        Assert.Equal(
            ["2026-10-05T08:00:00+02:00", "2026-10-12T08:00:00+02:00"],
            original.Select(e => e.Start!).ToArray()
        );
        Assert.Equal(
            ["2026-10-19T08:00:00+02:00", "2026-10-26T08:00:00+01:00", "2026-11-02T08:00:00+01:00"],
            next.Select(e => e.Start!).ToArray()
        );
        Assert.All(next, e => Assert.Equal("Sync (new room)", e.Summary));
        Assert.NotEqual("until-weekly-1", split.NewUid);
    }

    [Fact]
    public void Delete_this_and_future_then_reading_never_shows_later_occurrences()
    {
        var cal = Ics.Parse(WeeklyUntil);
        Assert.True(EventWriter.DeleteFrom(cal, "2026-10-26T08:00:00+01:00", Zurich));
        var events = Read(Ics.Serialize(cal), "2026-10-01T00:00:00Z", "2027-01-01T00:00:00Z");
        Assert.Equal(
            ["2026-10-05T08:00:00+02:00", "2026-10-12T08:00:00+02:00", "2026-10-19T08:00:00+02:00"],
            events.Select(e => e.Start!).ToArray()
        );
    }

    // --- ETags -------------------------------------------------------------

    [Theory]
    [InlineData("\"abc\"", "\"abc\"", true)]
    [InlineData("\"abc\"", "abc", true)]
    [InlineData("W/\"abc\"", "\"abc\"", true)]
    [InlineData(" \"abc\" ", "\"abc\"", true)]
    [InlineData("\"abc\"", "\"abd\"", false)]
    [InlineData("\"abc\"", "\"ABC\"", false)]
    public void Etag_comparison_ignores_quotes_and_weak_prefix_only(string a, string b, bool equal)
    {
        Assert.Equal(equal, CalendarService.EtagEquals(a, b));
    }

    private sealed class Recorder(HttpStatusCode status, string? etag = null) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Requests.Add(request);
            var r = new HttpResponseMessage(status)
            {
                Content = new StringContent("", Encoding.UTF8),
            };
            if (etag is not null)
                r.Headers.TryAddWithoutValidation("ETag", etag);
            return Task.FromResult(r);
        }
    }

    private static readonly Uri Href = new("https://dav.example/cal/e1.ics");

    private const string MinimalIcs =
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:e1\r\nSUMMARY:x\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    private static CalDavClient Client(HttpMessageHandler handler) =>
        new(
            new HttpClient(handler),
            new CalDavAccount(
                "t",
                new Uri("https://dav.example/"),
                "u",
                "p",
                ProviderProfile.Generic
            )
        );

    [Fact]
    public async Task Create_never_overwrites_an_existing_resource()
    {
        var rec = new Recorder(HttpStatusCode.Created, "\"v1\"");
        await Client(rec).PutAsync(Href, MinimalIcs, null, default);

        var put = Assert.Single(rec.Requests);
        Assert.Equal(HttpMethod.Put, put.Method);
        Assert.Equal("*", Assert.Single(put.Headers.GetValues("If-None-Match")));
        Assert.False(put.Headers.Contains("If-Match"));
    }

    [Fact]
    public async Task Update_and_delete_are_conditional_on_the_etag()
    {
        var put = new Recorder(HttpStatusCode.NoContent, "\"v2\"");
        Assert.Equal("\"v2\"", await Client(put).PutAsync(Href, MinimalIcs, "\"v1\"", default));
        Assert.Equal(
            "\"v1\"",
            Assert.Single(Assert.Single(put.Requests).Headers.GetValues("If-Match"))
        );

        var del = new Recorder(HttpStatusCode.NoContent);
        await Client(del).DeleteAsync(Href, "\"v1\"", default);
        Assert.Equal(
            "\"v1\"",
            Assert.Single(Assert.Single(del.Requests).Headers.GetValues("If-Match"))
        );
    }

    [Fact]
    public async Task Stale_etag_on_delete_is_a_conflict()
    {
        var del = new Recorder(HttpStatusCode.PreconditionFailed);
        var ex = await Assert.ThrowsAsync<TerminException>(() =>
            Client(del).DeleteAsync(Href, "\"stale\"", default)
        );
        Assert.Equal(ErrorCodes.Conflict, ex.Code);
        Assert.Single(del.Requests);
    }
}
