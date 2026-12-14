// LoadStageProbe.cs — per-stage instrumentation for a loading flow: a realtime wall clock per (async)
// stage plus ProfilerMarkers for the synchronous segments inside it, so a capture attributes cost to a
// STAGE instead of to a method.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your Editor version.
// Mechanism and citations: ../references/profiling.md §4.3 (instrument, don't Deep Profile) and §7 (Editor
// vs device); the stage list itself is ../references/async-patterns.md §1.1 and
// ../templates/LoadingPipeline.cs.
//
// WHAT THIS BUYS. With spans named per stage, "the load took 6 s" becomes "download 4.1 s, asset load
// 1.2 s of which integration was capped every frame, instantiate 0.7 s" — and, with a marker around each
// synchronous segment, in the CPU Timeline the engine's own work (Application.Integrate Assets in
// Background, AsyncUploadManager.*, worker-thread decompression) lines up next to yours. To check the
// per-stage numbers against a loading-screen total, time that total SEPARATELY — on a second probe
// (new LoadStageProbe("Load/Total")) or with a bare Stopwatch — never as an outer Stage span on the probe
// whose weights you copy: an outer span is summed with the stages it encloses, which doubles
// TotalMilliseconds and halves every weight CopyWeightsInto returns. Wall clock either way, not a marker:
// the total crosses frames. Deep Profile is not the alternative: it "injects profiler instrumentation
// into all your script methods", "runs significantly slower", and distorts exactly what you are trying
// to measure.
//
// EDITOR NUMBERS ARE NOT DEVICE NUMBERS. Quote these rather than paraphrasing them into a vibe:
// Play mode "runs in the same process as the Editor, so you can't fully isolate your application's CPU,
// GPU, and memory usage from the Unity Editor's usage"; Application.backgroundLoadingPriority "has no
// effect in the Editor" — so integration throttling, one of the top load-time factors, is INVISIBLE in an
// Editor capture; async state machines are classes in Debug and structs in Release, so Editor allocation
// numbers overstate await cost. And any refcount/bundle/memory conclusion needs Play Mode Script = Use
// Existing Build with a fresh content build: Use Asset Database creates no bundles at all. Locate and
// quantify in a development build ON DEVICE; sanity-check the final absolute number in a release build.
//
// THE DESIGN: TWO KINDS OF SPAN, BECAUSE A STAGE IS ASYNC AND A PROFILERMARKER CANNOT BE
//   * Stage(name) / MeasureAsync — WALL CLOCK ONLY (Stopwatch). An async stage crosses frames by
//     construction and a marker may not: "Any async `await` and any `yield` calls within an area marked up
//     with `ProfilerMarker`'s aren't supported and log an error message in the Console, even if you use
//     `Auto`." (Unity Manual, "Adding profiler markers to your code":
//     docs.unity.com/en-us/engine/6000.7/manual/analysis/profiler/customizing/adding-information-code/add-markers-code
//     — same text on the 6000.0 and 6000.3 lines.) So these spans begin no marker. They are safe across any
//     number of awaits, they exist in release players (Stopwatch is always available), and they are the
//     ONLY source of the timing table and of the pipeline weights.
//   * Sync(name) — PROFILERMARKER ONLY, for a segment that opens and closes with no await in between
//     (Object.Instantiate, one warm-up chunk), so Begin() and End() land in the same frame. ProfilerMarker
//     is in namespace Unity.Profiling: a name-taking constructor plus Begin(), End() and Auto()
//     (https://docs.unity3d.com/ScriptReference/Unity.Profiling.ProfilerMarker.html). It adds NOTHING to
//     the timing table, so a Sync inside a Stage is never counted twice.
//   ENABLE_PROFILER is a DEVELOPMENT-BUILD define: the markers (and the Addressables Profiler runtime, and
//   AsyncReadManagerMetrics) do not exist in a release player, where Sync compiles to a no-op. The
//   wall-clock timings do, which is why the weight table comes from those and not from the markers.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Cysharp.Threading.Tasks;
#if ENABLE_PROFILER
using Unity.Profiling;
#endif

namespace Game.Assets
{
    /// <summary>One measured stage: name, total realtime milliseconds, number of times it ran.</summary>
    public readonly struct StageTiming
    {
        public readonly string Name;
        public readonly double Milliseconds;
        public readonly int Hits;
        public StageTiming(string name, double ms, int hits) { Name = name; Milliseconds = ms; Hits = hits; }
        public override string ToString() => $"{Name} {Milliseconds:F1}ms x{Hits}";
    }

    /// <summary>A stage weight for <see cref="LoadingPipeline"/>: measured, normalized, sums to 1.</summary>
    public readonly struct StageWeight
    {
        public readonly string Name;
        public readonly float Weight;
        public StageWeight(string name, float weight) { Name = name; Weight = weight; }
    }

    public sealed class LoadStageProbe
    {
        /// <summary>A probe that measures nothing. Lets callers write <c>using (probe.Stage(name))</c> and
        /// <c>using (probe.Sync(name))</c> unconditionally instead of null-checking at every boundary.</summary>
        public static readonly LoadStageProbe Inactive = new LoadStageProbe("Load", enabled: false);

#if ENABLE_PROFILER
        // One marker per COMPOSED name ("prefix/segment"), created once and cached for the process. Do not
        // create a ProfilerMarker per load: the string is registered with the profiler, so per-load
        // creation is per-load registration. Main thread only, like the rest of this class.
        static readonly Dictionary<string, ProfilerMarker> s_markers =
            new Dictionary<string, ProfilerMarker>(16);

        // This probe's own segment-name -> marker view of the table above, so Sync() concatenates
        // "prefix/segment" once per name, not once per call (a warm-up chunk calls it every frame).
        readonly Dictionary<string, ProfilerMarker> _markers = new Dictionary<string, ProfilerMarker>(16);
#endif

        readonly bool _enabled;
        readonly Dictionary<string, int> _slots = new Dictionary<string, int>(16);
        readonly List<string> _names = new List<string>(16);
        readonly List<double> _ms = new List<double>(16);
        readonly List<int> _hits = new List<int>(16);
        readonly string _prefix;

        /// <param name="prefix">Marker namespace, so a capture can be filtered: "Boot/Instantiate",
        /// "Battle/WarmUpChunk". Keep it stable across builds or you cannot diff two captures.</param>
        public LoadStageProbe(string prefix = "Load", bool enabled = true)
        {
            _prefix = string.IsNullOrEmpty(prefix) ? "Load" : prefix;
            _enabled = enabled;
        }

        public bool Enabled => _enabled;

        /// <summary>
        /// Opens a WALL-CLOCK stage span: starts a realtime clock and nothing else. Dispose (or leave the
        /// <c>using</c>) to close it. Reentering the same name accumulates into the same bucket.
        /// </summary>
        /// <remarks>
        /// Safe to hold across any number of awaits and frames — that is the point: it begins no
        /// <c>ProfilerMarker</c>, because a marker around an awaited span is unsupported (see
        /// <see cref="Sync"/> for the marker, and for where it is allowed).
        /// <para>The clock is <c>Stopwatch</c> ticks — realtime, NOT scaled. Same discipline as a download
        /// timeout: a <c>Time.deltaTime</c>-based measurement stops advancing at <c>Time.timeScale == 0</c>,
        /// and a loading screen that pauses the game would then measure zero.</para>
        /// </remarks>
        public StageSpan Stage(string name)
        {
            if (!_enabled || string.IsNullOrEmpty(name)) return default;   // no-op span, no allocation
            return new StageSpan(this, SlotOf(name), Stopwatch.GetTimestamp());
        }

        /// <summary>
        /// Opens a PROFILERMARKER span around a SYNCHRONOUS segment — <c>Object.Instantiate</c>, one warm-up
        /// chunk — so it shows up by name in the CPU Timeline next to the engine's own work. Begins the
        /// cached marker now; Dispose (or leaving the <c>using</c>) ends it.
        /// </summary>
        /// <remarks>
        /// NEVER put an <c>await</c> (or a <c>yield</c>) inside the <c>using</c>: a Begin/End pair must
        /// close in the frame it opened. Unity's Manual, "Adding profiler markers to your code": "Any async
        /// `await` and any `yield` calls within an area marked up with `ProfilerMarker`'s aren't supported
        /// and log an error message in the Console, even if you use `Auto`." For a span that crosses an
        /// await use <see cref="Stage"/>, which is wall-clock only.
        /// <para>Marker-only on purpose: it adds nothing to the timing table, so a <c>Sync</c> segment
        /// inside a <c>Stage</c> span is not counted twice and the weights stay a partition of the wall
        /// clock. A no-op — no marker, no allocation — without <c>ENABLE_PROFILER</c> (any release
        /// player) and on a disabled probe.</para>
        /// </remarks>
        public SyncSpan Sync(string name)
        {
#if ENABLE_PROFILER
            if (!_enabled || string.IsNullOrEmpty(name)) return default;
            return new SyncSpan(MarkerFor(name));
#else
            return default;
#endif
        }

        /// <summary>
        /// Measures one awaited stage body — wall clock only, like <see cref="Stage"/>, which is what makes
        /// wrapping an await legal. Convenience for code that is not driven by
        /// <see cref="LoadingPipeline"/>; the token stays the last parameter, as everywhere else.
        /// </summary>
        public async UniTask<T> MeasureAsync<T>(string name, Func<CancellationToken, UniTask<T>> body,
                                                CancellationToken ct)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            using (Stage(name))
                return await body(ct);
            // The span closes on every path — success, failure, cancellation — so a cancelled stage is
            // recorded with the time it actually spent rather than vanishing from the table.
        }

        /// <summary>Per-stage totals in first-seen order. Copy, log, or upload as telemetry.</summary>
        public void CopyTimingsInto(List<StageTiming> into)
        {
            if (into == null) throw new ArgumentNullException(nameof(into));
            into.Clear();
            for (var i = 0; i < _names.Count; i++) into.Add(new StageTiming(_names[i], _ms[i], _hits[i]));
        }

        /// <summary>
        /// Normalized weights for <see cref="LoadStage.Weight"/>, derived from what this run measured.
        /// </summary>
        /// <remarks>
        /// This is the only honest source of pipeline weights: measure on the SLOWEST target device, store
        /// the table next to the content manifest, and renormalize per content set. A table measured on a
        /// warm cache is wrong for a cold install — carry both and pick using the gate's byte count. One
        /// run is not a measurement either: take three and report the spread before you commit numbers.
        /// </remarks>
        public void CopyWeightsInto(List<StageWeight> into)
        {
            if (into == null) throw new ArgumentNullException(nameof(into));
            into.Clear();
            var total = 0.0;
            for (var i = 0; i < _ms.Count; i++) total += _ms[i];
            if (total <= 0.0)
            {
                for (var i = 0; i < _names.Count; i++)
                    into.Add(new StageWeight(_names[i], 1f / Math.Max(_names.Count, 1)));
                return;   // nothing measured: equal slices, and the caller should say so in the review
            }
            for (var i = 0; i < _names.Count; i++)
                into.Add(new StageWeight(_names[i], (float)(_ms[i] / total)));
        }

        public double TotalMilliseconds
        {
            get { var t = 0.0; for (var i = 0; i < _ms.Count; i++) t += _ms[i]; return t; }
        }

        /// <summary>One-line summary for a log or a CI artifact. Include device, OS, build type, play mode
        /// and content-build identity next to it — a number without those five is not a measurement.</summary>
        public override string ToString()
        {
            var sb = new System.Text.StringBuilder(_prefix).Append(" total ")
                     .Append(TotalMilliseconds.ToString("F1")).Append("ms:");
            for (var i = 0; i < _names.Count; i++)
                sb.Append(' ').Append(_names[i]).Append('=').Append(_ms[i].ToString("F1"));
            return sb.ToString();
        }

        /// <summary>Clears the table between runs; never reuse one probe across two flows you compare.</summary>
        public void Reset() { _slots.Clear(); _names.Clear(); _ms.Clear(); _hits.Clear(); }

        int SlotOf(string name)
        {
            if (_slots.TryGetValue(name, out var slot)) return slot;
            slot = _names.Count;
            _slots.Add(name, slot);
            _names.Add(name);
            _ms.Add(0.0);
            _hits.Add(0);
            return slot;
        }

        internal void Close(int slot, long startTimestamp)
        {
            var ms = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
            _ms[slot] += ms;
            _hits[slot] += 1;
        }

        // ---------------------------------------------------------------- marker plumbing

#if ENABLE_PROFILER
        // Keyed by the COMPOSED marker name in the shared table, so two probes with different prefixes do
        // not share a marker and two probes with the same prefix do not register one twice.
        ProfilerMarker MarkerFor(string name)
        {
            if (_markers.TryGetValue(name, out var marker)) return marker;   // steady state: no concat
            var key = _prefix + "/" + name;
            if (!s_markers.TryGetValue(key, out marker))
            {
                marker = new ProfilerMarker(key);
                s_markers.Add(key, marker);
            }
            _markers.Add(name, marker);
            return marker;
        }
#endif

        /// <summary>
        /// The wall-clock span returned by <see cref="Stage"/>. A struct, so an instrumented stage
        /// allocates nothing; <c>default</c> is a valid no-op span (that is how <see cref="Inactive"/> works).
        /// </summary>
        public struct StageSpan : IDisposable
        {
            readonly LoadStageProbe _probe;
            readonly int _slot;
            readonly long _start;

            internal StageSpan(LoadStageProbe probe, int slot, long start)
            {
                _probe = probe; _slot = slot; _start = start;
            }

            public void Dispose() => _probe?.Close(_slot, _start);
        }

        /// <summary>
        /// The marker span returned by <see cref="Sync"/>: the constructor begins the marker, Dispose ends
        /// it. Synchronous segments only — no <c>await</c> between the two. <c>default</c> is a valid no-op
        /// span, and the only value that exists without <c>ENABLE_PROFILER</c>. For <c>using</c> only: a
        /// struct cannot remember that it was disposed, so a copied span, or a second manual
        /// <c>Dispose</c>, calls <c>End()</c> twice.
        /// </summary>
        public struct SyncSpan : IDisposable
        {
#if ENABLE_PROFILER
            readonly ProfilerMarker _marker;
            readonly bool _begun;   // false for default(SyncSpan): End() without a Begin() is an error

            internal SyncSpan(ProfilerMarker marker)
            {
                _marker = marker;
                _begun = true;
                marker.Begin();
            }

            public void Dispose() { if (_begun) _marker.End(); }
#else
            public void Dispose() { }
#endif
        }

        // WHAT TO AUTOMATE NEXT, once the stages are named (recipes in ../references/profiling.md §4.3):
        //   * Addressables' ProfilerCategory.Loading counters — Catalogs / Asset Bundles / Assets / Scenes
        //     [Addressables 1.21.8+] — sampled at defined checkpoints: a checkpoint where Asset Bundles
        //     should be 0 and is not is a leak, detectable with no window open and no human watching.
        //     TODO(verify) the ProfilerCounter/ProfilerRecorder API for your Editor version first.
        //   * AsyncReadManagerMetrics around a scripted flow to assert bytes read / read count, guarded by
        //     #if ENABLE_PROFILER && UNITY_2020_2_OR_NEWER ("only available in development builds"). There
        //     is NO parameterless summary call: use
        //     AsyncReadManagerMetrics.GetCurrentSummaryMetrics(AsyncReadManagerMetrics.Flags.None) — the
        //     other overload takes AsyncReadManagerMetricsFilters plus Flags, whose members are None and
        //     ClearOnRead.
        //   * handle.ReferenceCount == 0 asserted at scope teardown [Addressables 4.0.0+]; before 4.0 use
        //     the Profiler module's Handles column or a dev-build loads-vs-releases counter per key.
    }
}
