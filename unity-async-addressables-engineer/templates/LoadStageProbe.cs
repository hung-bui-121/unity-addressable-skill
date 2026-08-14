// LoadStageProbe.cs — per-stage instrumentation for a loading flow: one ProfilerMarker per stage plus a
// realtime wall clock, so a capture attributes cost to a STAGE instead of to a method.
// NOT compiled or tested in this repository. Adapt it, then validate against your Editor version.
// Mechanism and citations: ../references/profiling.md §4.3 (instrument, don't Deep Profile) and §7 (Editor
// vs device); the stage list itself is ../references/async-patterns.md §1.1 and
// ../templates/LoadingPipeline.cs.
//
// WHAT THIS BUYS. With markers named per stage, "the load took 6 s" becomes "download 4.1 s, asset load
// 1.2 s of which integration was capped every frame, instantiate 0.7 s" — and in the CPU Timeline the
// engine's own work (Application.Integrate Assets in Background, AsyncUploadManager.*, worker-thread
// decompression) lines up next to your spans. Add ONE outer marker for the loading-screen total so the
// per-stage numbers are checkable against it. Deep Profile is not the alternative: it "injects profiler
// instrumentation into all your script methods", "runs significantly slower", and distorts exactly what
// you are trying to measure.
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
// TWO MORE THINGS THIS FILE CANNOT DO FOR YOU
//   * ENABLE_PROFILER is a DEVELOPMENT-BUILD define: the markers below (and the Addressables Profiler
//     runtime, and AsyncReadManagerMetrics) do not exist in a release player. The wall-clock timings do,
//     Stopwatch being always available, which is why the weight table comes from those and not the markers.
//   * VERIFIED (no longer a TODO): ProfilerMarker is in namespace Unity.Profiling and exposes a name-taking
//     constructor plus Begin(), End() and Auto()
//     (https://docs.unity3d.com/ScriptReference/Unity.Profiling.ProfilerMarker.html). Re-check only if your
//     Editor version predates that page's coverage. STILL TODO(verify) before committing:
//     how a span that BEGINS in one frame and ENDS in a later one is attributed in the CPU Timeline —
//     an async stage crosses frames by construction, so treat the marker as a labelled region and treat
//     the wall clock as the number, or wrap markers only around each stage's synchronous segments
//     (Object.Instantiate, a warm-up chunk) where begin and end land in the same frame.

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
        /// <summary>A probe that measures nothing. Lets callers write <c>using (probe.Stage(name))</c>
        /// unconditionally instead of null-checking at every stage boundary.</summary>
        public static readonly LoadStageProbe Inactive = new LoadStageProbe("Load", enabled: false);

#if ENABLE_PROFILER
        // One marker per stage NAME, created once and cached. Do not create a ProfilerMarker per load: the
        // string is registered with the profiler, so per-load creation is per-load registration.
        static readonly Dictionary<string, ProfilerMarker> s_markers =
            new Dictionary<string, ProfilerMarker>(16);
#endif

        readonly bool _enabled;
        readonly Dictionary<string, int> _slots = new Dictionary<string, int>(16);
        readonly List<string> _names = new List<string>(16);
        readonly List<double> _ms = new List<double>(16);
        readonly List<int> _hits = new List<int>(16);
        readonly string _prefix;

        /// <param name="prefix">Marker namespace, so a capture can be filtered: "Boot/DownloadDeps",
        /// "Battle/LoadAsset". Keep it stable across builds or you cannot diff two captures.</param>
        public LoadStageProbe(string prefix = "Load", bool enabled = true)
        {
            _prefix = string.IsNullOrEmpty(prefix) ? "Load" : prefix;
            _enabled = enabled;
        }

        public bool Enabled => _enabled;

        /// <summary>
        /// Opens a stage span: begins the stage's marker and starts a realtime clock. Dispose (or leave the
        /// <c>using</c>) to close it. Reentering the same name accumulates into the same bucket.
        /// </summary>
        /// <remarks>
        /// The clock is <c>Stopwatch</c> ticks — realtime, NOT scaled. Same discipline as a download
        /// timeout: a <c>Time.deltaTime</c>-based measurement stops advancing at <c>Time.timeScale == 0</c>,
        /// and a loading screen that pauses the game would then measure zero.
        /// </remarks>
        public StageSpan Stage(string name)
        {
            if (!_enabled || string.IsNullOrEmpty(name)) return default;   // no-op span, no allocation
            var slot = SlotOf(name);
            BeginMarker(name);
            return new StageSpan(this, name, slot, Stopwatch.GetTimestamp());
        }

        /// <summary>
        /// Measures one awaited stage body. Convenience for code that is not driven by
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

        internal void Close(string name, int slot, long startTimestamp)
        {
            EndMarker(name);
            var ms = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
            _ms[slot] += ms;
            _hits[slot] += 1;
        }

        // ---------------------------------------------------------------- marker plumbing

        // Keyed by the COMPOSED marker name, so two probes with different prefixes do not share a marker.
        // Cost: one string concat per span boundary (a handful per run, not per asset).
        void BeginMarker(string name)
        {
#if ENABLE_PROFILER
            var key = _prefix + "/" + name;
            if (!s_markers.TryGetValue(key, out var marker))
            {
                marker = new ProfilerMarker(key);
                s_markers.Add(key, marker);
            }
            marker.Begin();
#endif
        }

        void EndMarker(string name)
        {
#if ENABLE_PROFILER
            if (s_markers.TryGetValue(_prefix + "/" + name, out var marker)) marker.End();
#endif
        }

        /// <summary>
        /// The span returned by <see cref="Stage"/>. A struct, so an instrumented stage allocates nothing;
        /// <c>default</c> is a valid no-op span (that is how <see cref="Inactive"/> works).
        /// </summary>
        public struct StageSpan : IDisposable
        {
            readonly LoadStageProbe _probe;
            readonly string _name;
            readonly int _slot;
            readonly long _start;

            internal StageSpan(LoadStageProbe probe, string name, int slot, long start)
            {
                _probe = probe; _name = name; _slot = slot; _start = start;
            }

            public void Dispose() => _probe?.Close(_name, _slot, _start);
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
