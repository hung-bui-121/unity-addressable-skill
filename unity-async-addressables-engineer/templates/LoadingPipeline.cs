// LoadingPipeline.cs — a staged loading flow whose stages are DATA, whose progress does not lie, and
// whose failures are a return value instead of an exception in the UI layer.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
// Mechanism and citations: ../references/async-patterns.md §1 (stage graph, progress that does not lie)
// and §6 (failure classification); ../references/profiling.md §4.3 (where the weights come from).
//
// WHY STAGES ARE DATA. Every stage has its own failure mode, its own meaning of "cancelled", its own progress
// currency and its own owner for what it produces. A hardcoded method chain hides all four and cannot be
// reordered, skipped or measured per stage. A list of LoadStage objects can: a project that checks catalogs
// after the gate, has no download stage at all (local content), or inserts a "fetch player profile" stage
// between load and warm-up edits the LIST, not this file's control flow.
//
// WHAT THIS PIPELINE OWNS: nothing releasable — the stage list, the progress mapping, the result. Assets a
// stage produces belong to the IAssetScope in the context (or the batch/pool that stage created), and the
// CALLER owns that scope's teardown, deliberately: after a retryable failure a caller may want to keep what
// landed and re-run only the failed stage (teardown order: ../templates/AssetScope.cs).
//
// RETRY AND RESUME stay with the caller: re-running RunAsync skips nothing by itself. Model resume as a
// stage list you REBUILD — drop the stages whose products are already in the context — not as hidden state.
//
// WHAT IT DOES NOT DO: hold the activate stage open for UI. With activateOnLoad: false Addressables blocks
// the whole operation queue — "including the loading of any other Addressable assets" — until you activate,
// and the engine stalls progress at 0.9 with isDone false, so "hold the scene at 90% until the player taps
// Continue" silently stalls every other load. Activate promptly; gate gameplay with your own state machine.

using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    /// <summary>How a run ended. Returned to the UI; never thrown at it.</summary>
    public enum PipelineOutcome
    {
        Completed,
        Cancelled,          // the caller's token: a screen closed, the app quit
        StoppedByStage,     // legitimate stop: consent declined, no disk space, offline by choice. NOT
                            // "0 bytes to download" — cached on disk is not loaded; that run continues
        RetryableFailure,   // transport class: timeout, 5xx, dropped connection
        PermanentFailure    // content addressing / programmer error: InvalidKeyException & friends
    }

    public readonly struct PipelineResult
    {
        public readonly PipelineOutcome Outcome;
        public readonly string StageName;   // where it ended; null when it completed
        public readonly string Reason;      // stage-supplied, user-facing-ish
        public readonly Exception Error;    // the typed exception as thrown, for telemetry (a failed
                                            // initialize arrives as AddressablesInitFailedException;
                                            // the original is its InnerException)
        public PipelineResult(PipelineOutcome outcome, string stageName, string reason, Exception error)
        { Outcome = outcome; StageName = stageName; Reason = reason; Error = error; }
        public bool IsSuccess => Outcome == PipelineOutcome.Completed;
    }

    /// <summary>Thrown by the default initialize stage when Addressables initialization FAILED — not
    /// when it timed out or was cancelled. The original exception is the
    /// <see cref="Exception.InnerException"/>; this wrapper is what <see cref="PipelineResult.Error"/>
    /// carries and what a classifier passed to <see cref="LoadingPipeline"/> receives.</summary>
    /// <remarks>PERMANENT FOR THIS PROCESS, which is why the default classifier maps it to
    /// <see cref="PipelineOutcome.PermanentFailure"/> and a custom one should too. Addressables never
    /// re-runs a failed initialization: its started flag is set once and never cleared, so the next
    /// <c>InitializeAsync</c> either hands back the stored failed handle (while someone still holds it)
    /// or, once that operation is destroyed, builds an already-SUCCEEDED operation from the first
    /// registered locator — or throws <c>ArgumentOutOfRangeException</c> when none is registered
    /// [AddressablesImpl.InitializeAsync, package source 1.21.21 / 2.11.2 / 5.0.0]. A retry therefore
    /// fails the same way forever or "succeeds" without a catalog; only an app restart initializes
    /// again. A TIMED-OUT initialization is different — still pending and shared, so a retry simply
    /// waits on it again — and is reported as retryable.</remarks>
    public sealed class AddressablesInitFailedException : Exception
    {
        public AddressablesInitFailedException(Exception inner)
            : base("Addressables initialization failed and cannot be re-run in this process: "
                   + (inner?.Message ?? "no detail"), inner) { }
    }

    // Stop is NOT an error: consent declined, not enough space. It is also not "nothing to download": a
    // stage with nothing to do returns Continue, because the stages after it still have all their work.
    public enum StageVerdict { Continue, Stop }

    /// <summary>What a cancelled stage MEANS — cancellation is not one thing across a pipeline.</summary>
    public enum CancelMeaning
    {
        Abort,   // download, load: cancelling the stage aborts the run
        Skip     // catalog check: cancelling or timing out means keep the old catalog and continue
    }

    /// <summary>The seam between stages (the gate hands bytes to the download stage; a load stage hands a
    /// pool to warm-up). Extend it with your own fields; keep it readable in one screen.</summary>
    public class PipelineContext
    {
        public IAssetScope Scope;   // owns every handle the stages produce
        public long WireBytes;      // written by the gate stage, read by telemetry
        // Set by the gate: the bytes are already on disk — the download stage is skipped, every later
        // stage still runs (on disk is not loaded).
        public bool NothingToDownload;
        public string StopReason;   // set by a stage that returns StageVerdict.Stop
    }

    public delegate UniTask<StageVerdict> StageBody(PipelineContext ctx, IProgress<float> progress,
                                                    CancellationToken ct);

    /// <summary>One stage, as data. Weight is a MEASURED number — see <see cref="LoadStageProbe"/>.</summary>
    public sealed class LoadStage
    {
        public string Name;
        public float Weight = 1f;
        public StageBody Body;
        public CancelMeaning OnCancel = CancelMeaning.Abort;
        /// <summary>Wall-clock ceiling, 0 = none. Realtime: a DeltaTime timer never advances at
        /// Time.timeScale 0, so such a timeout would never fire behind a pause menu. The ceiling can only
        /// pre-empt a wait that observes the stage token at once (owned-preempt, or a per-frame poll): a
        /// body that awaits its loads land-then-check, as <see cref="BoundedLoader"/> does, ends when
        /// those loads land — a hung transfer is bounded by the group's Request Timeout, not by
        /// this.</summary>
        public float TimeoutSeconds;
    }

    public sealed class LoadingPipeline
    {
        readonly List<LoadStage> _stages;
        readonly Action<float> _onProgress;
        readonly Func<Exception, PipelineOutcome> _classify;
        readonly LoadStageProbe _probe;
        float _lastReported;

        /// <param name="classify">Retryable vs permanent. Default: InvalidKeyException is permanent (a
        /// broken build — retrying forever hides it), so is <see cref="AddressablesInitFailedException"/>
        /// (a failed initialization cannot be re-run in this process); everything else retryable.</param>
        public LoadingPipeline(IReadOnlyList<LoadStage> stages, Action<float> onProgress,
                              Func<Exception, PipelineOutcome> classify = null, LoadStageProbe probe = null)
        {
            if (stages == null || stages.Count == 0) throw new ArgumentException("no stages", nameof(stages));
            _stages = new List<LoadStage>(stages);
            _onProgress = onProgress ?? (_ => { });
            _classify = classify ?? DefaultClassify;
            _probe = probe ?? LoadStageProbe.Inactive;
        }

        /// <summary>Runs the stages in list order; exceptions become a <see cref="PipelineResult"/> the UI
        /// can render. Swallowing <c>OperationCanceledException</c> is legitimate HERE and nowhere below:
        /// this is the pipeline boundary and every leaf still releases in its own catch/finally. Do not copy
        /// this catch into a stage body — a blanket <c>catch (Exception)</c> around a load turns "the screen
        /// closed" into "loaded null" and corrupts the ownership bookkeeping.</summary>
        /// <remarks>CANCELLING THREAD: a cancel of <paramref name="ct"/> MAY be delivered — a handle
        /// released through <c>Addressables.Release</c>, this method's continuation resumed, the
        /// <see cref="PipelineResult"/> handed to the caller — inside the canceller's <c>Cancel()</c>, on
        /// its thread. Of the default stages, the waits that deliver it that way (owned-preempt) are
        /// initialize, the catalog check, the gate's size query and the download stage's location
        /// lookup. The download stage's byte poll observes the token on the PlayerLoop,
        /// <c>UpdateCatalogs</c> is not interrupted at all, and the load / warm-up / activate bodies are
        /// the caller's. So cancel on the MAIN thread. <c>cts.CancelAfter(...)</c> and
        /// <c>new CancellationTokenSource(TimeSpan)</c> fire on a thread-pool timer: use UniTask's
        /// <c>cts.CancelAfterSlim(..., DelayType.Realtime)</c>, which fires on the PlayerLoop. And expect
        /// the result to arrive inside your own <c>Cancel()</c> call.</remarks>
        public async UniTask<PipelineResult> RunAsync(PipelineContext ctx, CancellationToken ct)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            ctx.StopReason = null;   // a context reused for a retry must not report the previous run's stop
            _lastReported = 0f;
            var total = 0f;
            for (var i = 0; i < _stages.Count; i++) total += Mathf.Max(_stages[i].Weight, 0f);
            if (total <= 0f) total = _stages.Count;   // unweighted: equal slices — say so in the review

            var offset = 0f;
            foreach (var stage in _stages)
            {
                var weight = Mathf.Max(stage.Weight, 0f) / total;
                if (ct.IsCancellationRequested)
                    return new PipelineResult(PipelineOutcome.Cancelled, stage.Name, null, null);

                // Per-stage token: linked to the caller's, plus an optional realtime ceiling. The linked
                // source MUST be disposed — undisposed it leaves a registration on the parent token for the
                // parent's lifetime, and linking to an already-disposed parent throws. Keep the timer's
                // IDisposable too: a stage that finishes early must not leave a live timer that later
                // cancels an already-disposed source.
                using (var stageCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var timer = stage.TimeoutSeconds > 0f
                        ? stageCts.CancelAfterSlim(TimeSpan.FromSeconds(stage.TimeoutSeconds), DelayType.Realtime)
                        : null;
                    try
                    {
                        StageVerdict verdict;
                        // A WALL-CLOCK span (Stopwatch), which is why it may enclose an await. It begins no
                        // ProfilerMarker: a marker must close in the frame it opened, so markers belong
                        // around a stage body's synchronous segments (LoadStageProbe.Sync), never out here.
                        using (_probe.Stage(stage.Name))
                            verdict = await stage.Body(ctx, new StageProgress(ReportGlobal, offset, weight),
                                                       stageCts.Token);
                        if (verdict == StageVerdict.Stop)
                            return new PipelineResult(PipelineOutcome.StoppedByStage, stage.Name, ctx.StopReason, null);
                    }
                    catch (OperationCanceledException)
                    {
                        // The OCE carries the LINKED token, never the predecessor: "why" is answered by
                        // asking the predecessors, never by comparing tokens.
                        if (ct.IsCancellationRequested)
                            return new PipelineResult(PipelineOutcome.Cancelled, stage.Name, null, null);
                        if (stage.OnCancel == CancelMeaning.Skip)
                        {
                            // Leave the canceller's stack first. After an owned-preempt wait this catch
                            // runs INSIDE the stage source's own Cancel() (its timeout timer): without the
                            // yield, the finally and the using below would dispose that source from within
                            // its own callback and the next stage would start there too. One frame later
                            // both happen on the PlayerLoop. No token on the yield: a caller cancel during
                            // that frame is answered by the check below, not by an exception. If play mode
                            // ends during it, it never resumes (UniTask clears its runners) — acceptable
                            // here: this branch is driven by the stage timer, and the cost is an undisposed
                            // linked source in the Editor. The caller-cancel branch above deliberately does
                            // not yield: it would add a frame to every cancel, and a cancel issued while
                            // play mode is ending would never deliver the caller's Cancelled result.
                            await UniTask.Yield();
                            if (ct.IsCancellationRequested)   // cancelled during that frame: same answer
                                return new PipelineResult(PipelineOutcome.Cancelled, stage.Name, null, null);
                            offset += weight;         // a skipped stage still spends its slice, or the bar
                            ReportGlobal(offset);     // jumps later
                            continue;
                        }
                        return new PipelineResult(PipelineOutcome.RetryableFailure, stage.Name, "timed out", null);
                    }
                    catch (Exception ex) { return new PipelineResult(_classify(ex), stage.Name, ex.Message, ex); }
                    finally { timer?.Dispose(); }
                }
                offset += weight;
                ReportGlobal(offset);
            }
            ReportGlobal(1f);   // only now — after the LAST stage, which must include activation
            return new PipelineResult(PipelineOutcome.Completed, null, null, null);
        }

        /// <summary>Monotonic, clamped, single sink — a bar that goes backwards reads as a bug.</summary>
        void ReportGlobal(float global)
        {
            var g = Mathf.Clamp01(global);
            if (g <= _lastReported) return;
            _lastReported = g;
            _onProgress(g);
        }
        static PipelineOutcome DefaultClassify(Exception ex) =>
            ex is InvalidKeyException || ex is AddressablesInitFailedException
                ? PipelineOutcome.PermanentFailure : PipelineOutcome.RetryableFailure;

        /// <summary>Maps a stage-local 0..1 into its slice of the global bar; one per stage per run.</summary>
        sealed class StageProgress : IProgress<float>
        {
            readonly Action<float> _sink;
            readonly float _offset, _weight;
            public StageProgress(Action<float> s, float offset, float weight)
            { _sink = s; _offset = offset; _weight = weight; }
            public void Report(float local) => _sink(_offset + Mathf.Clamp01(local) * _weight);
        }

        /// <summary>Awaits an infrastructure handle and releases THIS CALL's reference to it on every
        /// path. The reference must really be this call's own: see the initialize stage for the one
        /// Addressables call whose returned handle is not, and <see cref="CatalogCheckAsync"/> for the one
        /// that must not be released in flight.</summary>
        /// <remarks>The <b>owned-preempt</b> shape (../references/async-patterns.md §3.2): the finally owns
        /// the reference, so a stage timeout or the caller's cancel stops the WAIT at once while the
        /// operation finishes by itself — released in flight, which is legal: it keeps its own reference
        /// until it completes. Nothing reads the handle after an abandoned await. Cost: cancellation is
        /// observed synchronously, so that finally, the stage's unwinding and <c>RunAsync</c>'s own
        /// continuation up to its next real await all run inside the canceller's <c>cts.Cancel()</c> —
        /// the timeout timer's PlayerLoop tick, or the caller's stack and thread. With
        /// <c>CancellationToken.None</c>, <c>AttachExternalCancellation</c> returns the inner task
        /// unchanged [UniTask 2.5.11], so the UpdateCatalogs call below is a plain uncancellable
        /// await.</remarks>
        static async UniTask<T> OwnedAsync<T>(AsyncOperationHandle<T> handle, CancellationToken ct)
        {
            try
            {
                // Before attaching: given an already-cancelled token, AttachExternalCancellation would
                // forget the handle await and publish its late failure as unobserved. Thrown inside the
                // try, so the finally still releases.
                ct.ThrowIfCancellationRequested();
                return await handle.ToUniTask().AttachExternalCancellation(ct);
            }
            finally { if (handle.IsValid()) Addressables.Release(handle); }
        }

        /// <summary>The catalog check: an owned-preempt wait like <see cref="OwnedAsync{T}"/>, but its
        /// reference is released only once the check has LANDED — never in flight.</summary>
        /// <remarks>Addressables keeps the check in a field and, when the NEXT
        /// <c>CheckForCatalogUpdates</c> starts, releases the previous one itself if its handle is still
        /// valid [AddressablesImpl.CheckForCatalogUpdates, package source 1.21.21 / 2.11.2 / 5.0.0]. A
        /// check that the stage ceiling abandoned and that was released in flight IS still valid — it
        /// runs on the operation's own reference — so that second release would destroy it while it is
        /// running. An abandoned check is therefore left to that mechanism: Addressables releases it when
        /// the next check starts, and until then at most one finished operation stays allocated.
        /// PRECONDITIONS: (1) Addressables is initialized (the initialize stage ran). Before that the
        /// check comes back wrapped in a chain operation that no field tracks, and an abandoned one is
        /// never released. (2) Nothing else in the process calls <c>CheckForCatalogUpdates</c> while this
        /// stage is waiting. Addressables would release THIS check on behalf of that call; when it then
        /// lands, the finally below releases it again, the operation is destroyed inside its own
        /// completion and a second time when <c>Complete</c> drops its own reference — an invalid-handle
        /// exception inside Addressables' update. <c>autoReleaseHandle: true</c> fails the same way, so
        /// no caller-side shape avoids it. The pipeline's own retry is safe: it can only overlap an
        /// ABANDONED check, which this method never releases.</remarks>
        static async UniTask<List<string>> CatalogCheckAsync(CancellationToken ct)
        {
            var check = Addressables.CheckForCatalogUpdates(autoReleaseHandle: false);
            try
            {
                ct.ThrowIfCancellationRequested();   // before attaching, as in OwnedAsync
                return await check.ToUniTask().AttachExternalCancellation(ct);
            }
            // IsDone, not just IsValid: landed (succeeded or failed) means this call releases; still
            // running means the wait was abandoned and the reference stays with Addressables.
            finally { if (check.IsValid() && check.IsDone) Addressables.Release(check); }
        }
        static LoadStage Stage(string name, float weight, StageBody body,
                               CancelMeaning onCancel = CancelMeaning.Abort, float timeout = 0f) =>
            new LoadStage { Name = name, Weight = weight, Body = body, OnCancel = onCancel, TimeoutSeconds = timeout };

        /// <summary>The eight pipeline stages of ../references/async-patterns.md §1.1, minus the separate
        /// instantiate stage (folded into <c>load</c>), as a list you are meant to edit. The weights are
        /// PLACEHOLDERS: real ones come from per-stage wall-clock timings on the slowest
        /// device (<see cref="LoadStageProbe.CopyWeightsInto"/>), and a table measured on a warm cache is
        /// wrong for a cold install — carry both and pick using the gate's byte count.</summary>
        public static List<LoadStage> BuildDefaultStages(
            PreloadGate gate, IReadOnlyList<string> cohort,
            Func<PipelineContext, IProgress<float>, CancellationToken, UniTask> load,
            Func<PipelineContext, IProgress<float>, CancellationToken, UniTask> warmUp,
            Func<PipelineContext, CancellationToken, UniTask> activate) => new List<LoadStage>
        {
            Stage("initialize", 0.02f, async (ctx, p, ct) =>   // init verifies success; it speeds nothing up
            {
                // The one place "autoReleaseHandle: false, then release" is WRONG. Whenever the stored
                // initialization handle is still valid — initialization in flight, or completed and still
                // held by a caller that passed autoReleaseHandle: false — InitializeAsync hands every
                // caller that SAME handle and adds no reference for it [AddressablesImpl.InitializeAsync,
                // package source 1.21.21 / 2.11.2 / 5.0.0], and no caller can tell whether it was the
                // first. A retry after this stage timed out, or a run that follows any earlier
                // Addressables call (the first one starts initialization by itself), would release a
                // reference it never had — destroying the operation while it is still running, a second
                // time as it completes, or under the caller that still holds it. So the creation
                // reference is left to Addressables — autoReleaseHandle: true releases it on completion —
                // and this stage takes a reference of its OWN, which OwnedAsync releases: balanced
                // whoever started initialization, and whether this wait completes or is abandoned.
                // Acquire right here, before anything can run: the handle is valid at this point on every
                // path of InitializeAsync. (The untyped Acquire overload: the only one that exists in
                // every version, and it returns nothing to await.)
                try
                {
                    var init = Addressables.InitializeAsync(autoReleaseHandle: true);
                    Addressables.ResourceManager.Acquire((AsyncOperationHandle)init);
                    await OwnedAsync(init, ct);
                }
                // A FAILED initialization is permanent for this process (AddressablesInitFailedException
                // says why), so it must not reach the classifier looking like a transport error. A
                // timeout or a cancel is NOT wrapped: that initialization is still pending and shared, a
                // retry waits on it again, and RunAsync maps the OperationCanceledException itself.
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    throw new AddressablesInitFailedException(ex);
                }
                return StageVerdict.Continue;
            }, timeout: 30f),
            // Only the CHECK is skippable. Cancel/timeout while CheckForCatalogUpdates is awaited genuinely
            // means KEEP THE OLD CATALOG and continue — nothing has been swapped yet — hence Skip, and the
            // stage token and the 15 s ceiling only ever pre-empt that check. Once UpdateCatalogs has
            // started it is awaited TO COMPLETION (CancellationToken.None, on purpose): Addressables has no
            // cancel, so abandoning the await would not abort the swap — it would let the locator change
            // underneath gate/download/load while they are already running. The lever that actually bounds
            // a hung catalog request is the Addressables setting Catalog Download Timeout
            // (CatalogRequestsTimeout), not this stage's token — and it is OFF unless you set it: the field
            // defaults to 0 in AddressableAssetSettings.cs, the inspector tooltip reads "0 for no timeout",
            // and ContentCatalogProvider assigns the web request's timeout only when the value is > 0
            // [package source, 1.21.21 / 2.11.2 / 5.0.0]. A non-zero value is therefore REQUIRED for the
            // update to have any bound at all; it is not a tuning option. This stage belongs at a
            // quiescent point (content-update.md), and Addressables will not enforce one for you: Unity's
            // documentation says other requests are blocked while UpdateCatalogs runs, but in the package
            // source of these three versions the field that would queue them (m_ActiveUpdateOperation,
            // tested by ShouldChainRequest) is assigned only in the package's tests. A load issued during
            // the swap races the locator change, and bundles already loaded can conflict with the updated
            // ones.
            Stage("catalog", 0.03f, async (ctx, p, ct) =>
            {
                var updates = await CatalogCheckAsync(ct);   // released once landed, never in flight
                if (updates == null || updates.Count == 0) return StageVerdict.Continue;
                // Last exit before the point of no return: a cancel or timeout that landed as the check
                // completed still means "keep the old catalog". RunAsync turns this throw into Cancelled
                // for the caller's token and into Skip for the stage's own ceiling.
                ct.ThrowIfCancellationRequested();
                await OwnedAsync(Addressables.UpdateCatalogs(updates, autoReleaseHandle: false),
                                 CancellationToken.None);   // non-cancellable by design, see above
                return StageVerdict.Continue;   // RunAsync re-checks the caller's token at the next stage
            }, CancelMeaning.Skip, timeout: 15f),
            Stage("gate", 0.02f, async (ctx, p, ct) =>   // separate from "download" so the bar can say which
            {
                var verdict = await gate.RequestAsync(cohort, ct);
                ctx.WireBytes = verdict.WireBytes;
                // NothingToDownload is NOT a stop: the bytes are already ON DISK (every launch after the
                // first), and on disk is not loaded — load / warm-up / activate still have all their work
                // to do. Only the download stage is skipped. Assigned on every run, so a context reused for
                // a retry never carries the previous run's answer into a cache that has since been cleared.
                ctx.NothingToDownload = verdict.Decision == GateDecision.NothingToDownload;
                if (verdict.Decision == GateDecision.Ready || ctx.NothingToDownload) return StageVerdict.Continue;
                ctx.StopReason = verdict.Decision.ToString();   // declined, no space: real product states
                return StageVerdict.Stop;
            }),
            Stage("download", 0.63f, async (ctx, p, ct) =>
            {
                // The gate found 0 bytes to fetch: start no download operation, fill this stage's slice of
                // the bar and move on. (No existence probe is lost by skipping: a key that resolves to
                // nothing never reaches here, GetDownloadSizeAsync fails it with InvalidKeyException.)
                if (ctx.NothingToDownload) { p.Report(1f); return StageVerdict.Continue; }
                // KeyResolvesToNothing is a build error, not transport: stop instead of "fetched 0 bytes, fine".
                if (await gate.DownloadAsync(cohort, new DownloadFraction(p), ct) == GateDecision.KeyResolvesToNothing)
                { ctx.StopReason = nameof(GateDecision.KeyResolvesToNothing); return StageVerdict.Stop; }
                return StageVerdict.Continue;   // bytes on disk; NOTHING is loaded yet
            }),
            Stage("load", 0.22f, async (ctx, p, ct) => { await load(ctx, p, ct); return StageVerdict.Continue; }),
            Stage("warmup", 0.06f, async (ctx, p, ct) => { await warmUp(ctx, p, ct); return StageVerdict.Continue; }),
            Stage("activate", 0.02f, async (ctx, p, ct) => { await activate(ctx, ct); return StageVerdict.Continue; }),
        };
    }
}
