using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The Roblox engine globals Luau does not define, and the <c>utf8</c> members Roblox adds
/// to the ones it does.
/// </summary>
/// <remarks>
/// Most of these exist because anti-tamper code reads them, so the assertions are the ones
/// that code makes rather than the ones a tidy API would suggest: that each alias is its
/// own closure, that <c>collectgarbage</c> refuses in Roblox's words, and that the
/// normalizers agree with Unicode byte for byte.
/// </remarks>
public sealed class EngineGlobalsTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Fact]
    public void EachAliasIsItsOwnClosure()
    {
        // Roblox registers every alias separately, so no two names there answer with one
        // function. Several anti-tamper routines compare exactly these pairs and treat
        // equality as proof of a faked environment - BrickColor's pair is the one three of
        // them check. The emulator stored one closure under both names until the
        // twenty-ninth round, and reported nil for four of the globals.
        const string source = """
            local pairsToCheck = {
                { "elapsedTime", elapsedTime, ElapsedTime },
                { "version", version, Version },
                { "gcinfo", gcinfo, collectgarbage },
                { "BrickColor.new", BrickColor.new, BrickColor.New },
                { "BrickColor.random", BrickColor.random, BrickColor.Random },
                { "Vector3.Max", Vector3.new(1, 1, 1).Max, Vector3.max },
                { "Vector3.Min", Vector3.new(1, 1, 1).Min, Vector3.min },
                { "Vector3.FromNormalId", Vector3.FromNormalId, Vector3.fromNormalId },
                { "Vector3.FromAxis", Vector3.FromAxis, Vector3.fromAxis },
                { "Vector3:Lerp", Vector3.new().Lerp, Vector3.new().lerp },
                { "Vector3:FuzzyEq", Vector3.new().FuzzyEq, Vector3.new().isClose },
                { "Vector2:Lerp", Vector2.new().Lerp, Vector2.new().lerp },
                { "Color3:Lerp", Color3.new().Lerp, Color3.new().lerp },
                { "UDim2:Lerp", UDim2.new().Lerp, UDim2.new().lerp },
                { "CFrame:ToEulerAnglesYXZ", CFrame.new().ToEulerAnglesYXZ, CFrame.new().ToOrientation },
                { "CFrame.Angles", CFrame.Angles, CFrame.fromEulerAnglesXYZ },
                { "CFrame.fromEulerAnglesYXZ", CFrame.fromEulerAnglesYXZ, CFrame.fromOrientation },
            }

            local faults = {}
            for _, entry in ipairs(pairsToCheck) do
                local name, first, second = entry[1], entry[2], entry[3]
                if type(first) ~= "function" or type(second) ~= "function" then
                    table.insert(faults, name .. " is not a pair of functions")
                elseif rawequal(first, second) then
                    table.insert(faults, name .. " answers with one object under both names")
                end
            end
            print(#faults == 0 and "distinct" or table.concat(faults, "; "))
            """;

        Assert.Equal("distinct", fixture.Single(source));
    }

    [Fact]
    public void AnAliasBlamesTheCallerJustAsItsOtherNameDoes()
    {
        // This is the test the first attempt at making the aliases distinct failed. A
        // forwarder - `return f(...)` - leaves a frame on the stack, because Luau has no
        // proper tail calls, so everything reached through one reports a bad argument a
        // level too deep: Vector3.fromNormalId("x") blamed the prelude where
        // Vector3.FromNormalId("x") blamed the caller. The aliases are clones for that
        // reason, and the chunk name in the message is what distinguishes the two.
        const string source = """
            -- Called from inside a Luau function, because the level these report counts
            -- out to the caller and pcall's own frame is a C one with no position.
            local function blame(f)
                local ok, err = pcall(function()
                    return f("not an enum item")
                end)
                return (string.match(tostring(err), "^[^:]+"))
            end
            print(blame(Vector3.FromNormalId), blame(Vector3.fromNormalId))
            print(blame(Vector3.FromAxis), blame(Vector3.fromAxis))
            """;

        // "Test" is the chunk the fixture runs; the forwarder reported "RobloxPrelude".
        Assert.Equal(["Test Test", "Test Test"], fixture.Output(source));
    }

    [Fact]
    public void TheLegacyGlobalsAreTheEnginesRatherThanTheExecutors()
    {
        // isexecutorclosure answering yes about elapsedTime would be a tell in itself: a
        // real executor adds none of these, the client does.
        const string source = """
            local names = { "elapsedTime", "ElapsedTime", "version", "Version", "collectgarbage" }
            local claimed = {}
            for _, name in ipairs(names) do
                if isexecutorclosure(getfenv()[name]) then
                    table.insert(claimed, name)
                end
            end
            if isexecutorclosure(utf8.nfcnormalize) then
                table.insert(claimed, "utf8.nfcnormalize")
            end
            print(#claimed == 0 and "none claimed" or table.concat(claimed, " "))
            """;

        Assert.Equal("none claimed", fixture.Single(source));
    }

    [Fact]
    public void CollectGarbageCountsAndRefusesEverythingElseInRobloxsWords()
    {
        // Roblox's sandbox allows "count" alone, and the wording of the refusal is read by
        // scripts: Mercury's anti-tamper does a literal find for "must be called with
        // 'count'" on the failure of collectgarbage("collect") and folds the result into a
        // fingerprint, so different wording is a silent wrong answer.
        const string source = """
            local count = collectgarbage("count")
            local collectOk, collectErr = pcall(collectgarbage, "collect")
            local bareOk, bareErr = pcall(collectgarbage)

            print(
                type(count) == "number" and count > 0,
                collectOk, string.find(tostring(collectErr), "must be called with 'count'", 1, true) ~= nil,
                bareOk, string.find(tostring(bareErr), "must be called with 'count'", 1, true) ~= nil)
            """;

        Assert.Equal("true false true false true", fixture.Single(source));
    }

    [Fact]
    public void ElapsedTimeMeasuresFromTheProcessRatherThanTheRun()
    {
        // Seconds since the application started, as Roblox documents it, so it is already
        // well past zero on the first line of the first run and goes forward from there.
        const string source = """
            local first = elapsedTime()
            local waited = task.wait(0.05)
            local second = ElapsedTime()
            print(first > 0, second > first, (second - first) >= 0.04)
            """;

        Assert.Equal("true true true", fixture.Single(source));
    }

    [Fact]
    public void VersionReportsTheInstalledClientOrSaysWhyItCannot()
    {
        // The answer depends on the machine, so the test holds the two shapes rather than a
        // value: Roblox's four-part dotted version, or a refusal naming the folder it looked
        // in. Inventing a build number is the third option and the one this must never take,
        // which is why the pattern is anchored rather than a substring.
        const string source = """
            local ok, result = pcall(version)
            if ok then
                print(string.match(result, "^%d+%.%d+%.%d+%.%d+$") == result and "version" or "shape: " .. result)
            else
                print(string.find(result, "no Roblox installation was found", 1, true) and "refused" or "other: " .. result)
            end
            """;

        Assert.Contains(fixture.Single(source), new[] { "version", "refused" });
    }

    [Fact]
    public void NormalizationAgreesWithUnicode()
    {
        // The two vectors are the ones Luraph's anti-tamper carries and compares byte for
        // byte, and both are Hangul - which is the part worth testing, because Hangul
        // composition is algorithmic rather than tabular and so is where two
        // implementations part company. Checked against Python's unicodedata before being
        // written down here.
        const string source = """
            local function fromHex(hex)
                return (string.gsub(hex, "%x%x", function(byte) return string.char(tonumber(byte, 16)) end))
            end
            local function toHex(text)
                return (string.gsub(text, ".", function(byte) return string.format("%02x", string.byte(byte)) end))
            end

            local nfc = utf8.nfcnormalize(fromHex(
                "e1848fe185a9e186ade18492e185a2e186a9e18486e185a8e18481e185a2e186bae18492e185a4e186b5"))
            local nfd = utf8.nfdnormalize(fromHex("eabf94ebbdb0eb9ebaeb91b3ebb9a3eb9a89"))

            print(toHex(nfc))
            print(toHex(nfd))
            print(pcall(utf8.nfcnormalize, "\255\254"))
            """;

        Assert.Equal(
            [
                "ecbd9aed95b6ebaa8ceab9bbed96ba",
                "e18481e185afe18488e185aae186bbe18485e185a3e186ade18483e185afe186aee18488e185a1e186aae18484e185ade186b0",
                "false utf8 normalization: the string is not valid UTF-8",
            ],
            fixture.Output(source));
    }

    [Fact]
    public void GraphemesWalksClustersRatherThanCodepoints()
    {
        // The cases that separate a cluster walk from a codepoint walk: a base letter with a
        // combining mark, and a flag, which is two regional indicators and one cluster. Both
        // come back as a single pair of byte positions, which utf8.codes would not do.
        const string source = """
            local function walk(text, i, j)
                local out = {}
                for first, last in utf8.graphemes(text, i, j) do
                    table.insert(out, first .. ":" .. last)
                end
                return table.concat(out, " ")
            end

            print(walk("abc"))
            print(walk("e\204\129\240\159\135\172\240\159\135\167"))
            print(walk("abcdef", 2, 4))
            print(walk("abcdef", -2))
            print("[" .. walk("") .. "]")
            print(pcall(utf8.graphemes, "\255\254"))
            """;

        Assert.Equal(
            [
                "1:1 2:2 3:3",
                "1:3 4:11",
                "2:2 3:3 4:4",
                "5:5 6:6",
                "[]",
                "false utf8.graphemes: the string is not valid UTF-8",
            ],
            fixture.Output(source));
    }

    [Fact]
    public void TheUtf8LibraryKeepsLuausMembersAlongsideRobloxs()
    {
        // Added to Luau's own table rather than replacing it, as DebugApi does with debug.
        // Not asserted here, and recorded in docs/fidelity.md instead: with these three in
        // place `next(utf8)` happens to visit the nine members in the same order a real
        // client does, which is what Luraph's library fingerprint compares against. That is
        // a fact about Luau's table layout, so a test on it would break on a Luau bump for a
        // reason nobody could act on.
        const string source = """
            local seen = {}
            for key in pairs(utf8) do
                seen[key] = true
            end
            local missing = {}
            for _, name in ipairs({ "char", "charpattern", "codepoint", "codes", "len", "offset",
                                    "graphemes", "nfcnormalize", "nfdnormalize" }) do
                if not seen[name] then
                    table.insert(missing, name)
                end
            end
            print(#missing == 0 and "all nine" or table.concat(missing, " "))
            """;

        Assert.Equal("all nine", fixture.Single(source));
    }
}
