using System;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.Android.Runtime;

static class RuntimeFeature
{
	const bool IsMonoRuntimeEnabledByDefault = true;
	const bool IsCoreClrRuntimeEnabledByDefault = false;
	const bool IsNativeAotRuntimeEnabledByDefault = false;
	const bool IsAssignableFromCheckEnabledByDefault = true;
	const bool StartupNoGCRegionEnabledByDefault = true;
	const bool StartupHookSupportEnabledByDefault = true;
	const bool TrimmableTypeMapEnabledByDefault = false;
	const bool UseTypeMapAttributesForJavaDictionaryValueTypeLookupsEnabledByDefault = false;
	const bool ObjectReferenceLoggingEnabledByDefault = false;
	const bool ManagedToJavaUsesAssemblyFullNameEnabledByDefault = false;
	const bool GCBridgeContextValidationEnabledByDefault = false;
	const bool GCBridgeStatisticsEnabledByDefault = false;
	const bool GCBridgePeerAcquisitionEnabledByDefault = false;

	const string FeatureSwitchPrefix = "Microsoft.Android.Runtime.RuntimeFeature.";
	const string StartupHookProviderSwitch = "System.StartupHookProvider.IsSupported";

	// Diagnostic only: one log line per GC bridge round with the managed types of the candidates.
	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (GCBridgeStatistics)}")]
	internal static bool GCBridgeStatistics { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (GCBridgeStatistics)}", out bool isEnabled) ? isEnabled : GCBridgeStatisticsEnabledByDefault;

	// A thread that holds a strong JNI reference to a peer's Java object gets the peer during a GC bridge round without
	// waiting for the round, which retains the peer and the peers reachable from it. Off: the lookups wait as before.
	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (GCBridgePeerAcquisition)}")]
	internal static bool GCBridgePeerAcquisition { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (GCBridgePeerAcquisition)}", out bool isEnabled) ? isEnabled : GCBridgePeerAcquisitionEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (IsMonoRuntime)}")]
	internal static bool IsMonoRuntime { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (IsMonoRuntime)}", out bool isEnabled) ? isEnabled : IsMonoRuntimeEnabledByDefault;
		
	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (IsCoreClrRuntime)}")]
	internal static bool IsCoreClrRuntime { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (IsCoreClrRuntime)}", out bool isEnabled) ? isEnabled : IsCoreClrRuntimeEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (IsNativeAotRuntime)}")]
	internal static bool IsNativeAotRuntime { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (IsNativeAotRuntime)}", out bool isEnabled) ? isEnabled : IsNativeAotRuntimeEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (IsAssignableFromCheck)}")]
	internal static bool IsAssignableFromCheck { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (IsAssignableFromCheck)}", out bool isEnabled) ? isEnabled : IsAssignableFromCheckEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (StartupNoGCRegion)}")]
	internal static bool StartupNoGCRegion { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (StartupNoGCRegion)}", out bool isEnabled) ? isEnabled : StartupNoGCRegionEnabledByDefault;

	[FeatureSwitchDefinition (StartupHookProviderSwitch)]
	[FeatureGuard (typeof (RequiresUnreferencedCodeAttribute))]
	internal static bool StartupHookSupport { get; } =
		AppContext.TryGetSwitch (StartupHookProviderSwitch, out bool isEnabled) ? isEnabled : StartupHookSupportEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (TrimmableTypeMap)}")]
	internal static bool TrimmableTypeMap { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (TrimmableTypeMap)}", out bool isEnabled) ? isEnabled : TrimmableTypeMapEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (UseTypeMapAttributesForJavaDictionaryValueTypeLookups)}")]
	internal static bool UseTypeMapAttributesForJavaDictionaryValueTypeLookups { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (UseTypeMapAttributesForJavaDictionaryValueTypeLookups)}", out bool isEnabled) ? isEnabled : UseTypeMapAttributesForJavaDictionaryValueTypeLookupsEnabledByDefault;

	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (ObjectReferenceLogging)}")]
	internal static bool ObjectReferenceLogging { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (ObjectReferenceLogging)}", out bool isEnabled) ? isEnabled : ObjectReferenceLoggingEnabledByDefault;

	// Enabled for Debug builds, whose string-based typemaps support Fast Deployment without embedding assembly MVIDs.
	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (ManagedToJavaUsesAssemblyFullName)}")]
	internal static bool ManagedToJavaUsesAssemblyFullName { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (ManagedToJavaUsesAssemblyFullName)}", out bool isEnabled) ? isEnabled : ManagedToJavaUsesAssemblyFullNameEnabledByDefault;

	// Enabled for Debug builds: every context the GC bridge passes back is checked against the contexts this
	// process allocated, which costs a lock and a dictionary lookup per peer inside the bridge window.
	[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (GCBridgeContextValidation)}")]
	internal static bool GCBridgeContextValidation { get; } =
		AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (GCBridgeContextValidation)}", out bool isEnabled) ? isEnabled : GCBridgeContextValidationEnabledByDefault;
}
