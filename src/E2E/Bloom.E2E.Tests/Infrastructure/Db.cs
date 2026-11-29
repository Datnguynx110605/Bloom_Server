using Npgsql;

namespace Bloom.E2E.Tests;

public static class Db
{
    /// <summary>
    /// Runs one parameterised <c>UPDATE</c> (arguments are <c>$1</c>, <c>$2</c>, ...) on a service database and asserts it changed exactly one row.
    /// Only for moving timestamps into the past, so a time-based rule can be tested without waiting for it.
    /// </summary>
    public static async Task BackdateAsync(string db, string sql, params object[] args)
    {
        Assert.StartsWith("UPDATE ", sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
        var cancel = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(Stack.Postgres(db));
        await connection.OpenAsync(cancel);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.Add(new NpgsqlParameter { Value = arg });
        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancel));
    }
}
