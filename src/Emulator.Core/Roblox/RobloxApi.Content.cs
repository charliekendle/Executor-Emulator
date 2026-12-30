using Emulator.Core.Http;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// ContentProvider: <c>PreloadAsync</c>, the fetch status it leaves behind, and the queue.
/// </summary>
/// <remarks>
/// Images are fetched through the same <see cref="ImageAssets"/> the Viewport uses, but as
/// the script's own request (<see cref="HttpApiSource.ContentProvider"/>). So they appear in the
/// HTTP Inspector, the host needs approving like any other script request, and the Open
/// Cloud key is never sent. A Roblox thumbnail is therefore what decides Success for an
/// asset id: it says the asset exists and is an image, which is all a script can observe.
/// <para>
/// A sound that is a local file is loaded too. Everything else - a sound with an asset id, an
/// animation, a mesh, a video - reports Failure, because this emulator does not load it. That is the true answer about this client, and the
/// console and Emulation Notes say why. With no image loader (the tests, a headless harness)
/// every asset fails, saying so.
/// </para>
/// <para>
/// Measured in Studio, 0.751. The callback gets <c>(contentId, status)</c> and runs once per
/// occurrence, so an image used twice is reported twice. <c>PreloadAsync</c> returns nothing
/// once all have settled. An error in the callback does not stop it. The bad-argument
/// messages are the engine's own casts. Where the docs and the engine differ, the engine is
/// followed: the docs promise the changed signal one argument and it passes two, new then old.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>
    /// The image loader, given by the window. Set on the VM thread, as
    /// <see cref="TextMeasurer"/> is. Null in the tests.
    /// </summary>
    public ImageAssets? Images
    {
        get => _images;
        set
        {
            _images = value;

            if (value is not null)
                value.CustomAssets = name => _customAssets.TryGetValue(name, out byte[]? bytes) ? bytes : null;
        }
    }

    private ImageAssets? _images;

    private const int MaxCustomAssets = 500;

    private const long MaxCustomAssetBytes = 256L * 1024 * 1024;

    /// <summary>
    /// getcustomasset's copies, by the path after <c>rbxasset://</c>. Read by the image loader
    /// off the VM thread.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _customAssets = new(StringComparer.Ordinal);

    private long _customAssetBytes;

    /// <summary>
    /// Numbered, because each call is a copy taken then: a file written again and asked for
    /// again is a new picture, where the same address would be the image already loaded.
    /// </summary>
    private string? AddCustomAsset(string scriptPath, byte[] bytes)
    {
        if (_customAssets.Count >= MaxCustomAssets || _customAssetBytes + bytes.LongLength > MaxCustomAssetBytes)
            return null;

        string name = $"{CustomAssetFolder}{_customAssets.Count + 1}/{Path.GetFileName(scriptPath)}";
        _customAssets[name] = bytes;
        _customAssetBytes += bytes.LongLength;
        return "rbxasset://" + name;
    }

    internal const string CustomAssetFolder = "customassets/";

    /// <summary>What has been asked for, by content id, and how it went. Absent is None.</summary>
    private readonly Dictionary<string, AssetFetch> _assetFetches = new(StringComparer.Ordinal);

    private sealed class AssetFetch(bool image)
    {
        public bool Image { get; } = image;

        public string Status { get; set; } = "Loading";

        public string? Reason { get; set; }
    }

    /// <summary>
    /// The content properties <c>PreloadAsync</c> reads from an instance, by the class that
    /// declares them, and whether each is an image.
    /// </summary>
    /// <remarks>
    /// Not in either database, so measured: every scriptable ContentId property of every
    /// creatable class was set to a unique id in Studio 0.751 and the callback recorded. These
    /// are the ones it reported. Left out by the engine and so here: ImageButton's
    /// HoverImage and PressedImage, every cursor icon, the PBR maps on Decal, SurfaceAppearance,
    /// MaterialVariant and TerrainDetail (which Roblox's page says it does not support), Sky's
    /// sun and moon, a script's LinkedSource, AdGui's fallback, AudioPlayer's Asset, a tool's
    /// TextureId and the wrap cages. MeshPart's MeshId is read-only to a script, so it could not
    /// be set and is not measured.
    /// </remarks>
    private static readonly (string Class, string Property, bool Image)[] PreloadedProperties =
    [
        ("ImageLabel", "Image", true),
        ("ImageButton", "Image", true),
        ("ImageHandleAdornment", "Image", true),
        ("Decal", "Texture", true),
        ("Beam", "Texture", true),
        ("Trail", "Texture", true),
        ("ParticleEmitter", "Texture", true),
        ("FloorWire", "Texture", true),
        ("MeshPart", "TextureID", true),
        ("FileMesh", "TextureId", true),
        ("FileMesh", "MeshId", false),
        ("ScrollingFrame", "TopImage", true),
        ("ScrollingFrame", "MidImage", true),
        ("ScrollingFrame", "BottomImage", true),
        ("Sky", "SkyboxBk", true),
        ("Sky", "SkyboxDn", true),
        ("Sky", "SkyboxFt", true),
        ("Sky", "SkyboxLf", true),
        ("Sky", "SkyboxRt", true),
        ("Sky", "SkyboxUp", true),
        ("Shirt", "ShirtTemplate", true),
        ("Pants", "PantsTemplate", true),
        ("ShirtGraphic", "Graphic", true),
        ("Sound", "SoundId", false),
        ("Animation", "AnimationId", false),
        ("VideoFrame", "Video", false),
    ];

    private const string NoEncryption =
        "asset encryption keys are handed to Roblox's content delivery so it can decrypt an " +
        "asset on the way in, and this emulator downloads nothing that way. There is nothing a " +
        "key would be applied to";

    private const string NoRequestLog =
        "it is RobloxScriptSecurity, kept for Roblox's own scripts, and reads the engine's log of " +
        "every content request, which this emulator does not keep";

    private static readonly Dictionary<string, string> ContentProviderRefusals = new(StringComparer.Ordinal)
    {
        ["ListEncryptedAssets"] = NoEncryption,
        ["RegisterDefaultEncryptionKey"] = NoEncryption,
        ["RegisterDefaultSessionKey"] = NoEncryption,
        ["RegisterEncryptedAsset"] = NoEncryption,
        ["RegisterSessionEncryptedAsset"] = NoEncryption,
        ["UnregisterDefaultEncryptionKey"] = NoEncryption,
        ["UnregisterEncryptedAsset"] = NoEncryption,
        ["GetDependencyContentIds"] = NoRequestLog,
        ["GetDetailedFailedRequests"] = NoRequestLog,
        ["GetFailedRequests"] = NoRequestLog,
        ["SetBaseUrl"] =
            "it is LocalUserSecurity, for Studio's command bar, and there is no other base address " +
            "here to point it at",
    };

    private void ConfigureContentProvider(RobloxInstance contentProvider)
    {
        DynamicProperty(contentProvider, "BaseUrl", lua =>
        {
            lua.PushString("https://www.roblox.com/");
            return 1;
        });

        DynamicProperty(contentProvider, "RequestQueueSize", lua =>
        {
            RefreshAssetFetches(lua, contentProvider);
            lua.PushNumber(_assetFetches.Values.Count(fetch => fetch.Status == "Loading"));
            return 1;
        });

        CustomMethod(contentProvider, "PreloadAsync", lua => PreloadAsync(lua, contentProvider));

        // Deprecated: starts the fetch and does not wait for it, which is what it did before
        // PreloadAsync replaced it. Measured to return nothing.
        CustomMethod(contentProvider, "Preload", lua =>
        {
            if (ContentIdArgument(lua, 2) is not { } id)
                return -1;

            StartFetch(lua, contentProvider, id, image: true);
            return 0;
        });

        CustomMethod(contentProvider, "GetAssetFetchStatus", lua =>
        {
            if (ContentIdArgument(lua, 2) is not { } id)
                return -1;

            RefreshAssetFetches(lua, contentProvider);
            PushEnumItem(lua, "AssetFetchStatus", FetchStatusOf(id));
            return 1;
        });

        CustomMethod(contentProvider, "GetAssetFetchStatusChangedSignal", lua =>
        {
            if (ContentIdArgument(lua, 2) is not { } id)
                return -1;

            _bridge.PushSignal(lua, contentProvider.GetOrCreateSignal(FetchSignalName(id)));
            return 1;
        });
    }

    private static string FetchSignalName(string id) => $"AssetFetchStatusChanged:{id}";

    /// <summary>
    /// What a real client answers for an id: what became of it, None if it was never asked
    /// for, and Failure at once for text that is not a content address at all, as measured.
    /// </summary>
    private string FetchStatusOf(string id)
    {
        if (_assetFetches.TryGetValue(id, out AssetFetch? fetch))
            return fetch.Status;

        return IsContentAddress(id) ? "None" : "Failure";
    }

    private static bool IsContentAddress(string id) =>
        id.StartsWith("rbxassetid://", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("rbxasset://", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("rbxthumb://", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>A ContentId argument, or null with the engine's cast error pushed.</summary>
    private static string? ContentIdArgument(Lua L, int arg)
    {
        if (L.TypeOf(arg) == LuaType.String)
            return L.ToStringValue(arg);

        L.RaiseError($"Unable to cast {CastName(L, arg)} to ContentId");
        return null;
    }

    /// <summary>The name the engine's cast errors give a Luau value's type.</summary>
    private static string CastName(Lua L, int idx) => L.TypeOf(idx) switch
    {
        LuaType.Number => "double",
        LuaType.Boolean => "bool",
        LuaType.Table => "Array",
        LuaType.Function => "Function",
        _ => L.TypeName(idx),
    };

    private int PreloadAsync(Lua L, RobloxInstance contentProvider)
    {
        if (L.TypeOf(2) != LuaType.Table)
            return L.RaiseError(L.IsNoneOrNil(2) ? "Argument 1 missing or nil" : $"Unable to cast {CastName(L, 2)} to Array");

        bool hasCallback = !L.IsNoneOrNil(3);
        if (hasCallback && !L.IsFunction(3))
            return L.RaiseError($"Unable to cast {CastName(L, 3)} to Function");

        var wanted = new List<(string Id, bool Image)>();
        int count = L.ObjLen(2);

        for (int i = 1; i <= count; i++)
        {
            L.RawGetI(2, i);

            if (L.TypeOf(-1) == LuaType.String)
            {
                // A bare id says nothing about what it is, so it is tried as an image.
                wanted.Add((L.ToStringValue(-1)!, true));
            }
            else if (_bridge.ToInstance(L, -1) is { } instance)
            {
                CollectContent(instance, wanted);
            }
            else
            {
                string type = CastName(L, -1);
                L.Pop();
                return L.RaiseError($"Unable to cast {type} to ContentId");
            }

            L.Pop();
        }

        foreach ((string id, bool image) in wanted)
            StartFetch(L, contentProvider, id, image);

        var reported = new bool[wanted.Count];
        int remaining = wanted.Count;

        while (remaining > 0)
        {
            bool AnyNewlySettled()
            {
                for (int i = 0; i < wanted.Count; i++)
                {
                    if (!reported[i] && FetchSettled(wanted[i].Id))
                        return true;
                }

                return false;
            }

            if (_context.BlockUntil!(L, AnyNewlySettled) is { } interrupted)
                return L.RaiseError(interrupted);

            RefreshAssetFetches(L, contentProvider);

            for (int i = 0; i < wanted.Count; i++)
            {
                if (reported[i] || !FetchSettled(wanted[i].Id))
                    continue;

                reported[i] = true;
                remaining--;

                AssetFetch fetch = _assetFetches[wanted[i].Id];

                // Roblox's page: a failed asset puts an error in the output, and the method
                // carries on.
                if (fetch.Status == "Failure")
                    _context.Console.Error($"ContentProvider: failed to load {wanted[i].Id}: {fetch.Reason}");

                if (hasCallback)
                    CallPreloadCallback(L, wanted[i].Id, fetch.Status);
            }
        }

        return 0;
    }

    private bool FetchSettled(string id)
    {
        AssetFetch fetch = _assetFetches[id];

        if (fetch.Status != "Loading")
            return true;

        if (!fetch.Image)
            return !IsArriving(id);

        return Images is { } images && images.Get(id, HttpApiSource.ContentProvider).State != ImageAssetState.Loading;
    }

    private void CallPreloadCallback(Lua L, string id, string status)
    {
        L.PushValue(3);
        L.PushString(id);
        PushEnumItem(L, "AssetFetchStatus", status);

        // Measured: an error in the callback does not stop PreloadAsync or reach its caller.
        if (L.PCall(2, 0) != LuaStatus.Ok)
        {
            _context.Console.Error($"ContentProvider:PreloadAsync callback: {L.ToStringValue(-1) ?? "error"}");
            L.Pop();
        }
    }

    /// <summary>Adds what an instance and its descendants would preload, in tree order.</summary>
    private static void CollectContent(RobloxInstance root, List<(string Id, bool Image)> wanted)
    {
        foreach (RobloxInstance instance in new[] { root }.Concat(root.GetDescendants()))
        {
            foreach ((string declaredOn, string property, bool image) in PreloadedProperties)
            {
                if (!RobloxClassHierarchy.IsA(instance.ClassName, declaredOn))
                    continue;

                string id = ReadString(instance, property);

                // An unset image is not asked for, as measured.
                if (id.Length > 0)
                    wanted.Add((id, image));
            }
        }
    }

    private void StartFetch(Lua L, RobloxInstance contentProvider, string id, bool image)
    {
        if (_assetFetches.TryGetValue(id, out AssetFetch? known) && known.Status != "Failure")
            return;

        var fetch = new AssetFetch(image);

        // Only a sound's address finds an audio file here.
        if (!image && id.StartsWith("rbxasset://", StringComparison.OrdinalIgnoreCase) && LoadSound(id) is not null)
        {
            fetch.Status = "Success";
        }
        else if (!image && IsArriving(id))
        {
            // A Sound in the game is already fetching it. A preload waits for that, and never
            // starts one, because it never spends the Open Cloud key.
        }
        else if (!image && _soundAssets.ContainsKey(NormalSoundId(id)))
        {
            fetch.Status = "Success";
        }
        else if (!image)
        {
            fetch.Status = "Failure";
            fetch.Reason = "this emulator loads images and local audio files only, and this is another sound, an animation, a mesh or a video";
            _context.NoteApproximated("ContentProvider:PreloadAsync",
                "an animation, mesh, video or sound with an asset id reports Failure: only images and local audio files are loaded");
        }
        else if (!IsContentAddress(id))
        {
            fetch.Status = "Failure";
            fetch.Reason = "not a content address";
        }
        else if (Images is null)
        {
            fetch.Status = "Failure";
            fetch.Reason = "there is no image loader here: the window provides one, and this host has no window";
            _context.NoteApproximated("ContentProvider:PreloadAsync",
                "every asset reports Failure: there is no image loader without the window");
        }

        string previous = FetchStatusOf(id);
        _assetFetches[id] = fetch;

        if (fetch.Status == "Loading" && image)
            Images!.Get(id, HttpApiSource.ContentProvider);

        FireFetchChanged(L, contentProvider, id, fetch.Status, previous);
    }

    /// <summary>Takes in what the image loader has finished since it was last asked.</summary>
    private void RefreshAssetFetches(Lua L, RobloxInstance contentProvider)
    {
        foreach ((string id, AssetFetch fetch) in _assetFetches.ToList())
        {
            if (fetch.Status == "Loading" && !fetch.Image && !IsArriving(id))
            {
                fetch.Status = _soundAssets.ContainsKey(NormalSoundId(id)) ? "Success" : "Failure";
                fetch.Reason = "the sound could not be downloaded";
                FireFetchChanged(L, contentProvider, id, fetch.Status, "Loading");
            }

            if (fetch.Status != "Loading" || !fetch.Image || Images is not { } images)
                continue;

            ImageAsset asset = images.Get(id, HttpApiSource.ContentProvider);

            if (asset.State == ImageAssetState.Loading)
                continue;

            fetch.Status = asset.State == ImageAssetState.Ready ? "Success" : "Failure";
            fetch.Reason = asset.Reason;
            FireFetchChanged(L, contentProvider, id, fetch.Status, "Loading");
        }
    }

    private void FireFetchChanged(Lua L, RobloxInstance contentProvider, string id, string status, string previous)
    {
        if (status == previous || !contentProvider.Signals.TryGetValue(FetchSignalName(id), out RobloxSignal? signal))
            return;

        PushEnumItem(L, "AssetFetchStatus", status);
        PushEnumItem(L, "AssetFetchStatus", previous);
        FireInline(L, signal, L.Top - 1, 2);
        L.Pop(2);
    }
}
