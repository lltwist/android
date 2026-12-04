#pragma once

#include <cstddef>
#include <cstdint>
#include <jni.h>
#include <pthread.h>
#include <string_view>

#include <host/gc-bridge.hh>
#include <host/os-bridge.hh>
#include <shared/cpp-util.hh>

struct CrossReferenceTarget
{
	bool is_temporary_peer;
	union
	{
		jobject temporary_peer;
		HandleContext* context;
	};

	jobject get_handle () const noexcept;
	bool is_gc_user_peer_known () const noexcept;
	void mark_refs_added_if_needed () noexcept;
};

class TemporaryPeerMap
{
public:
	explicit TemporaryPeerMap (JNIEnv *env, MarkCrossReferencesArgs *cross_refs) noexcept;
	~TemporaryPeerMap () noexcept;

	TemporaryPeerMap (const TemporaryPeerMap&) = delete;
	TemporaryPeerMap& operator= (const TemporaryPeerMap&) = delete;
	TemporaryPeerMap (TemporaryPeerMap&&) = delete;
	TemporaryPeerMap& operator= (TemporaryPeerMap&&) = delete;

	static void initialize_on_runtime_init (JNIEnv *env, jclass runtimeClass) noexcept;

	void add (StronglyConnectedComponent &scc) noexcept;
	bool has_temporary_peer (const StronglyConnectedComponent &scc) const noexcept;
	jobject get (const StronglyConnectedComponent &scc) const noexcept;

private:
	// Count is unsigned, so encode the temporary peer index as ~index. This stores the same bit
	// pattern as -(index + 1), giving us a sign bit marker while preserving index 0.
	// The destructor resets every marker before returning cross_refs to the runtime.
	static constexpr size_t temporary_peer_index_sign_bit = ~(~size_t { 0 } >> 1);

	static bool is_temporary_peer_index (size_t count) noexcept;
	static size_t encode_temporary_peer_index (size_t index) noexcept;
	static size_t decode_temporary_peer_index (size_t count) noexcept;

	static inline jclass GCUserPeer_class = nullptr;
	static inline jmethodID GCUserPeer_ctor = nullptr;

	JNIEnv *env;
	MarkCrossReferencesArgs *cross_refs;
	jobject *peers {};
	size_t count {};
	size_t capacity {};
};

// Lets a thread that holds a strong JNI reference to a peer's Java object get the peer while a bridge round is in
// flight, instead of waiting for the round to finish. The reference keeps the Java object alive through the round's
// Java GC, so the round cannot collect the peer. What the thread must not run into is the round swapping the global
// reference of that peer, or of a peer reachable from it, for a weak one and back. So acquiring a peer retains its
// component and every component reachable from it: references that are already weak become global again, and the
// round does not weaken the others.
class BridgeRound
{
public:
	enum class AcquireResult : int32_t
	{
		NotFound = 0,
		Acquired = 1,
		Unproven = 2,
	};

	enum class Candidacy : int32_t
	{
		None = 0,
		Retained = 1,
		Unretained = 2,
	};

	enum Phase : uint32_t
	{
		Published = 0,
		Preparing = 1,
		Weakening = 2,
		JavaCollection = 3,
		Cleanup = 4,
		Done = 5,
	};

	static inline pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;

	// Called by the GC with the world stopped.
	static void publish (MarkCrossReferencesArgs *args) noexcept;
	static auto state () noexcept -> const BridgeRoundState*;
	static auto acquire (JNIEnv *env, HandleContext *context, jobject reference, uint32_t *round) noexcept -> AcquireResult;
	static auto candidacy (HandleContext *context) noexcept -> Candidacy;

	// Called on the bridge processing thread; begin_weakening and end_cleanup with the lock held.
	static void begin (MarkCrossReferencesArgs *args) noexcept;
	static void enter (Phase next) noexcept;
	static bool begin_weakening (size_t component) noexcept;
	static void end_cleanup (size_t component) noexcept;
	static void end () noexcept;
	static void finish () noexcept;

private:
	static constexpr uint8_t Retained = 1u << 0;
	static constexpr uint8_t Weakened = 1u << 1;
	static constexpr uint8_t Cleaned = 1u << 2;

	static inline BridgeRoundState published_state {};
	static inline MarkCrossReferencesArgs *published_args = nullptr;

	// Bridge thread only.
	static inline uint32_t processed_round = 0;

	// Guarded by the lock.
	static inline Phase phase = Done;
	static inline MarkCrossReferencesArgs *indexed_args = nullptr;
	static inline uint32_t indexed_round = 0;
	static inline size_t component_capacity = 0;
	static inline uint8_t *component_flags = nullptr;
	static inline size_t *first_edges = nullptr;
	static inline size_t *pending_components = nullptr;
	static inline size_t edge_capacity = 0;
	static inline size_t *edges = nullptr;

	static void index (MarkCrossReferencesArgs *args) noexcept;
	static void retain (JNIEnv *env, size_t component) noexcept;
	static void promote (JNIEnv *env, HandleContext &context) noexcept;
};

class BridgeProcessing
{
public:
	explicit BridgeProcessing (MarkCrossReferencesArgs *args) noexcept;
	static void initialize_on_runtime_init (JNIEnv *jniEnv, jclass runtimeClass) noexcept;
	void process () noexcept;
private:
	JNIEnv* env;
	MarkCrossReferencesArgs *cross_refs;

	// Cached `mono.android.IGCUserPeer` interface and its methods. The method IDs are looked up
	// once from the interface class and are valid for virtual dispatch on every implementing peer,
	// so we avoid a per-edge GetObjectClass + GetMethodID lookup during bridge processing.
	static inline jclass IGCUserPeer_class = nullptr;
	static inline jmethodID IGCUserPeer_monodroidAddReference = nullptr;
	static inline jmethodID IGCUserPeer_monodroidClearReferences = nullptr;

	void prepare_for_java_collection () noexcept;
	void prepare_sccs_and_cross_references_for_java_collection () noexcept;
	void prepare_scc_for_java_collection (size_t scc_index, const StronglyConnectedComponent &scc, TemporaryPeerMap &temporary_peers) noexcept;
	void take_weak_global_ref (const HandleContext &context) noexcept;

	void add_circular_references (const StronglyConnectedComponent &scc) noexcept;
	void add_cross_reference (size_t source_index, size_t dest_index, TemporaryPeerMap &temporary_peers) noexcept;
	CrossReferenceTarget select_cross_reference_target (size_t scc_index, TemporaryPeerMap &temporary_peers) noexcept;
	bool add_reference (jobject from, jobject to, bool known_gc_user_peer = false) noexcept;

	void cleanup_after_java_collection () noexcept;
	void cleanup_scc_for_java_collection (const StronglyConnectedComponent &scc) noexcept;
	void abort_unless_all_collected_or_all_alive (const StronglyConnectedComponent &scc) noexcept;
	void take_global_ref (HandleContext &context) noexcept;

	void clear_references_if_needed (const HandleContext &context) noexcept;
	void clear_references (jobject handle) noexcept;

	// If a Java exception is pending on `env`, describe it, clear it, and abort. Bridge
	// processing has no safe way to recover from an exception thrown by a peer's reference
	// callbacks, and leaving an exception pending would make subsequent JNI calls undefined.
	void abort_on_pending_java_exception (std::string_view message) noexcept;

	void log_missing_add_references_method (jclass java_class) noexcept;
	void log_weak_to_gref (jobject weak, jobject handle) noexcept;
	void log_weak_ref_collected (jobject weak) noexcept;
	void log_take_weak_global_ref (jobject handle) noexcept;
	void log_weak_gref_new (jobject handle, jobject weak) noexcept;
	void log_gref_delete (jobject handle) noexcept;
	void log_weak_ref_delete (jobject weak) noexcept;
	void log_gc_summary () noexcept;
};
