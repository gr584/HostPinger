using HostPinger.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HostPinger.Test
{
    internal static class TestDb
    {
        /// <summary>
        /// Creates an in-memory SQLite database that lives as long as the returned connection.
        /// Every context created from the options shares that connection. A query that limits
        /// unordered rows fails here rather than only warning; see <see cref="RefuseUnorderedLimits"/>.
        /// </summary>
        public static (SqliteConnection Connection, DbContextOptions<HostPingerDbContext> Options) CreateInMemory()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            var options = new DbContextOptionsBuilder<HostPingerDbContext>()
                .UseSqlite(connection)
                .ConfigureWarnings(RefuseUnorderedLimits)
                .Options;
            using var db = new HostPingerDbContext(options);
            db.Database.EnsureCreated();
            return (connection, options);
        }

        /// <summary>
        /// Turns EF's warning about a Skip or Take on unordered rows into an exception. In the
        /// service the warning goes to the journal, once a process, where it reads as a fault; the
        /// fix is an OrderBy on the column the query's index already reads in, which costs nothing.
        /// </summary>
        public static void RefuseUnorderedLimits(WarningsConfigurationBuilder warnings) =>
            warnings.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning);

        internal sealed class Factory(DbContextOptions<HostPingerDbContext> options) : IDbContextFactory<HostPingerDbContext>
        {
            public HostPingerDbContext CreateDbContext() => new(options);
        }
    }
}
