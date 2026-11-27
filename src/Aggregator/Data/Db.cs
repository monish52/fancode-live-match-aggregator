using System.Data;
using MySqlConnector;

namespace Aggregator.Data;

public static class Db
{
    /// <summary>
    /// Builds the data source with two settings the code relies on, whatever the configured
    /// connection string says:
    ///   UseAffectedRows: a statement that matches a row but changes nothing reports 0 rows
    ///                    (MySQL's default reports "found" rows), so rows affected means "changed".
    ///   DateTimeKind=Utc: DATETIME columns hold UTC, so read them back as UTC.
    /// </summary>
    public static MySqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString)
        {
            UseAffectedRows = true,
            DateTimeKind = MySqlDateTimeKind.Utc,
        };
        return new MySqlDataSource(builder.ConnectionString);
    }

    /// <summary>
    /// Runs work in a READ COMMITTED transaction and commits it. If InnoDB picks this transaction
    /// as a deadlock victim it has already been rolled back, so the whole unit of work is retried,
    /// up to three attempts. Anything else, including a 50 s lock wait timeout, is rethrown.
    /// </summary>
    public static async Task<T> InTransactionAsync<T>(
        MySqlDataSource db, Func<MySqlConnection, MySqlTransaction, Task<T>> work, CancellationToken ct = default)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            try
            {
                var result = await work(conn, tx);
                await tx.CommitAsync(ct);
                return result;
            }
            catch (MySqlException ex) when (attempt < maxAttempts && IsRetryable(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), ct);
            }
        }
    }

    /// <summary>
    /// True when the failed transaction can safely be run again from the start.
    /// Retrying is only safe when MySQL has already rolled the transaction back and nothing was
    /// committed, because the whole unit of work (claim the deliveryId, apply, record) runs again.
    /// </summary>
    private static bool IsRetryable(MySqlException ex)
    {
        //Not considering Lock waits as transient since it might retry 3 times
        //leading to the request taking a lot of time and I felt it wasn't needed for this process.
        return ex.IsTransient && ex.ErrorCode!= MySqlErrorCode.LockWaitTimeout;
    }
}
