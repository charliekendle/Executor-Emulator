namespace Emulator.Core.Roblox;

/// <summary>
/// The name a real client gives a new instance where it is not the class name.
/// </summary>
/// <remarks>
/// Nothing hand-written belongs in this project's Roblox tables - the reflection database
/// answers the classes, the services, the enums and the property defaults, and the
/// hand-written versions of all four were deleted in favour of it. This is one of the two
/// things it cannot answer: rbx-dom records no default for <c>Name</c>, because Roblox does
/// not expose one as a property default. It comes from the class registry instead, and for
/// 84 creatable classes it is not the class name - <c>Instance.new("WedgePart").Name</c> is
/// "Wedge", an <c>IntValue</c> is "Value", a <c>Hint</c> is "Message", and a long tail of
/// classes with no registered name at all answer "Instance".
///
/// So it is measured rather than reasoned about: every creatable class the database lists
/// was passed to <c>Instance.new</c> in a real client and its <c>Name</c> compared with the
/// class name. These are the 84 that differed. An anti-tamper payload reached for six of
/// them - WedgePart, ObjectValue, Hint, IntValue, TrussPart, BindableFunction - in one run,
/// reading nothing but the default name, so this is a fingerprint rather than a detail.
///
/// The same run recorded 25 classes the database calls creatable that a real client refuses
/// to create at all; that is a separate divergence and is not fixed here.
/// </remarks>
internal static class DefaultInstanceNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["AnimationGraphDefinition"] = "Instance",
        ["AnimationNodeDefinition"] = "Instance",
        ["AnimationValueNodeDefinition"] = "Instance",
        ["AnimationValueOutputDefinition"] = "Instance",
        ["Annotation"] = "Instance",
        ["AudioSearchParams"] = "Instance",
        ["BinaryStringValue"] = "Value",
        ["BindableEvent"] = "Event",
        ["BindableFunction"] = "Function",
        ["BlockMesh"] = "Mesh",
        ["BloomEffect"] = "Bloom",
        ["BlurEffect"] = "Blur",
        ["BodyColors"] = "Body Colors",
        ["BoolValue"] = "Value",
        ["BrickColorValue"] = "Value",
        ["BubbleChatMessageProperties"] = "Instance",
        ["CFrameValue"] = "Value",
        ["Color3Value"] = "Value",
        ["ColorCorrectionEffect"] = "ColorCorrection",
        ["ColorGradingEffect"] = "ColorGrading",
        ["CompositeValueCurve"] = "Instance",
        ["CornerWedgePart"] = "CornerWedge",
        ["CurveAnimation"] = "Instance",
        ["CylinderMesh"] = "Mesh",
        ["DataStoreGetOptions"] = "Instance",
        ["DataStoreIncrementOptions"] = "Instance",
        ["DataStoreOptions"] = "Instance",
        ["DataStoreSetOptions"] = "Instance",
        ["DepthOfFieldEffect"] = "DepthOfField",
        ["DoubleConstrainedValue"] = "Value",
        ["EulerRotationCurve"] = "Instance",
        ["ExperienceInviteOptions"] = "Instance",
        ["FileMesh"] = "Mesh",
        ["FloatCurve"] = "Instance",
        ["FunctionalTest"] = "Instance",
        ["GeneratedFolder"] = "Folder",
        ["GetTextBoundsParams"] = "Instance",
        ["HiddenSurfaceRemovalAsset"] = "Instance",
        ["Hint"] = "Message",
        ["HumanoidController"] = "Instance",
        ["IntConstrainedValue"] = "Value",
        ["IntValue"] = "Value",
        ["IntersectOperation"] = "Intersection",
        ["MarkerCurve"] = "Instance",
        ["NegateOperation"] = "NegativePart",
        ["NumberPose"] = "Pose",
        ["NumberValue"] = "Value",
        ["ObjectValue"] = "Value",
        ["Pants"] = "Clothing",
        ["PartOperationAsset"] = "Instance",
        ["Plane"] = "PlaneConstraint",
        ["PluginAction"] = "Instance",
        ["RayValue"] = "Value",
        ["ReflectionMetadata"] = "Instance",
        ["ReflectionMetadataCallbacks"] = "Instance",
        ["ReflectionMetadataClass"] = "Instance",
        ["ReflectionMetadataClasses"] = "Instance",
        ["ReflectionMetadataEnum"] = "Instance",
        ["ReflectionMetadataEnumItem"] = "Instance",
        ["ReflectionMetadataEnums"] = "Instance",
        ["ReflectionMetadataEvents"] = "Instance",
        ["ReflectionMetadataFunctions"] = "Instance",
        ["ReflectionMetadataMember"] = "Instance",
        ["ReflectionMetadataProperties"] = "Instance",
        ["ReflectionMetadataYieldFunctions"] = "Instance",
        ["RotationCurve"] = "Instance",
        ["Shirt"] = "Clothing",
        ["ShirtGraphic"] = "Shirt Graphic",
        ["SpecialMesh"] = "Mesh",
        ["StateMachineTransitionDefinition"] = "Instance",
        ["StringValue"] = "Value",
        ["SunRaysEffect"] = "SunRays",
        ["TeleportOptions"] = "Instance",
        ["TextChatMessageProperties"] = "Instance",
        ["TrussPart"] = "Truss",
        ["UnionOperation"] = "Union",
        ["ValueCurve"] = "Instance",
        ["Vector3Curve"] = "Instance",
        ["Vector3Value"] = "Value",
        ["VehicleController"] = "Instance",
        ["VisualizationMode"] = "Instance",
        ["VisualizationModeCategory"] = "Instance",
        ["WedgePart"] = "Wedge",
        ["WorkspaceAnnotation"] = "Instance",
    };

    /// <summary>
    /// What a real client calls a new instance of <paramref name="className"/>: the class
    /// name, unless it is one of the measured exceptions.
    /// </summary>
    public static string For(string className) =>
        Names.GetValueOrDefault(className, className);
}
