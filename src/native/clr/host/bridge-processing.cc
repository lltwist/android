#include <cinttypes>
#include <cstdlib>
#include <ctime>
#include <unistd.h>

#include <host/bridge-processing.hh>
#include <host/host-common.hh>
#include <host/runtime-util.hh>
#include <runtime-base/logger.hh>
#include <runtime-base/mutex.hh>
#include <shared/helpers.hh>

using namespace xamarin::android;

namespace {
	uint64_t monotonic_ns () noexcept
	{
		timespec now {};
		clock_gettime (CLOCK_MONOTONIC, &now);
		return static_cast<uint64_t> (now.tv_sec) * 1000000000u + static_cast<uint64_t> (now.tv_nsec);
	}

	void record_max_us (uint32_t &slot, uint64_t start_ns, uint64_t end_ns) noexcept
	{
		uint64_t us = (end_ns - start_ns) / 1000u;
		uint32_t value = us > UINT32_MAX ? UINT32_MAX : static_cast<uint32_t> (us);
		if (value > slot) {
			slot = value;
		}
	}

	template<typename T>
	void ensure_buffer_capacity (T *&buffer, size_t count) noexcept
	{
		size_t size = Helpers::multiply_with_overflow_check<size_t> (count, sizeof (T));
		T *grown = static_cast<T*> (std::realloc (buffer, size));
		abort_unless (grown != nullptr, "Failed to allocate the GC bridge round index");
		buffer = grown;
	}
}

void BridgeRound::publish (MarkCrossReferencesArgs *args) noexcept
{
	// Only the GC writes the round number, and rounds do not overlap.
	uint32_t round = published_state.round + 1;
	if (round == 0) {
		round = 1;
	}

	// Diagnostics only, so a racing increment from the end of the previous round does not matter.
	for (uint32_t &count : published_state.acquired) {
		count = 0;
	}
	published_state.acquired_candidates = 0;
	published_state.retained_components = 0;
	published_state.promoted = 0;
	published_state.promote_failures = 0;
	published_state.lock_wait_max_us = 0;
	published_state.same_object_max_us = 0;
	published_state.retain_max_us = 0;

	// The arguments go first, so that a thread which sees the new round also sees them.
	__atomic_store_n (&published_args, args, __ATOMIC_RELEASE);
	__atomic_store_n (&published_state.in_flight, round, __ATOMIC_RELEASE);
	__atomic_store_n (&published_state.round, round, __ATOMIC_RELEASE);
}

auto BridgeRound::state () noexcept -> const BridgeRoundState*
{
	return &published_state;
}

auto BridgeRound::acquire (JNIEnv *env, HandleContext *context, jobject reference, uint32_t *round) noexcept -> AcquireResult
{
	abort_if_invalid_pointer_argument (env, "env");
	abort_if_invalid_pointer_argument (context, "context");
	abort_if_invalid_pointer_argument (round, "round");

	// Under the lock, so that the bridge thread cannot delete `reference` meanwhile should it be a peer's own handle.
	uint64_t lock_start = monotonic_ns ();
	lock_guard guard { lock };
	uint64_t locked = monotonic_ns ();
	record_max_us (published_state.lock_wait_max_us, lock_start, locked);

	// A weak global reference does not keep the Java object alive, so it proves nothing.
	jobjectRefType type = env->GetObjectRefType (reference);
	if (type != JNILocalRefType && type != JNIGlobalRefType) {
		return AcquireResult::Unproven;
	}

	*round = __atomic_load_n (&published_state.round, __ATOMIC_ACQUIRE);

	JniObjectReferenceControlBlock *control_block = context->control_block;
	if (control_block == nullptr || control_block->handle == nullptr) {
		return AcquireResult::NotFound;
	}

	uint64_t compare_start = monotonic_ns ();
	bool same = env->IsSameObject (reference, control_block->handle);
	record_max_us (published_state.same_object_max_us, compare_start, monotonic_ns ());
	if (!same) {
		return AcquireResult::NotFound;
	}

	MarkCrossReferencesArgs *args = __atomic_load_n (&published_args, __ATOMIC_ACQUIRE);
	if (args != nullptr) {
		// The phase of the previous round stays Done until the bridge thread begins this one.
		published_state.acquired [phase == Done ? Published : phase]++;
		index (args);
		if (context->bridge_round == indexed_round) {
			published_state.acquired_candidates++;
			uint64_t retain_start = monotonic_ns ();
			retain (env, context->bridge_component);
			record_max_us (published_state.retain_max_us, retain_start, monotonic_ns ());
		}
	} else if (__atomic_load_n (&published_state.in_flight, __ATOMIC_RELAXED) != 0) {
		published_state.acquired [Done]++;
	}

	return AcquireResult::Acquired;
}

// Whether `context` is a candidate of the round whose arguments are published, that is, of a round that has not ended,
// and whether a thread has retained its component. A retained component keeps its global references and the bridge
// thread does not delete them, but it still reads the context and its control block until the round ends.
auto BridgeRound::candidacy (HandleContext *context) noexcept -> Candidacy
{
	abort_if_invalid_pointer_argument (context, "context");

	lock_guard guard { lock };
	MarkCrossReferencesArgs *args = __atomic_load_n (&published_args, __ATOMIC_ACQUIRE);
	if (args == nullptr) {
		return Candidacy::None;
	}

	index (args);
	if (context->bridge_round != indexed_round) {
		return Candidacy::None;
	}
	return (component_flags [context->bridge_component] & Retained) != 0 ? Candidacy::Retained : Candidacy::Unretained;
}

void BridgeRound::begin (MarkCrossReferencesArgs *args) noexcept
{
	lock_guard guard { lock };

	abort_unless (__atomic_load_n (&published_args, __ATOMIC_ACQUIRE) == args, "GC bridge round arguments must be the published ones");
	processed_round = __atomic_load_n (&published_state.round, __ATOMIC_ACQUIRE);
	index (args);
	phase = Preparing;
}

void BridgeRound::enter (Phase next) noexcept
{
	lock_guard guard { lock };
	phase = next;
}

bool BridgeRound::begin_weakening (size_t component) noexcept
{
	if ((component_flags [component] & Retained) != 0) {
		return false;
	}

	component_flags [component] |= Weakened;
	return true;
}

void BridgeRound::end_cleanup (size_t component) noexcept
{
	component_flags [component] |= Cleaned;
}

void BridgeRound::end () noexcept
{
	lock_guard guard { lock };

	// The runtime may reuse the address of these arguments for the next round's.
	__atomic_store_n (&published_args, nullptr, __ATOMIC_RELEASE);
	indexed_args = nullptr;
	phase = Done;
}

void BridgeRound::finish () noexcept
{
	// The managed part of the round runs managed code after the runtime has made the bridge inactive, so a collection
	// can publish the next round before this point; its flag must stay.
	uint32_t expected = processed_round;
	__atomic_compare_exchange_n (&published_state.in_flight, &expected, 0, false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
}

// Runs before the bridge thread starts preparing the round, while SCC counts are still unmodified.
void BridgeRound::index (MarkCrossReferencesArgs *args) noexcept
{
	if (indexed_args == args) {
		return;
	}

	size_t component_count = args->ComponentCount;
	abort_unless (component_count <= UINT32_MAX, "Too many components in a GC bridge round");

	if (component_count + 1 > component_capacity) {
		size_t capacity = Helpers::add_with_overflow_check<size_t> (component_count, 1);
		ensure_buffer_capacity (component_flags, capacity);
		ensure_buffer_capacity (first_edges, capacity);
		ensure_buffer_capacity (pending_components, capacity);
		component_capacity = capacity;
	}

	if (args->CrossReferenceCount > edge_capacity) {
		ensure_buffer_capacity (edges, args->CrossReferenceCount);
		edge_capacity = args->CrossReferenceCount;
	}

	indexed_args = args;
	if (++indexed_round == 0) {
		indexed_round = 1;
	}

	for (size_t i = 0; i < component_count; i++) {
		component_flags [i] = 0;
		first_edges [i] = 0;

		const StronglyConnectedComponent &scc = args->Components [i];
		for (size_t j = 0; j < scc.Count; j++) {
			HandleContext *context = scc.Contexts [j];
			abort_unless (context != nullptr, "Context must not be null");
			context->bridge_round = indexed_round;
			context->bridge_component = static_cast<uint32_t> (i);
		}
	}
	first_edges [component_count] = 0;

	// Lay the cross references out as per-component successor lists.
	for (size_t i = 0; i < args->CrossReferenceCount; i++) {
		const ComponentCrossReference &xref = args->CrossReferences [i];
		abort_unless (xref.SourceGroupIndex < component_count && xref.DestinationGroupIndex < component_count, "Cross reference must point at components of the round");
		first_edges [xref.SourceGroupIndex + 1]++;
	}

	for (size_t i = 0; i < component_count; i++) {
		first_edges [i + 1] += first_edges [i];
		pending_components [i] = first_edges [i];
	}

	for (size_t i = 0; i < args->CrossReferenceCount; i++) {
		const ComponentCrossReference &xref = args->CrossReferences [i];
		edges [pending_components [xref.SourceGroupIndex]++] = xref.DestinationGroupIndex;
	}
}

void BridgeRound::retain (JNIEnv *env, size_t component) noexcept
{
	if ((component_flags [component] & Retained) != 0) {
		return;
	}

	component_flags [component] |= Retained;
	published_state.retained_components++;
	size_t pending_count = 0;
	pending_components [pending_count++] = component;

	while (pending_count > 0) {
		size_t current = pending_components [--pending_count];

		// A component that is not weakened yet is left strong by the bridge thread, and a cleaned one is strong again.
		if ((component_flags [current] & (Weakened | Cleaned)) == Weakened) {
			const StronglyConnectedComponent &scc = indexed_args->Components [current];
			for (size_t j = 0; j < scc.Count; j++) {
				abort_unless (scc.Contexts [j] != nullptr, "Context must not be null");
				promote (env, *scc.Contexts [j]);
			}
		}

		for (size_t e = first_edges [current]; e < first_edges [current + 1]; e++) {
			size_t next = edges [e];
			if ((component_flags [next] & Retained) == 0) {
				component_flags [next] |= Retained;
				published_state.retained_components++;
				pending_components [pending_count++] = next;
			}
		}
	}
}

void BridgeRound::promote (JNIEnv *env, HandleContext &context) noexcept
{
	JniObjectReferenceControlBlock *control_block = context.control_block;
	abort_unless (control_block != nullptr, "Control block must not be null");
	if (control_block->handle_type != JNIWeakGlobalRefType) {
		return;
	}

	jobject weak = control_block->handle;
	jobject handle = env->NewGlobalRef (weak);
	if (handle == nullptr) {
		// As in BridgeProcessing::take_global_ref, null without an exception means that the Java GC has found the
		// object unreachable, and cleanup will see the peer as collected. It is never the acquired peer itself.
		if (env->ExceptionCheck ()) [[unlikely]] {
			env->ExceptionDescribe ();
			env->ExceptionClear ();
			Helpers::abort_application (LOG_GC, "Failed to promote a weak global reference to a global reference while acquiring a peer"sv);
		}
		published_state.promote_failures++;
		return;
	}

	published_state.promoted++;

	if ((log_categories & LOG_GREF) != 0) [[unlikely]] {
		OSBridge::_monodroid_gref_log_new (weak, OSBridge::get_object_ref_type (env, weak),
			handle, OSBridge::get_object_ref_type (env, handle),
			"acquire_peer", gettid (), "   at [[clr-gc:acquire_peer]]");
		OSBridge::_monodroid_weak_gref_delete (weak, OSBridge::get_object_ref_type (env, weak),
			"acquire_peer", gettid (), "   at [[clr-gc:acquire_peer]]");
	} else {
		OSBridge::_monodroid_gref_inc ();
		OSBridge::_monodroid_weak_gref_dec ();
	}

	control_block->handle = handle;
	control_block->handle_type = JNIGlobalRefType;
	env->DeleteWeakGlobalRef (weak);
}

TemporaryPeerMap::TemporaryPeerMap (JNIEnv *jni_env, MarkCrossReferencesArgs *args) noexcept
	: env{ jni_env },
	  cross_refs{ args }
{
	size_t map_capacity = 0;
	for (size_t i = 0; i < cross_refs->ComponentCount; i++) {
		const StronglyConnectedComponent &scc = cross_refs->Components [i];
		abort_unless (!is_temporary_peer_index (scc.Count), "SCC count must not use the temporary peer marker bit");
		if (scc.Count == 0) {
			map_capacity = Helpers::add_with_overflow_check<size_t> (map_capacity, 1);
		}
	}

	if (map_capacity == 0) {
		return;
	}

	constexpr size_t local_ref_slack = 16;
	constexpr size_t max_jint = static_cast<size_t> (0x7fffffff);
	size_t desired_capacity = Helpers::add_with_overflow_check<size_t> (map_capacity, local_ref_slack);
	jint requested_capacity = static_cast<jint> (desired_capacity > max_jint ? max_jint : desired_capacity);

	if (env->EnsureLocalCapacity (requested_capacity) != JNI_OK) [[unlikely]] {
		env->ExceptionClear ();
		log_warnf (LOG_GC, "Failed to reserve JNI local reference capacity for %zu temporary peers", map_capacity);
	}

	capacity = map_capacity;
	peers = static_cast<jobject*> (std::calloc (capacity, sizeof (jobject)));
	abort_unless (peers != nullptr, "Failed to allocate GC bridge temporary peer map");
}

TemporaryPeerMap::~TemporaryPeerMap () noexcept
{
	if (peers == nullptr) {
		return;
	}

	for (size_t i = 0; i < count; i++) {
		jobject temporary_peer = peers [i];
		if (temporary_peer != nullptr) {
			env->DeleteLocalRef (temporary_peer);
			peers [i] = nullptr;
		}
	}

	for (size_t i = 0; i < cross_refs->ComponentCount; i++) {
		StronglyConnectedComponent &scc = cross_refs->Components [i];
		if (is_temporary_peer_index (scc.Count)) {
			scc.Count = 0;
		}
	}

	count = 0;
	std::free (peers);
	peers = nullptr;
	capacity = 0;
}

void TemporaryPeerMap::initialize_on_runtime_init (JNIEnv *env, jclass runtimeClass) noexcept
{
	abort_if_invalid_pointer_argument (env, "env");
	abort_if_invalid_pointer_argument (runtimeClass, "runtimeClass");

	GCUserPeer_class = RuntimeUtil::get_class_from_runtime_field (env, runtimeClass, "mono_android_GCUserPeer", true);
	abort_unless (GCUserPeer_class != nullptr, "Failed to load mono.android.GCUserPeer!");

	GCUserPeer_ctor = env->GetMethodID (GCUserPeer_class, "<init>", "()V");
	abort_unless (GCUserPeer_ctor != nullptr, "Failed to load mono.android.GCUserPeer constructor!");
}

void TemporaryPeerMap::add (StronglyConnectedComponent &scc) noexcept
{
	abort_unless (peers != nullptr, "Temporary peer map must not be null");
	abort_unless (count < capacity, "Temporary peer map must not be full");

	jobject temporary_peer = env->NewObject (GCUserPeer_class, GCUserPeer_ctor);
	if (temporary_peer == nullptr) [[unlikely]] {
		constexpr std::string_view failure = "Failed to create a temporary peer during GC bridge processing"sv;
		if (env->ExceptionCheck ()) {
			env->ExceptionDescribe ();
			env->ExceptionClear ();
		}
		Helpers::abort_application (LOG_GC, failure);
	}

	size_t temporary_peer_index = count++;
	peers [temporary_peer_index] = temporary_peer;
	scc.Count = encode_temporary_peer_index (temporary_peer_index);
}

bool TemporaryPeerMap::has_temporary_peer (const StronglyConnectedComponent &scc) const noexcept
{
	return is_temporary_peer_index (scc.Count);
}

jobject TemporaryPeerMap::get (const StronglyConnectedComponent &scc) const noexcept
{
	size_t temporary_peer_index = decode_temporary_peer_index (scc.Count);
	abort_unless (temporary_peer_index < count, "Temporary peer index must be in range");

	return peers [temporary_peer_index];
}

bool TemporaryPeerMap::is_temporary_peer_index (size_t count) noexcept
{
	return (count & temporary_peer_index_sign_bit) != 0;
}

size_t TemporaryPeerMap::encode_temporary_peer_index (size_t index) noexcept
{
	abort_unless (!is_temporary_peer_index (index), "Temporary peer index is too large");
	return ~index;
}

size_t TemporaryPeerMap::decode_temporary_peer_index (size_t count) noexcept
{
	abort_unless (is_temporary_peer_index (count), "SCC count must use the temporary peer marker bit");
	return ~count;
}

void BridgeProcessing::initialize_on_runtime_init (JNIEnv *env, jclass runtimeClass) noexcept
{
	abort_if_invalid_pointer_argument (env, "env");
	abort_if_invalid_pointer_argument (runtimeClass, "runtimeClass");

	TemporaryPeerMap::initialize_on_runtime_init (env, runtimeClass);

	// Cache the IGCUserPeer interface method IDs once, instead of resolving them per reference edge.
	IGCUserPeer_class = RuntimeUtil::get_class_from_runtime_field (env, runtimeClass, "mono_android_IGCUserPeer", true);
	abort_unless (IGCUserPeer_class != nullptr, "Failed to load mono.android.IGCUserPeer!");

	IGCUserPeer_monodroidAddReference = env->GetMethodID (IGCUserPeer_class, "monodroidAddReference", "(Ljava/lang/Object;)V");
	IGCUserPeer_monodroidClearReferences = env->GetMethodID (IGCUserPeer_class, "monodroidClearReferences", "()V");

	abort_unless (
		IGCUserPeer_monodroidAddReference != nullptr && IGCUserPeer_monodroidClearReferences != nullptr,
		"Failed to load mono.android.IGCUserPeer methods!");
}

BridgeProcessing::BridgeProcessing (MarkCrossReferencesArgs *args) noexcept
	: env{ OSBridge::ensure_jnienv () },
	  cross_refs{ args }
{
	if (args == nullptr) [[unlikely]] {
		Helpers::abort_application (LOG_GC, "Cross references argument is a NULL pointer"sv);
	}

	if (args->ComponentCount > 0 && args->Components == nullptr) [[unlikely]] {
		Helpers::abort_application (LOG_GC, "Components member of the cross references arguments structure is NULL"sv);
	}

	if (args->CrossReferenceCount > 0 && args->CrossReferences == nullptr) [[unlikely]] {
		Helpers::abort_application (LOG_GC, "CrossReferences member of the cross references arguments structure is NULL"sv);
	}
}

void BridgeProcessing::process () noexcept
{
	BridgeRound::begin (cross_refs);
	prepare_for_java_collection ();
	BridgeRound::enter (BridgeRound::JavaCollection);
	GCBridge::trigger_java_gc (env);
	cleanup_after_java_collection ();
	BridgeRound::end ();
	log_gc_summary ();
}

void BridgeProcessing::prepare_for_java_collection () noexcept
{
	prepare_sccs_and_cross_references_for_java_collection ();

	// Temporary peer indexes have been reset, so SCC counts are safe to use normally again.
	// Switch global to weak references, except in the components that a thread has acquired a peer from
	BridgeRound::enter (BridgeRound::Weakening);
	for (size_t i = 0; i < cross_refs->ComponentCount; i++) {
		lock_guard round_lock { BridgeRound::lock };
		if (!BridgeRound::begin_weakening (i)) {
			continue;
		}

		const StronglyConnectedComponent &scc = cross_refs->Components [i];
		for (size_t j = 0; j < scc.Count; j++) {
			const HandleContext *context = scc.Contexts [j];
			abort_unless (context != nullptr, "Context must not be null");

			take_weak_global_ref (*context);
		}
	}
}

void BridgeProcessing::prepare_sccs_and_cross_references_for_java_collection () noexcept
{
	TemporaryPeerMap temporary_peers { env, cross_refs };

	// Before looking at xrefs, scan the SCCs. During collection, an SCC has to behave like a
	// single object. If the number of objects in the SCC is anything other than 1, the SCC
	// must be doctored to mimic that one-object nature.
	for (size_t i = 0; i < cross_refs->ComponentCount; i++) {
		const StronglyConnectedComponent &scc = cross_refs->Components [i];
		prepare_scc_for_java_collection (i, scc, temporary_peers);
	}

	// Add the cross scc refs
	for (size_t i = 0; i < cross_refs->CrossReferenceCount; i++) {
		const ComponentCrossReference &xref = cross_refs->CrossReferences [i];
		add_cross_reference (xref.SourceGroupIndex, xref.DestinationGroupIndex, temporary_peers);
	}
}

void BridgeProcessing::prepare_scc_for_java_collection (size_t scc_index, const StronglyConnectedComponent &scc, TemporaryPeerMap &temporary_peers) noexcept
{
	// Count == 0 case: Some SCCs might have no IGCUserPeers associated with them, so we must create one
	if (scc.Count == 0) {
		temporary_peers.add (cross_refs->Components [scc_index]);
		return;
	}

	// Count == 1 case: The SCC contains a single object, there is no need to do anything special.
	if (scc.Count == 1) {
		return;
	}

	// Count > 1 case: The SCC contains many objects which must be collected as one.
	// Solution: Make all objects within the SCC directly or indirectly reference each other
	add_circular_references (scc);
}

CrossReferenceTarget BridgeProcessing::select_cross_reference_target (size_t scc_index, TemporaryPeerMap &temporary_peers) noexcept
{
	const StronglyConnectedComponent &scc = cross_refs->Components [scc_index];

	if (temporary_peers.has_temporary_peer (scc)) {
		jobject temporary_peer = temporary_peers.get (scc);
		abort_unless (temporary_peer != nullptr, "Temporary peer must not be null");
		return { .is_temporary_peer = true, .temporary_peer = temporary_peer };
	}

	abort_unless (scc.Contexts [0] != nullptr, "SCC must have at least one context");
	return { .is_temporary_peer = false, .context = scc.Contexts [0] };
}

// caller must ensure that scc.Count > 1
void BridgeProcessing::add_circular_references (const StronglyConnectedComponent &scc) noexcept
{
	auto get_control_block = [&scc](size_t index) -> JniObjectReferenceControlBlock& {
		abort_unless (scc.Contexts [index] != nullptr, "Context in SCC must not be null");
		JniObjectReferenceControlBlock *control_block = scc.Contexts [index]->control_block;
		abort_unless (control_block != nullptr, "Control block in SCC must not be null");
		return *control_block;
	};

	size_t prev_index = scc.Count - 1;
	for (size_t next_index = 0; next_index < scc.Count; next_index++) {
		JniObjectReferenceControlBlock &prev = get_control_block (prev_index);
		const JniObjectReferenceControlBlock &next = get_control_block (next_index);

		bool reference_added = add_reference (prev.handle, next.handle);

		abort_unless (reference_added, [this, &prev, &next] {
			jclass prev_java_class = env->GetObjectClass (prev.handle);
			const char *prev_class_name = HostCommon::get_java_class_name_for_TypeManager (prev_java_class);

			jclass next_java_class = env->GetObjectClass (next.handle);
			const char *next_class_name = HostCommon::get_java_class_name_for_TypeManager (next_java_class);

			return detail::_format_message (
				"Failed to add reference between objects in a strongly connected component: %s -> %s.",
				prev_class_name,
				next_class_name);
		});

		prev.refs_added = 1;
		prev_index = next_index;
	}
}

void BridgeProcessing::add_cross_reference (size_t source_index, size_t dest_index, TemporaryPeerMap &temporary_peers) noexcept
{
	CrossReferenceTarget from = select_cross_reference_target (source_index, temporary_peers);
	CrossReferenceTarget to = select_cross_reference_target (dest_index, temporary_peers);

	if (add_reference (from.get_handle(), to.get_handle(), from.is_gc_user_peer_known ())) {
		from.mark_refs_added_if_needed ();
	}
}

bool BridgeProcessing::add_reference (jobject from, jobject to, bool known_gc_user_peer) noexcept
{
	abort_if_invalid_pointer_argument (from, "from");
	abort_if_invalid_pointer_argument (to, "to");

	if (!known_gc_user_peer && !env->IsInstanceOf (from, IGCUserPeer_class)) [[unlikely]] {
		jclass java_class = env->GetObjectClass (from);
		log_missing_add_references_method (java_class);
		env->DeleteLocalRef (java_class);
		return false;
	}

	env->CallVoidMethod (from, IGCUserPeer_monodroidAddReference, to);
	abort_on_pending_java_exception ("A Java exception was thrown by monodroidAddReference during GC bridge processing"sv);
	return true;
}

void BridgeProcessing::clear_references_if_needed (const HandleContext &context) noexcept
{
	if (context.is_collected ()) {
		return;
	}

	JniObjectReferenceControlBlock *control_block = context.control_block;

	abort_unless (control_block != nullptr, "Control block must not be null");
	abort_unless (control_block->handle != nullptr, "Control block handle must not be null");
	abort_unless (control_block->handle_type == JNIGlobalRefType, "Control block handle type must be global reference");

	if (control_block->refs_added == 0) {
		return;
	}

	clear_references (control_block->handle);
	control_block->refs_added = 0;
}

void BridgeProcessing::clear_references (jobject handle) noexcept
{
	abort_if_invalid_pointer_argument (handle, "handle");

	// refs_added is set only after add_reference verifies that the source implements IGCUserPeer.
#if DEBUG
	abort_unless (env->IsInstanceOf (handle, IGCUserPeer_class), "Object with added references must implement IGCUserPeer");
#endif

	env->CallVoidMethod (handle, IGCUserPeer_monodroidClearReferences);
	abort_on_pending_java_exception ("A Java exception was thrown by monodroidClearReferences during GC bridge processing"sv);
}

void BridgeProcessing::abort_on_pending_java_exception (std::string_view message) noexcept
{
	if (!env->ExceptionCheck ()) [[likely]] {
		return;
	}

	env->ExceptionDescribe ();
	env->ExceptionClear ();
	Helpers::abort_application (LOG_GC, message);
}

void BridgeProcessing::take_global_ref (HandleContext &context) noexcept
{
	abort_unless (context.control_block != nullptr, "Control block must not be null");
	abort_unless (context.control_block->handle_type == JNIWeakGlobalRefType, "Expected weak global reference type for handle");

	jobject weak = context.control_block->handle;
	jobject handle = env->NewGlobalRef (weak);

	log_weak_to_gref (weak, handle);

	if (handle == nullptr) {
		// A null result normally means the weak reference's target was collected by the Java GC.
		// However, NewGlobalRef can also fail (returning null with a pending exception) when the VM
		// is out of memory or the global reference table is full. Treating that as "collected" would
		// tear down a live peer, so distinguish the two and fail fast on a genuine failure.
		abort_on_pending_java_exception ("Failed to promote a weak global reference to a global reference during GC bridge processing"sv);
		log_weak_ref_collected (weak);
	}

	context.control_block->handle = handle; // by doing this, the weak reference won't be deleted AGAIN in managed code
	context.control_block->handle_type = JNIGlobalRefType;

	log_weak_ref_delete (weak);
	env->DeleteWeakGlobalRef (weak);
}

void BridgeProcessing::take_weak_global_ref (const HandleContext &context) noexcept
{
	abort_unless (context.control_block != nullptr, "Control block must not be null");
	abort_unless (context.control_block->handle_type == JNIGlobalRefType, "Expected global reference type for handle");

	jobject handle = context.control_block->handle;
	log_take_weak_global_ref (handle);

	jobject weak = env->NewWeakGlobalRef (handle);
	if (weak == nullptr) [[unlikely]] {
		// `handle` is a valid strong global reference, so NewWeakGlobalRef only returns null when the
		// VM is out of memory. Continuing would delete the strong reference below and lose the object
		// (a later NewGlobalRef of a null weak reference would look like a collected peer), so fail fast.
		// The OOM failure raises a pending exception; abort unconditionally in case it somehow did not.
		constexpr std::string_view failure = "Failed to create a weak global reference during GC bridge processing"sv;
		abort_on_pending_java_exception (failure);
		Helpers::abort_application (LOG_GC, failure);
	}
	log_weak_gref_new (handle, weak);

	context.control_block->handle = weak;
	context.control_block->handle_type = JNIWeakGlobalRefType;

	log_gref_delete (handle);
	env->DeleteGlobalRef (handle);
}

void BridgeProcessing::cleanup_after_java_collection () noexcept
{
	BridgeRound::enter (BridgeRound::Cleanup);
	for (size_t i = 0; i < cross_refs->ComponentCount; i++) {
		const StronglyConnectedComponent &scc = cross_refs->Components [i];

		// try to switch back to global refs to analyze what stayed alive; a peer acquired during the round
		// has a global reference already
		{
			lock_guard round_lock { BridgeRound::lock };
			for (size_t j = 0; j < scc.Count; j++) {
				HandleContext *context = scc.Contexts [j];
				abort_unless (context != nullptr, "Context must not be null");
				abort_unless (context->control_block != nullptr, "Control block must not be null");

				if (context->control_block->handle_type == JNIWeakGlobalRefType) {
					take_global_ref (*context);
				}
			}
			BridgeRound::end_cleanup (i);
		}

		for (size_t j = 0; j < scc.Count; j++) {
			clear_references_if_needed (*scc.Contexts [j]);
		}

		abort_unless_all_collected_or_all_alive (scc);
	}
}

void BridgeProcessing::abort_unless_all_collected_or_all_alive (const StronglyConnectedComponent &scc) noexcept
{
	if (scc.Count == 0) {
		return;
	}

	abort_unless (scc.Contexts [0] != nullptr, "Context must not be null");
	bool is_collected = scc.Contexts [0]->is_collected ();

	for (size_t j = 1; j < scc.Count; j++) {
		const HandleContext *context = scc.Contexts [j];
		abort_unless (context != nullptr, "Context must not be null");
		abort_unless (context->is_collected () == is_collected, "Cannot have a mix of collected and alive contexts in the SCC");
	}
}

jobject CrossReferenceTarget::get_handle () const noexcept
{
	if (is_temporary_peer) {
		return temporary_peer;
	}

	abort_unless (context != nullptr, "Context must not be null");
	abort_unless (context->control_block != nullptr, "Control block must not be null");
	return context->control_block->handle;
}

bool CrossReferenceTarget::is_gc_user_peer_known () const noexcept
{
	if (is_temporary_peer) {
		return true;
	}

	abort_unless (context != nullptr, "Context must not be null");
	abort_unless (context->control_block != nullptr, "Control block must not be null");
	return context->control_block->refs_added != 0;
}

void CrossReferenceTarget::mark_refs_added_if_needed () noexcept
{
	if (is_temporary_peer) {
		return;
	}

	abort_unless (context != nullptr, "Context must not be null");
	abort_unless (context->control_block != nullptr, "Control block must not be null");
	context->control_block->refs_added = 1;
}

[[gnu::always_inline]]
void BridgeProcessing::log_missing_add_references_method ([[maybe_unused]] jclass java_class) noexcept
{
	log_errorf (LOG_DEFAULT, "Failed to find monodroidAddReferences method");
#if DEBUG
	abort_if_invalid_pointer_argument (java_class, "java_class");
	if (!Logger::gc_spew_enabled ()) [[likely]] {
		return;
	}

	char *class_name = HostCommon::get_java_class_name_for_TypeManager (java_class);
	log_errorf (LOG_GC, "Missing monodroidAddReferences method for object of class %s", optional_string (class_name));
	free (class_name);
#endif
}

[[gnu::always_inline]]
void BridgeProcessing::log_weak_to_gref (jobject weak, jobject handle) noexcept
{
	if (handle != nullptr) {
		if ((log_categories & LOG_GREF) != 0) [[unlikely]] {
			OSBridge::_monodroid_gref_log_new (weak, OSBridge::get_object_ref_type (env, weak),
				handle, OSBridge::get_object_ref_type (env, handle),
				"finalizer", gettid (),
				"   at [[clr-gc:take_global_ref]]");
		} else {
			OSBridge::_monodroid_gref_inc ();
		}
	}

	if (!Logger::gref_log ()) [[likely]] {
		return;
	}

	OSBridge::_monodroid_gref_logf (
		"take_global_ref wref=0x%" PRIxPTR " -> handle=0x%" PRIxPTR "\n",
		reinterpret_cast<uintptr_t> (weak),
		reinterpret_cast<uintptr_t> (handle));
}

[[gnu::always_inline]]
void BridgeProcessing::log_weak_ref_collected (jobject weak) noexcept
{
	if (!Logger::gc_spew_enabled ()) [[likely]] {
		return;
	}

	OSBridge::_monodroid_gref_logf (
		"handle 0x%" PRIxPTR "/W; was collected by a Java GC",
		reinterpret_cast<uintptr_t> (weak));
}

[[gnu::always_inline]]
void BridgeProcessing::log_take_weak_global_ref (jobject handle) noexcept
{
	if (!Logger::gref_log ()) [[likely]] {
		return;
	}

	OSBridge::_monodroid_gref_logf ("take_weak_global_ref handle=0x%" PRIxPTR "\n", reinterpret_cast<uintptr_t> (handle));
}

[[gnu::always_inline]]
void BridgeProcessing::log_weak_gref_new (jobject handle, jobject weak) noexcept
{
	if ((log_categories & LOG_GREF) != 0) [[unlikely]] {
		OSBridge::_monodroid_weak_gref_new (handle, OSBridge::get_object_ref_type (env, handle),
			weak, OSBridge::get_object_ref_type (env, weak),
			"finalizer", gettid (), "   at [[clr-gc:take_weak_global_ref]]");
	} else {
		OSBridge::_monodroid_weak_gref_inc ();
	}
}

[[gnu::always_inline]]
void BridgeProcessing::log_gref_delete (jobject handle) noexcept
{
	if ((log_categories & LOG_GREF) != 0) [[unlikely]] {
		OSBridge::_monodroid_gref_log_delete (handle, OSBridge::get_object_ref_type (env, handle),
			"finalizer", gettid (), "   at [[clr-gc:take_weak_global_ref]]");
	} else {
		OSBridge::_monodroid_gref_dec ();
	}
}

[[gnu::always_inline]]
void BridgeProcessing::log_weak_ref_delete (jobject weak) noexcept
{
	if ((log_categories & LOG_GREF) != 0) [[unlikely]] {
		OSBridge::_monodroid_weak_gref_delete (weak, OSBridge::get_object_ref_type (env, weak),
			"finalizer", gettid (), "   at [[clr-gc:take_global_ref]]");
	} else {
		OSBridge::_monodroid_weak_gref_dec ();
	}
}

[[gnu::always_inline]]
void BridgeProcessing::log_gc_summary () noexcept
{
	if (!Logger::gc_spew_enabled ()) [[likely]] {
		return;
	}

	size_t total = 0;
	size_t alive = 0;

	for (size_t i = 0; i < cross_refs->ComponentCount; i++) {
		const StronglyConnectedComponent &scc = cross_refs->Components [i];

		for (size_t j = 0; j < scc.Count; j++) {
			HandleContext *context = scc.Contexts [j];
			abort_unless (context != nullptr, "Context must not be null");

			total = Helpers::add_with_overflow_check<size_t> (total, 1);
			if (!context->is_collected ()) {
				alive = Helpers::add_with_overflow_check<size_t> (alive, 1);
			}
		}
	}

	log_infof (LOG_GC, "GC cleanup summary: %zu objects tested - resurrecting %zu.", total, alive);
}
