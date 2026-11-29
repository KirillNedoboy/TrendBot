using System.Security.Cryptography;
using System.Text;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public static partial class SignalMarketStudyCommand
{
    private static readonly string[] EngineAssemblies = ["TradingBot.App.dll", "TradingBot.Core.dll", "TradingBot.Backtesting.dll", "TradingBot.Infrastructure.dll"];
    private static readonly int[] ExistingMaximumHours = [24, 48, 96];
    private static void FreezeProtocol(SignalMarketStudyRequest request, BinanceArchiveTradesCapture capture, string root)
    {
        string configuration = ProtocolHash(request);
        string formulas = ProtocolHash(EngineAssemblies
            .Select(name =>
            {
                using FileStream stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, name));
                return new { Name = name, Sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() };
            }).ToArray());
        List<SignalStudyHashDeclaration> inputs = [];
        foreach (SignalStudyInputKind kind in Enum.GetValues<SignalStudyInputKind>())
            inputs.Add(kind switch
            {
                SignalStudyInputKind.Dataset => SignalStudyHashDeclaration.Declared(kind, capture.Manifest.Sha256!),
                SignalStudyInputKind.Configuration => SignalStudyHashDeclaration.Declared(kind, configuration),
                SignalStudyInputKind.Formula => SignalStudyHashDeclaration.Declared(kind, formulas),
                SignalStudyInputKind.SeedHistory => SignalStudyHashDeclaration.Declared(kind, ProtocolHash(new { request.Volume.AnchorPolicy, request.Volume.CvdResetPolicy, request.Volume.InitialCvd, request.UtcDate })),
                SignalStudyInputKind.Labels => SignalStudyHashDeclaration.Declared(kind, request.ObservationsSha256),
                SignalStudyInputKind.Horizons => SignalStudyHashDeclaration.Declared(kind, ProtocolHash(new { Exit = "ohlc-reference-FixedTarget-v1", ExistingMaximumHours })),
                SignalStudyInputKind.LatencyAssumptions => SignalStudyHashDeclaration.Declared(kind, ProtocolHash(new { request.ModeledHistoricalLatency, OriginalAvailability = "UNKNOWN" })),
                SignalStudyInputKind.Exclusions => SignalStudyHashDeclaration.Declared(kind, ProtocolHash(capture.Diagnostics)),
                SignalStudyInputKind.PointInTimeUniverse => SignalStudyHashDeclaration.Unknown(kind, "One explicitly conditional symbol/day; historical universe and venue/base-unit metadata are not frozen observed facts."),
                SignalStudyInputKind.CostModel => SignalStudyHashDeclaration.Unknown(kind, "Feature-conditioned reference study only; a separate explicit economic scenario is not actual historical costs or approved promotion policy."),
                SignalStudyInputKind.OutOfSampleDataset => SignalStudyHashDeclaration.Unknown(kind, "Original OOS is already viewed; no new confirmation input is read or relabeled unseen."),
                _ => throw new InvalidOperationException("Undeclared study input kind: " + kind)
            });
        List<SignalStudyTrial> trials = [];
        foreach (string entry in request.EntryVersions)
            foreach (string timeframe in request.SetupTimeframes)
            {
                trials.Add(new(entry + ":" + timeframe + ":control", "unfiltered-common-covered-cohort", configuration, SignalStudyTrialRole.Control));
                foreach (string feature in FeatureVersions)
                    trials.Add(new(entry + ":" + timeframe + ":" + feature, feature + ":same-entry-same-exit", configuration, SignalStudyTrialRole.Candidate));
            }
        SignalStudyManifest manifest = SignalStudyManifest.Create("market-volume-development-v1", inputs,
            [SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.PrimaryEstimand, "Single-feature conditional reference-return difference on identical covered opportunities; actual net edge is a separate unanswered question."),
             SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.NullHypothesis, "No improved or positive net economic edge established; retain negative and missing observations."),
             SignalStudyCriterionDeclaration.Unknown(SignalStudyCriterionKind.PrecisionPolicy, "Independent temporal/instrument-cluster precision and approved economic acceptance must be frozen before any new confirmation view."),
             SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.RejectPolicy, "No promotion or execution from this development study, regardless of observed gross or modeled returns."),
             SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.MultiplicityPolicy, "Every declared single factor and control is reported; no combined filter, post-OOS tuning, IID significance or winner selection.")],
            SignalStudyTemporalSplitPlan.Unknown("Development is the named previously viewed day. Validation/walk-forward/untouched-confirmation schedule and forward label/purge/embargo dependencies must be frozen independently before confirmation."),
            SignalStudyTrialRegistry.Declared(trials));
        SignalStudyManifestJournal.WriteOnce(manifest, Path.Combine(root, "study-manifest.json"));
        Write(root, "confirmation-gate.json", new
        {
            manifest.Identity,
            manifest.State,
            manifest.UnknownReasons,
            ExistingOutOfSampleReceiptsPreserved = true,
            NewConfirmationViewed = false,
            StatisticalImprovementEstablished = false,
            AutomaticExecutionAllowed = false
        });
    }
    private static string ProtocolHash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(value)))).ToLowerInvariant();
}
