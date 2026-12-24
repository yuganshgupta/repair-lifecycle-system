using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

internal sealed partial class ConsistencyLab
{
    private async Task VerifyBlockingAsync(bool holdReadLock)
    {
        var fixture = await SeedAsync();
        await using var db = Open();
        var connectionString = db.Database.GetDbConnection().ConnectionString;
        await using var holder = new SqlConnection(connectionString);
        await using var contender = new SqlConnection(connectionString);
        await holder.OpenAsync(ct);
        await contender.OpenAsync(ct);

        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        const string read = "SELECT [ComplaintId] FROM [dbo].[Complaints] WHERE [ComplaintId] = @id";
        const string update = "UPDATE [dbo].[Complaints] SET [IssueDescription] = @description WHERE [ComplaintId] = @id";

        await using (var hold = ComplaintCommand(holder, holdReadLock ? read : update, fixture.Complaint))
        {
            hold.Transaction = transaction;
            if (holdReadLock)
                Check((int?)await hold.ExecuteScalarAsync(ct) == fixture.Complaint, "The seeded complaint was not read.");
            else
                Check(await hold.ExecuteNonQueryAsync(ct) == 1, "The seeded complaint was not updated.");
        }

        await PrintHeldLocksAsync(holder, transaction);
        await using (var timeout = new SqlCommand("SET LOCK_TIMEOUT 1000;", contender))
            await timeout.ExecuteNonQueryAsync(ct);

        await using var attempt = ComplaintCommand(contender, update, fixture.Complaint);
        try
        {
            await attempt.ExecuteNonQueryAsync(ct);
            throw new InvalidOperationException("The second connection unexpectedly updated the locked complaint.");
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            Console.WriteLine("  Update waited and hit SQL Server lock timeout 1222.");
        }

        await transaction.RollbackAsync(ct);
        Check(await attempt.ExecuteNonQueryAsync(ct) == 1, "The update did not succeed after the lock was released.");
    }

    private static SqlCommand ComplaintCommand(SqlConnection connection, string sql, int complaintId)
    {
        var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@id", SqlDbType.Int).Value = complaintId;
        if (sql.Contains("@description", StringComparison.Ordinal))
            command.Parameters.Add("@description", SqlDbType.NVarChar, 60).Value = "Lock scenario marker";
        return command;
    }

    private async Task PrintHeldLocksAsync(SqlConnection connection, SqlTransaction transaction)
    {
        const string sql = """
            SELECT resource_type, request_mode, request_status
            FROM sys.dm_tran_locks
            WHERE request_session_id = @@SPID AND resource_database_id = DB_ID()
            ORDER BY resource_type, request_mode
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                Console.WriteLine($"  {reader.GetString(0)} {reader.GetString(1)} {reader.GetString(2)}");
        }
        catch (SqlException ex) when (ex.Number is 229 or 297 or 300)
        {
            Console.WriteLine("  Lock diagnostics require additional server permissions. The blocking test continues.");
        }
    }
}
