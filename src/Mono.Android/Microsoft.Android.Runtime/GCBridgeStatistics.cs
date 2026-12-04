using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Java;
using System.Text;
using System.Threading;

namespace Microsoft.Android.Runtime;

static partial class JavaMarshalRegisteredPeers
{
	// Diagnostic only, behind RuntimeFeature.GCBridgeStatistics. Writes one logcat line per GC bridge round: the round
	// time, the shape of the graph, and the managed types of the candidates with how many of each Java kept alive.
	// It runs on the bridge thread inside the bridge callbacks, where the candidates are still alive, and reads their
	// targets with the plain handle getter: the bridge-wait getter of WeakReference would wait on this very round.
#pragma warning disable CA1416
	internal static unsafe class GCBridgeStatistics
	{
		const int TopTypes = 20;

		static readonly Dictionary<Type, (int Candidates, int Collected)> types = new ();
		static long startTicks;
		static int round, components, multiObjectComponents, objects, crossReferences, collected, untyped, gc0, gc1, gc2;

		public static void Begin (MarkCrossReferencesArgs* mcr)
		{
			types.Clear ();
			gc0 = GC.CollectionCount (0);
			gc1 = GC.CollectionCount (1);
			gc2 = GC.CollectionCount (2);
			components = (int) mcr->ComponentCount;
			crossReferences = (int) mcr->CrossReferenceCount;
			multiObjectComponents = objects = collected = untyped = 0;
			for (nuint i = 0; i < mcr->ComponentCount; i++) {
				StronglyConnectedComponent component = mcr->Components [i];
				if (component.Count > 1)
					multiObjectComponents++;
				for (nuint j = 0; j < component.Count; j++) {
					objects++;
					Type? type = TypeOf ((HandleContext*) component.Contexts [j]);
					if (type == null) {
						untyped++;
						continue;
					}
					types.TryGetValue (type, out var counts);
					types [type] = (counts.Candidates + 1, counts.Collected);
				}
			}
			// The round is timed from here, so the walk above is not part of it.
			startTicks = Stopwatch.GetTimestamp ();
		}

		public static void Collected (GCHandle handle)
		{
			collected++;
			Type? type = handle.Target?.GetType ();
			if (type != null && types.TryGetValue (type, out var counts))
				types [type] = (counts.Candidates, counts.Collected + 1);
		}

		// Deferred disposals since the previous line; any thread updates them.
		static int deferred, releasedOnBridgeThread, releasedLater, deferredMax;

		public static void Deferred (int pending)
		{
			Interlocked.Increment (ref deferred);
			int max;
			while (pending > (max = Volatile.Read (ref deferredMax)) && Interlocked.CompareExchange (ref deferredMax, pending, max) != max) {
			}
		}

		public static void Released (bool onBridgeThread)
		{
			if (onBridgeThread)
				Interlocked.Increment (ref releasedOnBridgeThread);
			else
				Interlocked.Increment (ref releasedLater);
		}

		public static void End ()
		{
			double ms = Stopwatch.GetElapsedTime (startTicks).TotalMilliseconds;
			round++;
			var text = new StringBuilder ();
			text.Append (CultureInfo.InvariantCulture,
				$"bridgestats round={round} ms={ms:0.#} components={components} multi={multiObjectComponents} objects={objects} xrefs={crossReferences} collected={collected} untyped={untyped} gc0={gc0} gc1={gc1} gc2={gc2}");
			if (s_bridgeRound != null) {
				BridgeRoundState* state = s_bridgeRound;
				text.Append (CultureInfo.InvariantCulture,
					$" acquired={state->Acquired [0]}/{state->Acquired [1]}/{state->Acquired [2]}/{state->Acquired [3]}/{state->Acquired [4]}/{state->Acquired [5]} candidates={state->AcquiredCandidates} retained={state->RetainedComponents} promoted={state->Promoted} promotefail={state->PromoteFailures} lockmax_us={state->LockWaitMaxMicroseconds} sameobjmax_us={state->SameObjectMaxMicroseconds} retainmax_us={state->RetainMaxMicroseconds}");
			}
			text.Append (CultureInfo.InvariantCulture,
				$" deferred={Interlocked.Exchange (ref deferred, 0)} released_bridge={Interlocked.Exchange (ref releasedOnBridgeThread, 0)} released_later={Interlocked.Exchange (ref releasedLater, 0)} deferredmax={Interlocked.Exchange (ref deferredMax, 0)}");
			var sorted = new List<KeyValuePair<Type, (int Candidates, int Collected)>> (types);
			sorted.Sort ((a, b) => b.Value.Candidates.CompareTo (a.Value.Candidates));
			var items = new List<string> ();
			for (int i = 0; i < sorted.Count && i < TopTypes; i++) {
				var entry = sorted [i];
				items.Add (string.Create (CultureInfo.InvariantCulture, $"{entry.Key.FullName ?? entry.Key.Name}:{entry.Value.Candidates}/{entry.Value.Candidates - entry.Value.Collected}"));
			}
			AppendLines (text, $"bridgetypes round={round} ", items);
			global::Android.Runtime.Logger.Log (global::Android.Runtime.LogLevel.Info, "PERFBRIDGE", text.ToString ());
		}

		// liblog cuts a message at 1024 bytes, so long lists go out as several lines that each repeat the round.
		static void AppendLines (StringBuilder text, string prefix, IEnumerable<string> items)
		{
			int lineStart = -1;
			foreach (var item in items) {
				if (lineStart < 0 || text.Length - lineStart + item.Length > 900) {
					text.Append ('\n');
					lineStart = text.Length;
					text.Append (prefix).Append (item);
					continue;
				}
				text.Append (',').Append (item);
			}
		}

		static Type? TypeOf (HandleContext* context) =>
			HandleContext.GetAssociatedGCHandle (context).Target?.GetType ();
	}
#pragma warning restore CA1416
}
