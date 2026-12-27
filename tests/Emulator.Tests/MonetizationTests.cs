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

    [Theory]
    [InlineData("PromptPurchase", "game:GetService('MarketplaceService'):PromptPurchase(game.Players.LocalPlayer, 1818)")]
    [InlineData("PromptGamePassPurchase", "game:GetService('MarketplaceService'):PromptGamePassPurchase(game.Players.LocalPlayer, 1)")]
    [InlineData("PromptProductPurchase", "game:GetService('MarketplaceService'):PromptProductPurchase(game.Players.LocalPlayer, 1)")]
    [InlineData("PromptVIPServerPurchase", "game:GetService('MarketplaceService'):PromptVIPServerPurchase(game.Players.LocalPlayer)")]
    [InlineData("OpenShop", "game:GetService('MarketplaceService'):OpenShop(game.Players.LocalPlayer)")]
    public void EveryPurchasePromptRefusesAndSaysThereIsNothingToCharge(string member, string call)
    {
        string error = fixture.Error(call);

        Assert.Contains(member, error);
        Assert.Contains("no purchase UI", error);
        Assert.Contains("charged", error);
    }

    [Theory]
    [InlineData("PlayerOwnsAsset", "game:GetService('MarketplaceService'):PlayerOwnsAsset(game.Players.LocalPlayer, 1818)")]
    [InlineData("UserOwnsGamePassAsync", "game:GetService('MarketplaceService'):UserOwnsGamePassAsync(1, 1)")]
    [InlineData("PlayerOwnsBundleAsync", "game:GetService('MarketplaceService'):PlayerOwnsBundleAsync(game.Players.LocalPlayer, 192)")]
    public void OwnershipQueriesRefuseBecauseTheInventoryApiNeedsCredentials(string member, string call)
    {
        // The reason is measured, not assumed: an anonymous request to the inventory API
        // answers 403, which is why this cannot be implemented the way GetProductInfo was.
        string error = fixture.Error(call);

        Assert.Contains(member, error);
        Assert.Contains("403", error);
        Assert.Contains("invented", error);
    }

    [Theory]
    [InlineData("Teleport", "game:GetService('TeleportService'):Teleport(1818)")]
    [InlineData("TeleportAsync", "game:GetService('TeleportService'):TeleportAsync(1818, {})")]
    [InlineData("TeleportToPlaceInstance", "game:GetService('TeleportService'):TeleportToPlaceInstance(1818, 'x')")]
    [InlineData("TeleportToPrivateServer", "game:GetService('TeleportService'):TeleportToPrivateServer(1818, 'x', {})")]
    [InlineData("TeleportToSpawnByName", "game:GetService('TeleportService'):TeleportToSpawnByName(1818, 'Spawn')")]
    public void EveryTeleportRefusesAndSaysThereIsNowhereToGo(string member, string call)
    {
        string error = fixture.Error(call);

        Assert.Contains(member, error);
        Assert.Contains("nowhere to go", error);

        // Not the purchase reason. Telling them apart is the point of naming one at all.
        Assert.DoesNotContain("Robux", error);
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
    public void AnUnsetTeleportSettingIsNil()
    {
        Assert.Equal("nil", fixture.Single("""
            print(tostring(game:GetService("TeleportService"):GetTeleportSetting("never-set")))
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

    [Theory]
    [InlineData("MarketplaceService", "PromptPurchaseFinished")]
    [InlineData("MarketplaceService", "PromptGamePassPurchaseFinished")]
    [InlineData("MarketplaceService", "PromptProductPurchaseFinished")]
    [InlineData("MarketplaceService", "PromptPremiumPurchaseFinished")]
    [InlineData("TeleportService", "TeleportInitFailed")]
    [InlineData("TeleportService", "LocalPlayerArrivedFromTeleport")]
    public void TheEventsConnectEvenThoughNoneCanFire(string service, string signal)
    {
        // A script connects these during setup. Refusing the connection would stop it
        // before the logic worth reading, which is the same call the input signals made.
        Assert.Equal("RBXScriptConnection", fixture.Single($"""
            local c = game:GetService("{service}").{signal}:Connect(function() end)
            print(typeof(c))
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
