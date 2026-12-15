using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.DbConfiguration;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Plugin.UserDataRestore.Jellyfin;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Jellyfin.Plugin.UserDataRestore.Tests.Shared;

/// <summary>
/// The gate that keeps a build from reading a server whose UserData model has moved on.
/// </summary>
/// <remarks>
/// Compiled into both the database suite, which measures the gate it compiles in, and the
/// adapter suite, which measures the copy shipped in the plugin assembly.
/// </remarks>
public sealed class DatabaseModelGateTests
{
    // A server whose model dropped a column this build reads must stop the run before a
    // query that would fail, or silently read nothing, ever starts.
    [Fact]
    public void AModelMissingAColumnThisBuildReadsIsRefused()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<JellyfinDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        using var db = new ContextWithoutRating(options);

        var error = Assert.Throws<InvalidOperationException>(() => DatabaseModelGate.EnsureCompatible(db));

        Assert.Contains("missing Rating", error.Message, StringComparison.Ordinal);
    }

    private sealed class ContextWithoutRating(DbContextOptions<JellyfinDbContext> options)
        : JellyfinDbContext(
            options,
            Substitute.For<ILogger<JellyfinDbContext>>(),
            Substitute.For<IJellyfinDatabaseProvider>(),
            Substitute.For<IEntityFrameworkCoreLockingBehavior>())
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<UserData>().Ignore(data => data.Rating);
        }
    }
}
