using Jellyfin.Plugin.UserDataRestore.Core.Analysis;
using Jellyfin.Plugin.UserDataRestore.Tests.Fixtures;

namespace Jellyfin.Plugin.UserDataRestore.Jellyfin.Tests;

/// <summary>
/// Edges of the shipped adapter that the database suite proves only for its own compiled copy.
/// </summary>
public class AdapterBoundaryTests
{
    [Fact]
    public async Task ReadingDetachedRowsForNoKeysAsksTheDatabaseNothing()
    {
        using var database = UserDataDatabase.Create();
        database.AddDetached(WriteHarness.UserId, "tt0133093");

        var rows = await database.Reader.ReadDetachedAsync(WriteHarness.UserId, [], TestContext.Current.CancellationToken);

        Assert.Empty(rows);
    }

    // Log lines name libraries the way the resolver does, so a refusal and the line that
    // explains it can be matched by eye.
    [Fact]
    public void LibraryIdsAreLoggedInTheResolversForm()
    {
        var id = Guid.Parse("7e64e319-657a-9516-ec78-490da03edccb");

        Assert.Equal(LibraryScopeResolver.Format(id), LibraryScope.Format(id));
    }
}
