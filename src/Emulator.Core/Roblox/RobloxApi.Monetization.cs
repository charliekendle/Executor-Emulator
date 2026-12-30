using Emulator.Core.Http;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// MarketplaceService and TeleportService: the few members that can be answered
/// truthfully, and the reason every other one refuses.
/// </summary>
/// <remarks>
/// Both services used to be bare, so every member read raised "none of its members are
/// emulated" - true, but it says nothing about why a purchase prompt or a teleport cannot
/// work here, and those reasons are different from each other and worth telling apart.
/// <para>
/// Three members are real. <c>GetProductInfo</c> and <c>GetProductInfoAsync</c> go to the
/// same public endpoints Roblox's own implementation proxies, so for an asset or a pass
/// the answer is the real one. <c>GetTeleportSetting</c> and <c>SetTeleportSetting</c> are
/// a local store in Roblox too, so a store that lives for the session is the whole of what
/// they do. And <c>GetLocalPlayerTeleportData</c> and <c>GetArrivingTeleportGui</c> answer
/// nil, which is not a stub: nil is exactly what Roblox returns to a player who did not
/// arrive by teleport, and nobody arrived here.
/// </para>
/// <para>
/// Everything else refuses through <see cref="UnreachableMemberReason"/>, which raises on
/// the call rather than the read because the member genuinely is a function - what cannot
/// happen is the call. The reasons are deliberately specific: "no purchase UI and no
/// account to charge" and "no server to teleport to" send a reader somewhere different.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    private const string NoPurchase =
        "it opens Roblox's purchase flow against a signed-in account, and this emulator has " +
        "no purchase UI, no session and no Robux. Nothing could be shown, agreed to or charged";

    private const string NoInventory =
        "it reads a user's inventory, and Roblox's inventory API refuses an unauthenticated " +
        "request with HTTP 403. This emulator has no session to make that request with, so the " +
        "answer would have to be invented";

    private const string NoCreatorCredentials =
        "it reads data Roblox serves only to the experience that owns it, and this emulator is " +
        "not signed in as any creator. There is nothing it could authenticate with";

    private const string NoDestination =
        "a teleport moves the player to another Roblox server, and this emulator never connects " +
        "to one. There is nowhere to go, nothing to arrive at, and no player to move";

    /// <summary>
    /// MarketplaceService members that cannot work here, each with the reason it cannot.
    /// </summary>
    private static readonly Dictionary<string, string> MarketplaceRefusals = new(StringComparer.Ordinal)
    {
        ["OpenShop"] = NoPurchase,
        ["PromptBulkPurchase"] = NoPurchase,
        ["PromptBundlePurchase"] = NoPurchase,
        ["PromptCancelSubscription"] = NoPurchase,
        ["PromptGamePassPurchase"] = NoPurchase,
        ["PromptPremiumPurchase"] = NoPurchase,
        ["PromptProductPurchase"] = NoPurchase,
        ["PromptPurchase"] = NoPurchase,
        ["PromptRobloxSubscriptionPurchase"] = NoPurchase,
        ["PromptSubscriptionPurchase"] = NoPurchase,
        ["PromptVIPServerPurchase"] = NoPurchase,
        ["PromptRobuxTransferAsync"] =
            "it transfers real Robux between real accounts. This emulator has no session, and a " +
            "transfer is not something it should be able to attempt even if it had one",

        ["PlayerOwnsAsset"] = NoInventory,
        ["PlayerOwnsAssetAsync"] = NoInventory,
        ["PlayerOwnsBundle"] = NoInventory,
        ["PlayerOwnsBundleAsync"] = NoInventory,
        ["UserOwnsGamePassAsync"] = NoInventory,

        ["GetDeveloperProductsAsync"] = NoCreatorCredentials,
        ["GetRobloxSubscriptionDetailsAsync"] = NoCreatorCredentials,
        ["GetSubscriptionProductInfoAsync"] = NoCreatorCredentials,
        ["GetUserSubscriptionDetailsAsync"] = NoCreatorCredentials,
        ["GetUserSubscriptionPaymentHistoryAsync"] = NoCreatorCredentials,
        ["GetUserSubscriptionStatusAsync"] = NoCreatorCredentials,
        ["GetUsersPriceLevelsAsync"] = NoCreatorCredentials,
        ["RankProductsAsync"] = NoCreatorCredentials,
        ["RecommendTopProductsAsync"] = NoCreatorCredentials,

        ["BindReceiptHandler"] =
            "it registers the handler Roblox calls when a purchase completes. No purchase can " +
            "complete here, so a handler registered now would never be called - and a connection " +
            "handed back for a callback that cannot fire is the plausible-looking stub this " +
            "emulator does not hand back",
    };

    /// <summary>
    /// TeleportService members that cannot work here, each with the reason it cannot.
    /// </summary>
    private static readonly Dictionary<string, string> TeleportRefusals = new(StringComparer.Ordinal)
    {
        ["Teleport"] = NoDestination,
        ["TeleportAsync"] = NoDestination,
        ["TeleportPartyAsync"] = NoDestination,
        ["TeleportToPlaceInstance"] = NoDestination,
        ["TeleportToPrivateServer"] = NoDestination,
        ["TeleportToSpawnByName"] = NoDestination,

        ["ReserveServer"] =
            "it asks Roblox to reserve a server for the experience, which needs the experience's " +
            "own credentials and a running game to reserve one for. This emulator has neither",
        ["ReserveServerAsync"] =
            "it asks Roblox to reserve a server for the experience, which needs the experience's " +
            "own credentials and a running game to reserve one for. This emulator has neither",
        ["GetPlayerPlaceInstanceAsync"] =
            "it asks Roblox which server a user is currently in, which Roblox answers only to the " +
            "experience itself. This emulator is not signed in as one",
        ["PromptExperienceDetailsAsync"] =
            "it opens Roblox's experience-details prompt, and this emulator has no prompt UI to " +
            "open and no player to show it to",
        ["SetTeleportGui"] =
            "it sets the loading screen shown while a teleport is in flight, and no teleport can " +
            "happen here. Accepting the GUI would record a setting nothing will ever read",
    };

    /// <summary>
    /// The handful of members that are real, plus the two that answer nil.
    /// </summary>
    private void ConfigureMonetizationServices(RobloxInstance marketplace, RobloxInstance teleport)
    {
        CustomMethod(marketplace, "GetProductInfo", lua => GetProductInfo(lua, "GetProductInfo"));
        CustomMethod(marketplace, "GetProductInfoAsync", lua => GetProductInfo(lua, "GetProductInfoAsync"));

        // nil, and it is the true answer rather than a stub: Roblox returns nil to a player
        // who did not arrive by teleport, and nobody arrived here. Raising instead would
        // break the `if teleportData then` that every arrival handler opens with.
        CustomMethod(teleport, "GetLocalPlayerTeleportData", lua =>
        {
            lua.PushNil();
            return 1;
        });

        CustomMethod(teleport, "GetArrivingTeleportGui", lua =>
        {
            lua.PushNil();
            return 1;
        });

        CustomMethod(teleport, "SetTeleportSetting", SetTeleportSetting);
        CustomMethod(teleport, "GetTeleportSetting", GetTeleportSetting);
    }

    // ------------------------------------------------------- teleport settings

    /// <summary>
    /// The teleport settings store. Keyed by setting name, holding a registry ref per value.
    /// </summary>
    /// <remarks>
    /// In Roblox this store is local to the client and survives teleports within one
    /// experience. There are no teleports here, so a store that lives as long as the VM is
    /// the whole of what the pair does - this is one of the few service members the
    /// emulator can implement completely rather than approximate.
    /// </remarks>
    private readonly Dictionary<string, int> _teleportSettings = new(StringComparer.Ordinal);

    private int SetTeleportSetting(Lua L)
    {
        string setting = L.CheckString(2);

        // Roblox documents that a disallowed value is removed and an error is written to the
        // console, rather than the call failing. That is both faithful and honest - the
        // failure is named - so it is what happens here, and it is why this does not raise.
        if (DisallowedTeleportSettingType(L, 3) is { } rejected)
        {
            _context.Console.Error(
                $"TeleportService:SetTeleportSetting: '{setting}' was not stored because the value " +
                $"contains {rejected}, which cannot be carried across a teleport.");

            return 0;
        }

        if (_teleportSettings.TryGetValue(setting, out int existing))
            L.Unref(existing);

        _teleportSettings[setting] = L.Ref(3);

        return 0;
    }

    private int GetTeleportSetting(Lua L)
    {
        string setting = L.CheckString(2);

        if (!_teleportSettings.TryGetValue(setting, out int reference))
        {
            L.PushNil();
            return 1;
        }

        L.GetRef(reference);
        return 1;
    }

    /// <summary>
    /// Names the first thing in <paramref name="index"/> a teleport setting may not hold,
    /// or null if the value is storable.
    /// </summary>
    /// <remarks>
    /// Roblox's list is instances, connections, functions, SharedTable, and anything holding
    /// engine state. Those are all either a Luau function, a thread, or userdata here - the
    /// bridge represents every instance and every value type as userdata - so the check is
    /// on the Luau type rather than on a list of class names. Tables are walked, because the
    /// restriction is on what the table contains.
    /// </remarks>
    private static string? DisallowedTeleportSettingType(Lua L, int index, int depth = 0)
    {
        // The same depth Roblox's own JSON and setting limits sit at; a table nested deeper
        // than this is a cycle or a mistake, and either way it is not storable.
        if (depth > 16)
            return "a table nested too deeply to store";

        index = L.AbsIndex(index);

        switch (L.TypeOf(index))
        {
            case LuaType.Function:
                return "a function";
            case LuaType.Thread:
                return "a thread";
            case LuaType.Userdata:
                return "an instance or a value holding engine state";
            case LuaType.Table:
                break;
            default:
                return null;
        }

        L.PushNil();
        while (L.Next(index))
        {
            // Key at -2, value at -1. The key is checked too: a function key is no more
            // storable than a function value.
            if (DisallowedTeleportSettingType(L, -1, depth + 1) is { } fromValue)
            {
                L.Pop(2);
                return fromValue;
            }

            if (DisallowedTeleportSettingType(L, -2, depth + 1) is { } fromKey)
            {
                L.Pop(2);
                return fromKey;
            }

            L.Pop();
        }

        return null;
    }

    // ------------------------------------------------------------ product info

    /// <summary>
    /// <c>GetProductInfo</c> over the same public endpoints Roblox's own implementation
    /// proxies, so an asset or a pass gets the real answer.
    /// </summary>
    /// <remarks>
    /// The asset and pass endpoints return the documented dictionary key for key - Name,
    /// PriceInRobux, Creator.CreatorTargetId and the rest - which is why the response is
    /// decoded straight through rather than mapped. Nothing is renamed, so nothing can be
    /// renamed wrongly. The one value changed is a group's <c>Creator.Id</c>: see
    /// <see cref="ProductInfoAsTheEngineAnswers"/>.
    /// <para>
    /// Bundle is the exception: its public endpoint answers, but in a different shape
    /// (lowercase keys, the price under a nested <c>product</c>), so those keys are mapped
    /// by hand and the ones the endpoint does not carry are absent rather than invented.
    /// That is an approximation and says so.
    /// </para>
    /// <para>
    /// Product and Subscription refuse. Developer products and subscriptions are served
    /// only to the experience that owns them, and this emulator has no credentials to be
    /// one. Returning an asset's details for a developer product id - which the asset
    /// endpoint would happily do for some ids - would be worse than refusing.
    /// </para>
    /// </remarks>
    private int GetProductInfo(Lua L, string api)
    {
        long assetId = (long)L.CheckNumber(2);

        string infoType;
        try
        {
            infoType = L.IsNoneOrNil(3) ? "Asset" : EnumItemNameArgument(L, 3, "InfoType");
        }
        catch (InvalidOperationException ex)
        {
            return L.RaiseError($"MarketplaceService:{api}: {ex.Message}");
        }

        if (!RobloxEnums.Definitions.TryGetValue("InfoType", out RobloxEnumItem[]? items) ||
            Array.FindIndex(items, item => string.Equals(item.Name, infoType, StringComparison.Ordinal)) < 0)
        {
            return L.RaiseError(
                $"MarketplaceService:{api}: '{infoType}' is not an Enum.InfoType item");
        }

        string url;
        switch (infoType)
        {
            case "Asset":
                url = $"https://economy.roblox.com/v2/assets/{assetId}/details";
                break;
            case "GamePass":
                url = $"https://apis.roblox.com/game-passes/v1/game-passes/{assetId}/product-info";
                break;
            case "Bundle":
                url = $"https://catalog.roblox.com/v1/bundles/{assetId}/details";
                break;
            default:
                return L.RaiseError(
                    $"MarketplaceService:{api} does not support Enum.InfoType.{infoType}: " +
                    "this emulator resolves product information through Roblox's public endpoints, " +
                    "and developer products and subscriptions are served only to the experience " +
                    "that owns them. Asset, GamePass and Bundle are answered for real.");
        }

        HttpExchange exchange = _context.Http.Send(HttpApiSource.HttpService, "GET", url, null, null);

        if (exchange.State == HttpExchangeState.Denied)
            return L.RaiseError($"MarketplaceService:{api} was blocked: {exchange.Error}");

        if (exchange.State == HttpExchangeState.Failed)
            return L.RaiseError($"MarketplaceService:{api} failed: {exchange.Error}");

        // Roblox's own GetProductInfo raises for an id that does not exist, so a 404 here is
        // the documented behaviour rather than an emulator failure.
        if (!exchange.IsSuccessStatus)
        {
            return L.RaiseError(
                $"MarketplaceService:{api}: Roblox returned HTTP {exchange.StatusCode} for " +
                $"{infoType} {assetId}; it may not exist or may not be public");
        }

        if (infoType == "Bundle")
            return PushBundleProductInfo(L, api, exchange.ResponseBody);

        // Decoded here rather than through BodyAsText, which substitutes a placeholder for a
        // body it reads as binary. These endpoints answer UTF-8 JSON; anything else should
        // reach JSONDecode and be reported as the parse failure it is.
        L.PushString(ProductInfoAsTheEngineAnswers(exchange.ResponseBody));
        return JsonBridge.Decode(L, L.Top);
    }

    /// <summary>
    /// The endpoint's JSON with a group creator's <c>Id</c> set to 0, as the engine returns it.
    /// </summary>
    /// <remarks>
    /// Roblox announced this for 6 July 2026 (devforum.roblox.com/t/4666671): <c>Creator.Id</c> is
    /// the user id for a user and 0 for a group. The web endpoint still answers with the group's
    /// legacy agent id, which matches neither <c>CreatorTargetId</c> nor <c>game.CreatorId</c>,
    /// so passing it through gave scripts a number no client gives them.
    /// </remarks>
    public static string ProductInfoAsTheEngineAnswers(byte[] body)
    {
        string text = System.Text.Encoding.UTF8.GetString(body);

        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            // JSONDecode reports it, with the engine's own message.
            return text;
        }

        if (root is not System.Text.Json.Nodes.JsonObject info ||
            info["Creator"] is not System.Text.Json.Nodes.JsonObject creator ||
            creator["CreatorType"]?.ToString() != "Group")
        {
            return text;
        }

        creator["Id"] = 0;
        return info.ToJsonString();
    }

    /// <summary>
    /// Maps the catalog endpoint's bundle shape onto the keys <c>GetProductInfo</c> documents.
    /// </summary>
    private int PushBundleProductInfo(Lua L, string api, byte[] body)
    {
        _context.NoteApproximated(
            $"MarketplaceService:{api}",
            "Enum.InfoType.Bundle is answered from Roblox's public bundle endpoint, whose shape " +
            "differs from the dictionary GetProductInfo documents; only the keys that endpoint " +
            "carries are present, and the rest are absent rather than guessed");

        System.Text.Json.JsonDocument document;
        try
        {
            document = System.Text.Json.JsonDocument.Parse(body);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return L.RaiseError($"MarketplaceService:{api}: could not parse the bundle response: {ex.Message}");
        }

        using (document)
        {
            System.Text.Json.JsonElement root = document.RootElement;

            L.CreateTable(0, 8);

            CopyString(L, root, "name", "Name");
            CopyString(L, root, "description", "Description");
            CopyNumber(L, root, "id", "TargetId");

            L.PushString("ProductType");
            L.PushString("Bundle");
            L.RawSet(-3);

            if (root.TryGetProperty("product", out System.Text.Json.JsonElement product))
            {
                CopyNumber(L, product, "id", "ProductId");
                CopyNumber(L, product, "priceInRobux", "PriceInRobux");
                CopyBoolean(L, product, "isPublicDomain", "IsPublicDomain");
                CopyBoolean(L, product, "isForSale", "IsForSale");
            }

            if (root.TryGetProperty("creator", out System.Text.Json.JsonElement creator))
            {
                L.PushString("Creator");
                L.CreateTable(0, 5);

                bool isGroup = creator.TryGetProperty("type", out System.Text.Json.JsonElement type) &&
                    type.ValueKind == System.Text.Json.JsonValueKind.String &&
                    type.GetString() == "Group";

                if (isGroup)
                {
                    L.PushString("Id");
                    L.PushNumber(0);
                    L.RawSet(-3);
                }
                else
                {
                    CopyNumber(L, creator, "id", "Id");
                }

                CopyNumber(L, creator, "id", "CreatorTargetId");
                CopyString(L, creator, "name", "Name");
                CopyString(L, creator, "type", "CreatorType");
                CopyBoolean(L, creator, "hasVerifiedBadge", "HasVerifiedBadge");

                L.RawSet(-3);
            }
        }

        return 1;
    }

    private static void CopyString(Lua L, System.Text.Json.JsonElement source, string from, string to)
    {
        if (!source.TryGetProperty(from, out System.Text.Json.JsonElement element) ||
            element.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return;
        }

        L.PushString(to);
        L.PushString(element.GetString()!);
        L.RawSet(-3);
    }

    private static void CopyNumber(Lua L, System.Text.Json.JsonElement source, string from, string to)
    {
        if (!source.TryGetProperty(from, out System.Text.Json.JsonElement element) ||
            element.ValueKind != System.Text.Json.JsonValueKind.Number)
        {
            return;
        }

        L.PushString(to);
        L.PushNumber(element.GetDouble());
        L.RawSet(-3);
    }

    private static void CopyBoolean(Lua L, System.Text.Json.JsonElement source, string from, string to)
    {
        if (!source.TryGetProperty(from, out System.Text.Json.JsonElement element) ||
            (element.ValueKind != System.Text.Json.JsonValueKind.True &&
             element.ValueKind != System.Text.Json.JsonValueKind.False))
        {
            return;
        }

        L.PushString(to);
        L.PushBoolean(element.GetBoolean());
        L.RawSet(-3);
    }
}
