// Copyright (c) RazorConsole. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components.Web;
using RazorConsole.Core.Controllers;
using RazorConsole.Core.Rendering;
using RazorConsole.Core.Vdom;

namespace RazorConsole.Core.Focus;

/// <summary>
/// Tracks focusable elements within the current virtual DOM and coordinates focus changes.
/// </summary>
public sealed class FocusManager : IObserver<ConsoleRenderer.RenderSnapshot>
{
    private readonly IFocusEventDispatcher? _eventDispatcher;
    private readonly bool _scopesEnabled;
#if NET9_0_OR_GREATER
    private readonly Lock _sync = new();
#else
    private readonly object _sync = new();
#endif
    private List<FocusTarget> _focusTargets = new();
    private int _currentIndex = -1;
    private string? _pendingFocusKey;
    private bool _pendingFocusNext;
    private bool _pendingFocusPrevious;
    private ConsoleLiveDisplayContext? _context;
    private CancellationTokenSource? _sessionCts;

    // --- Focus scope state ---
    private readonly Dictionary<string, List<FocusTarget>> _focusScopeTargets = new();
    private readonly List<string> _registeredScopes = new();
    private readonly Dictionary<string, int> _scopeRefCounts = new();
    private readonly Stack<ScopeActivation> _activationStack = new();
    private string? _pendingActivateScope;

    /// <summary>
    /// Raised when the focused element changes.
    /// </summary>
    public event EventHandler<FocusChangedEventArgs>? FocusChanged;

    public FocusManager()
        : this(null)
    {
    }

    internal FocusManager(IFocusEventDispatcher? eventDispatcher)
        : this(eventDispatcher, false)
    {
    }

    internal FocusManager(IFocusEventDispatcher? eventDispatcher, bool scopesEnabled)
    {
        _eventDispatcher = eventDispatcher;
        _scopesEnabled = scopesEnabled;
    }

    /// <summary>
    /// Gets the key of the currently focused element.
    /// </summary>
    public string? CurrentFocusKey { get; private set; }

    /// <summary>
    /// Gets the key of the currently active focus scope, or <see langword="null"/> when in root scope.
    /// </summary>
    public string? ActiveFocusScopeKey
    {
        get
        {
            lock (_sync)
            {
                return _activationStack.Count > 0 ? _activationStack.Peek().ScopeKey : null;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the manager has active focusable targets.
    /// </summary>
    public bool HasFocusables
    {
        get
        {
            lock (_sync)
            {
                return _focusTargets.Count > 0;
            }
        }
    }

    /// <summary>
    /// Determines whether the supplied focus key corresponds to the active focus target.
    /// </summary>
    /// <param name="key">Focus key to compare.</param>
    /// <returns><see langword="true"/> when the key matches the active focus target; otherwise <see langword="false"/>.</returns>
    public bool IsFocused(string? key)
        => key is not null && string.Equals(CurrentFocusKey, key, StringComparison.Ordinal);

    /// <summary>
    /// Attempts to retrieve metadata associated with the currently focused target.
    /// </summary>
    /// <param name="snapshot">Populated with focus target details when available.</param>
    /// <returns><see langword="true"/> when a focus target is active; otherwise <see langword="false"/>.</returns>
    internal bool TryGetFocusedTarget(out FocusTarget? snapshot)
    {
        lock (_sync)
        {
            if (_currentIndex < 0 || _currentIndex >= _focusTargets.Count)
            {
                snapshot = default;
                return false;
            }

            snapshot = _focusTargets[_currentIndex];
            return true;
        }
    }

    /// <summary>
    /// Begins a new focus session that tracks updates on the provided live display context.
    /// </summary>
    /// <param name="context">Live display context associated with the current console render.</param>
    /// <param name="initialView">The initial view rendered to the console.</param>
    /// <param name="shutdownToken">Token that signals when the session should be cancelled.</param>
    /// <returns>A disposable scope that tears down focus tracking when disposed.</returns>
    public FocusSession BeginSession(ConsoleLiveDisplayContext context, ConsoleViewResult initialView,
        CancellationToken shutdownToken)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (initialView is null)
        {
            throw new ArgumentNullException(nameof(initialView));
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);

        FocusTarget? initialFocus = null;

        lock (_sync)
        {
            ResetState_NoLock();

            _context = context;
            _sessionCts = linkedCts;

            if (initialView.VdomRoot is not null)
            {
                var snapshot = new ConsoleRenderer.RenderSnapshot(
                    initialView.VdomRoot,
                    initialView.Renderable,
                    initialView.AnimatedRenderables);

                initialFocus = UpdateFocusTargets(snapshot);
            }
        }

        var initializationTask = initialFocus is not null
            ? TriggerFocusChangedAsync(null, initialFocus, linkedCts.Token)
            : Task.CompletedTask;

        return new FocusSession(this, context, linkedCts, initializationTask);
    }

    /// <summary>
    /// Moves focus to the next focusable target in traversal order.
    /// </summary>
    /// <param name="token">Cancellation token.</param>
    /// <returns><see langword="true"/> when focus changed; otherwise <see langword="false"/>.</returns>
    public async Task<bool> FocusNextAsync(CancellationToken token = default)
    {
        if (!TryMoveFocus(+1, out var previousTarget, out var nextTarget))
        {
            return false;
        }

        await TriggerFocusChangedAsync(previousTarget, nextTarget, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Moves focus to the previous focusable target in traversal order.
    /// </summary>
    /// <param name="token">Cancellation token.</param>
    /// <returns><see langword="true"/> when focus changed; otherwise <see langword="false"/>.</returns>
    public async Task<bool> FocusPreviousAsync(CancellationToken token = default)
    {
        if (!TryMoveFocus(-1, out var previousTarget, out var nextTarget))
        {
            return false;
        }

        await TriggerFocusChangedAsync(previousTarget, nextTarget, token).ConfigureAwait(false);
        return true;
    }

    private bool TryMoveFocus(int direction, out FocusTarget? previousTarget,
        [NotNullWhen(true)] out FocusTarget? nextTarget)
    {
        previousTarget = null;
        nextTarget = null;

        lock (_sync)
        {
            var targets = GetActiveTargets_NoLock() ?? _focusTargets;

            if (targets.Count == 0)
            {
                return false;
            }

            if (_currentIndex >= 0 && _currentIndex < targets.Count)
            {
                previousTarget = targets[_currentIndex];
            }

            int nextIndex;
            if (_currentIndex < 0)
            {
                nextIndex = direction > 0 ? 0 : targets.Count - 1;
            }
            else
            {
                nextIndex = (_currentIndex + direction + targets.Count) % targets.Count;
            }

            _currentIndex = nextIndex;
            CurrentFocusKey = targets[nextIndex].Key;
            nextTarget = targets[nextIndex];
            return true;
        }
    }

    /// <summary>
    /// Attempts to focus the target that matches the supplied key.
    /// </summary>
    /// <param name="key">Focus key to activate.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns><see langword="true"/> when focus changed; otherwise <see langword="false"/>.</returns>
    public async Task<bool> FocusAsync(string key, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Focus key cannot be null or whitespace.", nameof(key));
        }

        FocusTarget? previousTarget = null;
        FocusTarget? target;

        lock (_sync)
        {
            var targets = GetActiveTargets_NoLock() ?? _focusTargets;

            if (targets.Count == 0)
            {
                return false;
            }

            var index = targets.FindIndex(t => string.Equals(t.Key, key, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            if (_currentIndex == index)
            {
                return false;
            }

            if (_currentIndex >= 0 && _currentIndex < targets.Count)
            {
                previousTarget = targets[_currentIndex];
            }

            _currentIndex = index;
            CurrentFocusKey = targets[index].Key;
            target = targets[index];
        }

        await TriggerFocusChangedAsync(previousTarget, target, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Attempts to focus the target that matches the supplied key after rendering.
    /// </summary>
    /// <param name="key">Focus key to activate.</param>
    public void FocusAfterRender(string key)
    {
        _pendingFocusKey = key;
        _pendingFocusNext = false;
    }

    /// <summary>
    /// Moves focus to the next focusable target in traversal order after rendering.
    /// </summary>
    public void FocusNextAfterRender()
    {
        _pendingFocusNext = true;
        _pendingFocusPrevious = false;
        _pendingFocusKey = null;
    }

    /// <summary>
    /// Moves focus to the previous focusable target in traversal order after rendering.
    /// </summary>
    public void FocusPreviousAfterRender()
    {
        _pendingFocusPrevious = true;
        _pendingFocusNext = false;
        _pendingFocusKey = null;
    }

    // ---- Focus Scope API ----

    /// <summary>
    /// Declares that a scope with this key exists. Multiple registrations with the same key
    /// increment a reference count. Actual target collection happens on each render.
    /// </summary>
    /// <param name="scopeKey">The scope key to register.</param>
    public void RegisterFocusScope(string scopeKey)
    {
        ThrowIfScopesDisabled();

        lock (_sync)
        {
            if (_scopeRefCounts.TryGetValue(scopeKey, out var count))
            {
                _scopeRefCounts[scopeKey] = count + 1;
            }
            else
            {
                _registeredScopes.Add(scopeKey);
                _scopeRefCounts[scopeKey] = 1;
            }
        }
    }

    /// <summary>
    /// Decrements the reference count for the scope. The scope is fully removed only when the
    /// count reaches zero. If the removed scope is the active scope, pops the activation stack.
    /// </summary>
    /// <param name="scopeKey">The scope key to remove.</param>
    public void RemoveFocusScope(string scopeKey)
    {
        ThrowIfScopesDisabled();

        lock (_sync)
        {
            if (!_scopeRefCounts.TryGetValue(scopeKey, out var count))
            {
                return;
            }

            if (count > 1)
            {
                _scopeRefCounts[scopeKey] = count - 1;
                return;
            }

            FullyRemoveScope_NoLock(scopeKey);
        }
    }

    /// <summary>
    /// Removes the scope regardless of its reference count. Use this to force-remove all
    /// registrations for a given key at once (e.g. when tearing down all modals sharing a scope).
    /// If it is the active scope, pops the activation stack and restores the previous scope.
    /// </summary>
    /// <param name="scopeKey">The scope key to force-remove.</param>
    public void ForceRemoveFocusScope(string scopeKey)
    {
        ThrowIfScopesDisabled();

        lock (_sync)
        {
            if (!_scopeRefCounts.ContainsKey(scopeKey))
            {
                return;
            }

            FullyRemoveScope_NoLock(scopeKey);
        }
    }

    private void FullyRemoveScope_NoLock(string scopeKey)
    {
        _scopeRefCounts.Remove(scopeKey);
        _registeredScopes.Remove(scopeKey);
        _focusScopeTargets.Remove(scopeKey);

        // If the removed scope is the active scope, pop it
        if (_activationStack.Count > 0 && _activationStack.Peek().ScopeKey == scopeKey)
        {
            _activationStack.Pop();
            RestoreTopScope_NoLock();
        }
    }

    /// <summary>
    /// Pushes the scope onto the activation stack and focuses its first element.
    /// </summary>
    /// <param name="scopeKey">The scope key to activate.</param>
    /// <param name="token">Cancellation token.</param>
    public async Task ActivateFocusScope(string scopeKey, CancellationToken token = default)
    {
        ThrowIfScopesDisabled();

        FocusTarget? previousTarget = null;
        FocusTarget? newTarget = null;

        lock (_sync)
        {
            // Save current focus index into the current top-of-stack entry
            SaveCurrentIndexToStack_NoLock();

            _activationStack.Push(new ScopeActivation(scopeKey, 0));

            if (_focusScopeTargets.TryGetValue(scopeKey, out var targets) && targets.Count > 0)
            {
                if (_currentIndex >= 0 && _currentIndex < _focusTargets.Count)
                {
                    previousTarget = _focusTargets[_currentIndex];
                }

                _currentIndex = 0;
                CurrentFocusKey = targets[0].Key;
                newTarget = targets[0];
            }
            else
            {
                // Scope is empty — clear focus
                _currentIndex = -1;
                CurrentFocusKey = null;
            }
        }

        if (newTarget is not null)
        {
            await TriggerFocusChangedAsync(previousTarget, newTarget, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deferred variant — activation is applied in the next <c>OnNext</c> render cycle.
    /// Required when the scope's children are not yet in the VDOM.
    /// </summary>
    /// <param name="scopeKey">The scope key to activate after render.</param>
    public void ActivateFocusScopeAfterRender(string scopeKey)
    {
        ThrowIfScopesDisabled();

        _pendingActivateScope = scopeKey;
    }

    /// <summary>
    /// Pops the current scope from the stack without destroying it. Restores focus to the previous scope's saved position.
    /// </summary>
    /// <param name="token">Cancellation token.</param>
    public async Task DeactivateFocusScope(CancellationToken token = default)
    {
        ThrowIfScopesDisabled();

        FocusTarget? previousTarget = null;
        FocusTarget? newTarget = null;

        lock (_sync)
        {
            if (_activationStack.Count == 0)
            {
                return;
            }

            // Get current focus target before popping
            var activeTargets = GetActiveTargets_NoLock();
            if (_currentIndex >= 0 && activeTargets is not null && _currentIndex < activeTargets.Count)
            {
                previousTarget = activeTargets[_currentIndex];
            }

            _activationStack.Pop();
            newTarget = RestoreTopScope_NoLock();
        }

        if (newTarget is not null)
        {
            await TriggerFocusChangedAsync(previousTarget, newTarget, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Activates the next scope in registration order.
    /// </summary>
    /// <param name="token">Cancellation token.</param>
    public async Task ActivateNextFocusScope(CancellationToken token = default)
    {
        ThrowIfScopesDisabled();

        await ActivateAdjacentScope(+1, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Activates the previous scope in registration order.
    /// </summary>
    /// <param name="token">Cancellation token.</param>
    public async Task ActivatePreviousFocusScope(CancellationToken token = default)
    {
        ThrowIfScopesDisabled();

        await ActivateAdjacentScope(-1, token).ConfigureAwait(false);
    }

    private async Task ActivateAdjacentScope(int direction, CancellationToken token)
    {
        string? nextScopeKey = null;

        lock (_sync)
        {
            if (_registeredScopes.Count == 0)
            {
                return;
            }

            var currentKey = _activationStack.Count > 0 ? _activationStack.Peek().ScopeKey : null;
            var currentIdx = currentKey is not null ? _registeredScopes.IndexOf(currentKey) : -1;
            var nextIdx = (currentIdx + direction + _registeredScopes.Count) % _registeredScopes.Count;
            nextScopeKey = _registeredScopes[nextIdx];
        }

        if (nextScopeKey is not null)
        {
            await ActivateFocusScope(nextScopeKey, token).ConfigureAwait(false);
        }
    }

    private void ThrowIfScopesDisabled()
    {
        if (!_scopesEnabled)
        {
            throw new InvalidOperationException(
                "Focus scopes are not enabled. Set ConsoleAppOptions.EnableFocusScopes = true.");
        }
    }

    private void SaveCurrentIndexToStack_NoLock()
    {
        if (_activationStack.Count > 0)
        {
            var top = _activationStack.Pop();
            _activationStack.Push(top with { FocusIndex = _currentIndex });
        }
        else
        {
            // Save root position so we can restore it when all scopes are deactivated
            _activationStack.Push(new ScopeActivation(null, _currentIndex));
        }
    }

    private FocusTarget? RestoreTopScope_NoLock()
    {
        if (_activationStack.Count > 0)
        {
            var top = _activationStack.Peek();

            if (top.ScopeKey is null)
            {
                // Root entry — pop it and restore focus to saved root index
                _activationStack.Pop();
                if (_focusTargets.Count > 0)
                {
                    var idx = Math.Clamp(top.FocusIndex, 0, _focusTargets.Count - 1);
                    _currentIndex = idx;
                    CurrentFocusKey = _focusTargets[idx].Key;
                    return _focusTargets[idx];
                }
            }
            else
            {
                var targets = GetActiveTargets_NoLock();
                if (targets is not null && targets.Count > 0)
                {
                    var idx = Math.Clamp(top.FocusIndex, 0, targets.Count - 1);
                    _currentIndex = idx;
                    CurrentFocusKey = targets[idx].Key;
                    return targets[idx];
                }
            }
        }

        // Restore to root scope
        if (_focusTargets.Count > 0)
        {
            var idx = Math.Clamp(_currentIndex, 0, _focusTargets.Count - 1);
            _currentIndex = idx;
            CurrentFocusKey = _focusTargets[idx].Key;
            return _focusTargets[idx];
        }

        _currentIndex = -1;
        CurrentFocusKey = null;
        return null;
    }

    private List<FocusTarget>? GetActiveTargets_NoLock()
    {
        if (_scopesEnabled && _activationStack.Count > 0 && _activationStack.Peek().ScopeKey is { } key)
        {
            return _focusScopeTargets.TryGetValue(key, out var targets) ? targets : null;
        }

        return _focusTargets;
    }

    internal void EndSession(ConsoleLiveDisplayContext context)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_context, context))
            {
                return;
            }

            ResetState_NoLock();
        }
    }

    private async Task TriggerFocusChangedAsync(FocusTarget? previousTarget, FocusTarget target,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        FocusChanged?.Invoke(this, new FocusChangedEventArgs(target.Key));

        await DispatchFocusEventsAsync(previousTarget, target, token).ConfigureAwait(false);
    }

    private async Task DispatchFocusEventsAsync(FocusTarget? previousTarget, FocusTarget target,
        CancellationToken token)
    {
        var dispatcher = _eventDispatcher;
        if (dispatcher is null)
        {
            return;
        }

        token.ThrowIfCancellationRequested();

        // Dispatch focusout to the previous target. This may fail if the component was disposed
        // (e.g., during navigation), so we catch and ignore the exception to ensure the new
        // target still receives its focus events.
        if (previousTarget is not null && previousTarget.Events.TryGetEvent("onfocusout", out var focusOutEvent))
        {
            try
            {
                await dispatcher.DispatchAsync(focusOutEvent.HandlerId, new FocusEventArgs { Type = "focusout" }, token)
                    .ConfigureAwait(false);
            }
            catch (ArgumentException ex) when (ex.ParamName == "eventHandlerId")
            {
                // The previous component was disposed (e.g., during navigation), so the event handler
                // no longer exists. This is expected and we can safely ignore it.
            }
        }

        if (target.Events.TryGetEvent("onfocusin", out var focusInEvent))
        {
            await dispatcher.DispatchAsync(focusInEvent.HandlerId, new FocusEventArgs { Type = "focusin" }, token)
                .ConfigureAwait(false);
        }

        if (target.Events.TryGetEvent("onfocus", out var focusEvent))
        {
            await dispatcher.DispatchAsync(focusEvent.HandlerId, new FocusEventArgs { Type = "focus" }, token)
                .ConfigureAwait(false);
        }
    }

    private void ResetState_NoLock()
    {
        _context = null;
        _sessionCts = null;
        _focusTargets = new List<FocusTarget>();
        _currentIndex = -1;
        CurrentFocusKey = null;

        if (_scopesEnabled)
        {
            _focusScopeTargets.Clear();
            _registeredScopes.Clear();
            _scopeRefCounts.Clear();
            _activationStack.Clear();
            _pendingActivateScope = null;
        }
    }

    private FocusTarget? UpdateFocusTargets(ConsoleRenderer.RenderSnapshot view)
    {
        lock (_sync)
        {
            return UpdateFocusTargets_NoLock(view);
        }
    }

    private FocusTarget? UpdateFocusTargets_NoLock(ConsoleRenderer.RenderSnapshot view)
    {
        if (_scopesEnabled)
        {
            return UpdateFocusTargetsWithScopes_NoLock(view);
        }

        // --- existing code unchanged below this line ---
        var targets = view.Root is null
            ? new List<FocusTarget>()
            : CollectTargets(view.Root);

        if (targets.Count == 0)
        {
            ResetState_NoLock();

            return null;
        }

        if (_currentIndex == -1)
        {
            _focusTargets = targets;
            _currentIndex = 0;
            CurrentFocusKey = targets[0].Key;
            return targets[0];
        }

        var previousFocusTarget = _focusTargets[_currentIndex];

        // Try to find a matching target by both Key (path) AND data-focus-key (component instance GUID).
        // This ensures that when navigating between pages, we don't accidentally focus a component
        // at the same position but with a different identity.
        previousFocusTarget.Attributes.TryGetValue("data-focus-key", out var previousFocusKey);
        var matchIndex = targets.FindIndex(t =>
        {
            if (!string.Equals(t.Key, previousFocusTarget.Key, StringComparison.Ordinal))
            {
                return false;
            }

            // If the previous target had a data-focus-key, the new target must have the same one
            if (previousFocusKey is not null)
            {
                t.Attributes.TryGetValue("data-focus-key", out var newFocusKey);
                return string.Equals(previousFocusKey, newFocusKey, StringComparison.Ordinal);
            }

            return true;
        });

        _focusTargets = targets;
        var currentFocusTarget = matchIndex >= 0
            ? _focusTargets[matchIndex]
            : _focusTargets[0];

        if (matchIndex >= 0)
        {
            _currentIndex = matchIndex;
            CurrentFocusKey = _focusTargets[matchIndex].Key;
            return previousFocusTarget == currentFocusTarget ? null : currentFocusTarget;
        }

        _currentIndex = 0;
        CurrentFocusKey = _focusTargets[0].Key;
        return _focusTargets[0];
    }

    private FocusTarget? UpdateFocusTargetsWithScopes_NoLock(ConsoleRenderer.RenderSnapshot view)
    {
        var (rootTargets, scopeTargets) = view.Root is null
            ? (new List<FocusTarget>(), new Dictionary<string, List<FocusTarget>>())
            : CollectTargetsWithScopes(view.Root);

        _focusScopeTargets.Clear();
        foreach (var kvp in scopeTargets)
        {
            _focusScopeTargets[kvp.Key] = kvp.Value;
        }

        // Determine the active target list; detect if the active scope disappeared or became empty
        var activeScopeGone = false;
        List<FocusTarget> activeTargets;
        if (_activationStack.Count > 0 && _activationStack.Peek().ScopeKey is { } activeKey)
        {
            if (_focusScopeTargets.TryGetValue(activeKey, out var scopeList) && scopeList.Count > 0)
            {
                activeTargets = scopeList;
            }
            else
            {
                // The active scope's elements were removed or the scope is now empty
                activeScopeGone = true;
                activeTargets = rootTargets;
            }
        }
        else
        {
            activeTargets = rootTargets;
        }

        // If the active scope disappeared or became empty, auto-pop the stack
        if (activeScopeGone && _activationStack.Count > 0)
        {
            _activationStack.Pop();
            // Also pop the root entry if present
            if (_activationStack.Count > 0 && _activationStack.Peek().ScopeKey is null)
            {
                var rootEntry = _activationStack.Pop();
                if (rootTargets.Count > 0)
                {
                    var restoredIdx = Math.Clamp(rootEntry.FocusIndex, 0, rootTargets.Count - 1);
                    _currentIndex = restoredIdx;
                    CurrentFocusKey = rootTargets[restoredIdx].Key;
                    _focusTargets = rootTargets;
                    return rootTargets[restoredIdx];
                }
            }

            // Try to fall back to the new top of stack or root
            activeTargets = _activationStack.Count > 0 && _activationStack.Peek().ScopeKey is { } fallbackKey
                && _focusScopeTargets.TryGetValue(fallbackKey, out var fallbackList)
                    ? fallbackList
                    : rootTargets;
        }

        _focusTargets = rootTargets;

        if (activeTargets.Count == 0)
        {
            if (rootTargets.Count == 0)
            {
                _currentIndex = -1;
                CurrentFocusKey = null;
                return null;
            }

            // Fall back to root targets
            activeTargets = rootTargets;
        }

        if (_currentIndex == -1)
        {
            _currentIndex = 0;
            CurrentFocusKey = activeTargets[0].Key;
            return activeTargets[0];
        }

        // Re-match current focus within the active target list
        var previousKey = CurrentFocusKey;
        var matchIndex = previousKey is not null
            ? activeTargets.FindIndex(t => string.Equals(t.Key, previousKey, StringComparison.Ordinal))
            : -1;

        if (matchIndex >= 0)
        {
            _currentIndex = matchIndex;
            CurrentFocusKey = activeTargets[matchIndex].Key;
            return activeTargets[matchIndex];
        }

        // Focus moved to first element in active scope
        var idx = Math.Clamp(_currentIndex, 0, activeTargets.Count - 1);
        _currentIndex = idx;
        CurrentFocusKey = activeTargets[idx].Key;
        return activeTargets[idx];
    }

    private static List<FocusTarget> CollectTargets(VNode root)
    {
        var targets = new List<FocusTarget>();
        var path = new List<int> { 0 };
        CollectRecursive(root, path, targets);

        // Sort by focus order if specified, maintaining DOM order for elements with same/no order
        targets = targets
            .Select(static (target, index) => new
            {
                Target = target,
                OriginalIndex = index,
                FocusOrder = target.Attributes.TryGetValue("data-focus-order", out var orderStr) &&
                             int.TryParse(orderStr, out var order)
                    ? order
                    : int.MaxValue // Elements without focus order come last
            })
            .OrderBy(static item => item.FocusOrder)
            .ThenBy(static item => item.OriginalIndex) // Maintain DOM order as tiebreaker
            .Select(static item => item.Target)
            .ToList();

        return targets;
    }

    private static void CollectRecursive(VNode node, List<int> path, List<FocusTarget> targets)
    {
        if (node.Kind == VNodeKind.Element && IsFocusable(node))
        {
            targets.Add(new FocusTarget(node, [.. path]));
        }

        var children = node.Children;
        for (var i = 0; i < children.Count; i++)
        {
            path.Add(i);
            CollectRecursive(children[i], path, targets);
            path.RemoveAt(path.Count - 1);
        }
    }

    private static (List<FocusTarget> RootTargets, Dictionary<string, List<FocusTarget>> ScopeTargets) CollectTargetsWithScopes(VNode root)
    {
        var rootTargets = new List<FocusTarget>();
        var scopeTargets = new Dictionary<string, List<FocusTarget>>();
        var path = new List<int> { 0 };
        CollectRecursiveWithScopes(root, path, rootTargets, scopeTargets, currentScope: null);

        // Sort root targets by focus order
        rootTargets = SortByFocusOrder(rootTargets);

        // Sort each scope's targets by focus order independently
        foreach (var key in scopeTargets.Keys.ToList())
        {
            scopeTargets[key] = SortByFocusOrder(scopeTargets[key]);
        }

        return (rootTargets, scopeTargets);
    }

    private static void CollectRecursiveWithScopes(
        VNode node,
        List<int> path,
        List<FocusTarget> rootTargets,
        Dictionary<string, List<FocusTarget>> scopeTargets,
        string? currentScope)
    {
        // Check if this node defines a scope boundary
        string? nodeScope = currentScope;
        if (node.Kind == VNodeKind.Element &&
            node.Attributes.TryGetValue("data-focus-scope-key", out var scopeKey) &&
            !string.IsNullOrWhiteSpace(scopeKey))
        {
            nodeScope = scopeKey;
        }

        if (node.Kind == VNodeKind.Element && IsFocusable(node))
        {
            var target = new FocusTarget(node, [.. path]);
            if (nodeScope is not null)
            {
                if (!scopeTargets.TryGetValue(nodeScope, out var list))
                {
                    list = new List<FocusTarget>();
                    scopeTargets[nodeScope] = list;
                }

                list.Add(target);
            }
            else
            {
                rootTargets.Add(target);
            }
        }

        var children = node.Children;
        for (var i = 0; i < children.Count; i++)
        {
            path.Add(i);
            CollectRecursiveWithScopes(children[i], path, rootTargets, scopeTargets, nodeScope);
            path.RemoveAt(path.Count - 1);
        }
    }

    private static List<FocusTarget> SortByFocusOrder(List<FocusTarget> targets)
    {
        return targets
            .Select(static (target, index) => new
            {
                Target = target,
                OriginalIndex = index,
                FocusOrder = target.Attributes.TryGetValue("data-focus-order", out var orderStr) &&
                             int.TryParse(orderStr, out var order)
                    ? order
                    : int.MaxValue
            })
            .OrderBy(static item => item.FocusOrder)
            .ThenBy(static item => item.OriginalIndex)
            .Select(static item => item.Target)
            .ToList();
    }

    private static bool IsFocusable(VNode element)
    {
        if (element.Kind != VNodeKind.Element)
        {
            return false;
        }

        if (!element.Attributes.TryGetValue("data-focusable", out var focusableValue) ||
            string.IsNullOrWhiteSpace(focusableValue))
        {
            return element.Events.Count > 0;
        }

        if (bool.TryParse(focusableValue, out var focusable))
        {
            return focusable;
        }

        return element.Events.Count > 0;
    }

    private static string ResolveKey(VNode element, IReadOnlyList<int> path)
    {
        if (element.Key is not null)
        {
            return element.Key;
        }

        if (element.Attributes.TryGetValue("id", out var id) && !string.IsNullOrWhiteSpace(id))
        {
            return id;
        }

        if (element.Attributes.TryGetValue("data-focus-key", out var focusKey) && !string.IsNullOrWhiteSpace(focusKey))
        {
            return focusKey;
        }

        return string.Join('.', path);
    }


    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    void IObserver<ConsoleRenderer.RenderSnapshot>.OnNext(ConsoleRenderer.RenderSnapshot value)
    {
        lock (_sync)
        {
            var activeTargets = GetActiveTargets_NoLock() ?? _focusTargets;
            FocusTarget? previousFocusTarget = _currentIndex >= 0 && _currentIndex < activeTargets.Count
                ? activeTargets[_currentIndex]
                : null;

            if (UpdateFocusTargets_NoLock(value) is not { } newFocus)
            {
                return;
            }

            // Handle pending scope activation (set by ActivateFocusScopeAfterRender)
            if (_scopesEnabled && _pendingActivateScope is { } pendingScopeKey)
            {
                _pendingActivateScope = null;

                // Save current focus index into the current top-of-stack entry
                SaveCurrentIndexToStack_NoLock();

                _activationStack.Push(new ScopeActivation(pendingScopeKey, 0));

                if (_focusScopeTargets.TryGetValue(pendingScopeKey, out var scopeTargets) &&
                    scopeTargets.Count > 0)
                {
                    _currentIndex = 0;
                    CurrentFocusKey = scopeTargets[0].Key;
                    TriggerFocusChangedAsync(previousFocusTarget, scopeTargets[0],
                        _sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }

            // Refresh active targets after update (scope targets may have changed)
            activeTargets = GetActiveTargets_NoLock() ?? _focusTargets;

            if (_pendingFocusKey != null)
            {
                var targetIndex = activeTargets.FindIndex(t => t.Key == _pendingFocusKey);
                _pendingFocusKey = null;

                if (targetIndex >= 0)
                {
                    _currentIndex = targetIndex;
                    CurrentFocusKey = activeTargets[targetIndex].Key;
                    TriggerFocusChangedAsync(previousFocusTarget, activeTargets[targetIndex],
                        _sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }

            if (_pendingFocusNext)
            {
                _pendingFocusNext = false;

                if (TryMoveFocus(+1, out var prevTarget, out var nextTarget))
                {
                    TriggerFocusChangedAsync(prevTarget ?? previousFocusTarget, nextTarget,
                        _sessionCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }
            else if (_pendingFocusPrevious)
            {
                _pendingFocusPrevious = false;

                if (TryMoveFocus(-1, out var prevTarget, out var nextTarget))
                {
                    TriggerFocusChangedAsync(prevTarget, nextTarget, _sessionCts?.Token ?? CancellationToken.None)
                        .ConfigureAwait(false);

                    return;
                }
            }

            if (previousFocusTarget?.Key != newFocus.Key)
            {
                TriggerFocusChangedAsync(previousFocusTarget, newFocus, _sessionCts?.Token ?? CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                TriggerFocusChangedAsync(null, newFocus, _sessionCts?.Token ?? CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    internal record struct ScopeActivation(string? ScopeKey, int FocusIndex);

    internal sealed class FocusTarget : IEquatable<FocusTarget>
    {
        private readonly VNode _vnode;
        private readonly int[] _path;

        public FocusTarget(VNode vnode, int[] path)
        {
            _vnode = vnode;
            _path = path;

            Key = ResolveKey(_vnode, _path);
        }

        public string Key { get; }

        public IReadOnlyDictionary<string, string?> Attributes => _vnode.Attributes;

        public IReadOnlyCollection<VNodeEvent> Events => _vnode.Events;

        public bool Equals(FocusTarget? other)
        {
            if (other is null)
            {
                return false;
            }

            if (ReferenceEquals(this, other))
            {
                return true;
            }

            return _vnode == other._vnode
                   && Key == other.Key;
        }

        public override bool Equals(object? obj)
            => Equals(obj as FocusTarget);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_vnode);

            foreach (var segment in _path)
            {
                hash.Add(segment);
            }

            return hash.ToHashCode();
        }

        public static bool operator ==(FocusTarget? left, FocusTarget? right)
        {
            if (left is null)
            {
                return right is null;
            }

            return left.Equals(right);
        }

        public static bool operator !=(FocusTarget? left, FocusTarget? right)
            => !(left == right);
    }


    /// <summary>
    /// Disposable scope representing an active focus tracking session.
    /// </summary>
    public sealed class FocusSession : IDisposable
    {
        private readonly FocusManager _manager;
        private readonly ConsoleLiveDisplayContext _context;
        private readonly CancellationTokenSource _cts;
        private readonly Task _initializationTask;
        private bool _disposed;

        internal FocusSession(FocusManager manager, ConsoleLiveDisplayContext context, CancellationTokenSource cts,
            Task initializationTask)
        {
            _manager = manager;
            _context = context;
            _cts = cts;
            _initializationTask = initializationTask;
        }

        /// <summary>
        /// Gets a token that is cancelled when the session ends.
        /// </summary>
        public CancellationToken Token => _cts.Token;

        /// <summary>
        /// Gets a task that completes once the initial focus state has been propagated.
        /// </summary>
        public Task InitializationTask => _initializationTask;

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _cts.Cancel();
            }
            catch
            {
                // Ignore cancellation exceptions during teardown.
            }
            finally
            {
                _cts.Dispose();
                _manager.EndSession(_context);
            }
        }
    }
}

/// <summary>
/// Event arguments emitted when focus switches between targets.
/// </summary>
public sealed class FocusChangedEventArgs : EventArgs
{
    internal FocusChangedEventArgs(string key)
    {
        Key = key;
    }

    /// <summary>
    /// Gets the focus key associated with the active target.
    /// </summary>
    public string Key { get; }
}
