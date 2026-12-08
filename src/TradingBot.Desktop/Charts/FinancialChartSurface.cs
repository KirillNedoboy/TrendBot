using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.Charts;

/// <summary>One local Pro surface shared by journal, market, History and Replay adapters.</summary>
public sealed class FinancialChartSurface : UserControl, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly NativeWebView web = new() { AdapterPreference = [WebViewAdapterType.WebView2] };
    private readonly FinancialChartStateStore state = new(Program.Options.RepositoryRoot);
    private bool started, disposed;
    public event Func<string, Task>? MessageReceived;

    public FinancialChartSurface()
    {
        Content = web;
        web.EnvironmentRequested += (_, args) =>
        {
            args.EnableDevTools = false;
            if (args is WindowsWebView2EnvironmentRequestedEventArgs windows)
            {
                windows.UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrendBot", "Desktop", "kline-pro-webview");
                windows.ProfileName = "TrendBotChart";
                windows.IsInPrivateModeEnabled = true;
                windows.AllowSingleSignOnUsingOSPrimaryAccount = false;
            }
        };
        web.NewWindowRequested += (_, args) => args.Handled = true;
        web.WebMessageReceived += async (_, args) =>
        {
            if (disposed || args.Body is not { } body || body.Length > FinancialChartStateStore.MaximumBytes) return;
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement message = document.RootElement;
                string? kind = message.GetProperty("kind").GetString();
                if (kind is "loadState" or "saveState")
                {
                    string scope = message.GetProperty("scope").GetString()!;
                    if (kind == "saveState") state.Save(scope, message.GetProperty("data"));
                    await ScriptAsync("historyReply", new { id = message.GetProperty("id").GetInt32(), data = kind == "loadState" ? state.Read(scope) : null });
                }
                else if (MessageReceived is { } receive) await receive(body);
            }
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or KeyNotFoundException)
            {
                using JsonDocument? document = TryParse(body);
                if (document?.RootElement.TryGetProperty("id", out JsonElement id) == true)
                    await ScriptAsync("historyReply", new { id = id.GetInt32(), error = error.GetType().Name });
            }
        };
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) return;
        if (!WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2).IsInstalled)
            throw new InvalidOperationException("Необходим установленный системный WebView2.");
        Uri source = new(Path.Combine(AppContext.BaseDirectory, "www", "history.html"));
        web.NavigationStarted += (_, args) => args.Cancel = args.Request != source;
        started = true; web.Source = source;
    }

    public Task<string?> ScriptAsync(string function, object? value) => web.InvokeScript("window." + function + "(" + JsonSerializer.Serialize(value, Json) + ")");
    public Task<string?> InvokeScript(string script) => web.InvokeScript(script);
    public async Task FlushAsync()
    {
        if (!started || disposed) return;
        string? value = await web.InvokeScript("window.collectHistoryState?.()");
        if (string.IsNullOrEmpty(value) || value == "null") return;
        using JsonDocument envelope = JsonDocument.Parse(value);
        using JsonDocument? decoded = envelope.RootElement.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(envelope.RootElement.GetString()!) : null;
        JsonElement root = decoded?.RootElement ?? envelope.RootElement;
        if (root.ValueKind == JsonValueKind.Object) state.Save(root.GetProperty("scope").GetString()!, root.GetProperty("data"));
    }
    private static JsonDocument? TryParse(string text) { try { return JsonDocument.Parse(text); } catch (JsonException) { return null; } }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if ((object)web is IDisposable resource) resource.Dispose();
        GC.SuppressFinalize(this);
    }
}
