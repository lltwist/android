#nullable enable

using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Java.Interop
{
	static class JniSystem {
		static JniType? _typeRef;
		static JniType TypeRef {
			get {return JniType.GetCachedJniType (ref _typeRef, "java/lang/System");}
		}

		static JniMethodInfo? _identityHashCode;

		// Read on every crossing that resolves a peer, so the per-call cache validity checks
		// in TypeRef/GetCachedStaticMethod and the argument validation in the generated
		// wrapper are worth skipping once the class and method are known.
		static IntPtr _systemClassHandle;
		static IntPtr _identityHashCodeId;

		[MethodImpl (MethodImplOptions.NoInlining)]
		static void BindIdentityHashCode ()
		{
			var type = TypeRef;
			type.GetCachedStaticMethod (ref _identityHashCode, "identityHashCode", "(Ljava/lang/Object;)I");
			_systemClassHandle  = type.PeerReference.Handle;
			_identityHashCodeId = _identityHashCode.ID;
		}

		internal static unsafe int IdentityHashCode (JniObjectReference value)
		{
			if (_identityHashCodeId == IntPtr.Zero)
				BindIdentityHashCode ();

			var args = stackalloc JniArgumentValue [1];
			args [0] = new JniArgumentValue (value);

			IntPtr __env = JniEnvironment.EnvironmentPointer;
			var tmp = JniNativeMethods.CallStaticIntMethodA (__env, _systemClassHandle, _identityHashCodeId, (IntPtr) args);
			if (JniNativeMethods.ExceptionCheck (__env) != 0) {
				Exception? __e = JniEnvironment.GetExceptionForLastThrowable (JniNativeMethods.ExceptionOccurred (__env));
				if (__e != null)
					ExceptionDispatchInfo.Capture (__e).Throw ();
			}
			return tmp;
		}
	}
}

