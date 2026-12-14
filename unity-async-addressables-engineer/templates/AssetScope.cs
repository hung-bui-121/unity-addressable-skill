// AssetScope.cs — scope-based ownership: one CancellationTokenSource + one set of things to release.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
//
// WHAT A SCOPE OWNS
//   1. one CancellationTokenSource, linked to its parent's token — the lifetime of every load started
//      "inside" this phase;
//   2. every AsyncOperationHandle handed to Track() — handles this scope releases directly, used when
//      there is no keyed AssetService in front of Addressables;
//   3. every IDisposable handed to Own() — leases, pools, subsystems, in LIFO order;
//   4. its child scopes.
// It owns NOTHING else: not instances (their pool destroys them), not assets, and not handles that the
// keyed AssetService owns. A handle must be tracked by exactly one scope and never ALSO registered with
// the service — that is two owners, which is the double-release failure mode.
//
// WHY A SCOPE AND NOT A LEASE: scopes fit phase-shaped lifetimes with many assets; leases fit lexical
// lifetimes with few. Scopes also make two otherwise-unanswerable questions answerable: the per-phase
// memory budget, and "when may we update the catalog" (only where the live set is provably empty).
// Comparison: ../references/asset-ownership.md §3.
//
// TEARDOWN ORDER IS THE POINT OF THIS FILE. See DisposeAsync.

using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    /// <summary>Extends UniTask's <c>IUniTaskAsyncDisposable</c> (<c>UniTask DisposeAsync()</c>), so a
    /// scope can be handed to anything that tears down async-disposables, and <c>await using</c> works on
    /// the interface as well as on <see cref="AssetScope"/>.</summary>
    public interface IAssetScope : IUniTaskAsyncDisposable
    {
        string Name { get; }

        /// <summary>Lifetime token for every load started in this phase. Pass it as the last argument of
        /// every async call; <c>CancellationToken.None</c> means "this load has no lifetime".</summary>
        CancellationToken Token { get; }

        /// <summary>Records a handle this scope will release. Call it on the line AFTER creating the
        /// handle and BEFORE the first await, so ownership never depends on a continuation running.</summary>
        void Track(AsyncOperationHandle handle);

        /// <summary>Releases one tracked handle early (a failed load, a cancelled load). Returns false if
        /// this scope was not tracking it — which is a finding, not a no-op to shrug at.</summary>
        bool Release(AsyncOperationHandle handle);

        /// <summary>Hands ownership of a disposable (lease, pool, subsystem) to this scope. Returns it so
        /// it can be used inline. Disposal is LIFO at teardown.</summary>
        T Own<T>(T disposable) where T : IDisposable;

        /// <summary>Creates a scope bounded by this one. It is torn down with this scope (children first)
        /// or earlier, by disposing it directly — it then leaves this scope's child list by itself.</summary>
        IAssetScope CreateChild(string name);

        // UniTask DisposeAsync() is inherited from IUniTaskAsyncDisposable; redeclaring it here would only
        // hide the inherited member (CS0108). Teardown order: AssetScope.DisposeAsync.
    }

    public sealed class AssetScope : IAssetScope
    {
        readonly List<AsyncOperationHandle> _handles = new List<AsyncOperationHandle>();
        readonly List<IDisposable> _owned = new List<IDisposable>();
        readonly List<AssetScope> _children = new List<AssetScope>();
        readonly CancellationTokenSource _cts;
        readonly CancellationToken _drainToken;
        readonly float _drainBudgetSeconds;
        readonly AssetScope _parent;   // null for a root; set only by CreateChild. Read once, at the end of
                                       // DisposeAsync, to leave the parent's child list
        bool _disposed;
        UniTaskCompletionSource _teardown;   // non-null from the first DisposeAsync on: the ONE teardown,
                                             // awaited by every caller of DisposeAsync

        /// <param name="parent">Lifetime this scope is bounded by. A linked source registers a callback
        /// that lives on the PARENT until the child is disposed, and linking to an already-disposed
        /// source throws <c>ObjectDisposedException</c> — so per-request linked sources must be disposed,
        /// and parents must outlive children (which the child-first teardown below guarantees).</param>
        /// <param name="drainToken">A token this scope does NOT cancel, used to bound the teardown drain.
        /// <c>Application.exitCancellationToken</c> [Unity 2022.2+] is the cheap correct choice: a quit
        /// must not hang teardown.</param>
        /// <param name="drainBudgetSeconds">Wall-clock ceiling for the drain. Realtime, not scaled.</param>
        public AssetScope(string name, CancellationToken parent, CancellationToken drainToken = default,
                          float drainBudgetSeconds = 2f)
        {
            Name = name;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
            _drainToken = drainToken;
            _drainBudgetSeconds = drainBudgetSeconds;
        }

        // Child construction, CreateChild only: same drain settings, lifetime linked to the parent's token,
        // and a back-reference so a child disposed directly can unlist itself.
        AssetScope(AssetScope parent, string name)
            : this($"{parent.Name}/{name}", parent.Token, parent._drainToken, parent._drainBudgetSeconds)
        {
            _parent = parent;
        }

        public string Name { get; }
        public CancellationToken Token => _cts.Token;
        public int TrackedHandleCount => _handles.Count;

        public void Track(AsyncOperationHandle handle)
        {
            if (_disposed)
            {
                // Release first, then throw: a handle created for a dead scope must not survive the
                // exception. Releasing in flight is legal — the operation keeps its own reference until
                // it completes, then self-destroys.
                if (handle.IsValid()) Addressables.Release(handle);
                throw new ObjectDisposedException($"{nameof(AssetScope)}({Name})");
            }
            _handles.Add(handle);
        }

        public bool Release(AsyncOperationHandle handle)
        {
            // The identity is right, but NOT via the struct's own Equals. The non-generic
            // AsyncOperationHandle declares `public bool Equals(AsyncOperationHandle other)` yet implements
            // only IEnumerator — no IEquatable<AsyncOperationHandle>, and no Equals(object) override
            // (package source, mirror tag 2.8.1). So List<T>.Remove falls through
            // EqualityComparer<T>.Default to ValueType.Equals: a boxed, reflective, field-by-field compare
            // of m_InternalOp / m_Version / m_LocationName. All three are copied verbatim by the implicit
            // typed->untyped conversion, so the right handle is found — but budget it as a boxing reflective
            // compare per element, acceptable on a teardown path and wrong in a hot loop. (The TYPED
            // AsyncOperationHandle<T> does implement IEquatable<>, so a typed list gets the fast path.)
            if (!_handles.Remove(handle)) return false;
            if (handle.IsValid()) Addressables.Release(handle);
            return true;
        }

        public T Own<T>(T disposable) where T : IDisposable
        {
            if (_disposed)
            {
                disposable?.Dispose();
                throw new ObjectDisposedException($"{nameof(AssetScope)}({Name})");
            }
            if (disposable != null) _owned.Add(disposable);
            return disposable;
        }

        public IAssetScope CreateChild(string name)
        {
            if (_disposed) throw new ObjectDisposedException($"{nameof(AssetScope)}({Name})");
            var child = new AssetScope(this, name);
            _children.Add(child);   // removed again by the child's own DisposeAsync, or cleared by ours
            return child;
        }

        /// <summary>
        /// Teardown, in the only order that is correct. Await it; do not fire-and-forget it.
        /// </summary>
        /// <remarks>
        /// <para>1. CHILDREN FIRST. A child's pools and leases consume assets this scope still holds
        /// (a child pool instantiates from a prefab whose handle the parent tracks). Releasing the
        /// parent's handles first leaves those instances "as GameObjects in the scene, but without
        /// Meshes, Materials, or other assets that they depend on" [Addressables 1.20] — no exception,
        /// no log, usually first seen after the next level transition.</para>
        /// <para>2. CANCEL BEFORE RELEASE. Release invalidates the handle, and touching an invalidated
        /// handle throws <c>Exception("Attempting to use an invalid operation handle")</c>, so every
        /// awaiter must have seen the cancellation first. An owned-preempt await sees it right here,
        /// inside this <c>Cancel()</c>; a land-then-check await sees it when its operation lands, which
        /// is what step 3 waits for (shapes: ../references/async-patterns.md §3.2). Cancelling does not
        /// stop the operations — no cancel API exists in any shipped Addressables line — it only stops
        /// your resumptions.</para>
        /// <para>3. DRAIN. Give the in-flight operations a bounded number of frames to land, so no
        /// completion callback races the releases. The drain must use a token this scope did not just
        /// cancel.</para>
        /// <para>4. OWNED DISPOSABLES, LIFO. Pools destroy their instances and then release their own
        /// prefab reference: instances before prefab handles, enforced by the pool itself.</para>
        /// <para>5. TRACKED HANDLES, exactly once each.</para>
        /// <para>6. THE CTS LAST, because a linked child source holds a registration on this token until
        /// it is disposed.</para>
        /// <para>7. LEAVE THE PARENT'S LIST, when this scope was disposed directly rather than by its
        /// parent: a long-lived parent that creates one child per screen-open must not accumulate disposed
        /// children.</para>
        /// <para>ONE TEARDOWN, HOWEVER MANY CALLERS. The first call starts it; every call — a repeat, or
        /// a parent arriving while this scope's own owner is still mid-teardown — gets the same task and
        /// therefore AWAITS the same teardown. A second <c>DisposeAsync</c> never returns early: if it
        /// did, a parent would go on to release its tracked handles while this child was still
        /// destroying instances built from them, which is exactly what "children first" forbids.</para>
        /// <para>The steps are resilient where foreign code runs: a child whose teardown throws, a
        /// cancellation callback that throws, an owned <c>Dispose</c> that throws and a handle release
        /// that throws are each logged and teardown CONTINUES — it runs once, so a step abandoned here
        /// would never be retried: a second <c>DisposeAsync</c> only awaits the first.</para>
        /// <para><c>await using var scope = new AssetScope(...)</c> binds to this method: C#
        /// <c>await using</c> is pattern-based, and this was compile-checked against UniTask 2.5.11.</para>
        /// <para>Known limits worth stating in a review rather than hiding: on editor play-mode exit
        /// UniTask drains its PlayerLoop runners once and then clears them, so a pending await is neither
        /// resumed nor cancelled and its <c>finally</c> never runs — the drain below can time out and an
        /// editor-only leak is the honest outcome, preferable to hanging teardown. And cancelling N
        /// awaits with one <c>Cancel()</c> produces N continuations, N releases and possibly N bundle
        /// unloads in one frame; if the transition frame spikes, budget the releases across frames and
        /// measure the transition frame, not steady state.</para>
        /// </remarks>
        public UniTask DisposeAsync()
        {
            // A UniTaskCompletionSource, not `DisposeCoreAsync().Preserve()`: Preserve memoizes the RESULT,
            // but while the task is still pending it forwards every OnCompleted to the async method's own
            // source, which takes ONE continuation — a second pending awaiter (the parent, while the owner
            // is still awaiting) gets an InvalidOperationException,
            // "Already continuation registered, can not await twice or get Status after await."
            // [UniTask 2.5.11]. UniTaskCompletionSource keeps a continuation list, so any number of
            // callers can wait on a teardown that is still running.
            if (_teardown != null) return _teardown.Task;
            _disposed = true;   // from here on Track/Own/CreateChild refuse, and children stop unlisting
            _teardown = new UniTaskCompletionSource();
            RunTeardownAsync(_teardown).Forget();   // started now, whether or not anyone awaits the task
            return _teardown.Task;
        }

        async UniTaskVoid RunTeardownAsync(UniTaskCompletionSource teardown)
        {
            try
            {
                await DisposeCoreAsync();
                teardown.TrySetResult();
            }
            catch (Exception ex) { teardown.TrySetException(ex); }   // to every awaiter; none left hanging
        }

        async UniTask DisposeCoreAsync()
        {
            // Backwards over a list nobody else mutates from here on: a child removes itself from this
            // list only while `_disposed` is false (step 7), and DisposeAsync set it before this ran. A
            // child that is already mid-teardown hands back its running teardown, so this await really
            // does wait for it.
            for (var i = _children.Count - 1; i >= 0; i--)          // 1
            {
                try { await _children[i].DisposeAsync(); }
                catch (Exception ex) { Debug.LogException(ex); }    // one child's failure must not skip the
            }                                                       // other children or our own releases
            _children.Clear();

            // Cancel() runs every registered callback synchronously, on this stack, and rethrows whatever
            // they threw as one AggregateException AFTER the token is cancelled — a lease.AddTo(token) whose
            // Dispose throws, a cancelImmediately: true continuation. Letting it escape would skip every
            // release below for good, so it is logged and teardown goes on.
            try { _cts.Cancel(); }                                  // 2
            catch (Exception ex) { Debug.LogException(ex); }

            await DrainAsync();                                     // 3

            for (var i = _owned.Count - 1; i >= 0; i--)             // 4
            {
                try { _owned[i].Dispose(); }
                catch (Exception ex) { Debug.LogException(ex); }    // one bad Dispose must not abort teardown
            }
            _owned.Clear();

            for (var i = 0; i < _handles.Count; i++)                // 5
            {
                // A release can run foreign code (a Destroyed/Completed callback that throws): one bad
                // handle must not strand the rest, the CTS disposal, or step 7.
                try { if (_handles[i].IsValid()) Addressables.Release(_handles[i]); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
            _handles.Clear();

            _cts.Dispose();                                         // 6

            // A parent that is itself disposing owns its list (it is iterating it, then clears it): only
            // a live parent is touched, so the parent's backwards loop never sees a concurrent removal.
            if (_parent != null && !_parent._disposed)              // 7
                _parent._children.Remove(this);
        }

        async UniTask DrainAsync()
        {
            // Realtime, NOT scaled: teardown during a Time.timeScale == 0 pause must still finish. This
            // is the same trap as UniTask's CancelAfterSlim defaulting to DelayType.DeltaTime, where a
            // download timeout never fires while the game is paused.
            var deadline = Time.realtimeSinceStartup + _drainBudgetSeconds;
            while (!AllHandlesDone() && Time.realtimeSinceStartup < deadline)
            {
                try
                {
                    await UniTask.NextFrame(_drainToken);   // token overloads: UniTask 2.2.2+
                }
                catch (OperationCanceledException)
                {
                    return;   // quitting: stop draining and release what we can, right now
                }
            }
        }

        bool AllHandlesDone()
        {
            for (var i = 0; i < _handles.Count; i++)
                if (!_handles[i].IsDone) return false;
            return true;
            // IsDone is `!IsValid() || op.IsDone`, so a released handle counts as done. That is what we
            // want HERE and wrong everywhere else — never use IsDone as ownership or validity state.
        }
    }
}
