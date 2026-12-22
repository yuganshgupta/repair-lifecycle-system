using Microsoft.Data.SqlClient;

namespace RepairSystem.Infrastructure.Data;

/// <summary>Recognizes actual SQL Server error numbers through provider exception wrappers.</summary>
public static class SqlServerErrors
{
    public static bool HasNumber(Exception exception, params int[] numbers)
    {
        // EF Core's SQL Server execution strategy can wrap a transient
        // DbUpdateException in InvalidOperationException, even without retries.
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql &&
                (numbers.Contains(sql.Number) || sql.Errors.Cast<SqlError>().Any(error => numbers.Contains(error.Number))))
                return true;
        }

        return false;
    }
}
