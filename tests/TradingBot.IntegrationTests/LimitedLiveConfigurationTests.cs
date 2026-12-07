using System.Text.Json;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class LimitedLiveConfigurationTests
{
    [Fact]
    public void ConfigurationRoundTripsUnknownParametersAndReportsMissingApproval()
    {
        LimitedLiveConfiguration configuration = new("limited-live-review",
            new Dictionary<string, decimal?> { ["risk-per-trade"] = null }, [], null);

        LimitedLiveConfiguration restored = LimitedLiveConfiguration.Parse(configuration.ToJson());

        Assert.Null(restored.Parameters["risk-per-trade"]);
        Assert.Contains("parameter-unknown:risk-per-trade", restored.Assess().Blockers);
        Assert.Contains("evidence-missing", restored.Assess().Blockers);
        Assert.Contains("approval-missing", restored.Assess().Blockers);
        Assert.False(restored.Assess().ReadyForReview);
    }

    [Fact]
    public void ConfigurationRejectsUnsupportedModeVersionDuplicateAndUnknownFields()
    {
        LimitedLiveConfiguration configuration = new("limited-live-review",
            new Dictionary<string, decimal?>(), [], null);
        string json = configuration.ToJson();

        Assert.Throws<JsonException>(() => LimitedLiveConfiguration.Parse(
            json.Replace("limited-live", "other", StringComparison.Ordinal)));
        Assert.Throws<JsonException>(() => LimitedLiveConfiguration.Parse(
            json.Replace("\"formatVersion\": 1", "\"formatVersion\": 2",
                StringComparison.Ordinal)));
        Assert.Throws<JsonException>(() => LimitedLiveConfiguration.Parse(
            json.Insert(json.IndexOf('{') + 1, "\"mode\":\"limited-live\",")));
        Assert.Throws<JsonException>(() => LimitedLiveConfiguration.Parse(
            json.Insert(json.LastIndexOf('}'), ",\"secretMarker\":\"do-not-echo\"")));
    }

    [Fact]
    public void ReviewReadinessRequiresApprovalBoundToExactParametersAndEvidence()
    {
        LimitedLiveConfiguration content = new("limited-live-review",
            new Dictionary<string, decimal?> { ["caller-approved-parameter"] = 123m },
            ["frozen-evidence-identity"], null);
        LimitedLiveConfiguration approved = new(content.ConfigurationId,
            content.Parameters, content.EvidenceIdentities, "review-identity",
            content.ContentIdentity);
        LimitedLiveConfiguration changed = new(content.ConfigurationId,
            content.Parameters, ["different-evidence-identity"], "review-identity",
            content.ContentIdentity);

        Assert.False(approved.Assess().ReadyForReview);
        Assert.Contains("approval-unverified", approved.Assess().Blockers);
        Assert.Contains("approval-binding-mismatch", changed.Assess().Blockers);

        LimitedLiveConfiguration restored = LimitedLiveConfiguration.Parse(approved.ToJson());

        Assert.False(restored.Assess().ReadyForReview);
        Assert.Contains("approval-unverified", restored.Assess().Blockers);
    }

    [Fact]
    public void ParameterApprovalBindsExactConfigurationContent()
    {
        LimitedLiveParameterApproval approval = LimitedLiveParameterApproval.Create(
            "approval-reference", "review-identity", "config-identity",
            new Dictionary<string, decimal?> { ["risk-per-trade"] = 0.25m },
            "approved-by-reviewer", "2026-11-04T00:00:00Z");

        Assert.True(approval.Matches("config-identity",
            new Dictionary<string, decimal?> { ["risk-per-trade"] = 0.25m },
            "review-identity"));
        Assert.False(approval.Matches("config-identity",
            new Dictionary<string, decimal?> { ["risk-per-trade"] = 0.50m },
            "review-identity"));

        LimitedLiveParameterApproval restored = LimitedLiveParameterApproval.Parse(
            approval.ToJson());
        Assert.Equal(approval.ApprovalIdentity, restored.ApprovalIdentity);
        Assert.False(restored.Matches("config-identity",
            new Dictionary<string, decimal?> { ["risk-per-trade"] = 0.50m },
            "review-identity"));
    }
}
