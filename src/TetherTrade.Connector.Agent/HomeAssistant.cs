using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TetherTrade.Connector.Agent;

/// <summary>
/// The agent as an app of Home Assistant (<c>home-assistant/</c>). Home Assistant starts it as root and leaves what the person filled in on the Configuration tab in <c>/data/options.json</c>, which only root may read, in a
/// folder that is root's too. So the agent reads that file first, makes a folder of its own and then becomes the ordinary user it is everywhere else. The yes is given on <see cref="HomeAssistantPage"/>.
/// </summary>
internal static class HomeAssistant
{
    /// <summary>The user of the image (1654, "app").</summary>
    private const uint Account = 1654;

    /// <summary>Set by the image of the app and by nothing else.</summary>
    public static bool IsHere => Environment.GetEnvironmentVariable("TT_CONNECTOR_HOME_ASSISTANT") == "1";

    public static void Enter(string optionsFile = "/data/options.json")
    {
        if (File.Exists(optionsFile)) Apply(File.ReadAllText(optionsFile));
        if (OperatingSystem.IsWindows() || !UnixService.IsRoot) return;
        var folder = AgentState.DefaultDirectory();
        UnixService.Give(folder, Account);
        UnixService.Become(Account, Account, folder);
    }

    /// <summary>The options, as the environment variables that say the same.</summary>
    internal static void Apply(string json)
    {
        var options = JsonSerializer.Deserialize(json, HomeAssistantJson.Default.HomeAssistantOptions) ?? new HomeAssistantOptions();
        if (!string.IsNullOrWhiteSpace(options.Relay)) Environment.SetEnvironmentVariable("TT_CONNECTOR_RELAY", options.Relay.Trim());
        Environment.SetEnvironmentVariable("TT_CONNECTOR_ALLOW", string.Join(',', options.Allow ?? []));
        Environment.SetEnvironmentVariable("TT_CONNECTOR_PAIRING_CODE", options.PairingCode?.Trim());
    }
}

/// <summary>The Configuration tab (<c>home-assistant/config.yaml</c>).</summary>
internal sealed class HomeAssistantOptions
{
    public string? PairingCode { get; set; }
    public List<string>? Allow { get; set; }
    public string? Relay { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(HomeAssistantOptions))]
internal sealed partial class HomeAssistantJson : JsonSerializerContext;

/// <summary>
/// The page that Home Assistant shows for the app: what the pairing found, and a button for the person's yes. It says yes to nothing by itself: the button sends back the name and the fingerprint that were on the page,
/// and only when those are still the pairing's is it confirmed. Home Assistant signs the person in and passes the page on (ingress); a caller from any other address gets nothing.
/// </summary>
internal sealed class HomeAssistantPage : IAsyncDisposable
{
    public const int Port = 8099;
    /// <summary>Where Home Assistant calls an app from.</summary>
    public static readonly IPAddress Caller = IPAddress.Parse("172.30.32.2");
    private const int MaxForm = 4096;

    private readonly HttpListener _listener = new();
    private readonly AgentState _state;
    private readonly IReadOnlyList<string> _allow;
    private readonly IPAddress _caller;
    private readonly Task _loop;

    /// <summary>Why there is no pairing, for the person who looks.</summary>
    public string? Problem { get; set; }

    public HomeAssistantPage(AgentState state, IReadOnlyList<string> allow, IPAddress? caller = null, string address = "*", int port = Port)
    {
        (_state, _allow, _caller) = (state, allow, caller ?? Caller);
        _listener.Prefixes.Add($"http://{address}:{port}/");
        _listener.Start();
        _loop = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }   // stopped
            try { await AnswerAsync(context).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException or JsonException or UnauthorizedAccessException or OperationCanceledException)
            {
                AgentLog.Warn($"The page could not be shown: {e.Message}");
                context.Response.Abort();
            }
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var (request, response) = (context.Request, context.Response);
        if (!Allowlist.Normalize(request.RemoteEndPoint.Address).Equals(_caller)) { response.StatusCode = 403; response.Close(); return; }
        if (request.HttpMethod is not ("GET" or "POST")) { response.StatusCode = 405; response.Close(); return; }
        if (request.HttpMethod == "POST") Confirm(await FormAsync(request).ConfigureAwait(false));

        var page = Encoding.UTF8.GetBytes(Html());
        response.ContentType = "text/html; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'self'";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentLength64 = page.Length;
        await response.OutputStream.WriteAsync(page).ConfigureAwait(false);
        response.Close();
    }

    private static async Task<string> FormAsync(HttpListenerRequest request)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[MaxForm];
        var length = await request.InputStream.ReadAtLeastAsync(buffer, MaxForm, throwOnEndOfStream: false, limit.Token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private void Confirm(string form)
    {
        var said = System.Web.HttpUtility.ParseQueryString(form);
        if (_state.LoadPairing() is not { Confirmed: false } pairing || said["organization"] != pairing.OrganizationName || said["fingerprint"] != pairing.AuthorityFingerprint) return;
        pairing.Confirmed = true;
        _state.SavePairing(pairing);
        AgentLog.Info($"Somebody said yes to \"{pairing.OrganizationName}\" on the page in Home Assistant.");
    }

    private string Html()
    {
        var pairing = _state.LoadPairing();
        var organization = WebUtility.HtmlEncode(pairing?.OrganizationName);
        var fingerprint = WebUtility.HtmlEncode(pairing?.AuthorityFingerprint);
        var body = pairing switch
        {
            null => $"<p>{WebUtility.HtmlEncode(Problem ?? NotPaired)}</p>",
            { Confirmed: false } => $"""
                <p>Compare this with the page of your connector in the Tethertrade Portal.</p>
                <dl><dt>Company</dt><dd>{organization}</dd><dt>Fingerprint</dt><dd><code>{fingerprint}</code></dd></dl>
                <form method="post">
                <input type="hidden" name="organization" value="{organization}"><input type="hidden" name="fingerprint" value="{fingerprint}">
                <button>Yes, exactly the same</button>
                </form>
                <p>Not the same? Do not click the button, and uninstall this app: somebody else's code was used.</p>
                """,
            _ => $"""
                <p>Done. This connector belongs to <strong>{organization}</strong>. The Portal shows it as online within a few seconds.</p>
                <p>It may reach: {(_allow.Count == 0 ? "nothing yet" : WebUtility.HtmlEncode(string.Join(", ", _allow)))}. You change that on the Configuration tab.</p>
                """,
        };
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>Tethertrade Connector</title>
            <style>
            :root { color-scheme: light dark; } body { font: 16px/1.5 system-ui, sans-serif; max-width: 36rem; margin: 2rem auto; padding: 0 1rem; }
            dt { opacity: .7; } dd { margin: 0 0 1rem; font-size: 1.15rem; overflow-wrap: anywhere; } button { font: inherit; padding: .6rem 1.2rem; cursor: pointer; }
            </style></head><body><h1>Tethertrade Connector</h1>
            {{body}}
            </body></html>
            """;
    }

    internal const string NotPaired = "Not paired yet. Fill in the pairing code from the Tethertrade Portal on the Configuration tab, and start the app again.";

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await _loop.ConfigureAwait(false);
    }
}
