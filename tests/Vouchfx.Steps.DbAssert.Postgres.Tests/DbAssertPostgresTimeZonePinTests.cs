// Pins whether db-assert.postgres rendering depends on the SESSION time zone or the PROCESS time
// zone (TZ), on Npgsql 8.0.9, and what the connection itself sets. Fake-server half; the session
// zone's effect on a real server is pinned by DbAssertPostgresRenderingPinDockerTests.
//
// Finding: the provider sets no session time zone (the startup message carries only user, database
// and client_encoding); timestamptz is delivered as UTC and written from a DateTime of Kind Utc in
// UTC ending "+00", timestamp and timetz from unconverted values, so none of the compared texts
// consults the process zone: each case below compares the same ISO text under UTC, Asia/Tokyo and
// America/New_York.
using System.Globalization;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Postgres.Tests;

[Collection(PostgresPinCollectionDefinition.Name)]
public sealed class DbAssertPostgresTimeZonePinTests : IClassFixture<PostgresWireFakeFixture>
{
    private static readonly string[] s_startupKeys = { "client_encoding", "database", "user" };

    private static readonly string[] s_zones = { "UTC", "Asia/Tokyo", "America/New_York" };

    private readonly PostgresWireFakeFixture _fixture;

    public DbAssertPostgresTimeZonePinTests(PostgresWireFakeFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Connection_SetsNoSessionTimeZone_OfItsOwn()
    {
        var before = _fixture.Fake.StartupParameters.Count;
        var renderCase = PostgresRenderCases.Find("timestamp with time zone / zero time of day, UTC");

        await PostgresStepHarness.RenderedAsync(renderCase, _fixture.ConnectionString());

        var startup = _fixture.Fake.StartupParameters.Skip(before).Single();
        Assert.Equal(
            s_startupKeys,
            startup.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("UTF8", startup["client_encoding"]);
    }

    [Fact]
    public async Task ConnectionString_Timezone_IsTheOnlyWayTheSessionZoneIsSet()
    {
        var before = _fixture.Fake.StartupParameters.Count;
        var renderCase = PostgresRenderCases.Find("timestamp with time zone / zero time of day, UTC");

        await PostgresStepHarness.RenderedAsync(renderCase, _fixture.ConnectionString(";Timezone=Asia/Tokyo"));

        var startup = _fixture.Fake.StartupParameters.Skip(before).Single();
        Assert.Equal("Asia/Tokyo", startup["TimeZone"]);
    }

    [Theory]
    [InlineData("timestamp with time zone / zero time of day, UTC", "2024-01-05 00:00:00+00")]
    [InlineData("timestamp with time zone / fractional seconds, +02", "2024-01-05 11:45:30.123456+00")]
    [InlineData("timestamp with time zone / offset with minutes, +05:30", "2024-01-05 08:15:30+00")]
    [InlineData("timestamp / fractional seconds", "2024-01-05 13:45:30.123456")]
    [InlineData("time with time zone / fractional seconds, +02", "13:45:30.123456+02")]
    [InlineData("date / single-digit day and month", "2024-01-05")]
    public async Task RenderedText_DoesNotDependOnTheProcessTimeZone(string caseName, string canonical)
    {
        var renderCase = PostgresRenderCases.Find(caseName);
        var connection = _fixture.ConnectionString();
        var originalTz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            var rendered = new List<string>();
            var zones = new List<string>();
            foreach (var tz in s_zones)
            {
                Environment.SetEnvironmentVariable("TZ", tz);
                TimeZoneInfo.ClearCachedData();
                zones.Add(TimeZoneInfo.Local.BaseUtcOffset.ToString("c", CultureInfo.InvariantCulture));
                rendered.Add(await PostgresStepHarness.UnderCultureAsync(
                    string.Empty, () => PostgresStepHarness.RenderedAsync(renderCase, connection)));
            }

            // The TZ variable is honoured on Unix only; on Windows the three runs share one zone and
            // the independence below is trivially true there, so only insist the zones moved where they can.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(3, zones.Distinct(StringComparer.Ordinal).Count());
            }

            Assert.Single(rendered.Distinct(StringComparer.Ordinal));
            Assert.Equal(canonical, rendered[0]);
            Assert.Equal(renderCase.RenderedUnder(string.Empty), rendered[0]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", originalTz);
            TimeZoneInfo.ClearCachedData();
        }
    }
}
