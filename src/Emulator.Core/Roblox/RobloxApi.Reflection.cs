using System.Text.Json;
using Emulator.Core.Api;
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
/// What that database cannot say is which thread identity a member needs. Roblox's own API
/// dump does, and <see cref="ThreadIdentity"/> says what each identity has.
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

    private void InstallReflectionGlobals(Lua L, ExecutorContext context)
    {
        L.SetGlobalHostFunction("gethiddenproperty", GetHiddenProperty);
        L.SetGlobalHostFunction("sethiddenproperty", SetHiddenProperty);
        L.SetGlobalHostFunction("isscriptable", IsScriptable);
        L.SetGlobalHostFunction("setscriptable", SetScriptable);

        L.SetGlobalHostFunction("getthreadidentity", lua =>
        {
            lua.PushInteger(ThreadTagger.IdentityOf(lua));
            return 1;
        });

        L.SetGlobalHostFunction("setthreadidentity", lua =>
        {
            int identity = lua.CheckInteger(1);

            if (!ThreadIdentity.IsKnown(identity))
            {
                return lua.RaiseError(
                    $"setthreadidentity: {identity} is not a thread identity this emulator knows. " +
                    $"Roblox's are {ThreadIdentity.Lowest} to {ThreadIdentity.Highest}, and what a thread " +
                    "could reach at any other is not documented");
            }

            ThreadTagger.SetIdentity(lua, identity);

            if (ThreadIdentity.CapabilitiesOf(identity) != ThreadCapabilities.All)
                _bridge.IdentitiesDiffer = true;

            return 0;
        });
    }

    // -------------------------------------------------- identity enforcement
    //
    // Each of these answers with Roblox's error if the thread's identity is too low, or null
    // if it may go ahead. Which operation is refused was measured, and it is not always the
    // first one: a restricted method can be read and an event indexed, and only the call or
    // the Connect fails.

    private string? ReadRefusal(Lua L, RobloxInstance self, string key) =>
        _bridge.IdentitiesDiffer
        && RobloxReflection.Member(self.ClassName, key) is { Kind: ApiMemberKind.Property } member
            ? Refusal(L, "read", key, member.Security)
            : null;

    private string? WriteRefusal(Lua L, RobloxInstance self, string key)
    {
        if (!_bridge.IdentitiesDiffer)
            return null;

        // These two carry no security level in the dump; the engine checks them by hand.
        if (self.ClassName == "Player" && key is "Name" or "UserId")
        {
            ThreadCapabilities missing = _bridge.Missing(L, ThreadCapabilities.WritePlayer);

            return missing == ThreadCapabilities.None
                ? null
                : ThreadIdentity.Refusal("set", key == "Name" ? "Player's name" : "Player's ID", missing);
        }

        return RobloxReflection.Member(self.ClassName, key) switch
        {
            { Kind: ApiMemberKind.Property } property => Refusal(L, "write", key, property.WriteSecurity),
            { Kind: ApiMemberKind.Callback } callback => Refusal(L, "assign", key, callback.Security),
            _ => null,
        };
    }

    private string? CallRefusal(Lua L, string className, string method) =>
        _bridge.IdentitiesDiffer && RobloxReflection.Member(className, method) is { } member
            ? Refusal(L, "call", method, member.Security)
            : null;

    private string? ConnectRefusal(Lua L, RobloxSignal signal) =>
        Refusal(L, "connect", signal.EventName, signal.Security);

    private string? Refusal(Lua L, string action, string member, string security)
    {
        ThreadCapabilities missing = _bridge.Missing(L, ThreadIdentity.Required(security));
        return missing == ThreadCapabilities.None ? null : ThreadIdentity.Refusal(action, member, missing);
    }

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
        WriteProperty(L, instance, property.CanonicalName, 3);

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

        if (property is null)
            return null;

        if (property.Scriptability is not (Scriptability.ReadWrite or Scriptability.Read)
            && !IsRestrictedWithDefault(self, property))
        {
            return null;
        }

        return PushPropertyValue(L, self, property) is { } failure
            ? L.RaiseError($"{key}: {failure}")
            : 1;
    }

    /// <summary>
    /// Whether a property rbx-dom calls unscriptable is really one that a thread with the right
    /// capability reads, and has a default to read.
    /// </summary>
    /// <remarks>
    /// rbx-dom folds "not bound to Luau" and "needs a higher identity" into one value, and only
    /// the API dump tells them apart: it leaves the first kind out. The thread's identity has
    /// been checked by the time this is asked. One with no recorded default goes on to say it is
    /// not implemented, and so do the two kinds of data whose recorded default is not the value
    /// a script would see: an id of the instance's own, and undecoded bytes.
    /// </remarks>
    private static bool IsRestrictedWithDefault(RobloxInstance self, PropertyDescriptor property) =>
        property is { Scriptability: Scriptability.None, DataType: not ("UniqueId" or "BinaryString") }
        && RobloxReflection.Member(self.ClassName, property.Name)
            is { Kind: ApiMemberKind.Property, Security: not "None" }
        && RobloxReflection.DefaultValue(self.ClassName, property.CanonicalName) is not null;

    private string? PushPropertyValue(Lua L, RobloxInstance instance, PropertyDescriptor property)
    {
        if (PushLayoutProperty(L, instance, property.CanonicalName) || PushSoundProperty(L, instance, property.CanonicalName))
            return null;

        // The value lives under the canonical name whichever alias was asked for.
        if (instance.Properties.TryGetValue(property.CanonicalName, out object? stored))
        {
            _bridge.PushValue(L, stored);
            return null;
        }

        JsonElement? fallback = RobloxReflection.DefaultValue(instance.ClassName, property.CanonicalName);

        if (fallback is null)
        {
            // BasePart.BrickColor is a second view of Color, which is why the database
            // records it as migrating there and gives it no default of its own.
            if (property is { Owner: "BasePart", DataType: "BrickColor" })
                return PushNearestBrickColor(L, instance);

            // Position, Orientation, Rotation and WorldPivot have no recorded default
            // because they do not serialise: a real client keeps one CFrame per part and
            // derives them from it. This used to answer nil and call that honest, which it
            // was not - the answer was in the CFrame the whole time.
            if (IsDerivedFromCFrame(instance, property.CanonicalName))
            {
                return PushDerivedFromCFrame(L, instance, property.CanonicalName)
                    ? null
                    : "the CFrame global has been replaced, so it cannot be derived from the CFrame";
            }

            // Name is the other one with no default, and for it nil really is the honest
            // answer rather than a made-up zero.
            L.PushNil();
            return null;
        }

        return PushEncodedValue(L, fallback.Value, property);
    }

    /// <summary>Pushes the BrickColor closest to a part's current Color.</summary>
    private string? PushNearestBrickColor(Lua L, RobloxInstance part)
    {
        if (!PushConstructor(L, "BrickColor", "new"))
            return "the BrickColor global has been replaced, so it cannot be built from Color";

        PropertyDescriptor color = RobloxReflection.FindProperty(part.ClassName, "Color")!;

        if (PushPropertyValue(L, part, color) is { } failure)
        {
            L.Pop();
            return failure;
        }

        if (L.PCall(1, 1) == LuaStatus.Ok)
            return null;

        string error = L.ToStringValue(-1) ?? "unknown error";
        L.Pop();
        return $"it could not be built from Color: {error}";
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
                // Either "None" or {"Uri": "rbxasset://..."}. Content.fromUri answers
                // Content.none for an empty string.
                if (!PushConstructor(L, "Content", "fromUri"))
                {
                    L.PushNil();
                    return null;
                }

                L.PushString(value.ValueKind == JsonValueKind.Object
                    ? value.GetProperty("Uri").GetString() ?? ""
                    : "");

                if (L.PCall(1, 1) != LuaStatus.Ok)
                {
                    L.Pop();
                    L.PushNil();
                }

                return null;

            case "ContentId" or "NetAssetRef":
                // Both are asset references and both reach Luau as the string a script
                // would assign. Every recorded default of either is the empty string.
                L.PushString(value.GetString() ?? "");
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
                CallConstructor(L, "BrickColor", "new", [value.GetInt64()]);
                return null;

            case "UDim2":
                // [[xScale, xOffset], [yScale, yOffset]], which is the argument order.
                CallConstructor(L, "UDim2", "new", Flatten(value, 4));
                return null;

            case "NumberSequence" or "ColorSequence":
                return PushSequence(L, value, property, entry.Name);

            case "Rect":
                // [[minX, minY], [maxX, maxY]], which is the four-number argument order.
                CallConstructor(L, "Rect", "new", Flatten(value, 4));
                return null;

            case "Vector3int16":
                CallConstructor(L, "Vector3int16", "new", Numbers(value, 3));
                return null;

            case "PhysicalProperties":
                // The one recorded form is the string "Default", which is the database
                // saying no custom properties are set. nil is that, rather than a value
                // this emulator could not convert: the property really is unset, and
                // CustomPhysicalProperties is the one property whose whole purpose is to
                // be absent until something assigns it.
                if (value.ValueKind == JsonValueKind.String && value.GetString() == "Default")
                {
                    L.PushNil();
                    return null;
                }

                return $"the default of '{property.Name}' is a PhysicalProperties in a form " +
                       "this emulator has not seen before, so it is not converted rather than " +
                       "guessed at";

            case "OptionalCFrame":
                // An optional CFrame that is null is a property holding no CFrame, which
                // is exactly what nil means here - the one encoding where nil is the
                // value rather than a failure to produce one. Every recorded default is
                // null; a present one is an ordinary CFrame.
                if (value.ValueKind == JsonValueKind.Null)
                {
                    L.PushNil();
                    return null;
                }

                return PushEncodedValue(
                    L,
                    JsonDocument.Parse($"{{\"CFrame\":{value.GetRawText()}}}").RootElement,
                    property);

            case "Ray":
                return PushRay(L, value, property);

            case "Axes":
                return PushEnumItemSet(L, value, property, "Axes", "Axis");

            case "Faces":
                return PushEnumItemSet(L, value, property, "Faces", "NormalId");

            case "Font":
                return PushFont(L, value, property);

            case "MaterialColors" or "AssetContentMap":
                // These two have no Luau type to be converted into. Roblox reaches the
                // first through Terrain:GetMaterialColor and does not expose the second at
                // all, so there is no value a script could have been handed. Both are
                // Custom or None scriptability, so this message is only ever reached
                // through gethiddenproperty.
                return $"'{property.Name}' holds a {entry.Name}, which Roblox exposes through " +
                       "its own methods rather than as a value type. There is nothing to hand " +
                       "back that a script could use.";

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

            // As for a Float32: infinity, which JSON cannot carry. UISizeConstraint.MaxSize.
            result[index++] = element.ValueKind == JsonValueKind.Null
                ? double.PositiveInfinity
                : element.GetDouble();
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

        if (!PushEnumItemNamed(L, property.DataType, itemName))
        {
            // Both sides read the reflection database now - the enums the emulator
            // installs are a projection of the same file these defaults come from - so a
            // miss here means the installer and the database have gone out of step rather
            // than that the enum is one the emulator never modelled.
            return $"'{property.Name}' defaults to Enum.{property.DataType}.{itemName}, " +
                   $"which was not installed from the reflection database";
        }

        return null;
    }

    /// <summary>
    /// Leaves <c>Enum.&lt;type&gt;.&lt;name&gt;</c> on the stack, or nothing at all.
    /// </summary>
    /// <remarks>
    /// Raw at every step: an enum's table carries an <c>__index</c> that raises on an
    /// unknown member, and calling that from managed code would unwind a Luau error
    /// through this frame. Items are plain fields, so a raw lookup finds all of them and
    /// leaves a miss reportable rather than raised.
    /// </remarks>
    private static bool PushEnumItemNamed(Lua L, string enumType, string itemName)
    {
        if (L.GetGlobal("Enum") != LuaType.Table)
        {
            L.Pop();
            return false;
        }

        if (L.RawGetField(-1, enumType) == LuaType.Nil)
        {
            L.Pop(2);
            return false;
        }

        if (L.RawGetField(-1, itemName) == LuaType.Nil)
        {
            L.Pop(3);
            return false;
        }

        L.Remove(-2); // the enum type table
        L.Remove(-2); // the Enum global
        return true;
    }

    /// <summary>
    /// Builds a Ray from the database's <c>{origin, direction}</c>, whose arguments are
    /// Vector3s rather than numbers.
    /// </summary>
    private static string? PushRay(Lua L, JsonElement encoded, PropertyDescriptor property)
    {
        string failure = $"'{property.Name}' defaults to a Ray this emulator could not build";

        if (!PushConstructor(L, "Ray", "new"))
            return failure;

        CallConstructor(L, "Vector3", "new", Numbers(encoded.GetProperty("origin"), 3));
        CallConstructor(L, "Vector3", "new", Numbers(encoded.GetProperty("direction"), 3));

        if (L.PCall(2, 1) == LuaStatus.Ok)
            return null;

        L.Pop();
        return failure;
    }

    /// <summary>
    /// Builds an Axes or a Faces from the database's array of enum item names.
    /// </summary>
    /// <remarks>
    /// The names are the items' own - <c>["X", "Y", "Z"]</c> for an Axes, the six face
    /// names for a Faces - so they are resolved through the Enum global rather than
    /// mapped here, which keeps the one list of items in the reflection database.
    /// </remarks>
    private static string? PushEnumItemSet(
        Lua L, JsonElement encoded, PropertyDescriptor property, string typeName, string enumType)
    {
        string failure = $"'{property.Name}' defaults to a {typeName} this emulator could not build";

        if (!PushConstructor(L, typeName, "new"))
            return failure;

        int count = 0;

        foreach (JsonElement item in encoded.EnumerateArray())
        {
            string name = item.GetString() ?? "";

            if (!PushEnumItemNamed(L, enumType, name))
            {
                L.Pop(count + 1); // the items pushed so far and the constructor
                return $"'{property.Name}' names Enum.{enumType}.{name}, which was not " +
                       "installed from the reflection database";
            }

            count++;
        }

        if (L.PCall(count, 1) == LuaStatus.Ok)
            return null;

        L.Pop();
        return failure;
    }

    /// <summary>
    /// Builds a Font from the database's family, weight and style.
    /// </summary>
    /// <remarks>
    /// The weight and style are recorded as item <em>names</em>, which is what
    /// <c>Font.new</c> takes - the family is a content string, and the recorded
    /// <c>cachedFaceId</c> is dropped because Roblox's Font exposes no member holding it.
    /// </remarks>
    private static string? PushFont(Lua L, JsonElement encoded, PropertyDescriptor property)
    {
        string failure = $"'{property.Name}' defaults to a Font this emulator could not build";

        if (!PushConstructor(L, "Font", "new"))
            return failure;

        L.PushString(encoded.GetProperty("family").GetString() ?? "");

        string weight = encoded.TryGetProperty("weight", out JsonElement w) ? w.GetString() ?? "Regular" : "Regular";
        string style = encoded.TryGetProperty("style", out JsonElement s) ? s.GetString() ?? "Normal" : "Normal";

        if (!PushEnumItemNamed(L, "FontWeight", weight))
        {
            L.Pop(2);
            return $"'{property.Name}' names Enum.FontWeight.{weight}, which was not installed " +
                   "from the reflection database";
        }

        if (!PushEnumItemNamed(L, "FontStyle", style))
        {
            L.Pop(3);
            return $"'{property.Name}' names Enum.FontStyle.{style}, which was not installed " +
                   "from the reflection database";
        }

        if (L.PCall(3, 1) == LuaStatus.Ok)
            return null;

        L.Pop();
        return failure;
    }

    /// <summary>Calls <c>Global.member(...)</c> with numbers, leaving the result on the stack.</summary>
    /// <summary>
    /// Builds a NumberSequence or a ColorSequence from the database's keypoint list.
    /// </summary>
    /// <remarks>
    /// Unlike the other composites these are variable-length, and their keypoints are
    /// themselves prelude values, so the constructors are called by hand rather than
    /// through <see cref="CallConstructor"/>: a ColorSequenceKeypoint takes a Color3 as
    /// its second argument, not a number.
    /// <para>
    /// A keypoint's envelope is optional in the database and absent throughout the
    /// ColorSequence defaults, which carry none; Roblox's own constructor defaults it to
    /// zero.
    /// </para>
    /// </remarks>
    private static string? PushSequence(
        Lua L, JsonElement encoded, PropertyDescriptor property, string typeName)
    {
        string failure =
            $"'{property.Name}' defaults to a {typeName} this emulator could not build";

        if (!PushConstructor(L, typeName, "new"))
            return failure;

        JsonElement keypoints = encoded.GetProperty("keypoints");

        L.CreateTable(keypoints.GetArrayLength(), 0);
        int array = L.AbsIndex(-1);
        int index = 0;

        foreach (JsonElement keypoint in keypoints.EnumerateArray())
        {
            if (!PushConstructor(L, typeName + "Keypoint", "new"))
            {
                L.Pop(2); // the array and the sequence constructor
                return failure;
            }

            L.PushNumber(keypoint.GetProperty("time").GetDouble());

            int arguments = 2;

            if (keypoint.TryGetProperty("color", out JsonElement colour))
            {
                CallConstructor(L, "Color3", "new", Numbers(colour, 3));
            }
            else
            {
                L.PushNumber(keypoint.GetProperty("value").GetDouble());

                if (keypoint.TryGetProperty("envelope", out JsonElement envelope))
                {
                    L.PushNumber(envelope.GetDouble());
                    arguments = 3;
                }
            }

            if (L.PCall(arguments, 1) != LuaStatus.Ok)
            {
                L.Pop(3); // the error, the array and the sequence constructor
                return failure;
            }

            L.RawSetI(array, ++index);
        }

        if (L.PCall(1, 1) == LuaStatus.Ok)
            return null;

        L.Pop();
        return failure;
    }

    /// <summary>Leaves a prelude constructor on the stack, or nothing if there is none.</summary>
    private static bool PushConstructor(Lua L, string global, string member)
    {
        if (L.GetGlobal(global) != LuaType.Table)
        {
            L.Pop();
            return false;
        }

        if (L.GetField(-1, member) != LuaType.Function)
        {
            L.Pop(2);
            return false;
        }

        L.Remove(-2); // drop the table, leave the function
        return true;
    }

    private static void CallConstructor(Lua L, string global, string member, double[] arguments)
    {
        if (!PushConstructor(L, global, member))
        {
            L.PushNil();
            return;
        }

        foreach (double argument in arguments)
            L.PushNumber(argument);

        if (L.PCall(arguments.Length, 1) != LuaStatus.Ok)
        {
            L.Pop();
            L.PushNil();
        }
    }
}
