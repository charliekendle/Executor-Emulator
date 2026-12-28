using System.Globalization;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// `DateTime`. The calendar is this emulator's own arithmetic, so it is checked against
/// .NET's rather than against values worked out by hand.
/// </summary>
public sealed class DateTimeTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void TheCalendarAgreesWithDotNetAcrossTheWholeRange()
    {
        // A prime number of milliseconds as the step, so dates and times of day both vary.
        const long first = -17987443200000, last = 253402300799999, step = 86_399_999_981;

        var expected = new List<string>();
        for (long millis = first; millis <= last; millis += step)
            expected.Add(Iso(millis));
        expected.Add(Iso(last));

        IReadOnlyList<string> actual = fixture.Output($"""
            local out = {"{}"}
            for millis = {first}, {last}, {step} do
                local d = DateTime.fromUnixTimestampMillis(millis)
                local p = d:ToUniversalTime()
                local back = DateTime.fromUniversalTime(p.Year, p.Month, p.Day, p.Hour, p.Minute, p.Second, p.Millisecond)
                assert(back == d, "fromUniversalTime did not round-trip " .. millis)
                assert(DateTime.fromIsoDate(d:ToIsoDate()) == d, "fromIsoDate did not round-trip " .. millis)
                table.insert(out, d:FormatUniversalTime("YYYY-MM-DD HH:mm:ss.SSS DDD d", "en-us"))
            end
            table.insert(out, DateTime.fromUnixTimestampMillis({last}):FormatUniversalTime("YYYY-MM-DD HH:mm:ss.SSS DDD d", "en-us"))
            print(table.concat(out, "\n"))
            """);

        Assert.Equal(string.Join("\n", expected), Assert.Single(actual));
        Assert.True(expected.Count > 3000);

        static string Iso(long millis)
        {
            DateTime utc = DateTime.UnixEpoch.AddMilliseconds(millis);
            return utc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + $" {utc.DayOfYear} {(int)utc.DayOfWeek}";
        }
    }

    [Theory]
    [InlineData(2024, 1, 15)]
    [InlineData(2024, 7, 15)]
    public void LocalTimeUsesTheMachinesZoneForThatDate(int year, int month, int day)
    {
        // Summer and winter, so a zone with daylight saving is caught using one offset for
        // both. On a UTC machine this proves only that the two agree.
        DateTime local = new(year, month, day, 12, 30, 0, DateTimeKind.Unspecified);
        long utc = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();

        Assert.Equal($"{utc} 12:30", fixture.Single($"""
            local d = DateTime.fromLocalTime({year}, {month}, {day}, 12, 30)
            local p = d:ToLocalTime()
            assert(p.Hour == 12 and p.Minute == 30 and p.Day == {day})
            print(d.UnixTimestampMillis, d:FormatLocalTime("HH:mm", "en-us"))
            """));
    }

    [Fact]
    public void NowIsNow()
    {
        long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long now = long.Parse(fixture.Single("print(tostring(DateTime.now()))"), CultureInfo.InvariantCulture);
        Assert.InRange(now, before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void TimeUnitsRollOverAndFractionsRoundDown()
    {
        Assert.Equal("2020-01-01T01:30:00Z 2019-12-31T23:59:50Z 2020-01-01T02:00:00Z 1970-01-01T00:00:00Z", fixture.Single("""
            print(DateTime.fromUniversalTime(2020, 1, 1, 0, 90):ToIsoDate(),
                DateTime.fromUniversalTime(2020, 1, 1, 0, 0, -10):ToIsoDate(),
                DateTime.fromUniversalTime(2020, 1, 1, 2.5):ToIsoDate(),
                DateTime.fromUniversalTime():ToIsoDate())
            """));
    }

    [Theory]
    [InlineData("DateTime.fromUniversalTime(2023, 1, 32)", "invalid date")]
    [InlineData("DateTime.fromUniversalTime(2023, 2, 29)", "invalid date")]
    [InlineData("DateTime.fromUniversalTime(1900, 2, 29)", "invalid date")]
    [InlineData("DateTime.fromLocalTime(1399)", "invalid date")]
    [InlineData("DateTime.fromUnixTimestamp(253402300800)", "outside the years")]
    [InlineData("DateTime.fromUnixTimestamp(0/0)", "outside the years")]
    [InlineData("DateTime.now().UnixTimestamp = 1", "readonly")]
    [InlineData("print(DateTime.now().Year)", "Year is not a valid member of DateTime")]
    [InlineData("DateTime.now():FormatLocalTime('LT')", "locale string")]
    public void BadInputRaises(string source, string expected)
    {
        string error = fixture.Error(source);
        Assert.Contains(expected, error);
        Assert.DoesNotContain("RobloxPrelude", error);
    }

    [Fact]
    public void SecondsAndMillisecondsDescribeOneInstant()
    {
        Assert.Equal("1 1999 -1 true", fixture.Single("""
            local d = DateTime.fromUnixTimestampMillis(1999)
            print(d.UnixTimestamp, d.UnixTimestampMillis, DateTime.fromUnixTimestampMillis(-1).UnixTimestamp,
                DateTime.fromUnixTimestamp(5) == DateTime.fromUnixTimestampMillis(5000))
            """));
    }

    [Theory]
    [InlineData("2020-01-02T10:30:45Z", "2020-01-02T10:30:45Z")]
    [InlineData("2020-01-02T10:30:45.5Z", "2020-01-02T10:30:45.500Z")]
    [InlineData("2020-01-02T10:30:45+02:00", "2020-01-02T08:30:45Z")]
    [InlineData("2020-01-02T23:30:00-01:00", "2020-01-03T00:30:00Z")]
    [InlineData("2020-01-02", "2020-01-02T00:00:00Z")]
    [InlineData("2020-02-30T00:00:00Z", "nil")]
    [InlineData("2020-01-02T25:00:00Z", "nil")]
    [InlineData("2020-01-02T10:30:45Zjunk", "nil")]
    [InlineData("yesterday", "nil")]
    [InlineData("", "nil")]
    public void IsoDatesParseOrAnswerNil(string input, string expected)
    {
        Assert.Equal(expected, fixture.Single($"""
            local d = DateTime.fromIsoDate("{input}")
            print(d and d:ToIsoDate() or "nil")
            """));
    }

    // The example column of Roblox's composite-token table, one row per token. Its instant
    // is 4 September 1986, 20:30:25.
    [Fact]
    public void CompositeTokensMatchRobloxsTable()
    {
        (string Token, string English, string Chinese)[] table =
        [
            ("LT", "8:30 PM", "20:30"),
            ("LTS", "8:30:25 PM", "20:30:25"),
            ("L", "09/04/1986", "1986/09/04"),
            ("l", "9/4/1986", "1986/9/4"),
            ("LL", "September 4, 1986", "1986年9月4日"),
            ("ll", "Sep 4, 1986", "1986年9月4日"),
            ("LLL", "September 4, 1986 8:30 PM", "1986年9月4日晚上8点30分"),
            ("lll", "Sep 4, 1986 8:30 PM", "1986年9月4日 20:30"),
            ("LLLL", "Thursday, September 4, 1986 8:30 PM", "1986年9月4日星期四晚上8点30分"),
            ("llll", "Thu, Sep 4, 1986 8:30 PM", "1986年9月4日星期四 20:30"),
        ];

        Assert.Equal(table.Select(row => $"{row.Token}|{row.English}|{row.Chinese}"), fixture.Output("""
            local d = DateTime.fromUniversalTime(1986, 9, 4, 20, 30, 25)
            for _, token in { "LT", "LTS", "L", "l", "LL", "ll", "LLL", "lll", "LLLL", "llll" } do
                print(token .. "|" .. d:FormatUniversalTime(token, "en-us") .. "|" .. d:FormatUniversalTime(token, "zh-cn"))
            end
            """));
    }

    [Fact]
    public void ElementalTokensAreReadLongestFirst()
    {
        Assert.Equal("24 2024 | 3 03 Mar March | 5 05 | 65 065 | 2 Tu Tue Tuesday | 0 00 12 12 | 7 07 | 9 09 | 0 04 045 | AM am",
            fixture.Single("""
                local d = DateTime.fromUniversalTime(2024, 3, 5, 0, 7, 9, 45)
                print(d:FormatUniversalTime(
                    "YY YYYY | M MM MMM MMMM | D DD | DDD DDDD | d dd ddd dddd | H HH h hh | m mm | s ss | S SS SSS | A a", "en-us"))
                """));
    }

    [Fact]
    public void AnUndocumentedLocaleFormatsNumbersAndRefusesNames()
    {
        Assert.Equal("2024-03-05", fixture.Single("""
            print(DateTime.fromUniversalTime(2024, 3, 5):FormatUniversalTime("YYYY-MM-DD", "fr-fr"))
            """));

        Assert.Contains("'MMMM' is not implemented for the locale 'fr-fr'", fixture.Error("""
            DateTime.fromUniversalTime(2024, 3, 5):FormatUniversalTime("D MMMM", "fr-fr")
            """));
    }
}
