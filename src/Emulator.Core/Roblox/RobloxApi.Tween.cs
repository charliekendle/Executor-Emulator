using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// TweenService: <c>Create</c>, <c>GetValue</c>, and the Tween objects they produce.
/// </summary>
/// <remarks>
/// A tween is time-based, and this emulator has no frame loop - there is nothing that
/// ticks on its own. Tweens are therefore advanced from the two places where the emulator
/// is already letting time pass: the pump that runs after the main chunk returns, and the
/// slices <c>task.wait</c> sleeps in. Both call
/// <see cref="ExecutorContext.StepTime"/>, which lands in <see cref="StepTweens"/>.
/// <para>
/// The consequence worth knowing: a script that plays a tween and then busy-loops without
/// waiting will not see it advance, because nothing hands control back. A script that
/// waits - which is what a script watching a tween does - sees it advance in real time.
/// </para>
/// <para>
/// Interpolation is componentwise over the value's components, which is exactly right for
/// Vector2, Vector3, Color3, UDim and UDim2 and plain numbers. CFrame is the exception
/// and goes through the prelude's own <c>CFrame:Lerp</c>, so that a tweened CFrame and a
/// hand-written <c>a:Lerp(b, t)</c> cannot disagree. A property whose type cannot be
/// interpolated raises at <c>Create</c>, naming the property and the type.
/// </para>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>One property a tween is driving, with its goal and its captured start.</summary>
    /// <remarks>
    /// <c>TypeName</c> is null for a plain number. The start is captured at
    /// <c>Play</c> rather than at <c>Create</c>, because Roblox replays a cancelled tween
    /// from wherever the property is now.
    /// </remarks>
    private sealed class TweenTarget(string name, string? typeName, double[] goal)
    {
        public string Name { get; } = name;

        public string? TypeName { get; } = typeName;

        public double[] Goal { get; } = goal;

        public double[]? Start { get; set; }

        /// <summary>
        /// For a goal of a type Roblox lists as tweenable but that has no midpoint - a
        /// boolean or an EnumItem - the value itself. Null for everything else, and its
        /// presence is what marks a target as snapped rather than interpolated.
        /// </summary>
        public object? SnapGoal { get; init; }

        /// <summary>The snapped property's value when the tween was played.</summary>
        public object? SnapStart { get; set; }

        /// <summary>
        /// What the snap last wrote, so a pass that sits at an end for many frames writes
        /// once. Comparing against the stored property would not do: a script's own
        /// EnumItem is kept as a Luau reference and would never compare equal to this.
        /// </summary>
        public object? SnapWritten { get; set; }
    }

    private sealed class EmulatedTween(
        RobloxInstance tween,
        RobloxInstance target,
        List<TweenTarget> targets,
        double time,
        string style,
        string direction,
        double repeatCount,
        bool reverses,
        double delayTime)
    {
        public RobloxInstance Tween { get; } = tween;

        public RobloxInstance Target { get; } = target;

        public List<TweenTarget> Targets { get; } = targets;

        public double Time { get; } = time;

        public string Style { get; } = style;

        public string Direction { get; } = direction;

        public double RepeatCount { get; } = repeatCount;

        public bool Reverses { get; } = reverses;

        public double DelayTime { get; } = delayTime;

        /// <summary>One of the Enum.PlaybackState item names.</summary>
        public string State { get; set; } = "Begin";

        public double Elapsed { get; set; }

        public double DelayRemaining { get; set; }

        public double LastStep { get; set; }

        public bool IsRunning => State is "Playing" or "Delayed";

        /// <summary>The length of one pass, which a reversing tween does twice.</summary>
        public double CycleLength => Reverses ? Time * 2 : Time;

        /// <summary>Null when the tween repeats forever.</summary>
        public double? TotalLength =>
            RepeatCount < 0 ? null : CycleLength * (RepeatCount + 1);
    }

    /// <summary>
    /// The tweens that are playing, delayed or paused - not every tween ever created.
    /// </summary>
    /// <remarks>
    /// A script can create tweens in a loop, and stepping is on the hot path of every
    /// wait slice, so the stepper must not walk a list that only grows. A tween leaves
    /// this list when it completes or is cancelled and rejoins it when it is played
    /// again; nothing else holds it, so its state lives on the object its own methods
    /// close over.
    /// </remarks>
    private readonly List<EmulatedTween> _running = [];

    private void ConfigureTweenService(RobloxInstance tweenService)
    {
        CustomMethod(tweenService, "Create", lua => CreateTween(lua));

        CustomMethod(tweenService, "GetValue", lua =>
        {
            double alpha = lua.CheckNumber(2);
            string style = EnumItemNameArgument(lua, 3, "EasingStyle");
            string direction = EnumItemNameArgument(lua, 4, "EasingDirection");

            if (TweenEasing.IsUnsupportedStyle(style))
            {
                return lua.RaiseError(
                    $"TweenService:GetValue: Enum.EasingStyle.{style} is not defined by alpha " +
                    "alone and Roblox raises for it here too");
            }

            if (!TweenEasing.IsKnownStyle(style))
                return lua.RaiseError($"TweenService:GetValue: no easing style named '{style}'");

            if (!TweenEasing.IsKnownDirection(direction))
                return lua.RaiseError($"TweenService:GetValue: no easing direction named '{direction}'");

            lua.PushNumber(TweenEasing.Evaluate(alpha, style, direction));
            return 1;
        });
    }

    /// <summary>
    /// Reads an EnumItem argument as its item name, accepting the string too.
    /// </summary>
    /// <remarks>
    /// Raw reads: an EnumItem is a table whose Name is a plain field, and its metatable's
    /// <c>__index</c> raises, which must not be called from a managed frame.
    /// </remarks>
    private static string EnumItemNameArgument(Lua L, int index, string expected)
    {
        if (L.IsTable(index))
        {
            L.RawGetField(index, "Name");
            string? name = L.ToStringValue(-1);
            L.Pop();

            if (name is not null)
                return name;
        }

        if (L.IsString(index))
            return L.ToStringValue(index)!;

        throw new InvalidOperationException($"expected an Enum.{expected} item");
    }

    private int CreateTween(Lua L)
    {
        RobloxInstance target = _bridge.CheckInstance(L, 2);

        if (!L.IsTable(3))
            return L.RaiseError("TweenService:Create expects a TweenInfo as its second argument");

        if (!L.IsTable(4))
            return L.RaiseError("TweenService:Create expects a table of properties as its third argument");

        double time = RawNumberField(L, 3, "Time", 1);
        double repeatCount = RawNumberField(L, 3, "RepeatCount", 0);
        double delayTime = RawNumberField(L, 3, "DelayTime", 0);
        bool reverses = RawBooleanField(L, 3, "Reverses");

        string style = RawEnumNameField(L, 3, "EasingStyle", "Quad");
        string direction = RawEnumNameField(L, 3, "EasingDirection", "Out");

        if (TweenEasing.IsUnsupportedStyle(style) || !TweenEasing.IsKnownStyle(style))
            return L.RaiseError($"TweenService:Create: unsupported easing style '{style}'");

        if (!TweenEasing.IsKnownDirection(direction))
            return L.RaiseError($"TweenService:Create: no easing direction named '{direction}'");

        var targets = new List<TweenTarget>();
        int propertyTable = L.AbsIndex(4);

        L.PushNil();
        while (L.Next(propertyTable))
        {
            // key at -2, value at -1.
            string? name = L.TypeOf(-2) == LuaType.String ? L.ToStringValue(-2) : null;

            if (name is null)
            {
                L.Pop(2);
                return L.RaiseError("TweenService:Create: the property table's keys must be strings");
            }

            if (L.TypeOf(-1) == LuaType.Number)
            {
                targets.Add(new TweenTarget(name, null, [L.ToNumber(-1)]));
            }
            else if (L.TypeOf(-1) == LuaType.Boolean)
            {
                targets.Add(new TweenTarget(name, null, []) { SnapGoal = L.ToBoolean(-1) });
            }
            else if (ReadEnumItem(L, -1) is ({ } enumType, { } itemName))
            {
                targets.Add(new TweenTarget(name, null, [])
                {
                    SnapGoal = new RobloxEnumValue(enumType, itemName),
                });
            }
            else if (_bridge.ReadValueAt(L, -1) is { } value)
            {
                targets.Add(new TweenTarget(name, value.TypeName, [.. value.Components]));
            }
            else
            {
                string type = L.TypeName(-1);
                L.Pop(2);

                // Roblox does not document what Create rejects. This emulator will not
                // hand back a tween that silently drives nothing.
                // Rect and Vector2int16 are on Roblox's tweenable list and are not here;
                // that gap is in docs/fidelity.md rather than hidden behind "cannot".
                return L.RaiseError(
                    $"TweenService:Create: '{name}' is a {type}, which this emulator cannot " +
                    "interpolate. Numbers, booleans, EnumItems, Vector2, Vector3, Color3, " +
                    "UDim, UDim2 and CFrame work.");
            }

            L.Pop();
        }

        if (targets.Count == 0)
            return L.RaiseError("TweenService:Create: the property table is empty");

        var tweenInstance = new RobloxInstance("Tween");
        var tween = new EmulatedTween(
            tweenInstance, target, targets, time, style, direction, repeatCount, reverses, delayTime);

        tweenInstance.Properties["Instance"] = target;

        // The TweenInfo is kept as the value the caller passed, so tween.TweenInfo is the
        // same table rather than a reconstruction of it.
        _bridge.StoreValue(L, tweenInstance.Properties, "TweenInfo", 3);

        tweenInstance.GetOrCreateSignal("Completed");

        DynamicProperty(tweenInstance, "PlaybackState", lua =>
        {
            PushEnumItem(lua, "PlaybackState", tween.State);
            return 1;
        });

        CustomMethod(tweenInstance, "Play", lua =>
        {
            string? failure = PlayTween(lua, tween);
            return failure is null ? 0 : lua.RaiseError($"Tween:Play: {failure}");
        });

        CustomMethod(tweenInstance, "Pause", _ =>
        {
            // Roblox: only a playing tween pauses; one that is delayed or finished does
            // not, and plays out as it was.
            if (tween.State == "Playing")
                tween.State = "Paused";

            return 0;
        });

        CustomMethod(tweenInstance, "Cancel", _ =>
        {
            CancelTween(tween);
            return 0;
        });

        _bridge.PushInstance(L, tweenInstance);
        return 1;
    }

    private string? PlayTween(Lua L, EmulatedTween tween)
    {
        if (tween.IsRunning)
            return null; // Roblox: no effect while it is already playing.

        if (tween.State != "Paused")
        {
            // Begin, Completed and Cancelled all start a fresh pass, from wherever the
            // properties are now - Roblox does not rewind them.
            tween.Elapsed = 0;

            foreach (TweenTarget target in tween.Targets)
            {
                if (target.SnapGoal is not null)
                {
                    // Kept so a reversing tween can put it back. Unlike a number there is
                    // nothing to interpolate from, so a property with no value yet is not
                    // an error here - the snap simply has nowhere to return to.
                    target.SnapStart = ReadCurrentSnapValue(L, tween.Target, target);
                    target.SnapWritten = null;
                    continue;
                }

                double[]? start = ReadCurrentValue(L, tween.Target, target);

                if (start is null)
                {
                    return $"'{target.Name}' has no value on {tween.Target.ClassName} to " +
                           "tween from; assign it first";
                }

                if (start.Length != target.Goal.Length)
                {
                    return $"'{target.Name}' is a {DescribeTarget(target)} now but the goal " +
                           "has a different shape";
                }

                target.Start = start;
            }
        }

        // Roblox cancels a tween that another tween takes over a property from.
        CancelConflictingTweens(tween);

        tween.DelayRemaining = tween.State == "Paused" ? 0 : tween.DelayTime;
        tween.State = tween.DelayRemaining > 0 ? "Delayed" : "Playing";
        tween.LastStep = Lua.Clock();

        if (!_running.Contains(tween))
            _running.Add(tween);

        return null;
    }

    private static string DescribeTarget(TweenTarget target) => target.TypeName ?? "number";

    private void CancelConflictingTweens(EmulatedTween playing)
    {
        foreach (EmulatedTween other in _running.ToArray())
        {
            if (ReferenceEquals(other, playing) || !other.IsRunning)
                continue;

            if (!ReferenceEquals(other.Target, playing.Target))
                continue;

            bool shares = other.Targets.Any(a =>
                playing.Targets.Any(b => string.Equals(a.Name, b.Name, StringComparison.Ordinal)));

            if (shares)
                CancelTween(other);
        }
    }

    private void CancelTween(EmulatedTween tween)
    {
        // Roblox leaves the properties where they are and reports Cancelled through
        // Completed, which is the only way a script watching it finds out.
        bool wasRunning = tween.IsRunning || tween.State == "Paused";

        tween.Elapsed = 0;
        tween.DelayRemaining = 0;
        tween.State = "Cancelled";
        _running.Remove(tween);

        if (wasRunning)
            QueueCompleted(tween, "Cancelled");
    }

    private void QueueCompleted(EmulatedTween tween, string state)
    {
        if (!tween.Tween.Signals.TryGetValue("Completed", out RobloxSignal? completed))
            return;

        completed.Queue(new RobloxEnumValue("PlaybackState", state));
        _bridge.MarkDirty(completed);
    }

    /// <summary>
    /// Advances every running tween to the current clock. Returns true while any is still
    /// running, so the caller knows not to stop pumping yet.
    /// </summary>
    private bool StepTweens(Lua L)
    {
        if (_running.Count == 0)
            return false;

        double now = Lua.Clock();
        bool running = false;

        foreach (EmulatedTween tween in _running.ToArray())
        {
            // Paused tweens stay in the list, holding their progress, and are skipped.
            if (!tween.IsRunning)
                continue;

            if (tween.Target.IsDestroyed)
            {
                // Roblox does not document what becomes of a tween whose instance is
                // destroyed. Driving properties on a destroyed instance is the one answer
                // that is certainly wrong, so it stops, reported as cancelled.
                CancelTween(tween);
                continue;
            }

            double delta = Math.Max(0, now - tween.LastStep);
            tween.LastStep = now;

            if (tween.State == "Delayed")
            {
                tween.DelayRemaining -= delta;

                if (tween.DelayRemaining > 0)
                {
                    running = true;
                    continue;
                }

                // Carry the overshoot into the tween itself rather than losing it.
                delta = -tween.DelayRemaining;
                tween.DelayRemaining = 0;
                tween.State = "Playing";
            }

            tween.Elapsed += delta;

            bool finished = tween.Time <= 0 ||
                (tween.TotalLength is { } total && tween.Elapsed >= total);

            double progress = finished ? FinalProgress(tween) : ProgressAt(tween);

            ApplyTween(L, tween, progress);

            if (finished)
            {
                tween.State = "Completed";
                _running.Remove(tween);
                QueueCompleted(tween, "Completed");
            }
            else
            {
                running = true;
            }
        }

        return running;
    }

    /// <summary>Where in its pass a tween is, as 0..1 before easing.</summary>
    private static double ProgressAt(EmulatedTween tween)
    {
        double position = tween.Elapsed % tween.CycleLength;

        // The second half of a reversing cycle runs the same pass backwards.
        return tween.Reverses && position > tween.Time
            ? (tween.CycleLength - position) / tween.Time
            : position / tween.Time;
    }

    /// <summary>
    /// A reversing tween ends where it started; every other one ends at its goal.
    /// </summary>
    private static double FinalProgress(EmulatedTween tween) => tween.Reverses ? 0 : 1;

    private void ApplyTween(Lua L, EmulatedTween tween, double progress)
    {
        double eased = TweenEasing.Evaluate(progress, tween.Style, tween.Direction);

        foreach (TweenTarget target in tween.Targets)
        {
            if (target.SnapGoal is not null)
            {
                SnapTween(L, tween.Target, target, progress);
                continue;
            }

            if (target.Start is not { } start)
                continue;

            var components = new double[start.Length];

            for (int i = 0; i < components.Length; i++)
                components[i] = start[i] + ((target.Goal[i] - start[i]) * eased);

            // Offsets are whole pixels and the constructors truncate, so a curve that ends
            // a rounding error short of 1 would finish one pixel short of its goal. Rounded
            // as UDim2:Lerp rounds.
            if (target.TypeName is "UDim" or "UDim2")
            {
                for (int i = 1; i < components.Length; i += 2)
                    components[i] = Math.Floor(components[i] + 0.5);
            }

            WriteTweenedValue(L, tween.Target, target, components, eased);
        }
    }

    /// <summary>
    /// Puts a snapped goal in place at the ends of a pass and leaves it alone in between.
    /// </summary>
    /// <remarks>
    /// Roblox lists boolean and EnumItem among the tweenable types and says nothing at all
    /// about when they change, so this is a decision rather than a quoted rule: the
    /// property holds the goal exactly while the tween is at its goal, and the value it
    /// started from while the tween is back at its start, which is what lets a reversing
    /// tween put it back. Anything in between would be a guess at a midpoint these types do
    /// not have, and would leave a cancelled tween having set a value at a moment the
    /// script cannot predict.
    /// <para>
    /// Raw progress, not the eased curve: Back and Elastic overshoot past 1 and below 0.
    /// </para>
    /// </remarks>
    private void SnapTween(Lua L, RobloxInstance instance, TweenTarget target, double progress)
    {
        object? value = progress >= 1 ? target.SnapGoal
            : progress <= 0 ? target.SnapStart
            : null;

        // Writing the same value again would clear the layout cache every frame for
        // nothing; a pass sits at progress 1 for as long as it takes the step after it.
        if (value is null || Equals(target.SnapWritten, value))
            return;

        int baseTop = L.Top;

        try
        {
            switch (value)
            {
                case bool flag:
                    L.PushBoolean(flag);
                    break;

                // Checked against the database rather than pushed straight in: indexing an
                // enum for a name it lacks raises, and this runs from the frame pump, where
                // that would unwind a Luau error through a managed frame - landmine 9.
                case RobloxEnumValue item when RobloxEnums.Definitions
                    .TryGetValue(item.EnumType, out RobloxEnumItem[]? items) &&
                    items.Any(defined => defined.Name == item.ItemName):
                    PushEnumItem(L, item.EnumType, item.ItemName);
                    break;

                default:
                    return;
            }

            WriteProperty(L, instance, target.Name, L.Top);
            target.SnapWritten = value;
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    private void WriteTweenedValue(
        Lua L, RobloxInstance instance, TweenTarget target, double[] components, double eased)
    {
        int baseTop = L.Top;

        try
        {
            if (target.TypeName is null)
            {
                L.PushNumber(components[0]);
            }
            else if (target.TypeName == "CFrame")
            {
                // Componentwise would blend the rotation matrix into something that is no
                // longer a rotation. The prelude's Lerp is a slerp, and using it
                // keeps a tweened CFrame and a:Lerp(b, t) in agreement by construction.
                if (!PushLerpedCFrame(L, target, eased))
                {
                    L.Top = baseTop;
                    return;
                }
            }
            else if (!PushComponents(L, target.TypeName, components))
            {
                L.Top = baseTop;
                return;
            }

            WriteProperty(L, instance, target.Name, L.Top);
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    /// <summary>Builds a value type by calling the prelude constructor for it.</summary>
    private static bool PushComponents(Lua L, string typeName, double[] components)
    {
        if (!PushConstructor(L, typeName, "new"))
            return false;

        foreach (double component in components)
            L.PushNumber(component);

        return L.PCall(components.Length, 1) == LuaStatus.Ok;
    }

    private static bool PushLerpedCFrame(Lua L, TweenTarget target, double alpha)
    {
        if (target.Start is not { } start)
            return false;

        if (!PushComponents(L, "CFrame", start))
            return false;

        if (!PushComponents(L, "CFrame", target.Goal))
            return false;

        // Taken off the metatable raw: reading the method through __index would call a
        // Luau function from this frame, which is the one thing a host function must not
        // do without a protected call.
        if (!L.GetMetatable(-2))
            return false;

        if (L.RawGetField(-1, "Lerp") != LuaType.Function)
            return false;

        L.Remove(-2);     // the metatable
        L.Insert(-3);     // Lerp, start, goal
        L.PushNumber(alpha);

        return L.PCall(3, 1) == LuaStatus.Ok;
    }

    /// <summary>
    /// The value a tween starts from: what the property holds now, or failing that the
    /// database default, which is what an unassigned property reads as.
    /// </summary>
    private double[]? ReadCurrentValue(Lua L, RobloxInstance instance, TweenTarget target)
    {
        if (instance.Properties.TryGetValue(target.Name, out object? stored))
        {
            switch (stored)
            {
                case double d:
                    return [d];
                case float f:
                    return [f];
                case int i:
                    return [i];
                case long l:
                    return [l];
                case LuaValueRef reference when _bridge.ReadValue(L, reference) is { } value:
                    return [.. value.Components];
                default:
                    return null;
            }
        }

        PropertyDescriptor? descriptor = RobloxReflection.FindProperty(instance.ClassName, target.Name);

        if (descriptor is null)
            return null;

        int baseTop = L.Top;

        try
        {
            if (PushPropertyValue(L, instance, descriptor) is not null)
                return null;

            if (L.TypeOf(-1) == LuaType.Number)
                return [L.ToNumber(-1)];

            return _bridge.ReadValueAt(L, -1) is { } value ? [.. value.Components] : null;
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    /// <summary>
    /// The boolean or EnumItem a snapped property holds now, read the way a script would
    /// read it so that a value the database defaults counts as much as one a script set.
    /// </summary>
    private object? ReadCurrentSnapValue(Lua L, RobloxInstance instance, TweenTarget target)
    {
        int baseTop = L.Top;

        try
        {
            if (RobloxReflection.FindProperty(instance.ClassName, target.Name) is { } descriptor)
            {
                if (PushPropertyValue(L, instance, descriptor) is not null)
                    return null;
            }
            else if (instance.Properties.TryGetValue(target.Name, out object? stored))
            {
                _bridge.PushValue(L, stored);
            }
            else
            {
                return null;
            }

            if (L.TypeOf(-1) == LuaType.Boolean)
                return L.ToBoolean(-1);

            return ReadEnumItem(L, -1) is ({ } enumType, { } itemName)
                ? new RobloxEnumValue(enumType, itemName)
                : null;
        }
        finally
        {
            L.Top = baseTop;
        }
    }

    private static double RawNumberField(Lua L, int table, string name, double fallback)
    {
        bool number = L.RawGetField(table, name) == LuaType.Number;
        double value = number ? L.ToNumber(-1) : fallback;
        L.Pop();
        return value;
    }

    private static bool RawBooleanField(Lua L, int table, string name)
    {
        L.RawGetField(table, name);
        bool value = L.ToBoolean(-1);
        L.Pop();
        return value;
    }

    private static string RawEnumNameField(Lua L, int table, string name, string fallback)
    {
        string result = fallback;

        if (L.RawGetField(table, name) == LuaType.Table)
        {
            L.RawGetField(-1, "Name");
            result = L.ToStringValue(-1) ?? fallback;
            L.Pop();
        }

        L.Pop();
        return result;
    }
}
