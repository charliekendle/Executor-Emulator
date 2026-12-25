using Emulator.Core.Api;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// sUNC's Instances group: <c>fireclickdetector</c>, <c>fireproximityprompt</c> and
/// <c>firetouchinterest</c>, plus the refusal for <c>getcallbackvalue</c>.
/// </summary>
/// <remarks>
/// These three are the tractable part of the group because the thing they reach for is
/// the emulator's own. A real executor has to find the engine object behind a
/// ClickDetector or a TouchInterest and poke it; here the signal <em>is</em> the model, so
/// each of these is "find the signal and run its connections", which is what
/// <see cref="RobloxApi.FireInline"/> already does for <c>firesignal</c>.
///
/// What they do not emulate is the gate each one bypasses in Roblox. A real
/// <c>fireclickdetector</c> defeats <c>MaxActivationDistance</c> and a real
/// <c>fireproximityprompt</c> defeats <c>HoldDuration</c> and the activation distance.
/// There is no character position, no render surface and no physics here, so there is no
/// gate to defeat - the emulator is in the state those functions exist to produce. Each
/// says so once through <see cref="ExecutorContext.NoteApproximated"/> rather than
/// pretending the bypass happened.
///
/// All three run their handlers immediately, like <c>firesignal</c>. sUNC's examples
/// print from the handler on the line after the call with no wait in between, so a queued
/// firing would read as the event never having happened.
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>The four events sUNC names for <c>fireclickdetector</c>.</summary>
    /// <remarks>
    /// An event name outside this set raises rather than falling back to
    /// <c>MouseClick</c>. Falling back would fire the wrong event under a name the caller
    /// chose deliberately, and the caller would see a handler run and conclude the name
    /// was accepted - the plausible-looking success this emulator is supposed not to give.
    /// </remarks>
    private static readonly string[] ClickDetectorEvents =
        ["MouseClick", "RightMouseClick", "MouseHoverEnter", "MouseHoverLeave"];

    private void InstallInstanceFireGlobals(Lua L)
    {
        // fireclickdetector(detector, distance?, event?)
        L.SetGlobalHostFunction("fireclickdetector", lua =>
        {
            RobloxInstance detector = _bridge.CheckInstance(lua, 1);

            if (!detector.IsA("ClickDetector"))
            {
                return lua.RaiseError(
                    $"fireclickdetector expects a ClickDetector, got a {detector.ClassName}");
            }

            // Documented as defaulting to infinite, which is the same as not gating on it.
            // Validated anyway: a caller passing a non-number made a mistake, and taking
            // it silently would hide the mistake rather than the distance.
            if (!lua.IsNoneOrNil(2))
            {
                lua.CheckNumber(2);

                _context.NoteApproximated(
                    "fireclickdetector",
                    "the distance argument is accepted but nothing is gated on it: there is " +
                    "no character position here to measure one from, and MaxActivationDistance " +
                    "is the gate this function exists to bypass");
            }

            string eventName = lua.IsNoneOrNil(3) ? "MouseClick" : lua.CheckString(3);

            if (!ClickDetectorEvents.Contains(eventName, StringComparer.Ordinal))
            {
                return lua.RaiseError(
                    $"'{eventName}' is not an event of ClickDetector. fireclickdetector can " +
                    $"fire {string.Join(", ", ClickDetectorEvents)}");
            }

            // Every one of the four passes the player who clicked, and there is exactly
            // one player here.
            _bridge.PushInstance(lua, _localPlayer);
            FireInline(lua, detector.GetOrCreateSignal(eventName), lua.Top, 1);
            lua.Pop();

            return 0;
        });

        // fireproximityprompt(prompt)
        L.SetGlobalHostFunction("fireproximityprompt", lua =>
        {
            RobloxInstance prompt = _bridge.CheckInstance(lua, 1);

            if (!prompt.IsA("ProximityPrompt"))
            {
                return lua.RaiseError(
                    $"fireproximityprompt expects a ProximityPrompt, got a {prompt.ClassName}");
            }

            _context.NoteApproximated(
                "fireproximityprompt",
                "fires Triggered directly. HoldDuration and the activation distance are not " +
                "emulated, so there is nothing to bypass - which is the state this function " +
                "exists to produce, reached a different way");

            // Triggered only. The documented contract is that it bypasses HoldDuration,
            // and PromptButtonHoldBegan/PromptButtonHoldEnded are the hold itself: raising
            // them would be emulating the hold this call is specified to skip.
            _bridge.PushInstance(lua, _localPlayer);
            FireInline(lua, prompt.GetOrCreateSignal("Triggered"), lua.Top, 1);
            lua.Pop();

            return 0;
        });

        // firetouchinterest(part1, part2, toggle)
        L.SetGlobalHostFunction("firetouchinterest", lua =>
        {
            RobloxInstance initiator = _bridge.CheckInstance(lua, 1);
            RobloxInstance touched = _bridge.CheckInstance(lua, 2);

            if (!initiator.IsA("BasePart"))
                return lua.RaiseError($"firetouchinterest expects a BasePart as part1, got a {initiator.ClassName}");

            if (!touched.IsA("BasePart"))
                return lua.RaiseError($"firetouchinterest expects a BasePart as part2, got a {touched.ClassName}");

            // Documented as boolean or number, with true/0 meaning touch and false/1
            // meaning un-touch. The two are inverted with respect to each other, which is
            // easy to read as a typo in the docs and is not: 0 is the engine's
            // "TouchInterest began" code, and true is the plain-language reading.
            bool isTouch;

            if (lua.IsBoolean(3))
            {
                isTouch = lua.ToBoolean(3);
            }
            else
            {
                double toggle = lua.CheckNumber(3);

                if (toggle != 0 && toggle != 1)
                {
                    return lua.RaiseError(
                        $"firetouchinterest's toggle must be 0 (touch) or 1 (un-touch) when " +
                        $"given as a number, got {toggle}");
                }

                isTouch = toggle == 0;
            }

            _context.NoteApproximated(
                "firetouchinterest",
                "raises Touched/TouchEnded on part2 with part1 as the argument. There is no " +
                "physics here, so nothing checks that the parts could actually touch, and " +
                "the reciprocal event on part1 is not raised");

            // part2 is "the BasePart that should be touched" and part1 "the initiating
            // BasePart", so part2 is the one whose event fires and part1 is what the
            // handler receives. The reciprocal firing on part1 - which real Roblox physics
            // does raise - is deliberately not emulated: nothing in the documentation
            // describes it, and a script connected to both parts would see the one call
            // arrive twice.
            _bridge.PushInstance(lua, initiator);
            FireInline(lua, touched.GetOrCreateSignal(isTouch ? "Touched" : "TouchEnded"), lua.Top, 1);
            lua.Pop();

            return 0;
        });

        // The fourth of the group, and the one the database cannot answer. See the remarks
        // on the constant below.
        UnsupportedApi.Install(L, _context, "getcallbackvalue", GetCallbackValueReason);
    }

    /// <summary>Why <c>getcallbackvalue</c> refuses.</summary>
    /// <remarks>
    /// Two reasons, and the second is the one that would still hold if the first were
    /// fixed.
    ///
    /// The reflection database records no callbacks at all: rbx-dom catalogues properties
    /// that serialise, and a callback does not, so <c>BindableFunction</c> and
    /// <c>RemoteFunction</c> have <em>zero</em> property descriptors in it. There is
    /// therefore no way to answer "is this property a callback" from data, and the
    /// alternative is a hand-written table of exactly the kind this project deleted.
    ///
    /// The second reason is the deciding one. <c>getcallbackvalue</c> exists to defeat the
    /// write-only-ness of a callback property, and an emulated instance has no such
    /// property: <c>bindable.OnInvoke = f</c> stores f in the ordinary property dictionary
    /// and <c>bindable.OnInvoke</c> reads it straight back. Implementing this would be a
    /// function that does nothing indexing does not already do, and that answers for every
    /// property rather than only for callbacks - so it would return <c>Part.Name</c> as
    /// happily as <c>OnInvoke</c>. That is a stub wearing the shape of a result.
    /// </remarks>
    private const string GetCallbackValueReason =
        "it reads back a callback property that Roblox makes write-only, and an emulated " +
        "instance has no write-only properties: assigning OnInvoke stores it where " +
        "indexing reads it from, so there is no limitation here to bypass. The reflection " +
        "database cannot tell a callback from any other property either - it catalogues " +
        "properties that serialise, and callbacks do not, so BindableFunction and " +
        "RemoteFunction carry no property descriptors in it at all";
}
