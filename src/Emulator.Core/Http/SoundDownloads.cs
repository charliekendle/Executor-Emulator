namespace Emulator.Core.Http;

/// <summary>Downloads audio by asset id with the user's Open Cloud key.</summary>
/// <remarks>
/// A script chooses the number and nothing else. The key goes to Open Cloud only, the file comes
/// only from a Roblox address, and each asset asked for is named in the console, since these
/// requests are the emulator's own and so not in the Inspector. The user agreed to that.
/// Safe to call from any thread.
/// </remarks>
public sealed class SoundDownloads(
    HttpInterceptor http, Func<string?> key, Action<string> announce, SoundDownloads.Options? options = null)
{
    public sealed record Options
    {
        public string OpenCloud { get; init; } = OpenCloudAssets.DefaultEndpoint;

        /// <summary>Which addresses in Roblox's answers may be followed.</summary>
        public Func<Uri, bool> MayDownload { get; init; } =
            address => address.Scheme == Uri.UriSchemeHttps && HttpInterceptor.IsRobloxHost(address.Host);

        public int MaxPerRun { get; init; } = 100;
    }

    public readonly record struct Result(byte[]? Bytes, string? Reason);

    private readonly Options _options = options ?? new Options();
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _slots = new(4);

    /// <summary>In progress or failed. The caller keeps what succeeded.</summary>
    private readonly Dictionary<long, Task<Result>> _known = [];

    private int _startedThisRun;

    public Task<Result> Get(long id)
    {
        lock (_lock)
        {
            if (_known.TryGetValue(id, out Task<Result>? known))
                return known;

            if (_startedThisRun >= _options.MaxPerRun)
                return Task.FromResult(new Result(null, "the limit on sounds in one run was reached"));

            _startedThisRun++;
            return _known[id] = Task.Run(() => LoadAsync(id));
        }
    }

    /// <summary>
    /// Starts the count again and forgets what failed. For a new run, and when a key was saved.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _startedThisRun = 0;

            foreach (long id in _known.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToList())
                _known.Remove(id);
        }
    }

    private async Task<Result> LoadAsync(long id)
    {
        if (!http.IsEnabled)
            return new Result(null, "outbound HTTP is off in Settings");

        if (key() is not { } secret)
            return new Result(null, "audio with an asset id needs an Open Cloud key, which Settings can save");

        await _slots.WaitAsync().ConfigureAwait(false);

        try
        {
            announce($"downloading audio asset {id} with your Open Cloud key");

            OpenCloudAssets.LocateResult found =
                await new OpenCloudAssets(http, _options.OpenCloud).LocateAsync(secret, id).ConfigureAwait(false);

            if (found.Location is null)
                return new Result(null, found.Message);

            if (!Uri.TryCreate(found.Location, UriKind.Absolute, out Uri? address) || !_options.MayDownload(address))
                return new Result(null, "Roblox answered with an address that is not one of its own");

            HttpExchange exchange =
                await http.SendAsync(HttpApiSource.Emulator, "GET", found.Location, null, null).ConfigureAwait(false);
            byte[] body = exchange.ResponseBody;

            // The interceptor keeps every exchange, and nothing shows these.
            exchange.ResponseBody = [];

            if (exchange.State is HttpExchangeState.Denied or HttpExchangeState.Failed)
                return new Result(null, $"the download did not go through: {exchange.Error}");

            if (!exchange.IsSuccessStatus)
                return new Result(null, $"the download answered HTTP {exchange.StatusCode}");

            if (exchange.Truncated)
                return new Result(null, "the file is too large");

            lock (_lock)
            {
                _known.Remove(id);
            }

            return new Result(body, null);
        }
        finally
        {
            _slots.Release();
        }
    }
}
