using Emulator.Core;
using Emulator.Core.Http;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// MarketplaceService and TeleportService: the reasons they refuse, and the members that
/// genuinely answer.
/// </summary>
/// <remarks>
/// Both services were bare before this, so every member read produced the same "none of
/// its members are emulated" error. These tests are about the message: a purchase prompt
/// and a teleport fail for different reasons, and the reasons are the whole product here.
/// <para>
/// The <c>GetProductInfo</c> tests assert the request the emulator makes rather than the
/// answer it gets back, by letting the interceptor deny it and reading the URL out of the
/// history. That keeps the suite off the network while still proving the endpoint mapping.
/// The live responses were checked separately - see HANDOFF.
/// </para>
/// </remarks>
public sealed class MonetizationTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------------- refusals

    [Fact]
    public void EveryPurchasePromptRefusesAndSaysThereIsNothingToCharge()
    {
        (string Member, string Arguments)[] calls =
        [
            ("PromptPurchase", "(game.Players.LocalPlayer, 1818)"),
            ("PromptGamePassPurchase", "(game.Players.LocalPlayer, 1)"),
            ("PromptProductPurchase", "(game.Players.LocalPlayer, 1)"),
            ("PromptVIPServerPurchase", "(game.Players.LocalPlayer)"),
            ("OpenShop", "(game.Players.LocalPlayer)"),
        ];

        foreach ((string member, string arguments) in calls)
        {
            string error = fixture.Error($"game:GetService('MarketplaceService'):{member}{arguments}");

            Assert.Contains(member, error);
            Assert.Contains("no purchase UI", error);
            Assert.Contains("charged", error);
        }
    }

    [Fact]
    public void OwnershipQueriesRefuseBecauseTheInventoryApiNeedsCredentials()
    {
        (string Member, string Arguments)[] calls =
        [
            ("PlayerOwnsAsset", "(game.Players.LocalPlayer, 1818)"),
            ("UserOwnsGamePassAsync", "(1, 1)"),
            ("PlayerOwnsBundleAsync", "(game.Players.LocalPlayer, 192)"),
        ];

        foreach ((string member, string arguments) in calls)
        {
            string error = fixture.Error($"game:GetService('MarketplaceService'):{member}{arguments}");

            Assert.Contains(member, error);
            Assert.Contains("403", error);
            Assert.Contains("invented", error);
        }
    }

    [Fact]
    public void EveryTeleportRefusesAndSaysThereIsNowhereToGo()
    {
        (string Member, string Arguments)[] calls =
        [
            ("Teleport", "(1818)"),
            ("TeleportAsync", "(1818, {})"),
            ("TeleportToPlaceInstance", "(1818, 'x')"),
            ("TeleportToPrivateServer", "(1818, 'x', {})"),
            ("TeleportToSpawnByName", "(1818, 'Spawn')"),
        ];

        foreach ((string member, string arguments) in calls)
        {
            string error = fixture.Error($"game:GetService('TeleportService'):{member}{arguments}");

            Assert.Contains(member, error);
            Assert.Contains("nowhere to go", error);

            // Not the purchase reason. Telling them apart is the point of naming one at all.
            Assert.DoesNotContain("Robux", error);
        }
    }

    [Fact]
    public void ReserveServerRefusesForItsOwnReasonRatherThanTheTeleportOne()
    {
        string error = fixture.Error("game:GetService('TeleportService'):ReserveServer(1818)");

        Assert.Contains("ReserveServer", error);
        Assert.Contains("credentials", error);
        Assert.DoesNotContain("nowhere to go", error);
    }

    [Fact]
    public void BindReceiptHandlerRefusesRatherThanHandBackADeadConnection()
    {
        // The temptation here is to return a connection and let it never fire. That is the
        // plausible-looking stub the project forbids, and the error says so.
        string error = fixture.Error(
            "game:GetService('MarketplaceService'):BindReceiptHandler(Enum.ReceiptType.DeveloperProduct, function() end)");

        Assert.Contains("BindReceiptHandler", error);
        Assert.Contains("never be called", error);
    }

    [Fact]
    public void RefusalsRaiseOnTheCallAndNotOnTheRead()
    {
        // The member genuinely is a function in Roblox; what cannot happen is the call.
        // Erroring on the read would misreport which step is missing.
        Assert.Equal("function function", fixture.Single("""
            local m = game:GetService("MarketplaceService")
            local t = game:GetService("TeleportService")
            print(type(m.PromptPurchase), type(t.TeleportAsync))
            """));
    }

    [Fact]
    public void AGenuineTypoIsStillReportedAsOne()
    {
        // Now that these services have members, an unknown name must go back to reading as
        // a typo rather than as "nothing on this service is emulated".
        string error = fixture.Error("game:GetService('MarketplaceService'):PromptPurchaze(1)");

        Assert.Contains("PromptPurchaze", error);
        Assert.Contains("not a valid member", error);
    }

    // ------------------------------------------------------- the real answers

    [Fact]
    public void TeleportDataAndArrivingGuiAnswerNilBecauseNobodyArrived()
    {
        // An answer, not a stub: nil is exactly what Roblox returns to a player who did not
        // arrive by teleport. Raising would break the `if data then` an arrival handler
        // opens with.
        Assert.Equal("nil nil", fixture.Single("""
            local t = game:GetService("TeleportService")
            print(tostring(t:GetLocalPlayerTeleportData()), tostring(t:GetArrivingTeleportGui()))
            """));
    }

    [Fact]
    public void TeleportSettingsRoundTrip()
    {
        Assert.Equal("hello 42 true", fixture.Single("""
            local t = game:GetService("TeleportService")
            t:SetTeleportSetting("a", "hello")
            t:SetTeleportSetting("b", 42)
            t:SetTeleportSetting("c", true)
            print(t:GetTeleportSetting("a"), t:GetTeleportSetting("b"), t:GetTeleportSetting("c"))
            """));
    }

    [Fact]
    public void SettingATeleportSettingTwiceOverwritesIt()
    {
        Assert.Equal("second", fixture.Single("""
            local t = game:GetService("TeleportService")
            t:SetTeleportSetting("k", "first")
            t:SetTeleportSetting("k", "second")
            print(t:GetTeleportSetting("k"))
            """));
    }

    [Fact]
    public void ATableTeleportSettingKeepsItsContents()
    {
        Assert.Equal("1 two", fixture.Single("""
            local t = game:GetService("TeleportService")
            t:SetTeleportSetting("k", { n = 1, s = "two" })
            local back = t:GetTeleportSetting("k")
            print(back.n, back.s)
            """));
    }

    [Fact]
    public void AnInstanceIsRejectedAndTheRejectionIsNamed()
    {
        // Roblox documents that a disallowed value is dropped and an error written to the
        // console rather than the call failing, so the call succeeds and the key stays
        // unset - but the console says why.
        Assert.Equal("nil", fixture.Single("""
            local t = game:GetService("TeleportService")
            t:SetTeleportSetting("inst", workspace)
            print(tostring(t:GetTeleportSetting("inst")))
            """));

        Assert.Contains(
            fixture.Diagnostics,
            entry => entry.Severity == ConsoleSeverity.Error
                && entry.Text.Contains("SetTeleportSetting")
                && entry.Text.Contains("instance"));
    }

    [Fact]
    public void AFunctionInsideATableIsRejectedToo()
    {
        // The restriction is on what the table contains, so the check walks it.
        Assert.Equal("nil", fixture.Single("""
            local t = game:GetService("TeleportService")
            t:SetTeleportSetting("fn", { ok = 1, bad = function() end })
            print(tostring(t:GetTeleportSetting("fn")))
            """));

        Assert.Contains(
            fixture.Diagnostics,
            entry => entry.Severity == ConsoleSeverity.Error && entry.Text.Contains("a function"));
    }

    // ------------------------------------------------------------ the events

    [Fact]
    public void TheEventsConnectEvenThoughNoneCanFire()
    {
        // A script connects these during setup. Refusing the connection would stop it
        // before the logic worth reading, which is the same call the input signals made.
        Assert.Equal("6", fixture.Single("""
            local market, teleport = game:GetService("MarketplaceService"), game:GetService("TeleportService")
            local connected = 0
            for _, signal in {
                market.PromptPurchaseFinished, market.PromptGamePassPurchaseFinished,
                market.PromptProductPurchaseFinished, market.PromptPremiumPurchaseFinished,
                teleport.TeleportInitFailed, teleport.LocalPlayerArrivedFromTeleport,
            } do
                if typeof(signal:Connect(function() end)) == "RBXScriptConnection" then connected += 1 end
            end
            print(connected)
            """));
    }

    // -------------------------------------------------------- GetProductInfo

    [Theory]
    [InlineData("Asset", "https://economy.roblox.com/v2/assets/1818/details")]
    [InlineData("GamePass", "https://apis.roblox.com/game-passes/v1/game-passes/1818/product-info")]
    [InlineData("Bundle", "https://catalog.roblox.com/v1/bundles/1818/details")]
    public void GetProductInfoAsksTheEndpointRobloxItselfProxies(string infoType, string expected)
    {
        // Denied by the interceptor, because this fixture has outbound HTTP off - which is
        // what makes the request itself assertable without touching the network.
        fixture.Http.ClearHistory();

        string error = fixture.Error(
            $"game:GetService('MarketplaceService'):GetProductInfo(1818, Enum.InfoType.{infoType})");

        Assert.Contains("GetProductInfo", error);

        HttpExchange attempt = Assert.Single(fixture.Http.History);
        Assert.Equal(expected, attempt.Url);
        Assert.Equal(HttpExchangeState.Denied, attempt.State);
    }

    [Fact]
    public void GetProductInfoAsyncGoesToTheSamePlace()
    {
        fixture.Http.ClearHistory();

        fixture.Error("game:GetService('MarketplaceService'):GetProductInfoAsync(1818, Enum.InfoType.Asset)");

        HttpExchange attempt = Assert.Single(fixture.Http.History);
        Assert.Equal("https://economy.roblox.com/v2/assets/1818/details", attempt.Url);
    }

    [Fact]
    public void GetProductInfoDefaultsToAsset()
    {
        fixture.Http.ClearHistory();

        fixture.Error("game:GetService('MarketplaceService'):GetProductInfo(1818)");

        Assert.Equal(
            "https://economy.roblox.com/v2/assets/1818/details",
            Assert.Single(fixture.Http.History).Url);
    }

    /// <summary>
    /// The web endpoint gives a group's legacy agent id; since July 2026 the engine gives 0.
    /// </summary>
    [Fact]
    public void AGroupCreatorsIdIsZeroAndAUsersIsKept()
    {
        static System.Text.Json.JsonElement Answer(string json) => System.Text.Json.JsonDocument.Parse(
            Emulator.Core.Roblox.RobloxApi.ProductInfoAsTheEngineAnswers(
                System.Text.Encoding.UTF8.GetBytes(json))).RootElement;

        System.Text.Json.JsonElement group = Answer(
            """{"Name":"Snipe é","PriceInRobux":null,"Creator":{"Id":11997589283,"CreatorType":"Group","CreatorTargetId":943135088}}""");

        Assert.Equal(0, group.GetProperty("Creator").GetProperty("Id").GetInt64());
        Assert.Equal(943135088, group.GetProperty("Creator").GetProperty("CreatorTargetId").GetInt64());
        Assert.Equal("Snipe é", group.GetProperty("Name").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, group.GetProperty("PriceInRobux").ValueKind);

        System.Text.Json.JsonElement user = Answer(
            """{"Creator":{"Id":156,"CreatorType":"User","CreatorTargetId":156}}""");

        Assert.Equal(156, user.GetProperty("Creator").GetProperty("Id").GetInt64());

        Assert.Equal("not json", Emulator.Core.Roblox.RobloxApi.ProductInfoAsTheEngineAnswers("not json"u8.ToArray()));
    }

    [Theory]
    [InlineData("Product")]
    [InlineData("Subscription")]
    public void DeveloperProductsAndSubscriptionsRefuseWithoutMakingARequest(string infoType)
    {
        fixture.Http.ClearHistory();

        string error = fixture.Error(
            $"game:GetService('MarketplaceService'):GetProductInfo(1818, Enum.InfoType.{infoType})");

        Assert.Contains($"Enum.InfoType.{infoType}", error);
        Assert.Contains("owns them", error);

        // Nothing was asked for, so no request can have been recorded. An asset lookup for
        // a developer product id would answer for some ids, which is why this refuses
        // before the request rather than after it.
        Assert.Empty(fixture.Http.History);
    }

    [Fact]
    public void ABadInfoTypeIsReportedAsABadInfoType()
    {
        fixture.Http.ClearHistory();

        string error = fixture.Error(
            "game:GetService('MarketplaceService'):GetProductInfo(1818, 'Assset')");

        Assert.Contains("Assset", error);
        Assert.Contains("not an Enum.InfoType item", error);
        Assert.Empty(fixture.Http.History);
    }
}
