using System.Data;
using Microsoft.Data.SqlClient;
using Xunit;

namespace PhotoCleanup.Tests;

/// <summary>
/// Guards the trap that caused the scanner to flag its entire 520,408-file catalogue as
/// "no longer present" in a single run.
///
/// SqlBulkCopy writes a DateTime into a DATETIME2 column at full precision. AddWithValue, given
/// the same DateTime, infers the legacy SqlDbType.DateTime instead - roughly 3.33 ms granularity,
/// rounded to the nearest 1/300 of a second. Comparing a value written one way against a parameter
/// bound the other way is therefore not reliable: the parameter can land ABOVE the value just
/// stored, so "storedValue < @parameter" is true for rows that were only just refreshed.
///
/// The scanner no longer compares timestamps at all - membership is decided by a semi-join against
/// the staging table - but these tests keep the reason on record.
/// </summary>
public class DateTimeParameterTests
{
    [Fact]
    public void AddWithValue_infers_the_lossy_legacy_datetime_type()
    {
        using var cmd = new SqlCommand();
        cmd.Parameters.AddWithValue("@t", new DateTime(2026, 7, 28, 12, 35, 22, 123, DateTimeKind.Utc));

        Assert.Equal(SqlDbType.DateTime, cmd.Parameters[0].SqlDbType);
        Assert.NotEqual(SqlDbType.DateTime2, cmd.Parameters[0].SqlDbType);
    }

    [Fact]
    public void Explicit_typing_preserves_datetime2()
    {
        using var cmd = new SqlCommand();
        cmd.Parameters.Add("@t", SqlDbType.DateTime2).Value = DateTime.UtcNow;

        Assert.Equal(SqlDbType.DateTime2, cmd.Parameters[0].SqlDbType);
    }

    [Fact]
    public void Legacy_datetime_cannot_represent_sub_millisecond_precision()
    {
        // A DATETIME2 value carries 100-nanosecond ticks. SQL Server's legacy datetime snaps to
        // 1/300 s increments, so a round trip through it can move the value in either direction -
        // including upwards, past the value that was actually stored.
        var precise = new DateTime(2026, 7, 28, 12, 35, 22, DateTimeKind.Utc).AddTicks(1_234_567);

        var snapped = SnapToLegacyDateTime(precise);

        Assert.NotEqual(precise, snapped);
        Assert.True(Math.Abs((snapped - precise).TotalMilliseconds) <= 4);
    }

    /// <summary>Models SQL Server's legacy datetime rounding: 1/300 of a second.</summary>
    private static DateTime SnapToLegacyDateTime(DateTime value)
    {
        const double tickPerIncrement = TimeSpan.TicksPerSecond / 300d;
        var increments = Math.Round(value.Ticks / tickPerIncrement, MidpointRounding.AwayFromZero);
        return new DateTime((long)(increments * tickPerIncrement), value.Kind);
    }
}
