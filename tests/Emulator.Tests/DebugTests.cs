using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The <c>debug</c> library: constants, prototypes, stack slots and upvalues.
/// </summary>
/// <remarks>
/// Every test here asserts on behaviour rather than on a shape. A getter is proved by
/// the value it reads matching something the script put there; a setter is proved by the
/// function afterwards doing something different, observed through a reference taken
/// before the write.
///
/// Two of Luau's habits shape these scripts. The optimiser constant-folds a local bound
/// to a literal, so a local that is never captured may have no register and no upvalue -
/// anything needing a real register or a real upvalue uses a function parameter. And a
/// pcall is a C frame of its own, so a level counted through one is one higher than it
/// looks.
/// </remarks>
public sealed class DebugTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // ------------------------------------------------------------- constants

    [Fact]
    public void GetConstantsListsTheConstantsAFunctionUses()
    {
        Assert.Equal("true true", fixture.Single("""
            local function greet(name)
                return "Hello, " .. tostring(name)
            end

            local found = { greeting = false, call = false }

            for _, k in pairs(debug.getconstants(greet)) do
                if k == "Hello, " then found.greeting = true end
                if k == "tostring" then found.call = true end
            end

            print(found.greeting, found.call)
            """));
    }

    [Fact]
    public void GetConstantReturnsNilPastTheEnd()
    {
        Assert.Equal("nil", fixture.Single("""
            local function trivial() return 1 end
            print(tostring(debug.getconstant(trivial, 500)))
            """));
    }

    [Fact]
    public void GetConstantsRejectsACClosure()
    {
        string error = fixture.Error("debug.getconstants(print)");

        Assert.Contains("C closure", error);
    }

    /// <summary>
    /// The real test of <c>setconstant</c>: the function behaves differently afterwards.
    /// </summary>
    /// <remarks>
    /// Read through a reference taken before the write, so this cannot pass by the write
    /// having produced a new function rather than changed the existing one.
    /// </remarks>
    [Fact]
    public void SetConstantChangesWhatTheFunctionReturns()
    {
        Assert.Equal("Goodbye, world", fixture.Single("""
            local function greet(name)
                return "Hello, " .. name
            end

            local before = greet

            for i = 1, 16 do
                if debug.getconstant(greet, i) == "Hello, " then
                    debug.setconstant(greet, i, "Goodbye, ")
                    break
                end
            end

            print(before("world"))
            """));
    }

    /// <summary>
    /// A constant slot's type is assumed by the instruction that reads it, so changing it
    /// is refused rather than corrupting the VM.
    /// </summary>
    [Fact]
    public void SetConstantRefusesToChangeAConstantsType()
    {
        string error = fixture.Error("""
            local function greet(name)
                return "Hello, " .. name
            end

            for i = 1, 16 do
                if debug.getconstant(greet, i) == "Hello, " then
                    debug.setconstant(greet, i, 42)
                    return
                end
            end

            error("the string constant was not found")
            """);

        Assert.Contains("same type", error);
    }

    [Fact]
    public void SetConstantRejectsAnIndexPastTheEnd()
    {
        string error = fixture.Error("""
            local function trivial() return 1 end
            debug.setconstant(trivial, 500, 2)
            """);

        Assert.Contains("out of range", error);
    }

    // ------------------------------------------------------------ prototypes

    /// <summary>
    /// A retrieved prototype is the nested function, proved by its hash.
    /// </summary>
    /// <remarks>
    /// <c>getfunctionhash</c> covers the constants and the instructions, so two functions
    /// hashing the same have the same prototype. Comparing the retrieved proto with the
    /// closure the parent actually produced is what shows getproto reached the right one,
    /// which counting them would not.
    /// </remarks>
    [Fact]
    public void GetProtosReturnsTheNestedPrototypes()
    {
        Assert.Equal("1 true", fixture.Single("""
            local function outer(p)
                return function() return p end
            end

            local protos = debug.getprotos(outer)
            local real = outer(1)

            print(#protos, getfunctionhash(protos[1]) == getfunctionhash(real))
            """));
    }

    /// <summary>
    /// A prototype retrieved without <c>activated</c> has no upvalues bound.
    /// </summary>
    /// <remarks>
    /// Upvalues are bound when the enclosing function runs NEWCLOSURE, which has not
    /// happened for a prototype lifted straight out of the parent. sUNC says such a proto
    /// should not be usable, and this is the shape that takes: it reads nil where the
    /// real closure reads its captured value.
    /// </remarks>
    [Fact]
    public void AnInactivePrototypeHasNoUpvaluesBound()
    {
        Assert.Equal("7 nil", fixture.Single("""
            local function outer(p)
                return function() return p end
            end

            local real = outer(7)
            local proto = debug.getproto(outer, 1)

            print(tostring(real()), tostring(proto()))
            """));
    }

    [Fact]
    public void GetProtoWithActivatedFindsTheLiveClosures()
    {
        Assert.Equal("true true", fixture.Single("""
            local function outer(p)
                return function() return p end
            end

            local first = outer(11)
            local second = outer(22)

            local seen = {}
            for _, fn in pairs(debug.getproto(outer, 1, true)) do
                seen[fn()] = true
            end

            print(seen[11] == true, seen[22] == true)
            """));
    }

    [Fact]
    public void GetProtoRejectsAnIndexPastTheEnd()
    {
        string error = fixture.Error("""
            local function childless() return 1 end
            debug.getproto(childless, 1)
            """);

        Assert.Contains("out of range", error);
    }

    // ----------------------------------------------------------- stack slots

    /// <summary>
    /// <c>getstack</c> reads a caller's register, proved against a value only the caller
    /// has.
    /// </summary>
    /// <remarks>
    /// The value is a parameter rather than a local bound to a literal: the optimiser
    /// folds the latter and it would never occupy a register to be read.
    /// </remarks>
    [Fact]
    public void GetStackReadsTheCallersFirstRegister()
    {
        Assert.Equal("7", fixture.Single("""
            local function inner()
                -- 0 is this C function, 1 is inner, 2 is outer.
                return debug.getstack(2, 1)
            end

            local function outer(p)
                return inner()
            end

            print(outer(7))
            """));
    }

    [Fact]
    public void GetStackWithoutAnIndexListsTheWholeFrame()
    {
        Assert.Equal("true", fixture.Single("""
            local function inner()
                local slots = debug.getstack(2)
                for _, v in pairs(slots) do
                    if v == 7 then return true end
                end
                return false
            end

            local function outer(p)
                return inner()
            end

            print(outer(7))
            """));
    }

    /// <summary>
    /// <c>setstack</c> writes a caller's register, observed by the caller afterwards.
    /// </summary>
    [Fact]
    public void SetStackWritesTheCallersRegister()
    {
        Assert.Equal("99", fixture.Single("""
            local function inner()
                debug.setstack(2, 1, 99)
            end

            local function outer(p)
                inner()
                return p
            end

            print(outer(7))
            """));
    }

    /// <summary>Level 0 is the C closure implementing getstack itself.</summary>
    [Fact]
    public void GetStackRejectsLevelZero()
    {
        string error = fixture.Error("debug.getstack(0, 1)");

        Assert.Contains("C closure", error);
    }

    [Fact]
    public void GetStackRejectsALevelThatDoesNotExist()
    {
        string error = fixture.Error("debug.getstack(200, 1)");

        Assert.Contains("call frame", error);
    }

    [Fact]
    public void GetStackRejectsASlotPastTheFrame()
    {
        string error = fixture.Error("""
            local function inner()
                return debug.getstack(2, 500)
            end

            local function outer(p)
                return inner()
            end

            outer(7)
            """);

        Assert.Contains("out of range", error);
    }

    // -------------------------------------------------------------- upvalues

    /// <summary>
    /// A closure over a parameter has a real upvalue; one over a literal does not,
    /// because the optimiser folds it.
    /// </summary>
    [Fact]
    public void GetUpvaluesReadsCapturedValues()
    {
        Assert.Equal("2 captured 5", fixture.Single("""
            local function make(word, number)
                return function()
                    return word, number
                end
            end

            local closure = make("captured", 5)
            local ups = debug.getupvalues(closure)

            print(#ups, ups[1], ups[2])
            """));
    }

    [Fact]
    public void GetUpvalueReadsOneUpvalueByIndex()
    {
        Assert.Equal("captured", fixture.Single("""
            local function make(word)
                return function() return word end
            end

            print(debug.getupvalue(make("captured"), 1))
            """));
    }

    [Fact]
    public void GetUpvaluesIsEmptyForAFunctionThatCapturesNothing()
    {
        Assert.Equal("0", fixture.Single("""
            local function nothing() return 1 end
            print(#debug.getupvalues(nothing))
            """));
    }

    /// <summary>sUNC documents index 0 as an error, and nil is a value an upvalue can hold.</summary>
    [Fact]
    public void GetUpvalueRejectsIndexZero()
    {
        string error = fixture.Error("""
            local function make(word)
                return function() return word end
            end

            debug.getupvalue(make("captured"), 0)
            """);

        // Caught by the index check before the upvalue lookup; either way it raises.
        Assert.Contains("at least 1", error);
    }

    [Fact]
    public void GetUpvaluesRejectsACClosure()
    {
        string error = fixture.Error("debug.getupvalues(print)");

        Assert.Contains("C closure", error);
    }

    /// <summary>
    /// A shared upvalue is one cell, so writing through one closure is visible from the
    /// other - which is what proves the write went to the upvalue and not to a copy.
    /// </summary>
    [Fact]
    public void SetUpvalueWritesTheSharedCell()
    {
        Assert.Equal("replaced", fixture.Single("""
            local function make(word)
                local function read() return word end
                local function write(v) word = v end
                return read, write
            end

            local read, write = make("original")

            debug.setupvalue(read, 1, "replaced")

            print(read())
            """));
    }

    [Fact]
    public void SetUpvalueRejectsAnIndexThatIsNotAnUpvalue()
    {
        string error = fixture.Error("""
            local function nothing() return 1 end
            debug.setupvalue(nothing, 1, "x")
            """);

        Assert.Contains("not an upvalue", error);
    }

    // ------------------------------------------------------------ stack level

    /// <summary>
    /// Every one of these accepts a stack level where it accepts a function.
    /// </summary>
    /// <remarks>
    /// Level 1 inside the closure is the closure itself, so asking for its upvalues is a
    /// way to read what it captured without naming it.
    /// </remarks>
    [Fact]
    public void ADebugCallAcceptsAStackLevelInPlaceOfAFunction()
    {
        Assert.Equal("captured", fixture.Single("""
            local function make(word)
                return function(readDirectly)
                    -- The branch is what makes `word` a genuine upvalue; without a use of
                    -- it the closure captures nothing and has none to read.
                    if readDirectly then
                        return word
                    end

                    return debug.getupvalue(1, 1)
                end
            end

            print(make("captured")(false))
            """));
    }

    [Fact]
    public void AStackLevelThatDoesNotExistIsRejected()
    {
        string error = fixture.Error("debug.getconstants(200)");

        Assert.Contains("stack level", error);
    }

    // ----------------------------------------------- argument validation

    /// <summary>
    /// A level or index that is not a usable whole number raises.
    /// </summary>
    /// <remarks>
    /// The values are the boundaries that actually break: 0, and numbers past what a
    /// 32-bit index can hold. A Luau number is a double, so 2^31 and 2^56 cast straight
    /// to int become int.MinValue and <em>0</em> — without a range check
    /// <c>getconstant(f, 2^56)</c> would quietly read constant 1 rather than fail, which
    /// is the kind of wrong answer this emulator exists to not give.
    ///
    /// Distinct from an index merely past the end of the constant table, which is nil;
    /// see <see cref="GetConstantReturnsNilPastTheEnd"/>.
    /// </remarks>
    [Theory]
    [InlineData("debug.getconstant(1, 0)")]
    [InlineData("debug.getconstant(1, 2^56)")]
    [InlineData("debug.getconstant(2^60, 0)")]
    [InlineData("debug.getconstants(2^48)")]
    [InlineData("debug.getconstants(32)")]
    [InlineData("debug.setupvalue(2147483648, 1, 1)")]
    [InlineData("debug.setupvalue(0, 1, 1)")]
    [InlineData("debug.getstack(2^60, 1)")]
    [InlineData("debug.getupvalue(1, 2^56)")]
    public void AnUnusableLevelOrIndexRaises(string call)
    {
        // Wrapped so a level argument has a real Lua frame to count from.
        string error = fixture.Error($"""
            local function inner()
                {call}
            end

            local function outer()
                return inner()
            end

            outer()
            """);

        Assert.NotEmpty(error);
    }

    // ------------------------------------------------- the engine's own half

    /// <summary>
    /// A memory category is a real per-thread value: set answers with the one it
    /// replaced, reset goes back to the default, and a coroutine cannot leak its own
    /// choice back to the thread that resumed it.
    /// </summary>
    /// <remarks>
    /// Nothing is attributed to it - there is no allocator here to ask - but all of that
    /// is observable from a script, so all of it is real rather than a stub. Anti-tamper
    /// routines read it back.
    /// </remarks>
    [Fact]
    public void AMemoryCategoryIsPerThreadAndAnswersWithWhatItReplaced() =>
        Assert.Equal("true true true true", fixture.Single("""
            local initial = debug.getmemorycategory()
            local previous = debug.setmemorycategory("First")
            local swapped = debug.setmemorycategory("Second")

            debug.resetmemorycategory()
            local afterReset = debug.getmemorycategory()

            debug.setmemorycategory("Outer")

            local thread = coroutine.create(function()
                debug.setmemorycategory("Inner")
                return debug.getmemorycategory()
            end)

            local _, inside = coroutine.resume(thread)

            print(previous == initial, swapped == "First",
                afterReset == initial, inside == "Inner" and debug.getmemorycategory() == "Outer")
            """));

    /// <summary>
    /// The profiler markers return nothing, and an unmatched <c>profileend</c> raises
    /// rather than passing silently, which is what Roblox does.
    /// </summary>
    [Fact]
    public void ProfileMarkersReturnNothingAndMustBeBalanced()
    {
        Assert.Equal("0 0", fixture.Single("""
            print(select("#", debug.profilebegin("Section")), select("#", debug.profileend()))
            """));

        Assert.Contains("matching", fixture.Error("""debug.profileend()"""));
    }

    // ------------------------------------------------------------- getinfo

    /// <summary>
    /// <c>debug.getinfo</c> describes a Lua function and a C closure, and its nine keys
    /// hold what the function actually is rather than placeholders.
    /// </summary>
    /// <remarks>
    /// The arity is the assertion that matters: <c>numparams</c> and <c>is_vararg</c> are
    /// read from the prototype, so a two-parameter variadic function proves the fields are
    /// the VM's and not something filled in. <c>is_vararg</c> is a number, 1 or 0, which is
    /// UNC's shape and not a boolean.
    ///
    /// The C closure half is the deliberate exception to the rule that this library
    /// refuses one - it is described, because UNC's page says what the answer is for one.
    /// </remarks>
    [Fact]
    public void GetInfoDescribesAFunctionsOwnShape()
    {
        Assert.Equal("Lua 2 1 true number C 0", fixture.Single("""
            local function variadic(first, second, ...)
                return first, second
            end

            local info = debug.getinfo(variadic)
            local c = debug.getinfo(print)

            print(info.what, info.numparams, info.is_vararg, info.func == variadic,
                type(info.nups), c.what, c.numparams)
            """));
    }

    /// <summary>
    /// A level and a function are different questions, and the answers differ as Luau
    /// defines them: a level has a call frame, so <c>currentline</c> is the line running in
    /// it; a function has none, so it is the line the function is defined on.
    /// </summary>
    [Fact]
    public void GetInfoAtALevelDescribesTheCallerNotTheLibrary()
    {
        Assert.Equal("true true true", fixture.Single("""
            local function caller()
                local atLevel = debug.getinfo(1)
                local asFunction = debug.getinfo(caller)

                return atLevel.func == caller,
                    atLevel.currentline > asFunction.currentline,
                    atLevel.short_src == asFunction.short_src
            end

            print(caller())
            """));
    }

    /// <summary>
    /// The level predicate answers for both of the names executors use, and does not raise
    /// for a level that simply is not there.
    /// </summary>
    /// <remarks>
    /// The two names are separate closures. An alias that is literally the same object is
    /// detectable, which is why the prelude's value-type aliases are clones.
    /// </remarks>
    [Fact]
    public void IsValidLevelAnswersUnderBothNames()
    {
        Assert.Equal("true false false true false", fixture.Single("""
            local function probe()
                return debug.isvalidlevel(1), debug.isvalidlevel(5000), debug.isvalidlevel(-1),
                    debug.validlevel(1), debug.isvalidlevel == debug.validlevel
            end

            print(probe())
            """));
    }

    // --------------------------------------------- the registry and metatables

    /// <summary>
    /// <c>debug.getregistry</c> is the registry itself, the same table <c>getreg</c>
    /// answers, proved by a write through one being visible through the other.
    /// </summary>
    [Fact]
    public void GetRegistryIsTheRegistry()
    {
        Assert.Equal("true true", fixture.Single("""
            local registry = debug.getregistry()
            registry.DebugRegistryProbe = "written"

            print(registry == getreg(), getreg().DebugRegistryProbe == "written")
            """));
    }

    /// <summary>
    /// <c>debug.setmetatable</c> and <c>debug.getmetatable</c> ignore <c>__metatable</c>,
    /// which is the whole reason the debug versions exist.
    /// </summary>
    /// <remarks>
    /// Both halves are behaviour, not shape: the getter is proved by reading a metatable
    /// that <c>getmetatable</c> refuses to show, and the setter by the table answering an
    /// absent key afterwards, through a reference taken before the write.
    /// </remarks>
    [Fact]
    public void TheDebugMetatableAccessorsIgnoreAProtectedMetatable()
    {
        Assert.Equal("locked true nil fallback", fixture.Single("""
            local guarded = setmetatable({}, { __metatable = "locked" })

            local before = {}
            debug.setmetatable(before, { __index = function() return "fallback" end })

            print(getmetatable(guarded),
                debug.getmetatable(guarded).__metatable == "locked",
                tostring(debug.getmetatable({})),
                before.anythingAtAll)
            """));

        // Narrower than Lua 5.1's version on purpose: lua_setmetatable on anything but a
        // table or a userdata writes the metatable of that whole type in the VM, so a
        // number here would change every number. A release build checks nothing, so the
        // check is in managed code.
        Assert.Contains("whole type", fixture.Error("debug.setmetatable(5, {})"));
    }

    // ------------------------------------------------------- the dump functions

    /// <summary>
    /// The three dump functions are present and refuse, each naming its own reason rather
    /// than a shared one.
    /// </summary>
    /// <remarks>
    /// Present matters as much as the text: absent, a script calling one dies on "attempt
    /// to call a nil value", which names neither the function nor a reason. The phrases
    /// asserted are the part of each reason that is specific to it.
    /// </remarks>
    [Theory]
    [InlineData("debug.dumpheap()", "command bar")]
    [InlineData("debug.dumpcodesize()", "native code")]
    [InlineData("debug.dumprefs('instances')", "unknown target")]
    public void TheDumpFunctionsRefuseWithTheirOwnReason(string call, string reason)
    {
        Assert.Contains(reason, fixture.Error(call));
    }

    // -------------------------------------------------------- what Luau ships

    /// <summary>
    /// The executor functions are added to Luau's own debug table, not substituted for it.
    /// </summary>
    [Fact]
    public void LuausOwnDebugFunctionsSurvive()
    {
        Assert.Equal("function function function", fixture.Single("""
            print(type(debug.info), type(debug.traceback), type(debug.getupvalues))
            """));
    }
}
