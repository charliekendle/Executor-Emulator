using Emulator.Core.Http;
using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The executor HTTP surface: <c>request</c>, <c>http_request</c>, <c>syn.request</c>,
/// <c>http.request</c>, and the <c>HttpGet</c>/<c>HttpGetAsync</c>/<c>HttpPost</c>
/// methods reached through <c>game:</c>.
/// </summary>
/// <remarks>
/// Deliberate differences from a real executor, both to avoid lying to the script:
///
/// * <c>HttpGet</c> on an error status raises a Luau error naming the status, rather
///   than returning the error page as if it were the script. Real executors differ
///   among themselves here, and silently returning a 404 page as source is the single
///   most confusing failure mode when a script is being analysed.
/// * There is no cookie jar and no Roblox authentication. Requests to endpoints that
///   need a logged-in Roblox session will fail, and that is the honest outcome - the
///   emulator has no session to offer.
/// </remarks>
public sealed class HttpApi : IApiModule
{
    public string Name => "http";

    public void Install(Lua L, ExecutorContext context)
    {
        // The three spellings are the same function; scripts pick one by executor.
        L.SetGlobalHostFunction("request", lua => Request(lua, context, HttpApiSource.Request));
        L.SetGlobalHostFunction("http_request", lua => Request(lua, context, HttpApiSource.HttpRequest));

        InstallNamespace(L, context, "syn", HttpApiSource.SynRequest);
        InstallNamespace(L, context, "http", HttpApiSource.HttpRequest);

        // Bare HttpGet/HttpGetAsync are provided by some executors alongside game:HttpGet.
        L.SetGlobalHostFunction("HttpGet", lua => HttpGetGlobal(lua, context));
        L.SetGlobalHostFunction("HttpGetAsync", lua => HttpGetGlobal(lua, context));
    }

    private static void InstallNamespace(Lua L, ExecutorContext context, string name, HttpApiSource source)
    {
        // Reuse the table if another module already created the namespace.
        if (L.GetGlobal(name) != LuaType.Table)
        {
            L.Pop();
            L.CreateTable(0, 4);
        }

        L.SetHostFunction(-1, "request", lua => Request(lua, context, source));
        L.SetGlobal(name);
    }

    /// <summary>Implements <c>game:HttpGet(url)</c>; the self argument is already removed.</summary>
    public static int HttpGet(Lua L, ExecutorContext context, int urlArg)
    {
        string url = L.CheckString(urlArg);

        HttpExchange exchange = context.Http.Send(HttpApiSource.HttpGet, "GET", url, null, null);

        return PushBodyOrError(L, exchange, "HttpGet");
    }

    private static int HttpGetGlobal(Lua L, ExecutorContext context) => HttpGet(L, context, 1);

    /// <summary>Implements <c>game:HttpPost(url, body, contentType)</c>.</summary>
    public static int HttpPost(Lua L, ExecutorContext context, int firstArg)
    {
        string url = L.CheckString(firstArg);
        string body = L.OptString(firstArg + 1, "");

        // Roblox's signature is (url, data, contentType) where contentType may be an
        // Enum.HttpContentType; only the string form is accepted here, and the default
        // matches Roblox's Enum.HttpContentType.ApplicationJson.
        string contentType = L.IsString(firstArg + 2)
            ? L.ToStringValue(firstArg + 2)!
            : "application/json";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = contentType,
        };

        HttpExchange exchange = context.Http.Send(HttpApiSource.HttpPost, "POST", url, headers, body);

        return PushBodyOrError(L, exchange, "HttpPost");
    }

    private static int PushBodyOrError(Lua L, HttpExchange exchange, string apiName)
    {
        if (exchange.State == HttpExchangeState.Denied)
            return L.RaiseError($"{apiName} was blocked: {exchange.Error}");

        if (exchange.State == HttpExchangeState.Failed)
            return L.RaiseError($"{apiName} failed: {exchange.Error}");

        if (!exchange.IsSuccessStatus)
        {
            // Surface the status instead of handing back an error page as script source.
            return L.RaiseError(
                $"{apiName} received HTTP {exchange.StatusCode} {exchange.StatusText} for {exchange.Url}. " +
                "The response body is in the HTTP Inspector.");
        }

        L.PushBytes(exchange.ResponseBody);
        return 1;
    }

    /// <summary>
    /// Implements the <c>request{...}</c> family: one table in, one response table out.
    /// </summary>
    private static int Request(Lua L, ExecutorContext context, HttpApiSource source)
    {
        L.CheckTable(1);

        string? url = LuaTableHelpers.GetStringField(L, 1, "Url");
        if (string.IsNullOrWhiteSpace(url))
            return L.RaiseError("request: the options table needs a 'Url' field");

        string method = LuaTableHelpers.GetStringField(L, 1, "Method") ?? "GET";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (LuaTableHelpers.TryGetTableField(L, 1, "Headers"))
        {
            headers = LuaTableHelpers.ReadStringMap(L, -1);
            L.Pop();
        }

        string? body = LuaTableHelpers.GetStringField(L, 1, "Body");

        if (LuaTableHelpers.TryGetTableField(L, 1, "Cookies"))
        {
            Dictionary<string, string> cookies = LuaTableHelpers.ReadStringMap(L, -1);
            L.Pop();

            if (cookies.Count > 0)
            {
                headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}"));
            }
        }

        AddIdentityHeaders(headers, context);

        HttpExchange exchange = context.Http.Send(source, method, url, headers, body);

        if (exchange.State == HttpExchangeState.Denied)
            return L.RaiseError($"request was blocked: {exchange.Error}");

        PushResponseTable(L, exchange);
        return 1;
    }

    /// <summary>
    /// Adds the headers sUNC says an executor attaches to every <c>request</c>:
    /// <c>PREFIX-User-Identifier</c>, <c>PREFIX-Fingerprint</c> and <c>User-Agent</c>.
    /// </summary>
    /// <remarks>
    /// The docs write PREFIX as a literal placeholder and never say what it stands for,
    /// because each executor uses its own - and their example matches the header with
    /// <c>key:match("Fingerprint")</c> rather than on a full name, which is the only part
    /// a script can rely on. It is derived from the executor's name here so that it
    /// follows whatever Settings reports, the way a real one does.
    ///
    /// Added here rather than in <see cref="HttpInterceptor"/> so the HTTP Inspector
    /// shows them: a key system reads them, so the user should see them leaving.
    /// A script that sets either header itself keeps its own value, as on a real
    /// executor the script's table wins.
    ///
    /// The User-Agent is left to <see cref="HttpInterceptor"/>, which sets it per source.
    /// </remarks>
    private static void AddIdentityHeaders(Dictionary<string, string> headers, ExecutorContext context)
    {
        string prefix = HeaderPrefix(context.Settings.ExecutorName);

        headers.TryAdd($"{prefix}-User-Identifier", context.Settings.UserIdentifier);
        headers.TryAdd($"{prefix}-Fingerprint", context.Settings.Hwid);
    }

    /// <summary>
    /// The executor's name reduced to something that is legal in a header name.
    /// </summary>
    private static string HeaderPrefix(string executorName)
    {
        string prefix = new([.. executorName.Where(char.IsAsciiLetterOrDigit)]);

        return prefix.Length > 0 ? prefix : EmulatorSettings.DefaultExecutorName;
    }

    /// <summary>
    /// Builds the response table scripts expect.
    /// </summary>
    /// <remarks>
    /// A transport failure is reported as <c>Success = false</c> with a
    /// <c>StatusCode</c> of 0 and the reason in <c>StatusMessage</c>, rather than as a
    /// Luau error, because <c>request</c> is routinely called inside pcall-free code
    /// that checks <c>Success</c>.
    /// </remarks>
    private static void PushResponseTable(Lua L, HttpExchange exchange)
    {
        L.CreateTable(0, 7);

        L.PushBoolean(exchange.State == HttpExchangeState.Completed && exchange.IsSuccessStatus);
        L.SetField(-2, "Success");

        L.PushInteger(exchange.StatusCode);
        L.SetField(-2, "StatusCode");

        L.PushString(exchange.State == HttpExchangeState.Failed
            ? exchange.Error ?? "request failed"
            : exchange.StatusText);
        L.SetField(-2, "StatusMessage");

        LuaTableHelpers.PushStringMap(L, exchange.ResponseHeaders);
        L.SetField(-2, "Headers");

        L.PushBytes(exchange.ResponseBody);
        L.SetField(-2, "Body");

        // Not part of the executor API, but the emulator should not hide that it cut a
        // body short; a script checking #Body would otherwise be quietly wrong.
        if (exchange.Truncated)
        {
            L.PushBoolean(true);
            L.SetField(-2, "Truncated");
        }

        L.PushString(exchange.FinalUrl ?? exchange.Url);
        L.SetField(-2, "Url");
    }
}
