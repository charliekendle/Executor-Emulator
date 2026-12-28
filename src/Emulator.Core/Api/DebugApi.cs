using Emulator.Luau;

namespace Emulator.Core.Api;

/// <summary>
/// The executor half of the <c>debug</c> library: constants, prototypes, stack slots
/// and upvalues.
/// </summary>
/// <remarks>
/// Luau ships <c>debug.info</c> and <c>debug.traceback</c> and nothing else, because
/// everything here reads the parts of a function the sandbox is meant to keep private.
/// They are reachable at all because the VM is linked statically, so the Proto's
/// constant and prototype arrays and another frame's stack slots are addressable — the
/// native accessors are in <c>luauhook.cpp</c> alongside the hooking internals.
///
/// Two deliberate restrictions, both of which keep a mistake a script-level error
/// instead of VM memory corruption:
///
/// * <c>setconstant</c> requires the replacement to have the same type as the constant
///   it replaces. The instruction that reads a slot assumes the type: a string constant
///   reached by NAMECALL or GETTABLEKS, turned into a number, is read as a TString
///   regardless.
/// * every function that reads a prototype refuses a C closure, as sUNC specifies. A C
///   closure has no prototype, so there is nothing to read; its upvalues could be read,
///   but sUNC excludes that and this follows it. <c>getinfo</c> is the exception and is
///   not a contradiction: it reads the call info, which a C closure has, and UNC's page
///   defines what it answers for one.
///
/// The second of those means <c>debug.getupvalues</c> cannot be used to count a
/// <c>newcclosure</c> wrapper's upvalues, which is what <c>NewCClosureHasNoUpvalues</c>
/// does from managed code. That test stays where it is.
/// </remarks>
/// <para>
/// The <em>engine</em> half - the profiler markers and the memory categories, which a
/// real client has and an executor does not add - is in <c>DebugApi.Engine.cs</c>.
/// </para>
public sealed partial class DebugApi : IApiModule
{
    public string Name => "debug";

    public void Install(Lua L, ExecutorContext context)
    {
        // Extends Luau's own debug table rather than replacing it: info and traceback are
        // already there and are the engine's, not the executor's.
        if (L.GetGlobal("debug") != LuaType.Table)
        {
            L.Pop();
            L.CreateTable(0, 10);
        }

        int debugIdx = L.AbsIndex(-1);

        context.Vm.HostFunctionScope = "debug";

        L.SetHostFunction(debugIdx, "getconstant", GetConstant);
        L.SetHostFunction(debugIdx, "getconstants", GetConstants);
        L.SetHostFunction(debugIdx, "setconstant", SetConstant);
        L.SetHostFunction(debugIdx, "getproto", GetProto);
        L.SetHostFunction(debugIdx, "getprotos", GetProtos);
        L.SetHostFunction(debugIdx, "getstack", GetStack);
        L.SetHostFunction(debugIdx, "setstack", SetStack);
        L.SetHostFunction(debugIdx, "getupvalue", GetUpvalue);
        L.SetHostFunction(debugIdx, "getupvalues", GetUpvalues);
        L.SetHostFunction(debugIdx, "setupvalue", SetUpvalue);

        L.SetHostFunction(debugIdx, "getinfo", GetInfo);
        L.SetHostFunction(debugIdx, "getregistry", GetRegistry);
        L.SetHostFunction(debugIdx, "getmetatable", GetMetatable);
        L.SetHostFunction(debugIdx, "setmetatable", SetMetatable);

        // Two names for one predicate because scripts in the wild probe both - the
        // commonest line is `debug.isvalidlevel or debug.validlevel`, which only makes
        // sense if executors disagree about the name. Registered twice rather than
        // assigned twice, so they are two closures: an alias that is literally the same
        // object is detectable, which is the house rule the prelude's aliases follow.
        L.SetHostFunction(debugIdx, "isvalidlevel", IsValidLevel);
        L.SetHostFunction(debugIdx, "validlevel", IsValidLevel);

        InstallEngineHalf(L, context, debugIdx);

        context.Vm.HostFunctionScope = null;

        L.SetGlobal("debug");

    }

    /// <summary>
    /// Resolves argument 1 — a function or a stack level — to a function on the stack.
    /// </summary>
    /// <remarks>
    /// Returns the index of the function, having pushed it when the argument was a
    /// level, or 0 after raising. Level numbering matches <c>getstack</c>: 1 is the
    /// function that called into the debug library.
    /// </remarks>
    private static int ResolveFunction(Lua L, string api, out int raised)
    {
        raised = 0;

        if (L.IsFunction(1))
            return 1;

        if (L.IsNumber(1))
        {
            if (!TryWholeNumber(L, 1, out int level) || level < 0)
            {
                raised = L.RaiseError($"{api}: '{L.CheckNumber(1)}' is not a usable stack level");
                return 0;
            }

            if (!L.PushFunctionAtLevel(level))
            {
                raised = L.RaiseError($"{api}: there is no function at stack level {level}");
                return 0;
            }

            return L.Top;
        }

        raised = L.RaiseError($"{api} expects a function or a stack level as its first argument");
        return 0;
    }

    /// <summary>
    /// Reads an argument that has to be a whole number the VM can actually use.
    /// </summary>
    /// <remarks>
    /// Casting a Luau number straight to int is not enough: Luau numbers are doubles, so
    /// 2^31 and 2^56 cast to int.MinValue and to 0 rather than being rejected, and an
    /// index of 2^56 would quietly become index 0 — reading constant 1 instead of
    /// failing. A level or an index that cannot be represented is a mistake in the
    /// caller, not a lookup that happens to miss, so it raises.
    /// </remarks>
    private static bool TryWholeNumber(Lua L, int arg, out int value)
    {
        value = 0;

        if (!L.IsNumber(arg))
            return false;

        double raw = L.CheckNumber(arg);

        if (double.IsNaN(raw) || raw != Math.Floor(raw) || raw < int.MinValue || raw > int.MaxValue)
            return false;

        value = (int)raw;
        return true;
    }

    /// <summary>Reads a 1-based index argument, which must be a whole number of at least 1.</summary>
    private static bool TryIndex(Lua L, int arg, out int value) =>
        TryWholeNumber(L, arg, out value) && value >= 1;

    /// <summary>Turns a native accessor's refusal into a Luau error that names the reason.</summary>
    private static int Fail(Lua L, string api, DebugResult result, int index) => result switch
    {
        DebugResult.NotAFunction =>
            L.RaiseError($"{api}: the value is not a function"),
        DebugResult.CClosure =>
            L.RaiseError($"{api}: expected a Lua function, got a C closure. A C closure has no " +
                         "prototype, so it has no constants, prototypes or readable upvalues."),
        DebugResult.OutOfRange =>
            L.RaiseError($"{api}: index {index} is out of range"),
        DebugResult.NoLevel =>
            L.RaiseError($"{api}: there is no call frame at that level"),
        DebugResult.OpaqueConstant =>
            L.RaiseError($"{api}: constant {index} is a table template or a nested prototype, " +
                         "which has no value a script can be given"),
        DebugResult.TypeMismatch =>
            L.RaiseError($"{api}: the replacement must have the same type as constant {index}. " +
                         "The instruction that reads a constant slot assumes its type, so changing " +
                         "the type would be a type confusion inside the VM rather than a script error."),
        DebugResult.NoStack =>
            L.RaiseError($"{api}: not enough Luau stack to complete the call"),
        _ => L.RaiseError($"{api}: unexpected result {result}"),
    };

    // ------------------------------------------------------------- constants

    /// <summary><c>debug.getconstant(f | level, index)</c>.</summary>
    /// <remarks>
    /// An out-of-range index returns nil rather than raising, which is what sUNC
    /// documents; a C closure still raises.
    /// </remarks>
    private static int GetConstant(Lua L)
    {
        int funcIdx = ResolveFunction(L, "debug.getconstant", out int raised);
        if (funcIdx == 0)
            return raised;

        if (!TryIndex(L, 2, out int index))
            return L.RaiseError("debug.getconstant: index must be a whole number of at least 1");

        int result = L.PushConstant(funcIdx, index);

        if (result == 1)
            return 1;

        if ((DebugResult)result is DebugResult.OutOfRange or DebugResult.OpaqueConstant)
        {
            L.PushNil();
            return 1;
        }

        return Fail(L, "debug.getconstant", (DebugResult)result, index);
    }

    /// <summary><c>debug.getconstants(f | level)</c>.</summary>
    /// <remarks>
    /// The table has a hole wherever a constant slot holds a table template or a nested
    /// prototype: there is no value for one, and leaving the index absent says so more
    /// honestly than substituting something.
    /// </remarks>
    private static int GetConstants(Lua L)
    {
        int funcIdx = ResolveFunction(L, "debug.getconstants", out int raised);
        if (funcIdx == 0)
            return raised;

        int count = L.ConstantCount(funcIdx);
        if (count < 0)
            return Fail(L, "debug.getconstants", (DebugResult)count, 0);

        L.CreateTable(count, 0);
        int tableIdx = L.AbsIndex(-1);

        for (int i = 1; i <= count; i++)
        {
            int result = L.PushConstant(funcIdx, i);

            if (result == 1)
            {
                L.RawSetI(tableIdx, i);
                continue;
            }

            if ((DebugResult)result == DebugResult.OpaqueConstant)
                continue;

            L.Pop();
            return Fail(L, "debug.getconstants", (DebugResult)result, i);
        }

        return 1;
    }

    /// <summary><c>debug.setconstant(f | level, index, value)</c>. Returns nothing.</summary>
    private static int SetConstant(Lua L)
    {
        // Captured before resolving: a level argument pushes a function and moves the top.
        if (L.TypeOf(3) == LuaType.None)
            return L.RaiseError("debug.setconstant expects a replacement value as its third argument");

        int funcIdx = ResolveFunction(L, "debug.setconstant", out int raised);
        if (funcIdx == 0)
            return raised;

        if (!TryIndex(L, 2, out int index))
            return L.RaiseError("debug.setconstant: index must be a whole number of at least 1");

        DebugResult result = L.SetConstant(funcIdx, index, 3);

        return result == DebugResult.Ok ? 0 : Fail(L, "debug.setconstant", result, index);
    }

    // ------------------------------------------------------------ prototypes

    /// <summary><c>debug.getproto(f | level, index [, activated])</c>.</summary>
    /// <remarks>
    /// Without <c>activated</c> the result is a closure over the prototype with nil
    /// upvalues — a view of the prototype, not a working function, because a prototype's
    /// upvalues are bound only when the enclosing function runs. With it, the result is a
    /// table of the closures actually alive over that prototype, found by walking the
    /// heap.
    /// </remarks>
    private static int GetProto(Lua L)
    {
        int funcIdx = ResolveFunction(L, "debug.getproto", out int raised);
        if (funcIdx == 0)
            return raised;

        if (!TryIndex(L, 2, out int index))
            return L.RaiseError("debug.getproto: index must be a whole number of at least 1");

        bool activated = L.ToBoolean(3);

        int result = activated
            ? L.PushActiveProtos(funcIdx, index)
            : L.PushProto(funcIdx, index);

        return result == 1 ? 1 : Fail(L, "debug.getproto", (DebugResult)result, index);
    }

    /// <summary><c>debug.getprotos(f | level)</c>.</summary>
    private static int GetProtos(Lua L)
    {
        int funcIdx = ResolveFunction(L, "debug.getprotos", out int raised);
        if (funcIdx == 0)
            return raised;

        int count = L.ProtoCount(funcIdx);
        if (count < 0)
            return Fail(L, "debug.getprotos", (DebugResult)count, 0);

        L.CreateTable(count, 0);
        int tableIdx = L.AbsIndex(-1);

        for (int i = 1; i <= count; i++)
        {
            int result = L.PushProto(funcIdx, i);

            if (result != 1)
            {
                L.Pop();
                return Fail(L, "debug.getprotos", (DebugResult)result, i);
            }

            L.RawSetI(tableIdx, i);
        }

        return 1;
    }

    // ----------------------------------------------------------- stack slots

    /// <summary><c>debug.getstack(level [, index])</c>.</summary>
    /// <remarks>
    /// Level 1 is the function that called <c>getstack</c>. Level 0 is this host
    /// function itself, which is a C closure and therefore raises, exactly as sUNC
    /// describes.
    ///
    /// Without an index the whole frame comes back as a list. Slots a frame has not used
    /// are nil, so the list can have holes; that is what the frame actually contains.
    /// </remarks>
    private static int GetStack(Lua L)
    {
        if (!TryWholeNumber(L, 1, out int level) || level < 0)
            return L.RaiseError($"debug.getstack: '{L.CheckNumber(1)}' is not a usable stack level");

        int slots = L.FrameSlotCount(level);
        if (slots < 0)
            return Fail(L, "debug.getstack", (DebugResult)slots, 0);

        if (!L.IsNoneOrNil(2))
        {
            if (!TryIndex(L, 2, out int index))
                return L.RaiseError("debug.getstack: index must be a whole number of at least 1");

            int one = L.PushFrameSlot(level, index);

            return one == 1 ? 1 : Fail(L, "debug.getstack", (DebugResult)one, index);
        }

        L.CreateTable(slots, 0);
        int tableIdx = L.AbsIndex(-1);

        for (int i = 1; i <= slots; i++)
        {
            int result = L.PushFrameSlot(level, i);

            if (result != 1)
            {
                L.Pop();
                return Fail(L, "debug.getstack", (DebugResult)result, i);
            }

            L.RawSetI(tableIdx, i);
        }

        return 1;
    }

    /// <summary><c>debug.setstack(level, index, value)</c>. Returns nothing.</summary>
    private static int SetStack(Lua L)
    {
        if (L.TypeOf(3) == LuaType.None)
            return L.RaiseError("debug.setstack expects a replacement value as its third argument");

        if (!TryWholeNumber(L, 1, out int level) || level < 0)
            return L.RaiseError($"debug.setstack: '{L.CheckNumber(1)}' is not a usable stack level");

        if (!TryIndex(L, 2, out int index))
            return L.RaiseError("debug.setstack: index must be a whole number of at least 1");

        DebugResult result = L.SetFrameSlot(level, index, 3);

        return result == DebugResult.Ok ? 0 : Fail(L, "debug.setstack", result, index);
    }

    // -------------------------------------------------------------- upvalues

    /// <summary><c>debug.getupvalue(f | level, index)</c>.</summary>
    /// <remarks>
    /// An invalid index raises rather than returning nil: sUNC specifies that, and nil is
    /// a value an upvalue can genuinely hold, so returning it would be ambiguous.
    /// </remarks>
    private static int GetUpvalue(Lua L)
    {
        int funcIdx = ResolveFunction(L, "debug.getupvalue", out int raised);
        if (funcIdx == 0)
            return raised;

        if (!TryIndex(L, 2, out int index))
            return L.RaiseError("debug.getupvalue: index must be a whole number of at least 1");

        int count = L.ProtoUpvalueCount(funcIdx);
        if (count < 0)
            return Fail(L, "debug.getupvalue", (DebugResult)count, index);

        if (index < 1 || index > count || !L.PushUpvalue(funcIdx, index))
            return L.RaiseError($"debug.getupvalue: index {index} is not an upvalue of that function");

        return 1;
    }

    /// <summary><c>debug.getupvalues(f | level)</c>. An empty table when there are none.</summary>
    private static int GetUpvalues(Lua L)
    {
        int funcIdx = ResolveFunction(L, "debug.getupvalues", out int raised);
        if (funcIdx == 0)
            return raised;

        int count = L.ProtoUpvalueCount(funcIdx);
        if (count < 0)
            return Fail(L, "debug.getupvalues", (DebugResult)count, 0);

        L.CreateTable(count, 0);
        int tableIdx = L.AbsIndex(-1);

        for (int i = 1; i <= count; i++)
        {
            if (!L.PushUpvalue(funcIdx, i))
            {
                L.Pop();
                return L.RaiseError($"debug.getupvalues: upvalue {i} could not be read");
            }

            L.RawSetI(tableIdx, i);
        }

        return 1;
    }

    /// <summary><c>debug.setupvalue(f | level, index, value)</c>. Returns nothing.</summary>
    private static int SetUpvalue(Lua L)
    {
        if (L.TypeOf(3) == LuaType.None)
            return L.RaiseError("debug.setupvalue expects a replacement value as its third argument");

        int funcIdx = ResolveFunction(L, "debug.setupvalue", out int raised);
        if (funcIdx == 0)
            return raised;

        if (!TryIndex(L, 2, out int index))
            return L.RaiseError("debug.setupvalue: index must be a whole number of at least 1");

        int count = L.ProtoUpvalueCount(funcIdx);
        if (count < 0)
            return Fail(L, "debug.setupvalue", (DebugResult)count, index);

        if (index < 1 || index > count)
            return L.RaiseError($"debug.setupvalue: index {index} is not an upvalue of that function");

        L.PushValue(3);

        if (!L.SetUpvalue(funcIdx, index))
        {
            L.Pop();
            return L.RaiseError($"debug.setupvalue: upvalue {index} could not be written");
        }

        return 0;
    }

    // ------------------------------------------------- the rest of the library

    /// <summary><c>debug.getinfo(f | level)</c>.</summary>
    /// <remarks>
    /// The nine keys are UNC's, which is the only source that defines them: sUNC does not
    /// document <c>getinfo</c> at all, and Roblox's own <c>debug.info</c> returns a tuple
    /// rather than a table. <c>is_vararg</c> is a number there, 1 or 0, not a boolean.
    ///
    /// This is the one function in the file that describes a C closure instead of refusing
    /// one: UNC's page says <c>what</c> is "C" for a C function and that
    /// <c>numparams</c> is always 0 for one, so refusing would contradict the contract. It
    /// can afford to, because it reads the call info rather than a prototype.
    ///
    /// A level and a function are not the same question. For a level the VM has a call
    /// frame, so <c>currentline</c> is the line executing in it; for a function there is
    /// none, and Luau answers with the line the function is defined on. Both are passed
    /// straight through rather than normalised, because that is what Roblox's
    /// <c>debug.info</c> does with the same two argument forms.
    ///
    /// <c>nups</c> for one of this emulator's own host functions is one higher than a
    /// script would expect: every host function is the same native trampoline and carries
    /// the managed function's id as its first Luau upvalue (landmine 24). Nothing can be
    /// done about that without hiding an upvalue the VM really has.
    /// </remarks>
    private static int GetInfo(Lua L)
    {
        int level;
        int funcIdx;

        if (L.IsFunction(1))
        {
            // A negative level is a stack index holding a function. Index 1 sits at the
            // frame's base, so its level is its distance below the top.
            funcIdx = 1;
            level = 1 - 1 - L.Top;
        }
        else if (L.IsNumber(1))
        {
            if (!TryWholeNumber(L, 1, out level) || level < 0)
                return L.RaiseError($"debug.getinfo: '{L.CheckNumber(1)}' is not a usable stack level");

            if (!L.PushFunctionAtLevel(level))
                return L.RaiseError($"debug.getinfo: there is no function at stack level {level}");

            funcIdx = L.Top;
        }
        else
        {
            return L.RaiseError("debug.getinfo expects a function or a stack level as its first argument");
        }

        if (!L.GetInfoEx(level, out LuaFunctionInfo info))
            return L.RaiseError("debug.getinfo: there is no function or call frame to describe");

        L.CreateTable(0, 9);
        int tableIdx = L.AbsIndex(-1);

        L.PushString(info.Source);
        L.RawSetField(tableIdx, "source");

        L.PushString(info.ShortSource);
        L.RawSetField(tableIdx, "short_src");

        L.PushString(info.Name);
        L.RawSetField(tableIdx, "name");

        L.PushString(info.What);
        L.RawSetField(tableIdx, "what");

        L.PushInteger(info.CurrentLine);
        L.RawSetField(tableIdx, "currentline");

        L.PushInteger(info.Upvalues);
        L.RawSetField(tableIdx, "nups");

        L.PushInteger(info.Parameters);
        L.RawSetField(tableIdx, "numparams");

        L.PushInteger(info.IsVararg ? 1 : 0);
        L.RawSetField(tableIdx, "is_vararg");

        L.PushValue(funcIdx);
        L.RawSetField(tableIdx, "func");

        return 1;
    }

    /// <summary><c>debug.getregistry()</c>, the same table the global <c>getreg</c> answers.</summary>
    private static int GetRegistry(Lua L)
    {
        L.PushValue(Lua.RegistryIndex);
        return 1;
    }

    /// <summary><c>debug.getmetatable(value)</c>: the raw metatable, <c>__metatable</c> ignored.</summary>
    /// <remarks>
    /// No documentation names this one, which is why it was first installed on reasoning:
    /// <c>debug.setmetatable</c> is documented, the two come from the same Lua 5.1 surface,
    /// and an absent global is an unnamed refusal. It has since been corroborated - Luraph's
    /// anti-tamper module, written against real executors, expects <c>getmetatable</c> among
    /// the 27 keys it requires a real <c>debug</c> table to yield. <c>docs/fidelity.md</c>
    /// records that measurement and the correction.

    /// </remarks>
    private static int GetMetatable(Lua L)
    {
        if (!L.GetMetatable(1))
            L.PushNil();

        return 1;
    }

    /// <summary><c>debug.setmetatable(t, metatable)</c>. Answers with the table.</summary>
    /// <remarks>
    /// Only a table or a userdata, which is narrower than Lua 5.1's version of this
    /// function and deliberately so. <c>lua_setmetatable</c> on anything else writes the
    /// *type's* shared metatable, so <c>debug.setmetatable(5, mt)</c> would quietly change
    /// every number in the VM - and with no argument at all it would do that to the nil
    /// type, since a release build checks nothing (landmine 14). Fluxus, the only executor
    /// that documents the function, types the first argument as a table.
    /// </remarks>
    private static int SetMetatable(Lua L)
    {
        if (L.TypeOf(1) is not (LuaType.Table or LuaType.Userdata))
        {
            return L.RaiseError(
                $"debug.setmetatable expects a table or a userdata, got {L.TypeName(1)}. Setting the " +
                "metatable of any other value sets it for that whole type in the VM, which is a " +
                "change to every value of it rather than to the one passed.");
        }

        L.CheckTable(2);
        L.PushValue(2);
        L.SetMetatable(1);
        L.PushValue(1);
        return 1;
    }

    /// <summary><c>debug.isvalidlevel(level)</c>, also reachable as <c>validlevel</c>.</summary>
    /// <remarks>
    /// A predicate, so a level that is simply out of range answers false rather than
    /// raising - including a negative one, which would otherwise reach
    /// <c>lua_getinfo</c>'s stack-index form and describe a value on the stack. A level
    /// that is not a number at all is a mistake in the caller and raises.
    ///
    /// Level numbering is the rest of the library's: 1 is the function that called in.
    /// </remarks>
    private static int IsValidLevel(Lua L)
    {
        if (!TryWholeNumber(L, 1, out int level))
        {
            return L.RaiseError(
                "debug.isvalidlevel: the level must be a whole number");
        }

        // Reads the call info and pushes nothing, so there is no stack to unwind here.
        L.PushBoolean(level >= 0 && L.GetInfo(level, out _, out _, out _));
        return 1;
    }
}
