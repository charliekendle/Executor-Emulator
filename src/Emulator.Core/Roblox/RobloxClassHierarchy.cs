namespace Emulator.Core.Roblox;

/// <summary>
/// Roblox's class tree, used by <c>IsA</c>.
/// </summary>
/// <remarks>
/// This was 105 hand-written parent links. It is now the reflection database's 983
/// classes, which is a strict superset: every relationship the table asserted still holds,
/// usually through intermediate classes the table skipped. <c>Workspace</c> was recorded
/// as a child of <c>Model</c>, where Roblox has
/// <c>Workspace -> WorldRoot -> Model</c> - <c>IsA("Model")</c> was right and
/// <c>IsA("WorldRoot")</c> was wrong, and seven entries were short-circuited that way.
/// <para>
/// The one rule that does not come from the database is the exact-name match below.
/// <c>Instance.new</c> still accepts a class the database has never heard of, and such an
/// instance must at least be an instance of its own class; beyond that it has no ancestry,
/// so <c>IsA</c> degrades to its own name rather than inventing a relationship.
/// </para>
/// </remarks>
internal static class RobloxClassHierarchy
{
    public static bool IsA(string className, string target) =>
        string.Equals(className, target, StringComparison.Ordinal)
        || RobloxReflection.IsA(className, target);

    /// <summary>Whether Roblox defines this class at all, for the "Instance.new" check.</summary>
    public static bool IsKnownClass(string className) => RobloxReflection.Class(className) is not null;

    /// <summary>Every class Roblox defines.</summary>
    public static IReadOnlyCollection<string> KnownClasses => (IReadOnlyCollection<string>)RobloxReflection.Classes.Keys;
}
