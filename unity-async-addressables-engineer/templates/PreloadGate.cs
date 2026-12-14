// PreloadGate.cs — the download gate: resolve, size, decide against a policy, download, and own every
// handle involved.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
// Mechanism and citations: ../references/remote-content.md §4.6 (preflight: size, space, consent),
// ../references/addressables-runtime.md §6 (API contract), ../references/async-patterns.md §1.1 (pipeline
// stages 3 and 4 — the size/consent gate, then the download — are different stages, with different
// currencies).
//
// DOWNLOAD DOES NOT MEAN LOADED. A completed DownloadDependenciesAsync means bytes are in the
// UnityWebRequest cache on disk. Nothing is in memory: no AssetBundle object, no asset deserialized, no
// texture uploaded, no shader warm. A bar that reaches 100% at the end of this file is followed by
// hitching, because pipeline stages 5-7 (§1.1: load / instantiate / warm-up) have not started. This gate
// answers one question — "may we fetch these bytes, and did we?" — and nothing else.
//
// HANDLE OWNERSHIP, per handle, because each one differs:
//   * locations (LoadResourceLocationsAsync): owned here, released in a finally AFTER the download that
//     uses those locations. Held that long on purpose — whether the returned IList<IResourceLocation>
//     stays usable once its handle is released is UNVERIFIED (addressables-runtime.md §4), so this file
//     does not depend on the answer.
//   * size (GetDownloadSizeAsync): owned here, released in a finally. Mandatory, not stylistic: there is
//     NO autoReleaseHandle overload for GetDownloadSizeAsync [Addressables 2.7].
//   * download (DownloadDependenciesAsync): autoReleaseHandle FALSE, released in a finally. Two reasons,
//     both load-bearing. (1) With autoReleaseHandle: true, a handle that completed — or FAILED — before
//     the await makes UniTask's UNTYPED ToUniTask see !IsValid() and return CompletedTask, so a failed
//     download awaits as success. (2) autoReleaseHandle: true plus a manual release is a double release,
//     which throws Exception("Attempting to use an invalid operation handle") from inside your own
//     cleanup. NEVER combine the two. Release is also required before use: "the returned handle must be
//     released before Assets can be be loaded from the downloaded bundles", and a retained download
//     handle keeps those bundles referenced — the usual cause of "peak memory doubled after we added a
//     preload step" [Addressables 2.1 / 2.7].
//
// CANCELLING DOES NOT SAVE BANDWIDTH. The token stops the await and triggers the release; the transfer
// continues. The only lever that calls Abort() is the group's Request Timeout / BundleTimeout. Verify
// claims about "cancelled downloads" with a network trace, not with logs.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    /// <summary>Why the gate opened or did not. Each value is a real product state with its own UI —
    /// collapsing them into one spinner is the finding in ../references/pitfalls.md.</summary>
    public enum GateDecision
    {
        NothingToDownload,   // 0 bytes needed: already cached ON DISK. Still not loaded.
        Ready,               // allowed by policy, or consent granted
        NeedsConsent,        // over threshold or metered: ask, then re-evaluate
        ConsentDeclined,
        NotEnoughSpace,
        KeyResolvesToNothing // build/catalog error: fail loud, never retry
    }

    public readonly struct GateVerdict
    {
        public readonly GateDecision Decision;
        public readonly long WireBytes;           // GetDownloadSizeAsync: bytes still to fetch
        public readonly long EstimatedDiskBytes;  // wire x measured multiplier (DownloadGatePolicy)
        public GateVerdict(GateDecision decision, long wireBytes, long estimatedDiskBytes)
        { Decision = decision; WireBytes = wireBytes; EstimatedDiskBytes = estimatedDiskBytes; }
    }

    public readonly struct DownloadProgress
    {
        public readonly long DownloadedBytes, TotalBytes;
        public readonly bool IsDone;
        public DownloadProgress(long downloaded, long total, bool isDone = false)
        { DownloadedBytes = downloaded; TotalBytes = total; IsDone = isDone; }
        /// <summary>0..1 by BYTES, mirroring <c>DownloadStatus.Percent</c> exactly — a fully-cached cohort
        /// reads 0 until <c>IsDone</c>, then 1; formula and doc-vs-source note in
        /// ../references/addressables-runtime.md §1.
        /// <para>Which is why the <c>IsDone</c> gate below is NOT optional: drop it and every poll that
        /// sees <c>TotalBytes == 0</c> reports 100%.</para></summary>
        public float Fraction => TotalBytes > 0 ? (float)DownloadedBytes / TotalBytes : (IsDone ? 1f : 0f);
    }

    /// <summary>Adapter for callers that only have a 0..1 bar (e.g. a LoadingPipeline stage).</summary>
    public sealed class DownloadFraction : IProgress<DownloadProgress>
    {
        readonly IProgress<float> _inner;
        public DownloadFraction(IProgress<float> inner) { _inner = inner; }
        public void Report(DownloadProgress value) => _inner?.Report(value.Fraction);
    }

    /// <summary>Platform facts the gate cannot get from Addressables. Implement in project code.</summary>
    public interface IDownloadEnvironment
    {
        /// <summary>True on cellular/metered. Addressables ships no metered-network guard.</summary>
        bool IsMeteredConnection { get; }
        /// <summary>Bytes writable for cached bundles. <c>Caching.defaultCache.spaceFree</c> is the usual
        /// source; how it relates to real device free space is UNVERIFIED (remote-content.md §4.6), so log
        /// it against OS-reported free space per platform before trusting it as a guard.</summary>
        long FreeDiskBytes { get; }
    }

    /// <summary>The consent UI. True if the player agreed to fetch that many bytes.</summary>
    public interface IDownloadConsent
    {
        UniTask<bool> AskAsync(long wireBytes, CancellationToken ct);
    }

    /// <summary>Thresholds. Every number here is a PRODUCT decision — these are placeholders, not
    /// recommendations, and the disk multiplier must be measured per platform.</summary>
    public sealed class DownloadGatePolicy
    {
        public long AskAboveBytes = 25L << 20;      // ask before spending more than this, any connection
        public long AskOnMeteredAboveBytes = 0;     // 0 = always ask on metered
        public long RequiredHeadroomBytes = 64L << 20;
        /// <summary>Disk needed per wire byte. Unity rewrites cached bundles as LZ4, so an LZMA remote
        /// bundle occupies MORE disk than it downloaded — measure the delta once per platform.</summary>
        public float DiskMultiplier = 1.5f;
        /// <summary>False on WebGL: GetDownloadSizeAsync there "always returns the full AssetBundle size
        /// regardless of caching" [Addressables 2.5], so a zero-means-cached gate must special-case it.</summary>
        public bool ZeroSizeMeansCached = true;
    }

    /// <remarks>
    /// CANCELLING THREAD: the size query (<see cref="EvaluateAsync"/>, <see cref="RequestAsync"/>) and the
    /// location lookup that opens <see cref="DownloadAsync"/> stop their waits AT ONCE (owned-preempt):
    /// the handle is released through <c>Addressables.Release</c> and the caller is resumed inside the
    /// canceller's <c>cts.Cancel()</c>, on its thread. Cancel on the MAIN thread.
    /// <c>cts.CancelAfter(...)</c> and <c>new CancellationTokenSource(TimeSpan)</c> fire on a thread-pool
    /// timer: use UniTask's <c>cts.CancelAfterSlim(..., DelayType.Realtime)</c>, which fires on the
    /// PlayerLoop. And expect the exception of a pending call to arrive inside your own <c>Cancel()</c>
    /// call. (The byte-polling loop of <see cref="DownloadAsync"/> observes the token on the PlayerLoop.)
    /// </remarks>
    public sealed class PreloadGate
    {
        readonly DownloadGatePolicy _policy;
        readonly IDownloadEnvironment _env;
        readonly IDownloadConsent _consent;

        public PreloadGate(DownloadGatePolicy policy, IDownloadEnvironment env, IDownloadConsent consent)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _env = env ?? throw new ArgumentNullException(nameof(env));
            _consent = consent ?? throw new ArgumentNullException(nameof(consent));
        }

        /// <summary>
        /// Sizes the cohort and applies the policy. Downloads nothing; loads nothing. Keys here are
        /// addresses OR LABELS — labels are download cohorts, the documented preload pattern ("assign the
        /// same label, e.g. 'preload', then use it as the key"). The byte count is valid only for the
        /// CURRENT cache state: re-query immediately before downloading and never persist it in a field,
        /// because any cache clear, catalog update or OS eviction invalidates it.
        /// </summary>
        /// <remarks>CANCELLATION: stops the wait at once, inside the canceller's <c>Cancel()</c> — see
        /// CANCELLING THREAD on <see cref="PreloadGate"/>.</remarks>
        public async UniTask<GateVerdict> EvaluateAsync(IReadOnlyList<string> keysOrLabels,
                                                       CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var handle = Addressables.GetDownloadSizeAsync((IEnumerable)ToList(keysOrLabels));
            long wire;
            // owned-preempt (../references/async-patterns.md §3.2): the finally owns the handle, so a
            // stage timeout or a cancel stops the WAIT at once — inside the canceller's cts.Cancel(),
            // where that finally then runs — while the size query finishes by itself. `wire` is assigned
            // only when the query really completed; nothing reads the handle after an abandoned await.
            try { wire = await handle.ToUniTask().AttachExternalCancellation(ct); }
            finally { if (handle.IsValid()) Addressables.Release(handle); }   // no autoRelease overload

            if (wire == 0 && _policy.ZeroSizeMeansCached)
                return new GateVerdict(GateDecision.NothingToDownload, 0, 0);

            var disk = (long)(wire * _policy.DiskMultiplier);
            if (_env.FreeDiskBytes < disk + _policy.RequiredHeadroomBytes)
                return new GateVerdict(GateDecision.NotEnoughSpace, wire, disk);

            var mustAsk = wire > _policy.AskAboveBytes
                          || (_env.IsMeteredConnection && wire > _policy.AskOnMeteredAboveBytes);
            return new GateVerdict(mustAsk ? GateDecision.NeedsConsent : GateDecision.Ready, wire, disk);
        }

        /// <summary>Evaluate, ask if the policy says to, report the final decision. Still downloads
        /// nothing: the caller decides whether to proceed, so "declined" stays a first-class state.</summary>
        /// <remarks>CANCELLATION: as <see cref="EvaluateAsync"/> while the size query is pending; after
        /// that, whatever the consent implementation does with the token.</remarks>
        public async UniTask<GateVerdict> RequestAsync(IReadOnlyList<string> keysOrLabels,
                                                      CancellationToken ct)
        {
            var verdict = await EvaluateAsync(keysOrLabels, ct);
            if (verdict.Decision != GateDecision.NeedsConsent) return verdict;

            var agreed = await _consent.AskAsync(verdict.WireBytes, ct);
            return new GateVerdict(agreed ? GateDecision.Ready : GateDecision.ConsentDeclined,
                                   verdict.WireBytes, verdict.EstimatedDiskBytes);
        }

        /// <summary>
        /// Fetches the bundles these keys depend on, reporting BYTES from <c>GetDownloadStatus()</c>.
        /// Progress is pumped here rather than handed to <c>ToUniTask(progress:)</c> because that
        /// parameter's meaning is version-scoped — <c>GetDownloadStatus().Percent</c> in UniTask 2.5.6+,
        /// <c>handle.PercentComplete</c> in &lt;= 2.5.5 (bytes vs evenly-weighted sub-operations) — and the
        /// UI needs downloaded/total for a real "downloading" state. Resolving locations first is not
        /// ceremony: <c>LoadResourceLocationsAsync</c> "always completes successfully" with an EMPTY list
        /// on a miss, so it is the only safe existence probe, turning a typo'd label from "downloaded 0
        /// bytes, all fine" into a loud <see cref="GateDecision.KeyResolvesToNothing"/>.
        /// <para>Retry belongs OUTSIDE this method (the work is idempotent — cached bytes are not
        /// re-fetched) and app-level attempts compose multiplicatively with the group's own Retry Count:
        /// read that value before adding a loop (../references/async-patterns.md §6).</para>
        /// </summary>
        /// <remarks>CANCELLATION: at once, inside the canceller's <c>Cancel()</c>, while the location
        /// lookup is pending (see CANCELLING THREAD on <see cref="PreloadGate"/>); within a frame, on the
        /// PlayerLoop, once bytes are being polled. Neither stops the transfer.</remarks>
        public async UniTask<GateDecision> DownloadAsync(IReadOnlyList<string> keysOrLabels,
                                                        IProgress<DownloadProgress> progress,
                                                        CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var locations = Addressables.LoadResourceLocationsAsync(
                (IEnumerable)ToList(keysOrLabels), Addressables.MergeMode.Union);
            try
            {
                // owned-preempt again: the outer finally owns `locations`. If the token wins, `found` is
                // never assigned, no download is started, and that finally releases the lookup in flight.
                var found = await locations.ToUniTask().AttachExternalCancellation(ct);
                if (found == null || found.Count == 0) return GateDecision.KeyResolvesToNothing;

                var download = Addressables.DownloadDependenciesAsync(found, autoReleaseHandle: false);
                try
                {
                    // Poll bytes on the PlayerLoop. There is NO handle await here at all — the token goes
                    // to NextFrame, not to the handle — so none of the await shapes applies: cancellation
                    // is observed on the PlayerLoop, within a frame, and the finally below owns the handle.
                    // IsValid() first: IsDone is `!IsValid() || op.IsDone`, so a released handle reports
                    // done — safe here only because we still own this one.
                    // This loop ends only when the operation ends or the token trips, so the token must be
                    // real: give the stage a realtime timeout AND set the group's Request Timeout, which is
                    // the only setting that can fail a hung transfer instead of waiting on it forever.
                    while (download.IsValid() && !download.IsDone)
                    {
                        var status = download.GetDownloadStatus();
                        // status.IsDone is threaded through so Fraction matches DownloadStatus.Percent
                        // exactly: without it, the first poll (TotalBytes still 0) reports 100%.
                        progress?.Report(new DownloadProgress(status.DownloadedBytes, status.TotalBytes,
                                                              status.IsDone));
                        await UniTask.NextFrame(ct);   // token overloads: UniTask 2.2.2+
                    }

                    // Read the outcome from Status rather than by awaiting the untyped handle: the untyped
                    // ToUniTask completes as SUCCESS for an invalid handle, while Status/OperationException
                    // are exact. Both go through InternalOp, hence the IsValid() guard.
                    if (download.IsValid() && download.Status == AsyncOperationStatus.Failed)
                    {
                        // Rethrow the operation's OWN exception object without resetting its stack trace —
                        // a bare `throw ex` would restart the trace at this line (same reason UniTask
                        // rethrows handle failures through ExceptionDispatchInfo). Throw() never returns.
                        var failure = download.OperationException;
                        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
                        throw new InvalidOperationException("download failed with no OperationException");
                    }

                    if (download.IsValid())
                    {
                        var status = download.GetDownloadStatus();
                        progress?.Report(new DownloadProgress(status.TotalBytes, status.TotalBytes,
                                                              isDone: true));
                    }
                    return GateDecision.Ready;
                }
                finally
                {
                    // Success, failure and cancel. Must happen before anything loads from these bundles.
                    if (download.IsValid()) Addressables.Release(download);
                }
            }
            finally
            {
                if (locations.IsValid()) Addressables.Release(locations);
            }
            // On return the bytes are on disk and NOTHING is loaded: pipeline stage 5 (§1.1 load —
            // BoundedLoader.cs) comes next.
        }

        // One allocation per gate call, not per key. The key overloads want a non-generic IEnumerable, and
        // a bare string is itself IEnumerable<char> — passing one directly is a different overload.
        static List<string> ToList(IReadOnlyList<string> keys)
        {
            var list = new List<string>(keys.Count);
            for (var i = 0; i < keys.Count; i++) list.Add(keys[i]);
            return list;
        }
    }
}
