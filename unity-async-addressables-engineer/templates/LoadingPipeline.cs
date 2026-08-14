// LoadingPipeline.cs — a staged loading flow whose stages are DATA, whose progress does not lie, and
// whose failures are a return value instead of an exception in the UI layer.
// NOT compiled or tested in this repository. Adapt it, then validate against your package pins.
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
        StoppedByStage,     // legitimate stop: consent declined, nothing to do, offline by choice
        RetryableFailure,   // transport class: timeout, 5xx, dropped connection
        PermanentFailure    // content addressing / programmer error: InvalidKeyException & friends
    }

    public readonly struct PipelineResult
    {
        public readonly PipelineOutcome Outcome;
        public readonly string StageName;   // where it ended; null when it completed
        public readonly string Reason;      // stage-supplied, user-facing-ish
        public readonly Exception Error;    // the ORIGINAL typed exception, for telemetry
        public PipelineResult(PipelineOutcome outcome, string stageName, string reason, Exception error)
        { Outcome = outcome; StageName = stageName; Reason = reason; Error = error; }
        public bool IsSuccess => Outcome == PipelineOutcome.Completed;
    }

    public enum StageVerdict { Continue, Stop }   // Stop is NOT an error: 0 bytes, declined, already there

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
        /// Time.timeScale 0, so such a timeout would never fire behind a pause menu.</summary>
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
        /// broken build — retrying forever hides it), everything else retryable.</param>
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
        public async UniTask<PipelineResult> RunAsync(PipelineContext ctx, CancellationToken ct)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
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
            ex is InvalidKeyException ? PipelineOutcome.PermanentFailure : PipelineOutcome.RetryableFailure;

        /// <summary>Maps a stage-local 0..1 into its slice of the global bar; one per stage per run.</summary>
        sealed class StageProgress : IProgress<float>
        {
            readonly Action<float> _sink;
            readonly float _offset, _weight;
            public StageProgress(Action<float> s, float offset, float weight)
            { _sink = s; _offset = offset; _weight = weight; }
            public void Report(float local) => _sink(_offset + Mathf.Clamp01(local) * _weight);
        }

        /// <summary>Awaits an infrastructure handle this call owns (init, catalogs) and releases it on every
        /// path. <c>autoReleaseHandle</c> is unused on purpose: it hides the release, and on an
        /// already-cancelled token this finally still runs while its release would be skipped (#684).</summary>
        static async UniTask<T> OwnedAsync<T>(AsyncOperationHandle<T> handle, CancellationToken ct)
        {
            try { return await handle.ToUniTask(cancellationToken: ct); }
            finally { if (handle.IsValid()) Addressables.Release(handle); }
        }
        static LoadStage Stage(string name, float weight, StageBody body,
                               CancelMeaning onCancel = CancelMeaning.Abort, float timeout = 0f) =>
            new LoadStage { Name = name, Weight = weight, Body = body, OnCancel = onCancel, TimeoutSeconds = timeout };

        /// <summary>The eight pipeline stages of ../references/async-patterns.md §1.1, minus the separate
        /// instantiate stage (folded into <c>load</c>), as a list you are meant to edit. The weights are
        /// PLACEHOLDERS: real ones come from per-stage marker timings on the slowest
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
                await OwnedAsync(Addressables.InitializeAsync(autoReleaseHandle: false), ct);
                return StageVerdict.Continue;
            }, timeout: 30f),
            // Cancel/timeout here means KEEP THE OLD CATALOG and continue — hence Skip. UpdateCatalogs blocks
            // every other Addressables request while it runs: quiescent points only (content-update.md).
            Stage("catalog", 0.03f, async (ctx, p, ct) =>
            {
                var updates = await OwnedAsync(Addressables.CheckForCatalogUpdates(autoReleaseHandle: false), ct);
                if (updates != null && updates.Count > 0)
                    await OwnedAsync(Addressables.UpdateCatalogs(updates, autoReleaseHandle: false), ct);
                return StageVerdict.Continue;
            }, CancelMeaning.Skip, timeout: 15f),
            Stage("gate", 0.02f, async (ctx, p, ct) =>   // separate from "download" so the bar can say which
            {
                var verdict = await gate.RequestAsync(cohort, ct);
                ctx.WireBytes = verdict.WireBytes;
                if (verdict.Decision == GateDecision.Ready) return StageVerdict.Continue;
                ctx.StopReason = verdict.Decision.ToString();
                return StageVerdict.Stop;
            }),
            Stage("download", 0.63f, async (ctx, p, ct) =>
            {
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
