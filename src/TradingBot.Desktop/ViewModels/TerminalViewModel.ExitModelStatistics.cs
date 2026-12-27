using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel
{
    private DesktopScope? _statsScope;
    private FourHourBook? _statsBook;
    private UnifiedVariantBook? _statsVariants;
    private long _statsMinute = -1;
    private SignalOnlyJournalView[] _statsViews = [];
    private IReadOnlyList<ExitModelObservation> _modelFacts = [];
    private string _modelFamily = ExitModelFilters.All, _modelInstrument = ExitModelFilters.All, _modelSide = ExitModelFilters.All,
        _modelPolicy = ExitModelFilters.All, _modelOrigin = ExitModelFilters.All, _modelPeriod = ExitModelFilters.All;
    public IReadOnlyList<ExitModelStatisticRow> ModelStatisticRows { get; private set; } = [];
    public IReadOnlyList<string> ModelFamilyOptions { get; private set; } = [ExitModelFilters.All];
    public IReadOnlyList<string> ModelInstrumentOptions { get; private set; } = [ExitModelFilters.All];
    public IReadOnlyList<string> ModelPolicyOptions { get; private set; } = [ExitModelFilters.All];
    public IReadOnlyList<string> ModelOriginOptions { get; } = [ExitModelFilters.All, "Live", "History", "Recovery", "Replay", "Synthetic", "Unknown"];
    public IReadOnlyList<string> ModelSideOptions { get; } = [ExitModelFilters.All, "LONG", "SHORT"];
    public IReadOnlyList<string> ModelPeriodOptions { get; } = [ExitModelFilters.All, "24 часа", "7 дней", "30 дней", "90 дней"];
    public string ModelFamilyFilter { get => _modelFamily; set { if (value != null && Set(ref _modelFamily, value)) ApplyModelFilters(); } }
    public string ModelInstrumentFilter { get => _modelInstrument; set { if (value != null && Set(ref _modelInstrument, value)) ApplyModelFilters(); } }
    public string ModelSideFilter { get => _modelSide; set { if (value != null && Set(ref _modelSide, value)) ApplyModelFilters(); } }
    public string ModelPolicyFilter { get => _modelPolicy; set { if (value != null && Set(ref _modelPolicy, value)) ApplyModelFilters(); } }
    public string ModelOriginFilter { get => _modelOrigin; set { if (value != null && Set(ref _modelOrigin, value)) ApplyModelFilters(); } }
    public string ModelPeriodFilter { get => _modelPeriod; set { if (value != null && Set(ref _modelPeriod, value)) ApplyModelFilters(); } }
    private void RefreshModelStatistics(DesktopJournalState journal)
    {
        var now = _clock.GetUtcNow();
        long minute = now.UtcTicks / TimeSpan.TicksPerMinute;
        // Journal reads reuse immutable views; do not repeatedly regroup every signal while idle.
        if (_statsScope == journal.Scope && ReferenceEquals(journal.FourHour, _statsBook)
            && ReferenceEquals(journal.VariantModels, _statsVariants) && minute == _statsMinute
            && _statsViews.Length == journal.Streams.Count
            && journal.Streams.Select((s, i) => ReferenceEquals(s.View, _statsViews[i])).All(x => x)) return;
        _statsMinute = minute;
        _statsScope = journal.Scope;
        _statsBook = journal.FourHour;
        _statsVariants = journal.VariantModels;
        _statsViews = journal.Streams.Select(s => s.View).ToArray();
        _modelFacts = ExitModelJournalProjection.Read(journal, now);
        ModelTrades = ModelTradeProjection.Read(journal, now);
        FilterTrades();
        string[] Options(Func<ExitModelObservation, string> key, string previous) =>
            [ExitModelFilters.All, .. _modelFacts.Select(key).Append(previous)
                .Where(k => k != ExitModelFilters.All).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var families = Options(r => r.Family, _modelFamily);
        var instruments = Options(r => r.Instrument, _modelInstrument);
        var policies = Options(r => r.Policy, _modelPolicy);
        if (!families.SequenceEqual(ModelFamilyOptions)) { ModelFamilyOptions = families; Raise(nameof(ModelFamilyOptions)); Raise(nameof(ModelFamilyFilter)); }
        if (!instruments.SequenceEqual(ModelInstrumentOptions)) { ModelInstrumentOptions = instruments; Raise(nameof(ModelInstrumentOptions)); Raise(nameof(ModelInstrumentFilter)); }
        if (!policies.SequenceEqual(ModelPolicyOptions)) { ModelPolicyOptions = policies; Raise(nameof(ModelPolicyOptions)); Raise(nameof(ModelPolicyFilter)); }
        ApplyModelFilters();
    }
    private void ApplyModelFilters()
    {
        var now = _clock.GetUtcNow();
        int days = ModelPeriodFilter switch { "24 часа" => 1, "7 дней" => 7, "30 дней" => 30, "90 дней" => 90, _ => 0 };
        ModelStatisticRows = ExitModelStatistics.Calculate(_modelFacts, new(_modelFamily, _modelInstrument,
            _modelSide, _modelPolicy, _modelOrigin, days > 0 ? now.AddDays(-days) : null, now));
        Raise(nameof(ModelStatisticRows));
    }
}
