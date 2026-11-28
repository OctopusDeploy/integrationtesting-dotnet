using System;
using Microsoft.Data.SqlClient;

namespace Octopus.IntegrationTesting.SqlServer
{
    /// <summary>
    /// Thrown when resetting a leased test database times out. This is almost never a database performance or
    /// infrastructure problem; it nearly always means a test left work behind which is still holding locks.
    /// </summary>
    public class DatabaseResetTimeoutException(string databaseName, string blockingSessionDiagnostics, SqlException innerException)
        : Exception(BuildMessage(databaseName, blockingSessionDiagnostics), innerException)
    {
        /// <summary>
        /// SQL client command timeout, or a lock request timeout inside SQL Server itself.
        /// </summary>
        public static bool IsTimeout(SqlException exception)
            => exception.Number is -2 or 1222;

        static string BuildMessage(string databaseName, string blockingSessionDiagnostics)
            => $"""
                Timed out resetting the test database '{databaseName}' so it could be returned to the pool.

                This is almost certainly NOT a database performance or infrastructure problem. The reset script
                needs exclusive access to the tables it truncates, so it will block (and eventually time out) if
                anything is still holding locks on the database after the test finished.

                The usual cause is a test that didn't clean up after itself, for example:
                  - a background task, subscription, or fire-and-forget Task still running against the store
                  - a transaction or unit of work that was never committed, rolled back, or disposed
                  - a leased environment that escaped its 'await using' and is still being used
                  - a SqlConnection, reader, or store opened by the test and never disposed

                Look at what the test under 'Blocking sessions' below was doing, and make sure the test awaits and
                disposes everything it starts before it completes.

                Blocking sessions:
                {blockingSessionDiagnostics}
                """;
    }
}
