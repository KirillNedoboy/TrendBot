using System.Text.Json;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel
{
    private readonly FinancialChartStateStore? _exitPreferences;
    private const string ExitPrefsScope = "signal-exit-chart-v1";
    private string? _preferredPolicy;
    private bool _compareExitPolicies;
    public IReadOnlyList<string> ExitPolicyChoices => SignalInspector.Scenarios.Select(x => x.Policy).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    public string? SelectedExitPolicy
    {
        get => ExitPresentation.SelectPolicy(ExitPolicyChoices, _preferredPolicy ?? (SelectedSignal?.FourHour is null ? null : "Динамический SL"));
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _preferredPolicy || !ExitPolicyChoices.Contains(value, StringComparer.Ordinal)) return;
            _preferredPolicy = value;
            Raise(nameof(SelectedExitPolicy)); Raise(nameof(SelectedExitSummary)); Raise(nameof(SelectedPolicyTarget));
            ChartRevision++;
            SaveExitPreferences();
        }
    }
    public string SelectedPolicyTarget => SignalInspector.Scenarios.FirstOrDefault(x => x.Policy == SelectedExitPolicy)?.Target ?? Models.DisplayText.Unknown;

    public string SelectedExitSummary
    {
        get
        {
            var inspector = SignalInspector;
            var policy = ExitPresentation.SelectPolicy(inspector.Scenarios.Select(x => x.Policy), _preferredPolicy ?? (SelectedSignal?.FourHour is null ? null : "Динамический SL"));
            var row = inspector.Scenarios.FirstOrDefault(x => x.Policy == policy);
            if (row is null) return "Выберите сигнал с модельным входом";
            var result = row.State == "Closed" || row.State == "Expired" && row.Gross != Models.DisplayText.Unknown ? $"реализовано: gross {row.Gross}, net {row.Net}" : row.State == "Active" ? $"оценка MTM: {row.Mark}" : "реализованный результат отсутствует";
            return $"{row.Policy} · {row.State} · {result} · MFE {row.Mfe} · MAE {row.Mae}";
        }
    }
    public bool CompareExitPolicies
    {
        get => _compareExitPolicies;
        set { if (Set(ref _compareExitPolicies, value)) { ChartRevision++; SaveExitPreferences(); } }
    }
    private void ReadExitPreferences()
    {
        try
        {
            if (_exitPreferences?.Read(ExitPrefsScope) is not { } saved) return;
            if (saved.TryGetProperty("policy", out var policy) && policy.ValueKind == JsonValueKind.String) _preferredPolicy = policy.GetString();
            // Compare mode is intentionally opt-in each time the Desktop starts.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { _preferredPolicy = null; }
    }
    private void SaveExitPreferences()
    {
        try { _exitPreferences?.Save(ExitPrefsScope, JsonSerializer.SerializeToElement(new { policy = _preferredPolicy })); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { CursorText = "Выбор модели не сохранён"; }
    }
}
