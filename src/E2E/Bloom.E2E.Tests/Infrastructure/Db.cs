using Npgsql;

namespace Bloom.E2E.Tests;

public static class Db
{
    /// <summary>
    /// Runs one parameterised <c>UPDATE</c> (arguments are <c>$1</c>, <c>$2</c>, ...) on a service database in a transaction that is committed only
    /// when exactly one row changed, and rolled back (and the test fails) otherwise. Only for moving timestamps into the past, so a time-based
    /// rule can be tested without waiting for it.
    /// </summary>
    public static async Task BackdateAsync(string db, string sql, params object[] args)
    {
        Assert.StartsWith("UPDATE ", sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
        var cancel = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(Stack.Postgres(db));
        await connection.OpenAsync(cancel);
        await using var transaction = await connection.BeginTransactionAsync(cancel);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var arg in args) command.Parameters.Add(new NpgsqlParameter { Value = arg });
        var rows = await command.ExecuteNonQueryAsync(cancel);
        if (rows != 1) await transaction.RollbackAsync(cancel);
        Assert.Equal(1, rows);
        await transaction.CommitAsync(cancel);
    }
}
