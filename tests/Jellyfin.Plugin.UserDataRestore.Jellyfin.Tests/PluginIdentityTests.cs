namespace Jellyfin.Plugin.UserDataRestore.Jellyfin.Tests;

/// <summary>
/// The names Jellyfin stores things under. Changing one does not fail anything at the time; it
/// orphans what a server already holds under the old one.
/// </summary>
public class PluginIdentityTests
{
    [Fact]
    public void ThePluginKeepsItsCatalogueIdentity()
    {
        using var harness = new RestoreTaskHarness();
        var plugin = harness.Plugin;

        // Jellyfin keys the installed plugin, its settings and its catalogue entry by this.
        Assert.Equal(new Guid("6b416775-6a90-436f-a034-796c52f5a317"), plugin.Id);
        Assert.Equal("Restore User Data After Move", plugin.Name);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
        Assert.Same(plugin, Plugin.Instance);
    }

    [Fact]
    public void PlansAreKeptInsideThePluginsDataFolder()
    {
        using var harness = new RestoreTaskHarness();

        Assert.Equal(Path.Join(harness.Plugin.DataFolderPath, "plans"), harness.Plugin.PlanDirectory);
    }

    [Fact]
    public void TheConfigurationPageIsEmbedded()
    {
        using var harness = new RestoreTaskHarness();

        var page = Assert.Single(harness.Plugin.GetPages());

        Assert.Equal(harness.Plugin.Name, page.Name);
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
        Assert.NotNull(stream);
    }

    [Fact]
    public void TheScheduledTaskKeepsItsKey()
    {
        using var harness = new RestoreTaskHarness();
        var task = harness.Task;

        // Jellyfin stores a task's triggers and last result under its key, so a new key
        // would quietly drop any schedule an administrator set.
        Assert.Equal("UserDataRestore", task.Key);
        Assert.Equal("Restore user data after move", task.Name);
        Assert.Equal("Restore User Data After Move", task.Category);
        Assert.False(string.IsNullOrWhiteSpace(task.Description));
    }
}
