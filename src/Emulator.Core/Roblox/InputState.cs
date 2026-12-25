namespace Emulator.Core.Roblox;

/// <summary>
/// What the emulated client currently believes about the keyboard, the mouse and the
/// pointer, so <c>UserInputService</c> can answer a question about input rather than only
/// raise an event about it.
/// </summary>
/// <remarks>
/// This is the model <c>VirtualInputManager</c> writes and <c>UserInputService</c> reads.
/// Keeping it managed, rather than deriving every answer from the event stream, is what
/// makes <c>IsKeyDown</c> answerable at all: a script asks whether a key is down now, and
/// an event that has already been dispatched cannot be re-interrogated.
///
/// Keys and buttons are held by <em>name</em> - "E", "MouseButton1" - rather than by enum
/// value. The names are the reflection database's own, and going by name is what keeps a
/// refreshed database from silently renumbering the contents of this set, which is the
/// same habit <c>PushEnumItem</c> keeps for the same reason.
/// </remarks>
public sealed class InputState
{
    /// <summary>KeyCode names currently held down.</summary>
    public HashSet<string> PressedKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>UserInputType names of the mouse buttons currently held down.</summary>
    public HashSet<string> PressedButtons { get; } = new(StringComparer.Ordinal);

    public double MouseX { get; set; }

    public double MouseY { get; set; }

    /// <summary>
    /// How far the pointer moved on the last move event.
    /// </summary>
    /// <remarks>
    /// Roblox reports a delta of zero unless the mouse is locked, because an unlocked
    /// pointer's movement is reported as a position instead. The emulator has no lock
    /// state to switch on, so it reports the real delta of the last move and
    /// <c>MouseBehavior</c> is recorded without being acted on - see the note
    /// <c>UserInputService</c> emits.
    /// </remarks>
    public double MouseDeltaX { get; set; }

    public double MouseDeltaY { get; set; }

    /// <summary>The UserInputType of the most recent event, for <c>GetLastInputType</c>.</summary>
    public string LastInputType { get; set; } = "None";

    public bool MouseIconEnabled { get; set; } = true;

    /// <summary>Recorded, not enforced; there is no pointer to capture.</summary>
    public string MouseBehavior { get; set; } = "Default";
}
