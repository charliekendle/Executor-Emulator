namespace Emulator.Core.Roblox;

/// <summary>
/// What a thread may reach, as Roblox's own errors name it: "lacking capability Plugin".
/// </summary>
[Flags]
public enum ThreadCapabilities
{
    None = 0,
    Plugin = 1 << 0,
    LocalUser = 1 << 1,
    WritePlayer = 1 << 2,
    RobloxScript = 1 << 3,
    RobloxEngine = 1 << 4,
    NotAccessible = 1 << 5,
    PluginOrOpenCloud = 1 << 6,

    All = Plugin | LocalUser | WritePlayer | RobloxScript | RobloxEngine | NotAccessible | PluginOrOpenCloud,
}

/// <summary>
/// What each thread identity may do, and what each restricted thing asks for.
/// </summary>
/// <remarks>
/// The table is Pseudoreality/Roblox-Identities' (read 2026-12-30). Two of its columns were
/// checked in Studio the same day, 2 with a LocalScript and 10 with Studio's assistant, and
/// both agreed with it; the rest are the table's word. So is identity 0, which it does not
/// list, and which is refused rather than guessed at.
/// <para>
/// Three of its capabilities are left out. <c>InternalTest</c>, <c>RemoteCommand</c> and
/// <c>Assistant</c> are conditional on things there is nothing here to answer for, so a member
/// that needs only one of those is not gated.
/// </para>
/// </remarks>
public static class ThreadIdentity
{
    /// <summary>
    /// What an executor's threads start at, and what the emulated engine's own always have.
    /// </summary>
    /// <remarks>The identity executors run at, and the elevated one in sUNC's example.</remarks>
    public const int Default = 8;

    public const int Lowest = 1;
    public const int Highest = 13;

    private const ThreadCapabilities Studio =
        ThreadCapabilities.Plugin | ThreadCapabilities.LocalUser | ThreadCapabilities.PluginOrOpenCloud;

    private static readonly ThreadCapabilities[] ByIdentity =
    [
        ThreadCapabilities.None,                                            // 0, not an identity
        Studio,                                                             // 1 LocalGui
        ThreadCapabilities.None,                                            // 2 GameScript
        Studio | ThreadCapabilities.RobloxScript,                           // 3 ElevatedGameScript
        Studio,                                                             // 4 CommandBar
        ThreadCapabilities.Plugin | ThreadCapabilities.PluginOrOpenCloud,   // 5 StudioPlugin
        Studio | ThreadCapabilities.RobloxScript,                           // 6 ElevatedStudioPlugin
        ThreadCapabilities.All,                                             // 7 COM
        ThreadCapabilities.All,                                             // 8 WebService
        ThreadCapabilities.WritePlayer | ThreadCapabilities.RobloxScript,   // 9 Replicator
        Studio,                                                             // 10 Assistant
        ThreadCapabilities.PluginOrOpenCloud,                               // 11 OpenCloudSession
        ThreadCapabilities.None,                                            // 12 TestingGameScript
        ThreadCapabilities.WritePlayer | ThreadCapabilities.RobloxScript,   // 13 UndoStack
    ];

    /// <summary>
    /// Services a thread cannot see, nor anything inside them, without the capability.
    /// </summary>
    /// <remarks>
    /// No database records this, so the list is what Studio answered: <c>GetService</c> gives
    /// nil for each of these at identity 2. The Plugin ones were there for identity 10. The
    /// first four of the rest were nil for it too, so they need more than that; the last four
    /// were only asked at identity 2, and are put with them.
    /// </remarks>
    private static readonly Dictionary<string, ThreadCapabilities> LockedServices = new(StringComparer.Ordinal)
    {
        ["CoreGui"] = ThreadCapabilities.Plugin,
        ["DebuggerManager"] = ThreadCapabilities.Plugin,
        ["DraggerService"] = ThreadCapabilities.Plugin,
        ["InstanceFileSyncService"] = ThreadCapabilities.Plugin,
        ["PlaceSettings"] = ThreadCapabilities.Plugin,
        ["PluginConnectionService"] = ThreadCapabilities.Plugin,
        ["PluginGuiService"] = ThreadCapabilities.Plugin,
        ["ScriptDebuggerService"] = ThreadCapabilities.Plugin,
        ["ScriptEditorService"] = ThreadCapabilities.Plugin,
        ["StudioCaptureService"] = ThreadCapabilities.Plugin,
        ["StudioDeviceSimulatorService"] = ThreadCapabilities.Plugin,
        ["StudioService"] = ThreadCapabilities.Plugin,
        ["TeamCreateService"] = ThreadCapabilities.Plugin,

        ["CSGDictionaryService"] = ThreadCapabilities.RobloxScript,
        ["CorePackages"] = ThreadCapabilities.RobloxScript,
        ["NonReplicatedCSGDictionaryService"] = ThreadCapabilities.RobloxScript,
        ["RobloxReplicatedStorage"] = ThreadCapabilities.RobloxScript,
        ["CoreScriptSyncService"] = ThreadCapabilities.RobloxScript,
        ["LinkingService"] = ThreadCapabilities.RobloxScript,
        ["RobloxPluginGuiService"] = ThreadCapabilities.RobloxScript,
        ["ScriptRegistrationService"] = ThreadCapabilities.RobloxScript,
    };

    /// <summary>Classes that <c>Instance.new</c> makes only for a thread with the capability.</summary>
    /// <remarks>
    /// Measured in Studio by creating every class the database calls creatable; it records
    /// nothing about these. Eight more lacked <c>InternalTest</c> and are left out with it.
    /// </remarks>
    private static readonly Dictionary<string, ThreadCapabilities> RestrictedClasses = new(StringComparer.Ordinal)
    {
        ["Player"] = ThreadCapabilities.WritePlayer,

        ["AnimationBinding"] = ThreadCapabilities.RobloxScript,
        ["AvatarAbilityRules"] = ThreadCapabilities.RobloxScript,
        ["Breakpoint"] = ThreadCapabilities.RobloxScript,
        ["CustomFaceControls"] = ThreadCapabilities.RobloxScript,
        ["ExplorerFilter"] = ThreadCapabilities.RobloxScript,
        ["Noise"] = ThreadCapabilities.RobloxScript,
        ["RTAnimationTracker"] = ThreadCapabilities.RobloxScript,
        ["RelativeGui"] = ThreadCapabilities.RobloxScript,
        ["StateMachineDefinition"] = ThreadCapabilities.RobloxScript,
        ["StudioAttachment"] = ThreadCapabilities.RobloxScript,
        ["StudioCallout"] = ThreadCapabilities.RobloxScript,
        ["TrackerStreamAnimation"] = ThreadCapabilities.RobloxScript,
        ["VideoDeviceInput"] = ThreadCapabilities.RobloxScript,
    };

    /// <summary>What a thread needs to create this class.</summary>
    public static ThreadCapabilities RequiredToCreate(string className) =>
        RestrictedClasses.GetValueOrDefault(className);

    public static bool IsKnown(int identity) => identity is >= Lowest and <= Highest;

    public static ThreadCapabilities CapabilitiesOf(int identity) =>
        IsKnown(identity) ? ByIdentity[identity] : ThreadCapabilities.None;

    /// <summary>The capability behind a security level of the API dump.</summary>
    public static ThreadCapabilities Required(string security) => security switch
    {
        "None" => ThreadCapabilities.None,
        "PluginSecurity" => ThreadCapabilities.Plugin,
        "LocalUserSecurity" => ThreadCapabilities.LocalUser,
        "RobloxScriptSecurity" => ThreadCapabilities.RobloxScript,
        "RobloxSecurity" => ThreadCapabilities.RobloxEngine,
        "NotAccessibleSecurity" => ThreadCapabilities.NotAccessible,
        "PluginOrOpenCloud" => ThreadCapabilities.PluginOrOpenCloud,
        _ => throw new InvalidOperationException($"the API dump has a security level this does not know: '{security}'"),
    };

    /// <summary>What a thread needs to see this instance at all.</summary>
    public static ThreadCapabilities RequiredToSee(RobloxInstance instance)
    {
        for (RobloxInstance? current = instance; current is not null; current = current.Parent)
        {
            if (LockedServices.TryGetValue(current.ClassName, out ThreadCapabilities required))
                return required;
        }

        return ThreadCapabilities.None;
    }

    /// <summary>Roblox's own error, word for word.</summary>
    /// <param name="action">"read", "write", "call", "connect", "assign", "access", "set" or "create".</param>
    /// <param name="target">What it was done to, which Roblox quotes.</param>
    /// <param name="missing">The capability the thread does not have.</param>
    public static string Refusal(string action, string target, ThreadCapabilities missing) =>
        $"The current thread cannot {action} '{target}' (lacking capability {missing})";
}

/// <summary>
/// Raised when a thread uses an instance its identity cannot see.
/// </summary>
/// <remarks>
/// A <see cref="NotSupportedException"/> because the host dispatcher passes on the message of
/// one of those unchanged, and this message is Roblox's own.
/// </remarks>
public sealed class ThreadCapabilityException(string message) : NotSupportedException(message);
