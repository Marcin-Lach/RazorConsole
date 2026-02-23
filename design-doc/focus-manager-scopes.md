# Focus Manager Scopes

## Overview

Focus scopes allow components (such as modal windows) to **trap focus** within a subset of focusable elements. When a scope is active, `Tab` / `Shift+Tab` navigation cycles only through the scope's targets, preventing focus from escaping to underlying content.

## Motivation

The current `FocusManager` collects every focusable element in the VDOM into a single flat list. When a modal opens, both the modal's buttons and the page's buttons appear in that list, so pressing Tab freely moves between them. Focus scopes solve this by partitioning focusable elements and constraining navigation to the active partition.

## Concepts

### Focus Scope
A named group of focusable elements identified by a `data-focus-scope-key` attribute on a parent element. All focusable descendants of that element belong to the scope. Multiple disjoint elements may share the same key — their children merge into one scope to handle opening multiple modals side-by-side and navigating across them.

### Root Scope
Focusable elements that are **not** inside any `data-focus-scope-key` element. This is the implicit default scope when no named scope is active.

### Activation Stack
A stack of activated scopes. The topmost entry is the "active" scope that constrains `FocusNextAsync` / `FocusPreviousAsync`. Pushing activates a new scope; popping restores the previous one. Each stack entry preserves the focus index so returning to a scope resumes where the user left off.

## VDOM Attribute

```razor
<modal data-focus-scope-key="exit-confirm" @attributes="AdditionalAttributes">
    @ChildContent
</modal>
```

Any element with `data-focus-scope-key="X"` marks a scope boundary. During `CollectRecursive`, focusable descendants are routed into scope `X` instead of the root list.

## Public API

### Properties

| Property | Type | Description |
|----------|------|-------------|
| `ActiveFocusScopeKey` | `string?` | Key of the currently active scope, or `null` when in root scope. |

### Methods

| Method | Signature | Description |
|--------|-----------|-------------|
| `RegisterFocusScope` | `void RegisterFocusScope(string scopeKey)` | Declares that a scope with this key exists. Actual target collection happens on each render. |
| `RemoveFocusScope` | `void RemoveFocusScope(string scopeKey)` | Removes the scope. If it is the active scope, pops the activation stack and restores the previous scope. |
| `ActivateFocusScope` | `Task ActivateFocusScope(string scopeKey, CancellationToken token = default)` | Pushes the scope onto the activation stack and focuses its first element. |
| `ActivateFocusScopeAfterRender` | `void ActivateFocusScopeAfterRender(string scopeKey)` | Deferred variant — activation is applied in the next `OnNext` render cycle. Required when the scope's children are not yet in the VDOM. |
| `DeactivateFocusScope` | `Task DeactivateFocusScope(CancellationToken token = default)` | Pops the current scope from the stack without destroying it. Restores focus to the previous scope's saved position. |
| `ActivateNextFocusScope` | `Task ActivateNextFocusScope(CancellationToken token = default)` | Activates the next scope in registration order. |
| `ActivatePreviousFocusScope` | `Task ActivatePreviousFocusScope(CancellationToken token = default)` | Activates the previous scope in registration order. |

### Existing Methods — Behavioral Changes

| Method | Change |
|--------|--------|
| `FocusNextAsync` / `FocusPreviousAsync` | Navigate within the active scope's target list (or root list when no scope is active). |
| `FocusAsync(key)` | Searches within the active scope only. |
| `FocusAfterRender(key)` | Searches within the active scope only. |

## Internal State

```
_focusScopeTargets    : Dictionary<string, List<FocusTarget>>   // scope key → targets
_registeredScopes     : List<string>                            // ordered by registration
_activationStack      : Stack<ScopeActivation>                  // active scope history

record struct ScopeActivation(string? ScopeKey, int FocusIndex);
```

- `_focusTargets` (existing field) becomes the **root scope** targets — elements not inside any `data-focus-scope-key`.
- `_focusScopeTargets` is rebuilt on every render alongside `_focusTargets`.
- `_activationStack` bottom entry is always `(null, index)` representing the root scope.

## Internal Changes

### `CollectRecursive`

Gains a `string? currentScope` parameter. When entering a node with `data-focus-scope-key="X"`, child recursion passes `"X"`. Focusable nodes are added to the scope's list (or root list when `currentScope` is `null`).

### `CollectTargets`

Returns both the root target list and the scope dictionary. Both are sorted by `data-focus-order` independently.

### `TryMoveFocus`

Resolves the active target list:
```
var targets = _activationStack.Count > 0 && _activationStack.Peek().ScopeKey is { } key
    ? _focusScopeTargets[key]
    : _focusTargets;
```
Then applies the existing `(index + direction + count) % count` logic against that list.

### `UpdateFocusTargets_NoLock`

Rebuilds `_focusScopeTargets` alongside `_focusTargets`. Re-matches the current focus within the active scope's new list. If the active scope becomes empty (element removed from VDOM), auto-pops the stack and falls back.

### `OnNext`

Handles `_pendingActivateScope` (set by `ActivateFocusScopeAfterRender`) the same way it handles `_pendingFocusKey`.

### `ResetState_NoLock`

Clears `_focusScopeTargets`, `_registeredScopes`, and `_activationStack`.

## Usage — ModalWindow Component

```razor
@namespace RazorConsole.Components
@using RazorConsole.Core.Focus
@inject FocusManager FocusManager
@implements IDisposable

@if (IsOpened)
{
    <modal data-focus-scope-key="@_scopeKey" @attributes="AdditionalAttributes">
        @ChildContent
    </modal>
}

@code {
    [Parameter] [EditorRequired]
    public required RenderFragment ChildContent { get; set; }

    [Parameter(CaptureUnmatchedValues = true)]
    public IReadOnlyDictionary<string, object?>? AdditionalAttributes { get; set; }

    [Parameter] [EditorRequired]
    public required bool IsOpened { get; set; }

    [Parameter]
    public string? FocusScopeKey { get; set; }

    private string _scopeKey = default!;
    private bool _wasOpened;

    protected override void OnInitialized()
    {
        _scopeKey = FocusScopeKey ?? Guid.NewGuid().ToString("N");
        FocusManager.RegisterFocusScope(_scopeKey);
    }

    protected override void OnParametersSet()
    {
        if (IsOpened && !_wasOpened)
        {
            FocusManager.ActivateFocusScopeAfterRender(_scopeKey);
        }
        else if (!IsOpened && _wasOpened)
        {
            _ = FocusManager.DeactivateFocusScope();
        }
        _wasOpened = IsOpened;
    }

    public void Dispose()
    {
        FocusManager.RemoveFocusScope(_scopeKey);
    }
}
```

Consumer code (Menu.razor) requires **no changes** — the trapping is handled entirely by `ModalWindow`.

## Sequence Diagram — Scope Activation

```mermaid
sequenceDiagram
    participant User
    participant Menu as Menu.razor
    participant Modal as ModalWindow
    participant FM as FocusManager
    participant Stack as Activation Stack

    Note over FM: Root scope active<br/>targets: [NewGame, Settings, Exit]

    User->>Menu: Press Enter on "Exit"
    Menu->>Modal: IsOpened = true
    Modal->>FM: ActivateFocusScopeAfterRender("exit-confirm")

    Note over FM: Render cycle (OnNext)
    FM->>FM: CollectRecursive builds root + scope targets
    FM->>Stack: Push ScopeActivation("exit-confirm", rootIndex=2)
    FM->>FM: Focus first element in scope ("Yes" button)

    Note over FM: Active scope: "exit-confirm"<br/>targets: [Yes, No]

    User->>FM: Tab
    FM->>FM: TryMoveFocus(+1) within scope
    Note over FM: Yes → No

    User->>FM: Tab
    FM->>FM: TryMoveFocus(+1) within scope — wraps
    Note over FM: No → Yes (trapped)

    User->>Menu: Press Enter on "No"
    Menu->>Modal: IsOpened = false
    Modal->>FM: DeactivateFocusScope()
    FM->>Stack: Pop "exit-confirm"
    FM->>FM: Restore root scope, index=2 ("Exit" button)

    Note over FM: Root scope active again<br/>focus restored to "Exit"
```

## Backward Compatibility & Feature Flag

### Problem

This codebase is a **library** consumed by third-party console applications. The focus scope feature changes the behavior of core methods (`TryMoveFocus`, `CollectRecursive`, `UpdateFocusTargets_NoLock`, etc.). Even though the design intends no behavioral change when no `data-focus-scope-key` attributes exist, subtle regressions are possible. The feature must be opt-in to protect existing consumers.

### Default Behavior (Feature Disabled)

When no `data-focus-scope-key` attribute is present anywhere in the VDOM **and** no scope has been registered via `RegisterFocusScope`, the `FocusManager` must behave **identically** to the current implementation:

- `CollectRecursive` collects all focusable elements into the single flat `_focusTargets` list — no scope dictionary is built.
- `TryMoveFocus` operates on `_focusTargets` directly — no activation stack lookup.
- `FocusNextAsync` / `FocusPreviousAsync` / `FocusAsync` / `FocusAfterRender` cycle through all focusable elements globally.
- `UpdateFocusTargets_NoLock` and `OnNext` follow the existing code paths unchanged.

This is the **zero-scope** path: if nobody registers a scope, the new code is never reached.

### Feature Flag: `ConsoleAppOptions.EnableFocusScopes`

Add a boolean property to the existing `ConsoleAppOptions` class:

```csharp
/// <summary>
/// Gets or sets whether focus scope partitioning is enabled.
/// When false (default), all focusable elements share a single global list
/// and the scope API methods throw InvalidOperationException.
/// </summary>
public bool EnableFocusScopes { get; set; } = false;
```

Consumer opt-in:

```csharp
builder.UseRazorConsole<App>(configure: config =>
{
    config.Services.Configure<ConsoleAppOptions>(opt =>
    {
        opt.EnableFocusScopes = true;
    });
});
```

### FocusManager Receives the Flag

`FocusManager` is registered as a singleton via `RazorConsoleServiceCollectionExtensions.AddRazorConsoleServices()`. The registration already uses a factory:

```csharp
services.TryAddSingleton<FocusManager>(sp => new FocusManager(sp.GetService<IFocusEventDispatcher>()));
```

Change this to also resolve `ConsoleAppOptions` and pass the flag:

```csharp
services.TryAddSingleton<FocusManager>(sp =>
    new FocusManager(
        sp.GetService<IFocusEventDispatcher>(),
        sp.GetRequiredService<IOptions<ConsoleAppOptions>>().Value.EnableFocusScopes));
```

`FocusManager` stores this as a `readonly bool _scopesEnabled` field.

### Branching Strategy in FocusManager

The branching is **clean and minimal** — a single `if` guard at each entry point:

#### Public API Methods

When `_scopesEnabled == false`, the scope API methods throw immediately:

```csharp
public void RegisterFocusScope(string scopeKey)
{
    if (!_scopesEnabled)
        throw new InvalidOperationException(
            "Focus scopes are not enabled. Set ConsoleAppOptions.EnableFocusScopes = true.");
    // ... scope logic
}
```

Same pattern for `RemoveFocusScope`, `ActivateFocusScope`, `ActivateFocusScopeAfterRender`, `DeactivateFocusScope`, `ActivateNextFocusScope`, `ActivatePreviousFocusScope`.

#### Internal Methods

| Method | Branching |
|--------|-----------|
| `CollectRecursive` | When `_scopesEnabled == false`: use existing signature and logic unchanged. When `true`: use overload with `currentScope` parameter and scope dictionary output. |
| `CollectTargets` | When `_scopesEnabled == false`: return `List<FocusTarget>` only (existing behavior). When `true`: also populate `_focusScopeTargets`. |
| `TryMoveFocus` | When `_scopesEnabled == false` or `_activationStack.Count == 0`: operate on `_focusTargets` (existing behavior). When `true` and stack is non-empty: resolve active scope's target list. |
| `UpdateFocusTargets_NoLock` | When `_scopesEnabled == false`: existing logic only. When `true`: also rebuild scope dictionary and handle scope-aware matching. |
| `OnNext` | When `_scopesEnabled == false`: skip `_pendingActivateScope` check. When `true`: handle pending scope activation. |
| `ResetState_NoLock` | When `_scopesEnabled == false`: existing logic only. When `true`: also clear `_focusScopeTargets`, `_registeredScopes`, `_activationStack`. |

#### Implementation Pattern

The recommended pattern is to keep the existing methods intact and add scope-aware variants that are called conditionally:

```csharp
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
    // ...
}
```

This ensures:
1. The existing code path is **never modified** — only a new branch is added at the top.
2. The feature-disabled path has **zero overhead** (one boolean check).
3. Code review can verify the existing path is untouched by diffing.

### Impact on KeyboardEventManager

**None.** `KeyboardEventManager.OnFocusChanged` is scope-agnostic (see analysis above). It reacts to `FocusChanged` events using focus keys and `TryGetFocusedTarget()`, both of which work identically regardless of whether scopes are enabled. No changes or branching needed in `KeyboardEventManager`.

### Impact on Existing Consumer Applications

| Scenario | Behavior |
|----------|----------|
| Consumer does **not** set `EnableFocusScopes` | Default `false`. All focus behavior identical to current. Scope API methods throw if called. |
| Consumer sets `EnableFocusScopes = true` but uses **no** `data-focus-scope-key` attributes | All focusable elements land in root scope. `_activationStack` is empty. `TryMoveFocus` resolves to `_focusTargets`. Behavior identical to current. |
| Consumer sets `EnableFocusScopes = true` and uses `data-focus-scope-key` | Full scope partitioning active. Tab navigation constrained to active scope. |

### Testing Strategy

1. **All existing `FocusManager` tests must pass unchanged** with `_scopesEnabled = false` (the default). This validates zero regression.
2. **Duplicate key test scenarios** with `_scopesEnabled = true` but no scopes registered — behavior must match case 1.
3. **New scope-specific tests** with `_scopesEnabled = true` and scopes registered — validates partitioning, activation stack, deactivation, edge cases.

## Unit Tests

### Existing Tests: `FocusManagerTests.cs`

The existing test class at `src/RazorConsole.Tests/Focus/FocusManagerTests.cs` must **not be modified**. These tests instantiate `FocusManager` with the default constructor (`new FocusManager()` or `new FocusManager(dispatcher)`), which will default to `_scopesEnabled = false`. They validate that the pre-scope behavior is fully preserved. All existing tests must continue to pass green as-is.

### New Test Class: `FocusManagerScopesTests.cs`

Create a **standalone** test class at `src/RazorConsole.Tests/Focus/FocusManagerScopesTests.cs`. This class tests **only** focus scope behavior and is completely independent from `FocusManagerTests.cs`.

#### Constructor Overload for Tests

The `FocusManager` constructor chain needs a test-friendly overload that accepts the `scopesEnabled` flag:

```csharp
internal FocusManager(IFocusEventDispatcher? eventDispatcher, bool scopesEnabled)
{
    _eventDispatcher = eventDispatcher;
    _scopesEnabled = scopesEnabled;
}
```

The existing constructors remain unchanged and default to `_scopesEnabled = false`:

```csharp
public FocusManager() : this(null) { }
internal FocusManager(IFocusEventDispatcher? eventDispatcher) : this(eventDispatcher, false) { }
```

#### Test Infrastructure

Reuse the same helper classes and patterns from `FocusManagerTests.cs`:

- `TestCanvas` — stub implementation of `ILiveDisplayCanvas`
- `FakeRenderable` — minimal `IRenderable` implementation
- `TestFocusEventDispatcher` — records focus events for assertion
- `PushInitialSnapshot` — helper to trigger `OnNext` with a view
- `CreateView` — helper to build a `ConsoleViewResult` from key arrays

These helpers should be duplicated into (or shared with) the new test class. If they are private in `FocusManagerTests`, duplicate them in `FocusManagerScopesTests`.

#### VDOM Helper for Scoped Views

The new test class needs a helper to build VDOM trees with `data-focus-scope-key` attributes:

```csharp
private static ConsoleViewResult CreateScopedView(
    IReadOnlyList<string> rootKeys,
    Dictionary<string, IReadOnlyList<string>> scopeKeys)
{
    var root = VNode.CreateElement("div");

    // Add root-level focusable elements (no scope)
    foreach (var key in rootKeys)
    {
        var element = VNode.CreateElement("button");
        element.SetKey(key);
        element.SetAttribute("data-focusable", "true");
        element.SetEvent("onclick", NextHandlerId());
        root.AddChild(element);
    }

    // Add scoped containers with their focusable children
    foreach (var (scopeKey, childKeys) in scopeKeys)
    {
        var scopeContainer = VNode.CreateElement("modal");
        scopeContainer.SetAttribute("data-focus-scope-key", scopeKey);

        foreach (var key in childKeys)
        {
            var element = VNode.CreateElement("button");
            element.SetKey(key);
            element.SetAttribute("data-focusable", "true");
            element.SetEvent("onclick", NextHandlerId());
            scopeContainer.AddChild(element);
        }

        root.AddChild(scopeContainer);
    }

    var renderable = new FakeRenderable("scoped");
    return ConsoleViewResult.Create("scoped", root, renderable,
        Array.Empty<IAnimatedConsoleRenderable>());
}
```

#### Instantiation Pattern

All tests in the new class create the `FocusManager` with scopes enabled:

```csharp
var manager = new FocusManager(dispatcher, scopesEnabled: true);
```

or without dispatcher:

```csharp
var manager = new FocusManager(null, scopesEnabled: true);
```

#### Test Scenarios

The following test methods must be implemented:

##### 1. Scopes Enabled — No Scopes Registered (Baseline)

| Test | Description |
|------|-------------|
| `ScopesEnabled_NoScopesRegistered_BehavesLikeDefault` | With `scopesEnabled: true` but no scopes registered and no `data-focus-scope-key` in VDOM, Tab navigation cycles through all elements globally. Validates identical behavior to the disabled path. |

##### 2. Scope Registration and Removal

| Test | Description |
|------|-------------|
| `RegisterFocusScope_AddsScope` | Register a scope, verify it exists (e.g., via `ActiveFocusScopeKey` remaining `null` until activated). |
| `RemoveFocusScope_RemovesScope` | Register then remove a scope. Activating the removed scope should fail or have no effect. |
| `RemoveFocusScope_ActiveScope_PopsStack` | Remove the currently active scope — activation stack should pop and restore the previous scope. |

##### 3. Scope Activation and Deactivation

| Test | Description |
|------|-------------|
| `ActivateFocusScope_FocusesFirstElement` | Activate a scope and verify focus moves to the first element within that scope. |
| `ActivateFocusScopeAfterRender_DefersActivation` | Call `ActivateFocusScopeAfterRender`, verify scope is not active yet. Push a render snapshot, verify scope activates and focuses first element. |
| `DeactivateFocusScope_RestoresPreviousFocus` | Activate a scope (saving root focus at index 2), deactivate it, verify focus returns to root scope at the saved position. |
| `ActivateFocusScope_SetsActiveFocusScopeKey` | After activation, `ActiveFocusScopeKey` should return the scope key. |
| `DeactivateFocusScope_ClearsActiveFocusScopeKey` | After deactivation back to root, `ActiveFocusScopeKey` should be `null`. |

##### 4. Tab Navigation Within Active Scope

| Test | Description |
|------|-------------|
| `FocusNext_WithinActiveScope_CyclesToNextElement` | With scope active containing [Yes, No], Tab from Yes → No. |
| `FocusNext_WithinActiveScope_WrapsAround` | With scope active containing [Yes, No], Tab from No → Yes (wraps within scope). |
| `FocusPrevious_WithinActiveScope_WrapsAround` | Shift+Tab from Yes → No (wraps backward within scope). |
| `FocusNext_DoesNotEscapeScope` | With scope active, Tab never reaches root-level elements. Cycle through entire scope and verify no root keys appear. |

##### 5. Activation Stack

| Test | Description |
|------|-------------|
| `ActivationStack_NestedScopes_InnerScopeActive` | Activate outer scope, then activate inner scope. Tab navigates only within inner scope. |
| `ActivationStack_PopInnerScope_RestoresOuterScope` | After popping inner scope, Tab navigates within outer scope. Focus restored to outer scope's saved position. |
| `ActivationStack_PopAll_RestoresRootScope` | Pop all scopes from stack. Tab navigates globally across all elements. |

##### 6. Focus Constraint

| Test | Description |
|------|-------------|
| `FocusAsync_WithinActiveScope_Succeeds` | `FocusAsync("Yes")` while scope containing "Yes" is active returns `true`. |
| `FocusAsync_OutsideActiveScope_ReturnsFalse` | `FocusAsync("Exit")` while a scope not containing "Exit" is active returns `false`. |

##### 7. Dynamic VDOM Updates

| Test | Description |
|------|-------------|
| `OnNext_ScopeElementRemoved_UpdatesScopeTargets` | Remove one element from active scope's VDOM. After render, scope targets list is updated. Focus moves to remaining element. |
| `OnNext_AllScopeElementsRemoved_AutoPopsStack` | Remove all elements from active scope's VDOM. After render, activation stack auto-pops to previous scope. |
| `OnNext_ScopeElementAdded_UpdatesScopeTargets` | Add a new element to active scope's VDOM. After render, new element appears in scope's target list. |

##### 8. Scope Navigation

| Test | Description |
|------|-------------|
| `ActivateNextFocusScope_CyclesToNextScope` | With scopes A, B registered, activating next from A activates B. |
| `ActivatePreviousFocusScope_CyclesToPreviousScope` | With scopes A, B registered, activating previous from B activates A. |

##### 9. Feature Flag Guard

| Test | Description |
|------|-------------|
| `RegisterFocusScope_WhenDisabled_ThrowsInvalidOperation` | With `scopesEnabled: false`, calling `RegisterFocusScope` throws `InvalidOperationException`. |
| `ActivateFocusScope_WhenDisabled_ThrowsInvalidOperation` | With `scopesEnabled: false`, calling `ActivateFocusScope` throws `InvalidOperationException`. |

##### 10. Edge Cases

| Test | Description |
|------|-------------|
| `ActivateFocusScope_EmptyScope_FocusesNothing` | Activate a scope with no focusable elements. `CurrentFocusKey` should be `null`, `HasFocusables` should be `false` within scope context. |
| `MergedScopes_SameKey_CombinesTargets` | Two VDOM containers with the same `data-focus-scope-key` merge their children. Tab cycles through all merged elements. |
| `NestedScopeKeys_InnerScopeExcludesFromOuter` | A `data-focus-scope-key` inside another creates a separate scope. Inner elements do not appear in the outer scope's target list. |

## Edge Cases

### Scope becomes empty during render
If the active scope's VDOM elements are removed but `RemoveFocusScope` has not been called yet, `UpdateFocusTargets_NoLock` detects an empty scope target list and auto-pops the activation stack.

### Multiple modals at the same level
Two modals with `data-focus-scope-key="modal-a"` and `data-focus-scope-key="modal-b"` register as separate scopes. `ActivateNextFocusScope` / `ActivatePreviousFocusScope` allow jumping between them in registration order.

### Merged scope elements
Two disjoint `<modal data-focus-scope-key="shared">` blocks merge their focusable children into one scope. Tab cycles through all of them.

### Navigation to another page
`ResetState_NoLock` (called during session teardown) clears all scope state. Components should still call `RemoveFocusScope` in `Dispose` for clean lifecycle, but the reset acts as a safety net.

### `FocusAsync(key)` for an element outside the active scope
Returns `false` — the element is not reachable while a scope is active. To reach it, the caller must first deactivate or switch scopes.

### Nested scopes
A `data-focus-scope-key` inside another `data-focus-scope-key` creates a separate scope. The inner scope's elements belong only to the inner scope, not the outer one. Activating the inner scope pushes it onto the stack above the outer scope.

## Implementation Analysis

> Analysis performed against branch `tasey/feat/focus-after-render/focus-scopes`.
> All 33 scope tests pass on net8.0 (xUnit v3): total: 33 | failed: 0 | succeeded: 33 | duration: 298ms.

### Fully Implemented

#### Public API — All 7 methods + 1 property

| Design Spec | Status |
|---|---|
| `ActiveFocusScopeKey` property | ✅ |
| `RegisterFocusScope(string)` | ✅ |
| `RemoveFocusScope(string)` | ✅ |
| `ActivateFocusScope(string, CancellationToken)` | ✅ |
| `ActivateFocusScopeAfterRender(string)` | ✅ |
| `DeactivateFocusScope(CancellationToken)` | ✅ |
| `ActivateNextFocusScope(CancellationToken)` | ✅ |
| `ActivatePreviousFocusScope(CancellationToken)` | ✅ |

#### Internal State — All fields present

| Design Spec | Location |
|---|---|
| `_focusScopeTargets : Dictionary<string, List<FocusTarget>>` | FocusManager.cs line 32 |
| `_registeredScopes : List<string>` | FocusManager.cs line 33 |
| `_activationStack : Stack<ScopeActivation>` | FocusManager.cs line 35 |
| `ScopeActivation(string? ScopeKey, int FocusIndex)` record | FocusManager.cs line 1140 |

#### Internal Changes — All methods modified as specified

- `CollectRecursive` → `CollectRecursiveWithScopes` with `currentScope` parameter
- `CollectTargets` → `CollectTargetsWithScopes` returns root + scope dictionary
- `TryMoveFocus` resolves active target list from scope stack
- `UpdateFocusTargets_NoLock` rebuilds scope targets, handles empty-scope auto-pop
- `OnNext` handles `_pendingActivateScope`
- `ResetState_NoLock` clears all scope state

#### Feature Flag / DI Wiring

- `ConsoleAppOptions.EnableFocusScopes` defaults to `false`
- `AddRazorConsoleServices()` resolves `IOptions<ConsoleAppOptions>` and passes `EnableFocusScopes` to `FocusManager` constructor
- `ThrowIfScopesDisabled()` guard on all scope methods

#### Test Coverage — All 10 design categories covered (28 spec + 5 extras)

| # | Category | Required | Implemented |
|---|---|---|---|
| 1 | Baseline (no scopes registered) | 1 | 1 |
| 2 | Registration/Removal | 3 | 3 |
| 3 | Activation/Deactivation | 5 | 5 |
| 4 | Tab Navigation | 4 | 4 |
| 5 | Activation Stack | 3 | 3 |
| 6 | Focus Constraint | 2 | 2 |
| 7 | Dynamic VDOM Updates | 3 | 3 |
| 8 | Scope Navigation | 2 | 2 |
| 9 | Feature Flag Guard | 2 | 2 |
| 10 | Edge Cases | 3 | 3 |
| **Total** | | **28** | **33** |

Extra tests beyond the spec: `RegisterFocusScope_DuplicateKey_IncrementsRefCount`, `RemoveFocusScope_WithHighRefCount_RequiresMatchingRemoves`, `ForceRemoveFocusScope_RemovesRegardlessOfRefCount`, `RemoveFocusScope_UnknownKey_DoesNotThrow`, `ForceRemoveFocusScope_UnknownKey_DoesNotThrow`.

### Deviations From Design

#### 1. `ModalWindow` — Optional vs. Always-On scope

The design specifies that every `ModalWindow` auto-registers a scope (using a GUID when no key is provided). The implementation only registers a scope when the consumer explicitly provides a `FocusScopeKey` parameter. This means existing consumers that do not pass `FocusScopeKey` will **not** get focus trapping — they behave exactly as before.

The design states *"Consumer code (Menu.razor) requires no changes"*, implying auto-registration. The implementation requires consumers to opt in.

**Severity**: Medium — intentional backward-compatibility choice, but conflicts with the design's stated consumer experience.

#### 2. `ModalWindow` renders conditionally different markup

The design always renders `<modal data-focus-scope-key="...">` when `IsOpened`. The implementation renders two different element trees: one with the attribute (when `_hasScope` is true) and one without. This avoids placing an unused attribute in the VDOM.

**Severity**: Low — cleaner output, no functional impact.

#### 3. `ForceRemoveFocusScope` — Extra method not in design API table

The Public API table lists 7 methods. `ForceRemoveFocusScope(string scopeKey)` is not listed but is implemented and tested. It removes a scope regardless of reference count.

**Severity**: Low — additive enhancement.

#### 4. `_scopeRefCounts` — Extra internal state not in design

The design's Internal State section lists three fields. The implementation adds `_scopeRefCounts : Dictionary<string, int>` for reference counting duplicate registrations. This supports the scenario where multiple components register the same scope key.

**Severity**: Low — additive improvement.

### Gaps / Potential Issues

#### 1. No example application demonstrating the feature

No example or sample application in the codebase enables `EnableFocusScopes = true` and demonstrates `ModalWindow` with `FocusScopeKey`. This makes it harder for consumers to understand how to adopt the feature.

**Severity**: Medium.

#### 2. `FocusAfterRender(key)` scope constraint not explicitly tested

The design states *"`FocusAfterRender(key)` — Searches within the active scope only."* The `OnNext` method correctly uses `activeTargets` (scope-aware via `GetActiveTargets_NoLock()`), but there is no dedicated test verifying that `FocusAfterRender` targeting an element outside the active scope is rejected.

**Severity**: Medium — behavioral contract stated in the design but not directly verified by tests.

#### 3. `DeactivateFocusScope` is fire-and-forget in `ModalWindow`

Both the design and implementation use `_ = FocusManager.DeactivateFocusScope()`. Since `DeactivateFocusScope` is async and returns a `Task`, discarding it means any exception during focus restoration would be swallowed.

**Severity**: Low — consistent with design, but a potential silent-failure concern.

#### 4. `ActivateFocusScope` silently ignores unregistered scope keys

`ActivateFocusScope` checks `_registeredScopes.Contains(scopeKey)` and returns early if unregistered. A consumer calling `ActivateFocusScope("nonexistent")` gets no feedback (no exception, no return value).

**Severity**: Low — defensive coding, fine in practice.

#### 5. `_pendingActivateScope` set outside lock

`_pendingActivateScope` is written outside `lock (_sync)` in `ActivateFocusScopeAfterRender` but read inside the lock in `OnNext`. The current single-threaded render cycle prevents races, but this violates the locking discipline used elsewhere in the class.

**Severity**: Low in practice, worth noting for correctness.

### Summary

| Category | Count | Details |
|---|---|---|
| ✅ Fully Implemented | 28/28 spec tests + all API + all internal changes | All pass |
| 🔶 Intentional Deviations | 4 | ModalWindow opt-in scope, extra `ForceRemoveFocusScope`, ref-counting, conditional markup |
| 🔴 Gaps | 5 | No example app, `FocusAfterRender` untested for scope constraint, fire-and-forget deactivation, silent activation of unregistered scope, locking of `_pendingActivateScope` |

The core `FocusManager` scopes feature is **fully implemented and well-tested**. The main deviation is in `ModalWindow` which takes an opt-in approach (require `FocusScopeKey` parameter) rather than the design's auto-registration via GUID. The gaps are minor — the most actionable ones are adding a test for `FocusAfterRender` scope constraint and creating an example app.
