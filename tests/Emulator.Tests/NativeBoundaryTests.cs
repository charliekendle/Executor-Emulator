using Xunit;

namespace Emulator.Tests;

/// <summary>
/// That bad arguments and raising metamethods come back as ordinary Luau errors, rather
/// than crashing the process or crossing a managed frame.
/// </summary>
public sealed class NativeBoundaryTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    [Theory]
    [InlineData("5")]
    [InlineData("'x'")]
    [InlineData("nil")]
    [InlineData("")]
    [InlineData("print")]
    public void IsReadOnlyRejectsWhatIsNotATable(string argument)
    {
        Assert.Contains("table expected", fixture.Error($"isreadonly({argument})"));
    }

    [Fact]
    public void IsReadOnlyStillAnswersForTables()
    {
        Assert.Equal("false true", fixture.Single(
            "print(tostring(isreadonly({})) .. ' ' .. tostring(isreadonly(table.freeze({}))))"));
    }

    [Theory]
    [InlineData("print(setmetatable({}, {__tostring = function() error('boom', 0) end}))")]
    [InlineData("request(setmetatable({}, {__index = function() error('boom', 0) end}))")]
    public void AnErrorInAMetamethodKeepsItsOwnMessage(string source)
    {
        string error = fixture.Error(source);

        Assert.Contains("boom", error);
        Assert.DoesNotContain("SEHException", error);
    }

    [Fact]
    public void AnErrorObjectSurvivesTheTripUnchanged()
    {
        Assert.Equal("true", fixture.Single(
            """
            local marker = {}
            local _, raised = pcall(print, setmetatable({}, {__tostring = function() error(marker) end}))
            print(raised == marker)
            """));
    }

    [Theory]
    [InlineData("setrawmetatable(table.freeze({}), {})")]
    [InlineData("hookmetamethod(setmetatable({}, setmetatable({}, {__index = function() error('boom', 0) end})), '__index', function() end)")]
    [InlineData("saveinstance(setmetatable({}, {__index = function() error('boom', 0) end}))")]
    public void AFailureIsNeverReportedAsANativeException(string source)
    {
        Assert.DoesNotContain("SEHException", fixture.Run(source).Error ?? "");
    }

    [Fact]
    public void NoGlobalFunctionLeaksANativeExceptionOnBadArguments()
    {
        // Reaching the print at all is most of the test: a release build of Luau does not
        // check the types it is given, so a missing check is a process that has gone.
        IReadOnlyList<string> lines = fixture.Output(
            """
            local skip = { yield = true, wait = true }
            local hostile = setmetatable({}, {
                __index = function() error("hostile", 0) end,
                __newindex = function() error("hostile", 0) end,
                __tostring = function() error("hostile", 0) end,
                __eq = function() error("hostile", 0) end,
            })
            local arguments = {
                table.pack(), table.pack(5), table.pack("x"), table.pack(nil), table.pack({}),
                table.pack(table.freeze({})), table.pack(hostile), table.pack(hostile, hostile, hostile),
                table.pack(5, 5, 5), table.pack("x", "x", "x"), table.pack(print, 5), table.pack({}, {}),
            }

            local seen, targets = {}, {}
            local function collect(container, prefix)
                for name, value in pairs(container) do
                    if type(value) == "function" and type(name) == "string"
                        and iscclosure(value) and not skip[name] and not seen[value] then
                        seen[value] = true
                        table.insert(targets, { prefix .. name, value })
                    end
                end
            end

            for _, scope in { getgenv(), getrenv() } do
                collect(scope, "")
                for name, value in pairs(scope) do
                    if type(value) == "table" and value ~= scope and name ~= "Enum" then
                        pcall(collect, value, tostring(name) .. ".")
                    end
                end
            end

            local bad = {}
            for _, target in targets do
                for _, set in arguments do
                    local ok, message = pcall(target[2], table.unpack(set, 1, set.n))
                    if not ok and type(message) == "string"
                        and (message:find("SEHException") or message:find("NullReference")) then
                        table.insert(bad, target[1] .. ": " .. message)
                    end
                end
            end

            warn(#targets)
            print("bad: " .. table.concat(bad, "\n"))
            """);

        // The functions under test print too, and some of what they schedule prints later.
        Assert.Equal("bad: ", lines.Single(line => line.StartsWith("bad: ", StringComparison.Ordinal)));
        Assert.True(int.Parse(fixture.Diagnostics.Last(d => int.TryParse(d.Text, out _)).Text) > 100);
    }
}
