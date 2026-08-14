// AssetScope.cs — scope-based ownership: one CancellationTokenSource + one set of things to release.
// NOT compiled or tested in this repository. Adapt it, then validate against your package pins.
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
    public interface IAssetScope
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

        IAssetScope CreateChild(string name);

        UniTask DisposeAsync();
    }

    public sealed class AssetScope : IAssetScope
    {
        readonly List<AsyncOperationHandle> _handles = new List<AsyncOperationHandle>();
        readonly List<IDisposable> _owned = new List<IDisposable>();
        readonly List<AssetScope> _children = new List<AssetScope>();
        readonly CancellationTokenSource _cts;
        readonly CancellationToken _drainToken;
        readonly float _drainBudgetSeconds;
        bool _disposed;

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
            var child = new AssetScope($"{Name}/{name}", Token, _drainToken, _drainBudgetSeconds);
            _children.Add(child);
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
        /// handle throws <c>Exception("Attempting to use an invalid operation handle")</c>, so the
        /// awaiters must stop first. Cancelling does not stop the operations — no cancel API exists in
        /// any shipped Addressables line — it only stops your resumptions.</para>
        /// <para>3. DRAIN. Give the cancelled awaits a bounded number of frames to land, so no completion
        /// callback races the releases. The drain must use a token this scope did not just cancel.</para>
        /// <para>4. OWNED DISPOSABLES, LIFO. Pools destroy their instances and then release their own
        /// prefab reference: instances before prefab handles, enforced by the pool itself.</para>
        /// <para>5. TRACKED HANDLES, exactly once each.</para>
        /// <para>6. THE CTS LAST, because a linked child source holds a registration on this token until
        /// it is disposed.</para>
        /// <para>Known limits worth stating in a review rather than hiding: on editor play-mode exit
        /// UniTask drains its PlayerLoop runners once and then clears them, so a pending await is neither
        /// resumed nor cancelled and its <c>finally</c> never runs — the drain below can time out and an
        /// editor-only leak is the honest outcome, preferable to hanging teardown. And cancelling N
        /// awaits with one <c>Cancel()</c> produces N continuations, N releases and possibly N bundle
        /// unloads in one frame; if the transition frame spikes, budget the releases across frames and
        /// measure the transition frame, not steady state.</para>
        /// </remarks>
        public async UniTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            for (var i = _children.Count - 1; i >= 0; i--)          // 1
                await _children[i].DisposeAsync();
            _children.Clear();

            _cts.Cancel();                                          // 2

            await DrainAsync();                                     // 3

            for (var i = _owned.Count - 1; i >= 0; i--)             // 4
            {
                try { _owned[i].Dispose(); }
                catch (Exception ex) { Debug.LogException(ex); }    // one bad Dispose must not abort teardown
            }
            _owned.Clear();

            for (var i = 0; i < _handles.Count; i++)                // 5
                if (_handles[i].IsValid()) Addressables.Release(_handles[i]);
            _handles.Clear();

            _cts.Dispose();                                         // 6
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
