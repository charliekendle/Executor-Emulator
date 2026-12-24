using System.Text.Json;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// The reflection globals: <c>gethiddenproperty</c>, <c>sethiddenproperty</c>,
/// <c>isscriptable</c>, <c>setscriptable</c>, and thread identity.
/// </summary>
/// <remarks>
/// Roblox marks some properties as not bound to Luau at all. <c>Fire.Size</c> is
/// readable; the same value under its serialised name <c>size_xml</c> is not, and
/// indexing it from a script fails as if the member did not exist. Reflection reaches
/// those anyway, which is what an executor is expected to offer and what these implement.
///
/// None of it is guessed. <see cref="RobloxReflection"/> carries Roblox's own database —
/// which properties are unscriptable, which are aliases for which, and what each one
/// defaults to — so <c>gethiddenproperty(Instance.new("Fire"), "size_xml")</c> answers
/// <c>5, true</c> because that is what the engine would answer, not because 5 was typed
/// in here.
///
/// The one thing the database cannot support is enforcement. It records scriptability
/// but not Roblox's security levels, so <c>setthreadidentity</c> records an identity
/// rather than gating anything on it, and says so through the emulation notes.
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>
    /// Scriptability overridden by <c>setscriptable</c>, keyed <c>Owner.Property</c>.
    /// </summary>
    /// <remarks>
    /// Keyed by the declaring class rather than by the instance, because that is what the
    /// call actually does: a real executor patches the property descriptor, so making
    /// <c>Fire.size_xml</c> scriptable through one Fire makes it scriptable through every
    /// Fire. Keying it per instance would look tidier and be wrong.
    /// </remarks>
    private readonly Dictionary<string, bool> _scriptableOverrides = new(StringComparer.Ordinal);

    /// <summary>Thread identity, per Luau thread.</summary>
    private readonly Dictionary<IntPtr, int> _threadIdentities = [];

    /// <summary>
    /// What a thread reports before anything sets it.
    /// </summary>
    /// <remarks>
    /// 8 is the identity executors conventionally run at, and the one sUNC's own example
    /// uses as the elevated case. Nothing here enforces it.
    /// </remarks>
    private const int DefaultThreadIdentity = 8;

    private void InstallReflectionGlobals(Lua L, ExecutorContext context)
    {
        L.SetGlobalHostFunction("gethiddenproperty", GetHiddenProperty);
        L.SetGlobalHostFunction("sethiddenproperty", SetHiddenProperty);
        L.SetGlobalHostFunction("isscriptable", IsScriptable);
        L.SetGlobalHostFunction("setscriptable", SetScriptable);

        L.SetGlobalHostFunction("getthreadidentity", lua =>
        {
            lua.PushInteger(ThreadIdentity(lua));
            return 1;
        });

        L.SetGlobalHostFunction("setthreadidentity", lua =>
        {
            int identity = lua.CheckInteger(1);
            _threadIdentities[lua.State] = identity;

            // Said once per run rather than silently: in Roblox the identity decides what
            // a thread may touch, and here it decides nothing. A script that lowers its
            // identity expecting to lose access keeps it.
            context.NoteApproximated(
                "setthreadidentity",
                "the identity is recorded and reported back, but nothing is gated on it: " +
                "the emulator has no security context to enforce, and the reflection " +
                "database it uses does not carry Roblox's security levels.");

            return 0;
        });
    }

    private int ThreadIdentity(Lua L) =>
        _threadIdentities.TryGetValue(L.State, out int identity) ? identity : DefaultThreadIdentity;

    /// <summary>
    /// Resolves argument 1 and 2 to an instance and a property descriptor.
    /// </summary>
    /// <remarks>
    /// Null when the class has no such property, which the callers report differently:
    /// <c>isscriptable</c> answers nil, the others raise.
    /// </remarks>
    private PropertyDescriptor? Describe(Lua L, out RobloxInstance instance, out string propertyName)
    {
        instance = _bridge.CheckInstance(L, 1);
        propertyName = L.CheckString(2);

        return RobloxReflection.FindProperty(instance.ClassName, propertyName);
    }

    /// <summary>Whether this property is reachable by ordinary indexing right now.</summary>
    private bool EffectivelyScriptable(PropertyDescriptor property) =>
        _scriptableOverrides.TryGetValue($"{property.Owner}.{property.Name}", out bool overridden)
            ? overridden
            : !property.IsHidden;

    /// <summary>
    /// <c>gethiddenproperty(object, property)</c> -> value, wasHidden.
    /// </summary>
    private int GetHiddenProperty(Lua L)
    {
        PropertyDescriptor? property = Describe(L, out RobloxInstance instance, out string propertyName);

        if (property is null)
        {
            return L.RaiseError(
                $"gethiddenproperty: '{propertyName}' is not a property of {instance.ClassName}");
        }

        if (PushPropertyValue(L, instance, property) is { } failure)
            return L.RaiseError($"gethiddenproperty: {failure}");

        // The second result is the property's own hiddenness, not whether setscriptable
        // has since exposed it: the question is whether reflection was needed to read it.
        L.PushBoolean(property.IsHidden);
        return 2;
    }

    /// <summary>
    /// <c>sethiddenproperty(object, property, value)</c> -> wasHidden.
    /// </summary>
    /// <remarks>
    /// The write happens either way; the boolean only reports whether the property was
    /// one that needed reflection.
    /// </remarks>
    private int SetHiddenProperty(Lua L)
    {
        PropertyDescriptor? property = Describe(L, out RobloxInstance instance, out string propertyName);

        if (property is null)
        {
            return L.RaiseError(
                $"sethiddenproperty: '{propertyName}' is not a property of {instance.ClassName}");
        }

        if (L.TypeOf(3) == LuaType.None)
            return L.RaiseError("sethiddenproperty expects a value as its third argument");

        // Stored under the canonical name, so a write through size_xml is visible as Size
        // and the other way round - which is the whole point of an alias.
        instance.Properties[property.CanonicalName] = _bridge.CaptureValue(L, 3);

        L.PushBoolean(property.IsHidden);
        return 1;
    }

    /// <summary>
    /// <c>isscriptable(object, property)</c> -> boolean, or nil when there is no such property.
    /// </summary>
    private int IsScriptable(Lua L)
    {
        PropertyDescriptor? property = Describe(L, out _, out _);

        if (property is null)
        {
            L.PushNil();
            return 1;
        }

        L.PushBoolean(EffectivelyScriptable(property));
        return 1;
    }

    /// <summary>
    /// <c>setscriptable(object, property, state)</c> -> the previous state, or nil.
    /// </summary>
    /// <remarks>
    /// sUNC documents the argument order and the effect but not the return value. The
    /// previous state is what the implementations in the wild return and the only answer
    /// that carries information the caller cannot already get, so that is what this gives.
    /// </remarks>
    private int SetScriptable(Lua L)
    {
        PropertyDescriptor? property = Describe(L, out _, out _);

        if (property is null)
        {
            L.PushNil();
            return 1;
        }

        if (!L.IsBoolean(3))
            return L.RaiseError("setscriptable expects a boolean as its third argument");

        bool previous = EffectivelyScriptable(property);
        _scriptableOverrides[$"{property.Owner}.{property.Name}"] = L.ToBoolean(3);

        L.PushBoolean(previous);
        return 1;
    }

    /// <summary>
    /// Applies a <c>setscriptable</c> override to an ordinary property read, or returns
    /// null to let normal resolution continue.
    /// </summary>
    /// <remarks>
    /// Only properties <c>setscriptable</c> has actually been called on are consulted
    /// here. Every other property is answered by <see cref="DatabaseDefault"/>, at the far
    /// end of member resolution. An overridden property therefore never reaches that
    /// fallback, which is why the fallback does not consult the override map itself.
    /// </remarks>
    private int? ScriptableOverride(Lua L, RobloxInstance self, string key)
    {
        if (_scriptableOverrides.Count == 0)
            return null;

        PropertyDescriptor? property = RobloxReflection.FindProperty(self.ClassName, key);

        if (property is null ||
            !_scriptableOverrides.TryGetValue($"{property.Owner}.{property.Name}", out bool scriptable))
        {
            return null;
        }

        if (!scriptable)
        {
            // Roblox reports an unscriptable property as a missing member, so a property
            // hidden by setscriptable has to fail the same way a never-scriptable one does.
            return L.RaiseError($"{key} is not a valid member of {self.ClassName} \"{self.Name}\"");
        }

        return PushPropertyValue(L, self, property) is { } failure
            ? L.RaiseError($"{key}: {failure}")
            : 1;
    }

    /// <summary>
    /// Pushes a property's current value: what the instance holds, or Roblox's default.
    /// </summary>
    /// <summary>
    /// Answers an ordinary property read from the reflection database, or returns null to
    /// let member resolution carry on to its error.
    /// </summary>
    /// <remarks>
    /// This is what makes <c>Instance.new("Part").Transparency</c> return 0 instead of
    /// raising, and the same for the other 9,145 defaults Roblox records.
    /// <para>
    /// Three things about where and how it runs, each load-bearing:
    /// </para>
    /// <para>
    /// It runs <b>last</b>, after stored properties, signals and children. Roblox resolves
    /// a property before a same-named child, so strictly this is in the wrong place - but
    /// running last means it can only ever turn an error into a value, never shadow
    /// something that already resolved. Across 4,368 property descriptors that is the
    /// difference between a change with a blast radius and one without, and the case it
    /// gets wrong needs a class with both a property and a child of one name.
    /// </para>
    /// <para>
    /// It answers <b>only <c>ReadWrite</c> and <c>Read</c></b> properties. A
    /// <c>Scriptability.None</c> or <c>Write</c> property is precisely what
    /// <c>gethiddenproperty</c> exists to reach, so answering it here would make the
    /// reflection globals pointless and <c>isscriptable</c> a lie. <c>Custom</c> is
    /// excluded too: it means reachable indirectly, like <c>Tags</c> through
    /// CollectionService, which is not ordinary indexing either.
    /// </para>
    /// <para>
    /// A property whose default the emulator cannot convert <b>raises</b>, naming the
    /// property, rather than falling through to "not a valid member". The property does
    /// exist; claiming otherwise would send whoever is reading to look for a typo.
    /// </para>
    /// </remarks>
    private int? DatabaseDefault(Lua L, RobloxInstance self, string key)
    {
        PropertyDescriptor? property = RobloxReflection.FindProperty(self.ClassName, key);

        if (property is null || property.Scriptability is not (Scriptability.ReadWrite or Scriptability.Read))
            return null;

        return PushPropertyValue(L, self, property) is { } failure
            ? L.RaiseError($"{key}: {failure}")
            : 1;
    }

    private string? PushPropertyValue(Lua L, RobloxInstance instance, PropertyDescriptor property)
    {
        // The value lives under the canonical name whichever alias was asked for.
        if (instance.Properties.TryGetValue(property.CanonicalName, out object? stored))
        {
            _bridge.PushValue(L, stored);
            return null;
        }

        JsonElement? fallback = RobloxReflection.DefaultValue(instance.ClassName, property.CanonicalName);

        if (fallback is null)
        {
            // Some canonical properties genuinely have no recorded default - Name and
            // Position among them, because Studio does not serialise them from a bare
            // instance. nil is the honest answer rather than a made-up zero.
            L.PushNil();
            return null;
        }

        return PushEncodedValue(L, fallback.Value, property);
    }

    /// <summary>
    /// Pushes a value in the reflection database's encoding, such as
    /// <c>{"Float32": 5.0}</c> or <c>{"Vector3": [4, 1.2, 2]}</c>.
    /// </summary>
    /// <remarks>
    /// The composite types are built by calling the Luau constructors from
    /// <c>Prelude.luau</c>, so a Vector3 out of here is the same kind of value as one a
    /// script makes itself. A type with no conversion raises naming itself, rather than
    /// returning something of the wrong shape that fails further away.
    /// </remarks>
    private static string? PushEncodedValue(Lua L, JsonElement encoded, PropertyDescriptor property)
    {
        JsonProperty entry = encoded.EnumerateObject().First();
        JsonElement value = entry.Value;

        switch (entry.Name)
        {
            case "Bool":
                L.PushBoolean(value.GetBoolean());
                return null;

            case "Float32" or "Float64":
                // Float32 can be null where the real default is infinity, which JSON
                // cannot carry.
                if (value.ValueKind == JsonValueKind.Null)
                    L.PushNumber(double.PositiveInfinity);
                else
                    L.PushNumber(value.GetDouble());
                return null;

            case "Int32" or "Int64":
                L.PushNumber(value.GetInt64());
                return null;

            case "String" or "BinaryString" or "UniqueId":
                L.PushString(value.GetString() ?? "");
                return null;

            case "Content":
                // Either "None" or {"Uri": "rbxasset://..."}.
                L.PushString(value.ValueKind == JsonValueKind.Object
                    ? value.GetProperty("Uri").GetString() ?? ""
                    : "");
                return null;

            case "Enum":
                return PushEnumItem(L, property, value.GetInt64());

            case "Vector3":
                CallConstructor(L, "Vector3", "new", Numbers(value, 3));
                return null;

            case "Vector2":
                CallConstructor(L, "Vector2", "new", Numbers(value, 2));
                return null;

            case "Color3":
                CallConstructor(L, "Color3", "new", Numbers(value, 3));
                return null;

            case "Color3uint8":
                CallConstructor(L, "Color3", "fromRGB", Numbers(value, 3));
                return null;

            case "UDim":
                CallConstructor(L, "UDim", "new", Numbers(value, 2));
                return null;

            case "NumberRange":
                CallConstructor(L, "NumberRange", "new", Numbers(value, 2));
                return null;

            case "BrickColor":
                L.PushNumber(value.GetInt64());
                return null;

            case "UDim2":
                // [[xScale, xOffset], [yScale, yOffset]], which is the argument order.
                CallConstructor(L, "UDim2", "new", Flatten(value, 4));
                return null;

            case "CFrame":
            {
                // position, then orientation as three rows. Roblox's 12-argument
                // CFrame.new takes the rotation row-major in exactly that order, and
                // rbx-dom stores the basis vectors as the matrix's columns just as Roblox
                // does, so this needs no transpose. Checked against the one asymmetric
                // default in the file - Camera.CFrame, the Studio camera at (0, 20, 20)
                // looking at the origin - where column 1 is the up vector and the negated
                // column 2 is the look direction, which is what came out.
                double[] components = new double[12];
                Numbers(value.GetProperty("position"), 3).CopyTo(components, 0);
                Flatten(value.GetProperty("orientation"), 9).CopyTo(components, 3);

                CallConstructor(L, "CFrame", "new", components);
                return null;
            }

            default:
                // Deliberately a failure. A CFrame or a NumberSequence returned as nil
                // would read as "the property is unset", which is a different and wrong
                // answer.
                return $"the default of '{property.Name}' is a {entry.Name}, which this " +
                       "emulator cannot yet turn into a Luau value. Assign the property " +
                       "first and it will read back what you assigned.";
        }
    }

    /// <summary>
    /// Reads a nested array of numbers in row order, such as a CFrame's three orientation
    /// rows or a UDim2's two scale/offset pairs.
    /// </summary>
    private static double[] Flatten(JsonElement array, int count)
    {
        var result = new double[count];
        int index = 0;

        foreach (JsonElement row in array.EnumerateArray())
        {
            foreach (JsonElement element in row.EnumerateArray())
            {
                if (index == count)
                    return result;

                result[index++] = element.GetDouble();
            }
        }

        return result;
    }

    private static double[] Numbers(JsonElement array, int count)
    {
        var result = new double[count];
        int index = 0;

        foreach (JsonElement element in array.EnumerateArray())
        {
            if (index == count)
                break;

            result[index++] = element.GetDouble();
        }

        return result;
    }

    /// <summary>
    /// Pushes the <c>EnumItem</c> a recorded enum default refers to.
    /// </summary>
    /// <remarks>
    /// Resolved by name, never by number. The database records Roblox's own numeric
    /// values, while the emulator numbers its enum items positionally, so carrying the
    /// number across would hand back the wrong item. Going via the name is correct in
    /// both directions.
    /// </remarks>
    private static string? PushEnumItem(Lua L, PropertyDescriptor property, long value)
    {
        string? itemName = RobloxReflection.EnumItemName(property.DataType, value);

        if (itemName is null)
            return $"'{property.Name}' defaults to {property.DataType} value {value}, which is not an item of that enum";

        if (L.GetGlobal("Enum") != LuaType.Table)
        {
            L.Pop();
            return "the Enum global is missing";
        }

        if (L.GetField(-1, property.DataType) == LuaType.Nil)
        {
            L.Pop(2);

            // The emulator models a few dozen of Roblox's several hundred enums. Saying
            // which one is missing is more use than a number pretending to be an EnumItem.
            return $"'{property.Name}' defaults to Enum.{property.DataType}.{itemName}, " +
                   $"and this emulator does not model the {property.DataType} enum";
        }

        if (L.GetField(-1, itemName) == LuaType.Nil)
        {
            L.Pop(3);
            return $"Enum.{property.DataType} has no item named '{itemName}'";
        }

        L.Remove(-2); // the enum type table
        L.Remove(-2); // the Enum global
        return null;
    }

    /// <summary>Calls <c>Global.member(...)</c> with numbers, leaving the result on the stack.</summary>
    private static void CallConstructor(Lua L, string global, string member, double[] arguments)
    {
        if (L.GetGlobal(global) != LuaType.Table)
        {
            L.Pop();
            L.PushNil();
            return;
        }

        if (L.GetField(-1, member) != LuaType.Function)
        {
            L.Pop(2);
            L.PushNil();
            return;
        }

        L.Remove(-2); // drop the table, leave the function

        foreach (double argument in arguments)
            L.PushNumber(argument);

        if (L.PCall(arguments.Length, 1) != LuaStatus.Ok)
        {
            L.Pop();
            L.PushNil();
        }
    }
}
