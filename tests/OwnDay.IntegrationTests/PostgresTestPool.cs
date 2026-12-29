using Npgsql;

namespace OwnDay.IntegrationTests;

// A GUID search path creates a pool that no later test can reuse.
internal sealed class PostgresTestPool(string connectionString) : IDisposable
{
    public string ConnectionString => connectionString;

    public void Dispose()
    {
        if (string.IsNullOrEmpty(connectionString)) return;
        using var connection = new NpgsqlConnection(connectionString);
        NpgsqlConnection.ClearPool(connection);
    }
}
