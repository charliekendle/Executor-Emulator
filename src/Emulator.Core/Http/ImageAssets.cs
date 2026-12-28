using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Emulator.Core.Roblox;

namespace Emulator.Core.Http;

public enum ImageAssetState
{
    Loading,
    Ready,
    Failed,
}

/// <summary>What is known about one image. Never changed: a new one takes its place.</summary>
public sealed class ImageAsset
{
    public required ImageAssetState State { get; init; }

    /// <summary>The file, in one of the formats <see cref="ImageHeader"/> reads.</summary>
    public byte[] Bytes { get; init; } = [];

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Whether this is Roblox's scaled picture of the image and not the image itself.</summary>
    public bool IsThumbnail { get; init; }

    /// <summary>Why there is no image, or why there is only a thumbnail although a key is saved.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Finds the images a script's GUI names: in the local Roblox install, with the user's Open
/// Cloud key, or as Roblox's public thumbnails.
/// </summary>
/// <remarks>
/// The addresses come from an untrusted script, so nothing it writes is requested as it is.
/// It can only choose a file inside Roblox's content folders or a number to ask Roblox about.
/// <para>
/// Safe to call from any thread, and never waits: <see cref="Get"/> answers with what there is
/// and starts loading what there is not. Watch <see cref="Version"/> for the rest.
/// </para>
/// <para>
/// Kept in memory only. A cache on disk would leave files a script chose behind.
/// </para>
/// </remarks>
public sealed partial class ImageAssets(HttpInterceptor http, Func<string?> key, ImageAssets.Options? options = null)
{
    public sealed record Options
    {
        public string Thumbnails { get; init; } = "https://thumbnails.roblox.com/v1/batch";

        public string OpenCloud { get; init; } = OpenCloudAssets.DefaultEndpoint;

        /// <summary>Where <c>rbxasset://</c> may point, best first. Null looks for Roblox.</summary>
        public IReadOnlyList<string>? ContentFolders { get; init; }

        /// <summary>Which addresses in Roblox's answers may be followed.</summary>
        public Func<Uri, bool> MayDownload { get; init; } =
            address => address.Scheme == Uri.UriSchemeHttps && HttpInterceptor.IsRobloxHost(address.Host);

        /// <summary>How long to collect ids before asking about them together.</summary>
        public TimeSpan BatchDelay { get; init; } = TimeSpan.FromMilliseconds(100);

        public TimeSpan PendingDelay { get; init; } = TimeSpan.FromSeconds(2);

        public int MaxPerRun { get; init; } = 200;
    }

    /// <summary>The longest side of an image that will be decoded. Four bytes a pixel, so 64 MB.</summary>
    public const int MaxDimension = 4096;

    private const int MaxFileBytes = 16 * 1024 * 1024;

    private const long MaxCachedBytes = 128 * 1024 * 1024;

    /// <summary>The most Roblox accepts in one request.</summary>
    private const int BatchSize = 100;

    private const int MaxPendingRetries = 5;

    private static readonly ImageAsset TooMany = Failure("the limit on images in one run was reached");

    private readonly Options _options = options ?? new Options();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ImageAsset> _assets = new(StringComparer.Ordinal);
    private readonly List<ThumbnailRequest> _waiting = [];
    private readonly SemaphoreSlim _downloads = new(4);
    private readonly Lazy<IReadOnlyList<string>> _contentFolders =
        new(() => options?.ContentFolders ?? FindContentFolders());

    private bool _batchScheduled;
    private int _startedThisRun;
    private int _version;

    /// <summary>
    /// <c>getcustomasset</c>'s copies, by the path after <c>rbxasset://</c>. Only addresses under
    /// <c>customassets/</c> are asked about, and nothing on disk is read for them.
    /// </summary>
    public Func<string, byte[]?>? CustomAssets { get; set; }

    /// <summary>Goes up whenever <see cref="Get"/> would answer something new.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <param name="source">
    /// Who wants it. The Viewport asks as <see cref="HttpApiSource.Emulator"/>; a script that
    /// asks directly (<c>ContentProvider:PreloadAsync</c>) asks as itself, so that its requests
    /// appear in the HTTP Inspector, need the host approved like any other script request, and
    /// never carry the Open Cloud key - which the Viewport sends only while it is showing.
    /// The two are cached apart, so a script's thumbnail never stands in for the Viewport's
    /// original.
    /// </param>
    public ImageAsset Get(string uri, HttpApiSource source = HttpApiSource.Emulator)
    {
        string entry = source == HttpApiSource.Emulator ? uri : $"{source}\u0001{uri}";
        ImageAsset loading;

        lock (_lock)
        {
            if (_assets.TryGetValue(entry, out ImageAsset? known))
                return known;

            // Not remembered, or a script could fill the memory with made-up addresses.
            if (_startedThisRun >= _options.MaxPerRun)
                return TooMany;

            _startedThisRun++;
            _assets[entry] = loading = new ImageAsset { State = ImageAssetState.Loading };
        }

        _ = Task.Run(async () => Replace(entry, loading, await LoadAsync(uri, source).ConfigureAwait(false)));
        return loading;
    }

    /// <summary>Records that an image could not be decoded after all.</summary>
    public void Reject(string uri, ImageAsset asset, string reason) => Replace(uri, asset, Failure(reason));

    /// <summary>Starts the count again, and forgets what went wrong last time.</summary>
    public void BeginRun()
    {
        lock (_lock)
        {
            _startedThisRun = 0;

            bool full = _assets.Values.Sum(asset => (long)asset.Bytes.Length) > MaxCachedBytes;
            Forget(asset => asset.Reason is not null || (full && asset.State == ImageAssetState.Ready));
        }
    }

    /// <summary>Tries the failed ones again, as the user may have turned HTTP on since.</summary>
    public void RetryFailed()
    {
        lock (_lock)
        {
            Forget(asset => asset.State == ImageAssetState.Failed);
        }
    }

    /// <summary>A key was saved, so what was only a thumbnail may now be had in full.</summary>
    public void KeyChanged()
    {
        lock (_lock)
        {
            Forget(asset => asset.IsThumbnail || asset.State != ImageAssetState.Ready);
        }
    }

    /// <summary>What is missing or approximate among a scene's images, for the window to say.</summary>
    public IReadOnlyList<string> Describe(GuiScene scene)
    {
        var gaps = new List<string>();

        List<(GuiPicture Picture, ImageAsset Asset)> images =
            [.. scene.Items.Where(item => item.Picture is not null)
                .Select(item => item.Picture!)
                .DistinctBy(picture => picture.Uri)
                .Select(picture => (picture, Get(picture.Uri)))];

        foreach (IGrouping<string?, (GuiPicture, ImageAsset Asset)> group in images
            .Where(image => image.Asset.State == ImageAssetState.Failed)
            .GroupBy(image => image.Asset.Reason))
        {
            gaps.Add($"{Count(group.Count())} ({group.Key})");
        }

        List<ImageAsset> thumbnails = [.. images.Select(image => image.Asset).Where(asset => asset.IsThumbnail)];

        if (thumbnails.Count > 0)
        {
            string why = thumbnails.Find(asset => asset.Reason is not null)?.Reason
                ?? "an Open Cloud key in Settings gets the original";

            gaps.Add($"{Count(thumbnails.Count)} in full, only as Roblox's thumbnail ({why})");
        }

        return gaps;

        static string Count(int count) => count == 1 ? "1 image" : $"{count:N0} images";
    }

    private void Forget(Func<ImageAsset, bool> which)
    {
        foreach (string uri in _assets.Where(entry => which(entry.Value)).Select(entry => entry.Key).ToList())
            _assets.Remove(uri);

        Interlocked.Increment(ref _version);
    }

    /// <summary>Only if nothing else has: an entry may be forgotten and started again meanwhile.</summary>
    private void Replace(string uri, ImageAsset expected, ImageAsset asset)
    {
        lock (_lock)
        {
            if (!_assets.TryGetValue(uri, out ImageAsset? current) || !ReferenceEquals(current, expected))
                return;

            _assets[uri] = asset;
            Interlocked.Increment(ref _version);
        }
    }

    private static ImageAsset Failure(string reason) => new() { State = ImageAssetState.Failed, Reason = reason };

    // ------------------------------------------------------- the address

    private async Task<ImageAsset> LoadAsync(string uri, HttpApiSource source)
    {
        uri = uri.Trim();

        if (After(uri, "rbxasset://") is { } path)
        {
            if (path.StartsWith("customassets/", StringComparison.Ordinal))
            {
                return CustomAssets?.Invoke(path) is { } bytes
                    ? Check(bytes)
                    : Failure("no file was given this address by getcustomasset in this session");
            }

            return ReadLocal(path);
        }

        if (After(uri, "rbxthumb://") is { } thumbnail)
        {
            return ParseThumbnail(thumbnail) is var (type, target, size)
                ? await LoadThumbnailAsync(type, target, size, null, source).ConfigureAwait(false)
                : Failure("an rbxthumb address needs type, id, w and h");
        }

        return AssetIdOf(uri) is { } id
            ? await LoadAssetAsync(id, source).ConfigureAwait(false)
            : Failure("not a Roblox image address");
    }

    private static string? After(string uri, string scheme) =>
        uri.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? uri[scheme.Length..] : null;

    private static long? AssetIdOf(string uri)
    {
        string? digits = After(uri, "rbxassetid://");

        // The older form, http://www.roblox.com/asset/?id=1. Only the number is used.
        if (digits is null && Uri.TryCreate(uri, UriKind.Absolute, out Uri? address) &&
            (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps) &&
            HttpInterceptor.IsRobloxHost(address.Host) &&
            address.AbsolutePath.TrimEnd('/').EndsWith("/asset", StringComparison.OrdinalIgnoreCase))
        {
            digits = HttpUtility.ParseQueryString(address.Query)["id"];
        }

        return ParseId(digits);
    }

    private static long? ParseId(string? digits) =>
        digits is not null && digits.All(char.IsAsciiDigit) && long.TryParse(digits, out long id) && id > 0 ? id : null;

    private static (string Type, long Target, string Size)? ParseThumbnail(string address)
    {
        var fields = HttpUtility.ParseQueryString(address);

        return fields["type"] is { } type && ThumbnailType().IsMatch(type) &&
            ParseId(fields["id"]) is { } target &&
            ParseId(fields["w"]) is { } width and < 10_000 &&
            ParseId(fields["h"]) is { } height and < 10_000
                ? (type, target, $"{width}x{height}")
                : null;
    }

    [GeneratedRegex("^[A-Za-z]{1,40}$")]
    private static partial Regex ThumbnailType();

    // -------------------------------------------------- the local install

    private ImageAsset ReadLocal(string path)
    {
        if (_contentFolders.Value.Count == 0)
            return Failure("rbxasset:// needs Roblox installed on this PC");

        // A colon would name a drive or an alternate stream of a file.
        if (path.Contains(':') || path.Contains('\0'))
            return Failure("not a path inside Roblox's content folder");

        foreach (string folder in _contentFolders.Value)
        {
            string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            string file = Path.GetFullPath(Path.Combine(root, path.TrimStart('/', '\\')));

            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Failure("not a path inside Roblox's content folder");

            var info = new FileInfo(file);

            if (!info.Exists)
                continue;

            if (info.Length > MaxFileBytes)
                return Failure("the file is too large");

            try
            {
                return Check(File.ReadAllBytes(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Failure(ex.Message);
            }
        }

        return Failure("no such file in the installed Roblox");
    }

    /// <summary>The content folders of every installed version, newest first.</summary>
    private static IReadOnlyList<string> FindContentFolders()
    {
        var versions = new DirectoryInfo(Roblox.RobloxInstall.VersionsRoot);

        if (!versions.Exists)
            return [];

        return [.. versions.EnumerateDirectories()
            .OrderByDescending(version => version.LastWriteTimeUtc)
            .SelectMany(version => new[] { "content", "ExtraContent" }
                .Select(name => Path.Combine(version.FullName, name)))
            .Where(Directory.Exists)];
    }

    // ---------------------------------------------------------- by number

    private async Task<ImageAsset> LoadAssetAsync(long id, HttpApiSource source)
    {
        string? shortfall = null;

        if (source == HttpApiSource.Emulator && http.IsEnabled && key() is { } secret)
        {
            ImageAsset original = await LoadOriginalAsync(secret, id).ConfigureAwait(false);

            if (original.State == ImageAssetState.Ready)
                return original;

            shortfall = original.Reason;
        }

        return await LoadThumbnailAsync("Asset", id, "420x420", shortfall, source).ConfigureAwait(false);
    }

    private async Task<ImageAsset> LoadOriginalAsync(string secret, long id)
    {
        OpenCloudAssets.LocateResult found;
        await _downloads.WaitAsync().ConfigureAwait(false);

        try
        {
            found = await new OpenCloudAssets(http, _options.OpenCloud).LocateAsync(secret, id).ConfigureAwait(false);
        }
        finally
        {
            _downloads.Release();
        }

        return found.Location is { } location
            ? await DownloadAsync(location, HttpApiSource.Emulator).ConfigureAwait(false)
            : Failure(found.Message);
    }

    private async Task<ImageAsset> LoadThumbnailAsync(
        string type, long target, string size, string? shortfall, HttpApiSource source)
    {
        // Asked here so that a script's images do not each write a refusal to the console.
        if (!http.IsEnabled)
            return Failure("outbound HTTP is off in Settings");

        var request = new ThumbnailRequest(type, target, size, source);

        lock (_lock)
        {
            _waiting.Add(request);

            if (!_batchScheduled)
            {
                _batchScheduled = true;
                _ = Task.Run(SendBatchesAsync);
            }
        }

        (string? url, string? reason) = await request.Answer.Task.ConfigureAwait(false);

        if (url is null)
            return Failure(reason!);

        ImageAsset image = await DownloadAsync(url, source).ConfigureAwait(false);

        // rbxthumb:// asks for the thumbnail, so there it is the real thing.
        return image.State != ImageAssetState.Ready || type != "Asset" ? image : new ImageAsset
        {
            State = ImageAssetState.Ready,
            Bytes = image.Bytes,
            Width = image.Width,
            Height = image.Height,
            IsThumbnail = true,
            Reason = shortfall,
        };
    }

    /// <summary>Fetches a file from an address Roblox gave. The key is never sent with it.</summary>
    private async Task<ImageAsset> DownloadAsync(string url, HttpApiSource source)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? address) || !_options.MayDownload(address))
            return Failure("Roblox answered with an address that is not one of its own");

        await _downloads.WaitAsync().ConfigureAwait(false);

        try
        {
            HttpExchange exchange = await http.SendAsync(
                source, "GET", url, null, null).ConfigureAwait(false);

            byte[] body = exchange.ResponseBody;

            // The interceptor keeps every exchange, and nothing shows these.
            exchange.ResponseBody = [];

            if (exchange.State is HttpExchangeState.Denied or HttpExchangeState.Failed)
                return Failure($"the download did not go through: {exchange.Error}");

            if (!exchange.IsSuccessStatus)
                return Failure($"the download answered HTTP {exchange.StatusCode}");

            return exchange.Truncated ? Failure("the file is too large") : Check(body);
        }
        finally
        {
            _downloads.Release();
        }
    }

    private static ImageAsset Check(byte[] bytes)
    {
        if (ImageHeader.Read(bytes) is not var (width, height))
            return Failure("the file is not a PNG, JPEG, GIF or BMP image");

        return width > MaxDimension || height > MaxDimension
            ? Failure($"the image is {width:N0} x {height:N0}, more than {MaxDimension:N0} on a side")
            : new ImageAsset { State = ImageAssetState.Ready, Bytes = bytes, Width = width, Height = height };
    }

    // --------------------------------------------------------- thumbnails

    private sealed record ThumbnailRequest(string Type, long Target, string Size, HttpApiSource Source)
    {
        public TaskCompletionSource<(string? Url, string? Reason)> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Retries { get; set; }
    }

    private sealed record BatchAnswer(List<BatchEntry>? Data);

    private sealed record BatchEntry(string? RequestId, string? State, string? ImageUrl, string? ErrorMessage);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task SendBatchesAsync()
    {
        while (true)
        {
            await Task.Delay(_options.BatchDelay).ConfigureAwait(false);

            List<ThumbnailRequest> batch;

            lock (_lock)
            {
                if (_waiting.Count == 0)
                {
                    _batchScheduled = false;
                    return;
                }

                // One source per request, so a batch is labelled as whoever asked for all of it.
                HttpApiSource source = _waiting[0].Source;
                batch = [.. _waiting.Where(request => request.Source == source).Take(BatchSize)];

                foreach (ThumbnailRequest request in batch)
                    _waiting.Remove(request);
            }

            await SendBatchAsync(batch).ConfigureAwait(false);
        }
    }

    private async Task SendBatchAsync(List<ThumbnailRequest> batch)
    {
        string body = JsonSerializer.Serialize(batch.Select((request, index) => new
        {
            requestId = index.ToString(),
            type = request.Type,
            targetId = request.Target,
            size = request.Size,
            format = "png",
        }));

        HttpExchange exchange = await http.SendAsync(
            batch[0].Source, "POST", _options.Thumbnails, null, body).ConfigureAwait(false);

        Dictionary<string, BatchEntry> entries = [];
        string missing = "Roblox's thumbnail service did not mention it";

        if (exchange.State is HttpExchangeState.Denied or HttpExchangeState.Failed)
        {
            missing = $"the thumbnail request did not go through: {exchange.Error}";
        }
        else if (!exchange.IsSuccessStatus)
        {
            missing = $"Roblox's thumbnail service answered HTTP {exchange.StatusCode}";
        }
        else
        {
            try
            {
                foreach (BatchEntry entry in JsonSerializer.Deserialize<BatchAnswer>(exchange.ResponseBody, Json)?.Data ?? [])
                    entries[entry.RequestId ?? ""] = entry;
            }
            catch (JsonException)
            {
                missing = "Roblox's thumbnail service gave an answer that could not be read";
            }
        }

        for (int i = 0; i < batch.Count; i++)
        {
            ThumbnailRequest request = batch[i];
            BatchEntry? entry = entries.GetValueOrDefault(i.ToString());

            // Anything but Completed may still carry an address, of a grey stand-in.
            if (entry is { State: "Completed", ImageUrl.Length: > 0 })
                request.Answer.SetResult((entry.ImageUrl, null));
            else if (entry?.State == "Pending" && request.Retries++ < MaxPendingRetries)
                _ = AskAgainAsync(request);
            else
                request.Answer.SetResult((null, entry is null ? missing : Explain(entry)));
        }
    }

    private async Task AskAgainAsync(ThumbnailRequest request)
    {
        await Task.Delay(_options.PendingDelay).ConfigureAwait(false);

        lock (_lock)
        {
            _waiting.Add(request);

            if (_batchScheduled)
                return;

            _batchScheduled = true;
        }

        await SendBatchesAsync().ConfigureAwait(false);
    }

    private static string Explain(BatchEntry entry) => entry.State switch
    {
        "Blocked" => "Roblox's moderation blocked it",
        "Pending" => "Roblox is still making its thumbnail",
        "InReview" => "Roblox is still reviewing it",
        _ when !string.IsNullOrEmpty(entry.ErrorMessage) => $"Roblox said: {entry.ErrorMessage}",
        _ => "Roblox has no such image",
    };
}
