using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Java;
using System.Threading;
using Android.Runtime;
using Java.Interop;

namespace Microsoft.Android.Runtime;

// Originally from: https://github.com/dotnet/java-interop/blob/9b1d8781e8e322849d05efac32119c913b21c192/src/Java.Runtime.Environment/Java.Interop/ManagedValueManager.cs
/// <summary>
/// Tracks the JavaMarshal registered peers and integrates them with the CLR's GC bridge.
/// </summary>
/// <remarks>
/// <para>
/// This is a process-wide, static type. <see cref="InitializeIfNeeded"/> performs a
/// process-global, one-shot GC-bridge initialization (<c>clr_initialize_gc_bridge</c>),
/// which spawns a detached bridge-processing thread and aborts the process if it runs more
/// than once. <see cref="InitializeIfNeeded"/> is idempotent: the first call performs the
/// initialization and any subsequent call returns immediately, so it is safe to call from
/// every value manager (e.g. the <c>llvm-ir</c> and <c>trimmable-typemap</c> implementations).
/// </para>
/// <para>
/// The GC-bridge registration lives for the entire lifetime of the process and is never torn
/// down: stopping the detached bridge-processing thread is not supported by the runtime.
/// </para>
/// </remarks>
static partial class JavaMarshalRegisteredPeers
{
	static readonly Dictionary<int, RegisteredPeerBucket> RegisteredInstances = new ();
	static readonly ConcurrentQueue<IntPtr> CollectedContexts = new ();
	static readonly Lock s_instancesLock = new ();

	const int BridgeThreadLockTimeoutMilliseconds = 5;

	static readonly object initializeLock = new ();
	static bool initialized;
	static unsafe BridgeRoundState* s_bridgeRound;

	[ThreadStatic]
	static WeakReference<object?>? t_bridgeRoundProbe;

	/// <summary>
	/// Performs the one-shot, process-global GC-bridge initialization the first time it is
	/// called; subsequent calls return immediately. See <see cref="JavaMarshalRegisteredPeers"/>
	/// for details on the process-lifetime semantics.
	/// </summary>
	internal static void InitializeIfNeeded ()
	{
		lock (initializeLock) {
			if (initialized)
				return;

			unsafe {
				var mark_cross_references_ftn = RuntimeNativeMethods.clr_initialize_gc_bridge (
					&BridgeProcessingStarted, &BridgeProcessingFinished);
				s_bridgeRound = (BridgeRoundState*) RuntimeNativeMethods.clr_gc_bridge_get_round_state ();
				JavaMarshal.Initialize (mark_cross_references_ftn);
			}

			initialized = true;
		}
	}

	static unsafe bool IsBridgeRoundInFlight
		=> s_bridgeRound != null && Volatile.Read (ref s_bridgeRound->InFlight) != 0;

	// Waits for the GC bridge round in flight to decide about `value` if it is one of the round's candidates. A peer
	// that a thread reached without a JNI reference to its Java object, e.g. as the value of a ConditionalWeakTable
	// whose key it acquired during the round, is not retained by the round: its JNI reference can be swapped and its
	// registration freed under it. A weak reference read waits exactly when its target is a candidate.
	internal static void WaitForBridgeRound (object value)
	{
		var probe = t_bridgeRoundProbe ??= new WeakReference<object?> (null);
		probe.SetTarget (value);
		probe.TryGetTarget (out _);
		probe.SetTarget (null);
	}

	public static void CollectPeers ()
	{
		unsafe {
			while (CollectedContexts.TryDequeue (out IntPtr contextPtr)) {
				Debug.Assert (contextPtr != IntPtr.Zero, "CollectedContexts should not contain null pointers.");
				HandleContext* context = (HandleContext*)contextPtr;

				lock (s_instancesLock) {
					RemoveCollectedContext (context);
				}

				HandleContext.Free (ref context);
			}
		}
	}

	// Runs on the GC bridge thread once a round has finished, so that the first thread to create or release a
	// peer after a mass death does not pay for all of the cleanup. It must not wait for s_instancesLock: a thread
	// holding it can be blocked in a weak reference read until the next bridge round, which needs this thread.
	// Whatever is left over when the lock is busy is collected by the next AddPeer/RemovePeer as before.
	static void CollectPeersOnBridgeThread ()
	{
		unsafe {
			while (!CollectedContexts.IsEmpty) {
				if (!s_instancesLock.TryEnter (BridgeThreadLockTimeoutMilliseconds))
					return;

				HandleContext* context;
				try {
					if (!CollectedContexts.TryDequeue (out IntPtr contextPtr))
						return;
					context = (HandleContext*)contextPtr;
					RemoveCollectedContext (context);
				} finally {
					s_instancesLock.Exit ();
				}

				HandleContext.Free (ref context);
			}
		}
	}

	static unsafe void RemoveCollectedContext (HandleContext* context)
	{
		int key = context->PeerIdentityHashCode;
		if (!RegisteredInstances.TryGetValue (key, out RegisteredPeerBucket peers))
			return;

		for (int i = peers.Count - 1; i >= 0; i--) {
			if (peers [i].BelongsToContext (context)) {
				peers.RemoveAt (i);
			}
		}

		if (peers.Count == 0) {
			RegisteredInstances.Remove (key);
		} else {
			RegisteredInstances [key] = peers;
		}
	}

	public static void AddPeer (IJavaPeerable value)
	{
		// Remove any collected contexts before adding a new peer.
		CollectPeers ();

		var r = value.PeerReference;
		if (!r.IsValid)
			throw new ObjectDisposedException (value.GetType ().FullName);

		if (r.Type != JniObjectReferenceType.Global) {
			value.SetPeerReference (r.NewGlobalRef ());
			JniObjectReference.Dispose (ref r, JniObjectReferenceOptions.CopyAndDispose);
		}
		int key = value.JniIdentityHashCode;
		lock (s_instancesLock) {
			if (!RegisteredInstances.TryGetValue (key, out RegisteredPeerBucket peers)) {
				RegisteredInstances.Add (key, new RegisteredPeerBucket (new ReferenceTrackingHandle (value)));
				return;
			}

			for (int i = peers.Count - 1; i >= 0; i--) {
				var result = ReconcilePeer (peers [i], value, key, out ReferenceTrackingHandle replacement);
				if (result == PeerReconciliationResult.Replace) {
					peers [i] = replacement;
					RegisteredInstances [key] = peers;
					return;
				}
				if (result == PeerReconciliationResult.Keep)
					return;
			}

			peers.Add (new ReferenceTrackingHandle (value));
			RegisteredInstances [key] = peers;
		}
	}

	enum PeerReconciliationResult
	{
		NoMatch,
		Keep,
		Replace,
	}

	static PeerReconciliationResult ReconcilePeer (
			ReferenceTrackingHandle registered,
			IJavaPeerable value,
			int key,
			out ReferenceTrackingHandle replacement)
	{
		replacement = default;
		if (registered.Target is not IJavaPeerable target)
			return PeerReconciliationResult.NoMatch;
		if (!JniEnvironment.Types.IsSameObject (target.PeerReference, value.PeerReference))
			return PeerReconciliationResult.NoMatch;

		// JNIEnv.NewObject/JNIEnv.CreateInstance() compatibility.
		// When two MCW's are created for one Java instance [0],
		// we want the 2nd MCW to replace the 1st, as the 2nd is
		// the one the dev created; the 1st is an implicit intermediary.
		//
		// Meanwhile, a new "replaceable" instance should *not* replace an
		// existing "replaceable" instance; see dotnet/android#9862.
		//
		// [0]: If Java ctor invokes overridden virtual method, we'll
		// transition into managed code w/o a registered instance, and
		// thus will create an "intermediary" via
		// (IntPtr, JniHandleOwnership) .ctor.
		if (target.JniManagedPeerState.HasFlag (JniManagedPeerStates.Replaceable) &&
				!value.JniManagedPeerState.HasFlag (JniManagedPeerStates.Replaceable)) {
			registered.Dispose ();
			replacement = new ReferenceTrackingHandle (value);
			GC.KeepAlive (target);
			return PeerReconciliationResult.Replace;
		}

		if (JniEnvironment.Runtime.ObjectReferenceManager.LogGlobalReferenceMessages)
			WarnNotReplacing (key, value, target);
		GC.KeepAlive (target);
		return PeerReconciliationResult.Keep;
	}

	static void WarnNotReplacing (int key, IJavaPeerable ignoreValue, IJavaPeerable keepValue)
	{
		JniEnvironment.Runtime.ObjectReferenceManager.WriteGlobalReferenceLine (
				"Warning: Not registering PeerReference={0} IdentityHashCode=0x{1} Instance={2} Instance.Type={3} Java.Type={4}; " +
				"keeping previously registered PeerReference={5} Instance={6} Instance.Type={7} Java.Type={8}.",
				ignoreValue.PeerReference.ToString (),
				key.ToString ("x", CultureInfo.InvariantCulture),
				RuntimeHelpers.GetHashCode (ignoreValue).ToString ("x", CultureInfo.InvariantCulture),
				ignoreValue.GetType ().FullName,
				JniEnvironment.Types.GetJniTypeNameFromInstance (ignoreValue.PeerReference),
				keepValue.PeerReference.ToString (),
				RuntimeHelpers.GetHashCode (keepValue).ToString ("x", CultureInfo.InvariantCulture),
				keepValue.GetType ().FullName,
				JniEnvironment.Types.GetJniTypeNameFromInstance (keepValue.PeerReference));
	}

	public static IJavaPeerable? PeekPeer (JniObjectReference reference)
	{
		if (!reference.IsValid)
			return null;

		int key = JniEnvironment.References.GetIdentityHashCode (reference);

		lock (s_instancesLock) {
			if (!RegisteredInstances.TryGetValue (key, out RegisteredPeerBucket peers))
				return null;

			// A strong reference keeps the Java object alive through a GC bridge round in flight, so the peer can be
			// acquired without waiting for the round. Any other reference falls back to the weak reference, which waits,
			// and so does every lookup while no round is in flight, when the weak reference does not wait.
			bool strongReference = RuntimeFeature.GCBridgePeerAcquisition && IsBridgeRoundInFlight;
			for (int i = peers.Count - 1; i >= 0; i--) {
				if (strongReference) {
					PeerAcquisition acquisition = peers [i].TryAcquire (reference, out IJavaPeerable? acquired);
					if (acquisition == PeerAcquisition.Acquired)
						return acquired;
					if (acquisition == PeerAcquisition.NotFound)
						continue;
					strongReference = false;
				}

				if (peers [i].Target is IJavaPeerable peer
					&& JniEnvironment.Types.IsSameObject (reference, peer.PeerReference))
				{
					return peer;
				}
			}

			if (peers.Count == 0)
				RegisteredInstances.Remove (key);
		}
		return null;
	}

	public static void RemovePeer (IJavaPeerable value)
	{
		// Remove any collected contexts before modifying RegisteredInstances
		CollectPeers ();

		if (value == null)
			throw new ArgumentNullException (nameof (value));

		// A peer acquired during a GC bridge round stays a candidate of the round until it finishes, and the weak
		// reference reads below would wait for it while holding s_instancesLock, stalling every other lookup. A stale
		// flag only moves that wait back under the lock.
		if (RuntimeFeature.GCBridgePeerAcquisition && IsBridgeRoundInFlight)
			WaitForBridgeRound (value);

		// The weak reference of another peer in the bucket waits while that peer is a candidate of a GC bridge round in
		// flight, and the wait would hold s_instancesLock, stalling every other lookup. A registration carries the control
		// block of its peer, which never changes while the peer is registered and is freed only after RemovePeer, so a
		// registration with another block belongs to another peer and is skipped without reading its weak reference.
		IntPtr controlBlock = value.JniObjectReferenceControlBlock;

		lock (s_instancesLock) {
			int key = value.JniIdentityHashCode;
			if (!RegisteredInstances.TryGetValue (key, out RegisteredPeerBucket peers))
				return;

			for (int i = peers.Count - 1; i >= 0; i--) {
				ReferenceTrackingHandle peer = peers [i];
				if (controlBlock != IntPtr.Zero && !peer.MayBelongTo (controlBlock))
					continue;
				IJavaPeerable? target = peer.Target;
				if (ReferenceEquals (value, target)) {
					peers.RemoveAt (i);
					peer.Dispose ();
				}
				GC.KeepAlive (target);
			}
			if (peers.Count == 0)
				RegisteredInstances.Remove (key);
			else
				RegisteredInstances [key] = peers;
		}
	}

	public static void FinalizePeer (IJavaPeerable value)
	{
		var h = value.PeerReference;
		var o = JniEnvironment.Runtime.ObjectReferenceManager;
		// MUST NOT use SafeHandle.ReferenceType: local refs are tied to a JniEnvironment
		// and the JniEnvironment's corresponding thread; it's a thread-local value.
		// Accessing SafeHandle.ReferenceType won't kill anything (so far...), but
		// instead it always returns JniReferenceType.Invalid.
		if (!h.IsValid || h.Type == JniObjectReferenceType.Local) {
			if (o.LogGlobalReferenceMessages) {
				o.WriteGlobalReferenceLine ("Finalizing PeerReference={0} IdentityHashCode=0x{1} Instance=0x{2} Instance.Type={3}",
						h.ToString (),
						value.JniIdentityHashCode.ToString ("x", CultureInfo.InvariantCulture),
						RuntimeHelpers.GetHashCode (value).ToString ("x", CultureInfo.InvariantCulture),
						value.GetType ().ToString ());
			}
			RemovePeer (value);
			value.SetPeerReference (new JniObjectReference ());
			value.Finalized ();
			return;
		}

		RemovePeer (value);
		if (o.LogGlobalReferenceMessages) {
			o.WriteGlobalReferenceLine ("Finalizing PeerReference={0} IdentityHashCode=0x{1} Instance=0x{2} Instance.Type={3}",
					h.ToString (),
					value.JniIdentityHashCode.ToString ("x", CultureInfo.InvariantCulture),
					RuntimeHelpers.GetHashCode (value).ToString ("x", CultureInfo.InvariantCulture),
					value.GetType ().ToString ());
		}
		value.SetPeerReference (new JniObjectReference ());
		JniObjectReference.Dispose (ref h);
		value.Finalized ();
	}

	public static List<JniSurfacedPeerInfo> GetSurfacedPeers ()
	{
		// Remove any collected contexts before iterating over all the registered instances
		CollectPeers ();

		lock (s_instancesLock) {
			var peers = new List<JniSurfacedPeerInfo> (RegisteredInstances.Count);
			foreach (var (identityHashCode, registered) in RegisteredInstances) {
				for (int i = 0; i < registered.Count; i++) {
					var peer = registered [i];
					if (peer.Target is IJavaPeerable target) {
						peers.Add (new JniSurfacedPeerInfo (identityHashCode, new WeakReference<IJavaPeerable> (target)));
					}
				}
			}
			return peers;
		}
	}

	// Mirrors BridgeRoundState in the native host.
	[StructLayout (LayoutKind.Sequential)]
	unsafe struct BridgeRoundState
	{
		public uint Round;
		public uint InFlight;
		public fixed uint Acquired [6];
		public uint AcquiredCandidates;
		public uint RetainedComponents;
		public uint Promoted;
		public uint PromoteFailures;
		public uint LockWaitMaxMicroseconds;
		public uint SameObjectMaxMicroseconds;
		public uint RetainMaxMicroseconds;
	}

	// Mirrors BridgeRound::AcquireResult in the native host.
	enum PeerAcquisition
	{
		NotFound = 0,
		Acquired = 1,
		Unproven = 2,
	}

	struct RegisteredPeerBucket
	{
		ReferenceTrackingHandle _first;
		List<ReferenceTrackingHandle>? _rest;

		public RegisteredPeerBucket (ReferenceTrackingHandle first)
		{
			_first = first;
			_rest = null;
		}

		public int Count => (_first.IsValid ? 1 : 0) + (_rest?.Count ?? 0);

		public ReferenceTrackingHandle this [int index] {
			get {
				if (index == 0 && _first.IsValid)
					return _first;

				var rest = _rest;
				if (rest == null)
					throw new ArgumentOutOfRangeException (nameof (index));
				return rest [index - 1];
			}
			set {
				if (index == 0 && _first.IsValid) {
					_first = value;
					return;
				}

				var rest = _rest;
				if (rest == null)
					throw new ArgumentOutOfRangeException (nameof (index));
				rest [index - 1] = value;
			}
		}

		public void Add (ReferenceTrackingHandle peer)
		{
			if (!_first.IsValid) {
				_first = peer;
				return;
			}

			_rest ??= [];
			_rest.Add (peer);
		}

		public void RemoveAt (int index)
		{
			if (index == 0) {
				_first = default;
				if (_rest?.Count > 0) {
					_first = _rest [0];
					_rest.RemoveAt (0);
				}
			} else {
				_rest?.RemoveAt (index - 1);
			}

			if (_rest?.Count == 0)
				_rest = null;
		}
	}

	unsafe struct ReferenceTrackingHandle : IDisposable
	{
		WeakReference<IJavaPeerable?> _weakReference;
		HandleContext* _context;

		public bool BelongsToContext (HandleContext* context)
			=> _context == context;

		public bool MayBelongTo (IntPtr controlBlock)
			=> _context == null || _context->ControlBlock == IntPtr.Zero || _context->ControlBlock == controlBlock;

		public ReferenceTrackingHandle (IJavaPeerable peer)
		{
			_context = HandleContext.Alloc (peer);
			_weakReference = new (peer);
		}

		public IJavaPeerable? Target
			=> _weakReference.TryGetTarget (out var target) ? target : null;

		// Reads the target through the reference tracking handle, which does not wait for a GC bridge round. The native
		// side checks that `reference` is a strong reference to this peer's Java object and, if the peer is a candidate
		// of the round in flight, makes the round keep it and the peers reachable from it.
		// The native side reads the context's control block before anything shows that the peer is alive. That is safe
		// because the caller holds s_instancesLock: a context leaves its bucket under that lock before it is freed, and
		// a peer's control block is freed only after RemovePeer.
		public PeerAcquisition TryAcquire (JniObjectReference reference, out IJavaPeerable? peer)
		{
			peer = null;
			if (_context == null)
				return PeerAcquisition.NotFound;
			if (s_bridgeRound == null)
				return PeerAcquisition.Unproven;

			IntPtr env = JniEnvironment.EnvironmentPointer;
			uint round;
			var acquisition = (PeerAcquisition) RuntimeNativeMethods.clr_gc_bridge_acquire_peer (env, (IntPtr) _context, reference.Handle, &round);
			if (acquisition != PeerAcquisition.Acquired)
				return acquisition;

			object? target = HandleContext.GetAssociatedGCHandle (_context).Target;

			// A round published since the native call can have made the peer a candidate before this thread held it,
			// and nothing retained it; acquiring again does. Once held, the peer cannot become a candidate.
			while (Volatile.Read (ref s_bridgeRound->Round) != round) {
				acquisition = (PeerAcquisition) RuntimeNativeMethods.clr_gc_bridge_acquire_peer (env, (IntPtr) _context, reference.Handle, &round);
				if (acquisition != PeerAcquisition.Acquired)
					return acquisition;
			}

			peer = target as IJavaPeerable;
			return peer == null ? PeerAcquisition.NotFound : PeerAcquisition.Acquired;
		}

		public bool IsValid => _context != null;

		public void Dispose ()
		{
			if (_context == null)
				return;

			IJavaPeerable? target = Target;

			GCHandle handle = HandleContext.GetAssociatedGCHandle (_context);
			HandleContext.Free (ref _context);
			_weakReference.SetTarget (null);
			if (handle.IsAllocated) {
				handle.Free ();
			}

			// Make sure the target is not collected before we finish disposing
			GC.KeepAlive (target);
		}
	}

	[StructLayout (LayoutKind.Sequential)]
	unsafe struct HandleContext
	{
		static readonly nuint Size = (nuint)Marshal.SizeOf<HandleContext> ();
		static readonly Dictionary<IntPtr, GCHandle> referenceTrackingHandles = new ();

		int identityHashCode;
		IntPtr controlBlock;
		// The native bridge only reads the two fields above.
		IntPtr gcHandle;
#pragma warning disable CS0169
		// Owned by the native bridge (BridgeRound).
		uint bridgeRound;
		uint bridgeComponent;
#pragma warning restore CS0169

		public int PeerIdentityHashCode => identityHashCode;
		public IntPtr ControlBlock => controlBlock;
		public bool IsCollected
		{
			get
			{
				if (controlBlock == IntPtr.Zero)
					throw new InvalidOperationException ("HandleContext control block is not initialized.");

				return ((JniObjectReferenceControlBlock*) controlBlock)->handle == IntPtr.Zero;
			}
		}

		// This is an internal mirror of the Java.Interop.JniObjectReferenceControlBlock
		[StructLayout (LayoutKind.Sequential)]
		private struct JniObjectReferenceControlBlock
		{
			public IntPtr handle;
			public int handle_type;
			public int refs_added;
		}

		public static GCHandle GetAssociatedGCHandle (HandleContext* context)
		{
			if (!RuntimeFeature.GCBridgeContextValidation) {
				return GCHandle.FromIntPtr (context->gcHandle);
			}

			lock (referenceTrackingHandles) {
				if (!referenceTrackingHandles.TryGetValue ((IntPtr) context, out GCHandle handle)) {
					throw new InvalidOperationException ("Unknown reference tracking handle.");
				}

				return handle;
			}
		}

		public static unsafe void EnsureAllContextsAreOurs (MarkCrossReferencesArgs* mcr)
		{
// This call site is reachable on all platforms. 'MarkCrossReferencesArgs.ComponentCount' is only supported on: 'android'.
// This call site is reachable on all platforms. 'MarkCrossReferencesArgs.Components' is only supported on: 'android'.
// This call site is reachable on all platforms. 'StronglyConnectedComponent.Count' is only supported on: 'android'.
// This call site is reachable on all platforms. 'StronglyConnectedComponent.Contexts' is only supported on: 'android'.
#pragma warning disable CA1416

			lock (referenceTrackingHandles) {
				for (nuint i = 0; i < mcr->ComponentCount; i++) {
					StronglyConnectedComponent component = mcr->Components [i];
					EnsureAllContextsInComponentAreOurs (component);
				}
			}

			static void EnsureAllContextsInComponentAreOurs (StronglyConnectedComponent component)
			{
				for (nuint i = 0; i < component.Count; i++) {
					EnsureContextIsOurs ((IntPtr)component.Contexts [i]);
				}
			}

			static void EnsureContextIsOurs (IntPtr context)
			{
				if (!referenceTrackingHandles.ContainsKey (context)) {
					throw new InvalidOperationException ("Unknown reference tracking handle.");
				}
			}

#pragma warning restore CA1416
		}

		public static HandleContext* Alloc (IJavaPeerable peer)
		{
			var context = (HandleContext*) NativeMemory.AllocZeroed (1, Size);
			if (context == null) {
				throw new OutOfMemoryException ("Failed to allocate memory for HandleContext.");
			}

			context->identityHashCode = peer.JniIdentityHashCode;
			context->controlBlock = peer.JniObjectReferenceControlBlock;

			GCHandle handle = JavaMarshal.CreateReferenceTrackingHandle (peer, context);
			context->gcHandle = GCHandle.ToIntPtr (handle);
			if (RuntimeFeature.GCBridgeContextValidation) {
				lock (referenceTrackingHandles) {
					referenceTrackingHandles [(IntPtr) context] = handle;
				}
			}

			return context;
		}

		public static void Free (ref HandleContext* context)
		{
			if (context == null) {
				return;
			}

			if (RuntimeFeature.GCBridgeContextValidation) {
				lock (referenceTrackingHandles) {
					referenceTrackingHandles.Remove ((IntPtr)context);
				}
			}

			NativeMemory.Free (context);
			context = null;
		}
	}

	[UnmanagedCallersOnly]
	static unsafe void BridgeProcessingStarted (MarkCrossReferencesArgs* mcr)
	{
		if (mcr == null) {
			throw new ArgumentNullException (nameof (mcr), "MarkCrossReferencesArgs should never be null.");
		}

		if (RuntimeFeature.GCBridgeContextValidation) {
			HandleContext.EnsureAllContextsAreOurs (mcr);
		}

		if (RuntimeFeature.GCBridgeStatistics) {
			GCBridgeStatistics.Begin (mcr);
		}
	}

	[UnmanagedCallersOnly]
	static unsafe void BridgeProcessingFinished (MarkCrossReferencesArgs* mcr)
	{
		if (mcr == null) {
			throw new ArgumentNullException (nameof (mcr), "MarkCrossReferencesArgs should never be null.");
		}

		ReadOnlySpan<GCHandle> handlesToFree = ProcessCollectedContexts (mcr);

// This call site is reachable on all platforms. 'JavaMarshal.FinishCrossReferenceProcessing(MarkCrossReferencesArgs*, ReadOnlySpan<GCHandle>)' is only supported on: 'android'.
#pragma warning disable CA1416
		JavaMarshal.FinishCrossReferenceProcessing (mcr, handlesToFree);
#pragma warning restore CA1416

		AndroidRuntimeInternal.NotifyBridgeProcessingFinished ();
		if (RuntimeFeature.GCBridgeStatistics) {
			GCBridgeStatistics.End ();
		}
		CollectPeersOnBridgeThread ();
	}

	static unsafe ReadOnlySpan<GCHandle> ProcessCollectedContexts (MarkCrossReferencesArgs* mcr)
	{
		List<GCHandle> handlesToFree = [];

// This call site is reachable on all platforms. 'MarkCrossReferencesArgs.ComponentCount' is only supported on: 'android'.
// This call site is reachable on all platforms. 'MarkCrossReferencesArgs.Components' is only supported on: 'android'.
// This call site is reachable on all platforms. 'StronglyConnectedComponent.Count' is only supported on: 'android'.
// This call site is reachable on all platforms. 'StronglyConnectedComponent.Contexts' is only supported on: 'android'.
#pragma warning disable CA1416

		for (int i = 0; (nuint)i < mcr->ComponentCount; i++) {
			StronglyConnectedComponent component = mcr->Components [i];
			for (int j = 0; (nuint)j < component.Count; j++) {
				ProcessContext ((HandleContext*)component.Contexts [j]);
			}
		}

#pragma warning restore CA1416

		void ProcessContext (HandleContext* context)
		{
			if (context == null) {
				throw new ArgumentNullException (nameof (context), "HandleContext should never be null.");
			}

			// Ignore contexts which were not collected
			if (!context->IsCollected) {
				return;
			}

			GCHandle handle = HandleContext.GetAssociatedGCHandle (context);

			if (RuntimeFeature.GCBridgeStatistics) {
				GCBridgeStatistics.Collected (handle);
			}

			// Note: modifying the RegisteredInstances dictionary while processing the collected contexts
			// is tricky and can lead to deadlocks, so we remember which contexts were collected and we will free
			// them later outside of the bridge processing loop.
			CollectedContexts.Enqueue ((IntPtr)context);

			// important: we must not free the handle before passing it to JavaMarshal.FinishCrossReferenceProcessing
			handlesToFree.Add (handle);
		}

		return CollectionsMarshal.AsSpan (handlesToFree);
	}

}
