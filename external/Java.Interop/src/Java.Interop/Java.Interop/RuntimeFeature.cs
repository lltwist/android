using System;
using System.Diagnostics.CodeAnalysis;

namespace Java.Interop
{
	static class RuntimeFeature
	{
		const bool ManagedPeerNativeRegistrationEnabledByDefault = true;
		const bool JniSuppressGCTransitionEnabledByDefault = false;
		const string FeatureSwitchPrefix = "Java.Interop.RuntimeFeature.";

		[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (ManagedPeerNativeRegistration)}")]
		[FeatureGuard (typeof (RequiresUnreferencedCodeAttribute))]
		internal static bool ManagedPeerNativeRegistration { get; } =
			AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (ManagedPeerNativeRegistration)}", out bool isEnabled)
				? isEnabled
				: ManagedPeerNativeRegistrationEnabledByDefault;

		// Calls the JNI functions ART implements as leaves (ExceptionCheck) without a GC transition.
		// Only safe without CheckJNI, which enters the runnable state in every function and can block
		// there on an ART suspension while the thread is still in cooperative mode.
		[FeatureSwitchDefinition ($"{FeatureSwitchPrefix}{nameof (JniSuppressGCTransition)}")]
		internal static bool JniSuppressGCTransition { get; } =
			AppContext.TryGetSwitch ($"{FeatureSwitchPrefix}{nameof (JniSuppressGCTransition)}", out bool isEnabled)
				? isEnabled
				: JniSuppressGCTransitionEnabledByDefault;
	}
}
