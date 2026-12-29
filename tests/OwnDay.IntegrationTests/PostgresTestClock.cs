using Microsoft.EntityFrameworkCore;

namespace OwnDay.IntegrationTests;

internal static class PostgresTestClock
{
    // Match the clock used for queue eligibility, leases and analysis creation.
    public static Task<DateTime> UtcNowAsync(DbContext db, CancellationToken token = default) =>
        db.Database.SqlQuery<DateTime>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(token);
}
