using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class HistoryWorkspacePreferencesTests
{
    [Fact]
    public void RestartRestoresOnlyTheCatalogChosenForThisCheckout()
    {
        using Fixture fixture = new();
        string firstRepository = Path.Combine(fixture.Root, "repository-a"), secondRepository = Path.Combine(fixture.Root, "repository-b");
        string firstCatalog = Path.Combine(fixture.Root, "btc-library", "catalog.json"), secondCatalog = Path.Combine(fixture.Root, "other-library", "catalog.json");
        HistoryWorkspacePreferences first = new(firstRepository, fixture.Root), second = new(secondRepository, fixture.Root);
        Assert.Null(first.Read()); Assert.Null(second.Read());
        first.Save(firstCatalog); second.Save(secondCatalog);
        Assert.Equal(firstCatalog, new HistoryWorkspacePreferences(firstRepository, fixture.Root).Read());
        Assert.Equal(secondCatalog, new HistoryWorkspacePreferences(secondRepository, fixture.Root).Read());
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"version\":\"unknown\",\"catalogPath\":\"relative.json\"}")]
    [InlineData("oversized")]
    public void DamagedSelectionCannotSilentlyChooseAnotherLibrary(string body)
    {
        using Fixture fixture = new();
        HistoryWorkspacePreferences preferences = new(Path.Combine(fixture.Root, "repository"), fixture.Root);
        preferences.Save(Path.Combine(fixture.Root, "catalog.json"));
        string path = Assert.Single(Directory.GetFiles(fixture.Root, "*.json"));
        File.WriteAllText(path, body == "oversized" ? new string('x', 16 * 1024 + 1) : body);
        Assert.Throws<InvalidDataException>(() => preferences.Read());
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "trendbot-history-preferences-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
    }
}
