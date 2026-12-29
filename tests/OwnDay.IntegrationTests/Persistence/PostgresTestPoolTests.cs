using Npgsql;
using Xunit;

namespace OwnDay.IntegrationTests.Persistence;

[Trait("Requires", "PostgreSQL via OWNDAY_TEST_POSTGRES_CONNECTION")]
public sealed class PostgresTestPoolTests
{
    [Fact]
    public async Task Dispose_SeparateSearchPaths_ReleasesOnlyTheCompletedTestConnection()
    {
        var connection = Environment.GetEnvironmentVariable("OWNDAY_TEST_POSTGRES_CONNECTION") ??
            throw new InvalidOperationException("OWNDAY_TEST_POSTGRES_CONNECTION is required.");
        string IsolatedConnection() => new NpgsqlConnectionStringBuilder(connection)
        {
            SearchPath = "ownday_test_" + Guid.NewGuid().ToString("N"),
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 1
        }.ConnectionString;

        var first = IsolatedConnection();
        using var other = new PostgresTestPool(IsolatedConnection());
        var otherPid = await BackendAsync(other.ConnectionString);
        int original;
        using (var completed = new PostgresTestPool(first))
            original = await BackendAsync(completed.ConnectionString);

        using var reopened = new PostgresTestPool(first);
        Assert.NotEqual(original, await BackendAsync(reopened.ConnectionString));
        Assert.Equal(otherPid, await BackendAsync(other.ConnectionString));
    }

    private static async Task<int> BackendAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection.ProcessID;
    }
}
