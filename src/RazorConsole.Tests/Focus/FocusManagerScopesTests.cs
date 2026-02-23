// Copyright (c) RazorConsole. All rights reserved.

using RazorConsole.Core.Controllers;
using RazorConsole.Core.Focus;
using RazorConsole.Core.Rendering;
using RazorConsole.Core.Rendering.ComponentMarkup;
using RazorConsole.Core.Vdom;
using Spectre.Console.Rendering;

namespace RazorConsole.Tests.Focus;

public sealed class FocusManagerScopesTests
{
    private static ulong _handlerId;

    private static ulong NextHandlerId() => ++_handlerId;

    // --- 1. Scopes Enabled — No Scopes Registered (Baseline) ---

    [Fact]
    public async Task ScopesEnabled_NoScopesRegistered_BehavesLikeDefault()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var keys = new[] { "first", "second", "third" };
        var initial = CreateView(keys);

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.CurrentFocusKey.ShouldBe("first");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("second");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("third");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("first"); // wraps
    }

    // --- 2. Scope Registration and Removal ---

    [Fact]
    public async Task RegisterFocusScope_AddsScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        manager.RegisterFocusScope("my-scope");

        // ActiveFocusScopeKey should still be null — scope is registered but not activated
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    [Fact]
    public async Task RemoveFocusScope_RemovesScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["scopeA"] = new[] { "a1", "a2" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("scopeA");
        await manager.ActivateFocusScope("scopeA", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scopeA");

        manager.RemoveFocusScope("scopeA");
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    [Fact]
    public async Task RemoveFocusScope_ActiveScope_PopsStack()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["outer"] = new[] { "o1" },
            ["inner"] = new[] { "i1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("outer");
        manager.RegisterFocusScope("inner");

        await manager.ActivateFocusScope("outer", session.Token);
        await manager.ActivateFocusScope("inner", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("inner");

        manager.RemoveFocusScope("inner");
        manager.ActiveFocusScopeKey.ShouldBe("outer");
    }

    // --- 2b. Scope Ref-Counting ---

    [Fact]
    public async Task RegisterFocusScope_DuplicateKey_IncrementsRefCount()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["shared"] = new[] { "s1", "s2" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        // Two modals register the same scope
        manager.RegisterFocusScope("shared");
        manager.RegisterFocusScope("shared");

        await manager.ActivateFocusScope("shared", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("shared");

        // First remove just decrements — scope stays
        manager.RemoveFocusScope("shared");
        manager.ActiveFocusScopeKey.ShouldBe("shared");
        manager.CurrentFocusKey.ShouldBe("s1");

        // Second remove fully removes the scope
        manager.RemoveFocusScope("shared");
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    [Fact]
    public async Task RemoveFocusScope_WithHighRefCount_RequiresMatchingRemoves()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["shared"] = new[] { "s1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        // Three modals register the same scope
        manager.RegisterFocusScope("shared");
        manager.RegisterFocusScope("shared");
        manager.RegisterFocusScope("shared");

        await manager.ActivateFocusScope("shared", session.Token);

        // Remove two — still one ref left, scope stays
        manager.RemoveFocusScope("shared");
        manager.RemoveFocusScope("shared");
        manager.ActiveFocusScopeKey.ShouldBe("shared");

        // Third remove — scope fully removed
        manager.RemoveFocusScope("shared");
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    [Fact]
    public async Task ForceRemoveFocusScope_RemovesRegardlessOfRefCount()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["shared"] = new[] { "s1", "s2" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        // Three modals register the same scope
        manager.RegisterFocusScope("shared");
        manager.RegisterFocusScope("shared");
        manager.RegisterFocusScope("shared");

        await manager.ActivateFocusScope("shared", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("shared");

        // Force-remove ignores ref count
        manager.ForceRemoveFocusScope("shared");
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    [Fact]
    public void RemoveFocusScope_UnknownKey_DoesNotThrow()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        // Should be a no-op, not throw
        manager.RemoveFocusScope("nonexistent");
    }

    [Fact]
    public void ForceRemoveFocusScope_UnknownKey_DoesNotThrow()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        // Should be a no-op, not throw
        manager.ForceRemoveFocusScope("nonexistent");
    }

    // --- 3. Scope Activation and Deactivation ---

    [Fact]
    public async Task ActivateFocusScope_FocusesFirstElement()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1", "root2" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.CurrentFocusKey.ShouldBe("root1");

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);

        manager.CurrentFocusKey.ShouldBe("yes");
        manager.ActiveFocusScopeKey.ShouldBe("modal");
    }

    [Fact]
    public async Task ActivateFocusScopeAfterRender_DefersActivation()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateView(new[] { "root1", "root2" });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("deferred");
        manager.ActivateFocusScopeAfterRender("deferred");

        // Scope should not be active yet
        manager.CurrentFocusKey.ShouldBe("root1");

        // Now push a render with scope elements — scope should activate
        var updated = CreateScopedView(new[] { "root1", "root2" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["deferred"] = new[] { "d1", "d2" }
        });
        PushSnapshot(manager, updated);

        manager.ActiveFocusScopeKey.ShouldBe("deferred");
        manager.CurrentFocusKey.ShouldBe("d1");
    }

    [Fact]
    public async Task DeactivateFocusScope_RestoresPreviousFocus()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1", "root2", "root3" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        // Move focus to root3 (index 2)
        await manager.FocusNextAsync(session.Token);
        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("root3");

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);
        manager.CurrentFocusKey.ShouldBe("yes");

        await manager.DeactivateFocusScope(session.Token);
        manager.ActiveFocusScopeKey.ShouldBeNull();
        manager.CurrentFocusKey.ShouldBe("root3");
    }

    [Fact]
    public async Task ActivateFocusScope_SetsActiveFocusScopeKey()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["my-scope"] = new[] { "s1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.ActiveFocusScopeKey.ShouldBeNull();
        manager.RegisterFocusScope("my-scope");
        await manager.ActivateFocusScope("my-scope", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("my-scope");
    }

    [Fact]
    public async Task DeactivateFocusScope_ClearsActiveFocusScopeKey()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["scope1"] = new[] { "s1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("scope1");
        await manager.ActivateFocusScope("scope1", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scope1");

        await manager.DeactivateFocusScope(session.Token);
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    // --- 4. Tab Navigation Within Active Scope ---

    [Fact]
    public async Task FocusNext_WithinActiveScope_CyclesToNextElement()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);
        manager.CurrentFocusKey.ShouldBe("yes");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("no");
    }

    [Fact]
    public async Task FocusNext_WithinActiveScope_WrapsAround()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);

        await manager.FocusNextAsync(session.Token); // yes -> no
        await manager.FocusNextAsync(session.Token); // no -> yes (wraps)
        manager.CurrentFocusKey.ShouldBe("yes");
    }

    [Fact]
    public async Task FocusPrevious_WithinActiveScope_WrapsAround()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);
        manager.CurrentFocusKey.ShouldBe("yes");

        await manager.FocusPreviousAsync(session.Token); // yes -> no (wraps backward)
        manager.CurrentFocusKey.ShouldBe("no");
    }

    [Fact]
    public async Task FocusNext_DoesNotEscapeScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1", "root2", "root3" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);

        var visitedKeys = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            visitedKeys.Add(manager.CurrentFocusKey!);
            await manager.FocusNextAsync(session.Token);
        }

        visitedKeys.ShouldAllBe(k => k == "yes" || k == "no");
    }

    // --- 5. Activation Stack ---

    [Fact]
    public async Task ActivationStack_NestedScopes_InnerScopeActive()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["outer"] = new[] { "o1", "o2" },
            ["inner"] = new[] { "i1", "i2" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("outer");
        manager.RegisterFocusScope("inner");

        await manager.ActivateFocusScope("outer", session.Token);
        await manager.ActivateFocusScope("inner", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("inner");
        manager.CurrentFocusKey.ShouldBe("i1");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("i2");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("i1"); // wraps within inner
    }

    [Fact]
    public async Task ActivationStack_PopInnerScope_RestoresOuterScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["outer"] = new[] { "o1", "o2" },
            ["inner"] = new[] { "i1", "i2" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("outer");
        manager.RegisterFocusScope("inner");

        await manager.ActivateFocusScope("outer", session.Token);
        await manager.FocusNextAsync(session.Token); // o1 -> o2
        manager.CurrentFocusKey.ShouldBe("o2");

        await manager.ActivateFocusScope("inner", session.Token);
        manager.CurrentFocusKey.ShouldBe("i1");

        await manager.DeactivateFocusScope(session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("outer");
        manager.CurrentFocusKey.ShouldBe("o2"); // restored to saved position
    }

    [Fact]
    public async Task ActivationStack_PopAll_RestoresRootScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1", "root2" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["scope1"] = new[] { "s1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("scope1");
        await manager.ActivateFocusScope("scope1", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scope1");

        await manager.DeactivateFocusScope(session.Token);
        manager.ActiveFocusScopeKey.ShouldBeNull();

        // Should navigate root elements
        await manager.FocusNextAsync(session.Token);
        var key = manager.CurrentFocusKey;
        (key == "root1" || key == "root2").ShouldBeTrue();
    }

    // --- 6. Focus Constraint ---

    [Fact]
    public async Task FocusAsync_WithinActiveScope_Succeeds()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);

        var result = await manager.FocusAsync("no", session.Token);
        result.ShouldBeTrue();
        manager.CurrentFocusKey.ShouldBe("no");
    }

    [Fact]
    public async Task FocusAsync_OutsideActiveScope_ReturnsFalse()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);

        var result = await manager.FocusAsync("root1", session.Token);
        result.ShouldBeFalse();
        manager.CurrentFocusKey.ShouldBe("yes"); // stays in scope
    }

    // --- 7. Dynamic VDOM Updates ---

    [Fact]
    public async Task OnNext_ScopeElementRemoved_UpdatesScopeTargets()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no", "cancel" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);
        manager.CurrentFocusKey.ShouldBe("yes");

        // Remove "yes" from the scope
        var updated = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "no", "cancel" }
        });
        PushSnapshot(manager, updated);

        // Focus should move to remaining element
        (manager.CurrentFocusKey == "no" || manager.CurrentFocusKey == "cancel").ShouldBeTrue();
    }

    [Fact]
    public async Task OnNext_AllScopeElementsRemoved_AutoPopsStack()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1", "root2" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("modal");

        // Remove all scope elements
        var updated = CreateScopedView(new[] { "root1", "root2" }, new Dictionary<string, IReadOnlyList<string>>());
        PushSnapshot(manager, updated);

        // Scope should auto-pop
        manager.ActiveFocusScopeKey.ShouldBeNull();
    }

    [Fact]
    public async Task OnNext_ScopeElementAdded_UpdatesScopeTargets()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("modal");
        await manager.ActivateFocusScope("modal", session.Token);
        manager.CurrentFocusKey.ShouldBe("yes");

        // Add a new element to the scope
        var updated = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["modal"] = new[] { "yes", "no" }
        });
        PushSnapshot(manager, updated);

        manager.CurrentFocusKey.ShouldBe("yes");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("no"); // new element is reachable
    }

    // --- 8. Scope Navigation ---

    [Fact]
    public async Task ActivateNextFocusScope_CyclesToNextScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["scopeA"] = new[] { "a1" },
            ["scopeB"] = new[] { "b1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("scopeA");
        manager.RegisterFocusScope("scopeB");

        await manager.ActivateFocusScope("scopeA", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scopeA");
        manager.CurrentFocusKey.ShouldBe("a1");

        await manager.ActivateNextFocusScope(session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scopeB");
        manager.CurrentFocusKey.ShouldBe("b1");
    }

    [Fact]
    public async Task ActivatePreviousFocusScope_CyclesToPreviousScope()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>
        {
            ["scopeA"] = new[] { "a1" },
            ["scopeB"] = new[] { "b1" }
        });

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("scopeA");
        manager.RegisterFocusScope("scopeB");

        await manager.ActivateFocusScope("scopeB", session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scopeB");

        await manager.ActivatePreviousFocusScope(session.Token);
        manager.ActiveFocusScopeKey.ShouldBe("scopeA");
        manager.CurrentFocusKey.ShouldBe("a1");
    }

    // --- 9. Feature Flag Guard ---

    [Fact]
    public void RegisterFocusScope_WhenDisabled_ThrowsInvalidOperation()
    {
        var manager = new FocusManager(); // scopesEnabled defaults to false
        Should.Throw<InvalidOperationException>(() => manager.RegisterFocusScope("scope1"));
    }

    [Fact]
    public async Task ActivateFocusScope_WhenDisabled_ThrowsInvalidOperation()
    {
        var manager = new FocusManager(); // scopesEnabled defaults to false
        await Should.ThrowAsync<InvalidOperationException>(
            () => manager.ActivateFocusScope("scope1", CancellationToken.None));
    }

    // --- 10. Edge Cases ---

    [Fact]
    public async Task ActivateFocusScope_EmptyScope_FocusesNothing()
    {
        var manager = new FocusManager(null, scopesEnabled: true);
        // Create a view with root elements but no scoped elements for "empty-scope"
        var initial = CreateScopedView(new[] { "root1" }, new Dictionary<string, IReadOnlyList<string>>());

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), initial, new VdomDiffService());
        using var session = manager.BeginSession(context, initial, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, initial);

        manager.RegisterFocusScope("empty-scope");
        await manager.ActivateFocusScope("empty-scope", session.Token);

        manager.ActiveFocusScopeKey.ShouldBe("empty-scope");
        manager.CurrentFocusKey.ShouldBeNull();
    }

    [Fact]
    public async Task MergedScopes_SameKey_CombinesTargets()
    {
        var manager = new FocusManager(null, scopesEnabled: true);

        // Build a view where two containers share the same scope key
        var root = VNode.CreateElement("div");

        var container1 = VNode.CreateElement("div");
        container1.SetAttribute("data-focus-scope-key", "shared");
        var m1 = VNode.CreateElement("button");
        m1.SetKey("m1");
        m1.SetAttribute("data-focusable", "true");
        m1.SetEvent("onclick", NextHandlerId());
        m1.AddChild(VNode.CreateText("m1"));
        container1.AddChild(m1);

        var container2 = VNode.CreateElement("div");
        container2.SetAttribute("data-focus-scope-key", "shared");
        var m2 = VNode.CreateElement("button");
        m2.SetKey("m2");
        m2.SetAttribute("data-focusable", "true");
        m2.SetEvent("onclick", NextHandlerId());
        m2.AddChild(VNode.CreateText("m2"));
        container2.AddChild(m2);

        root.AddChild(container1);
        root.AddChild(container2);

        var view = ConsoleViewResult.Create("merged", root, new FakeRenderable("merged"), Array.Empty<IAnimatedConsoleRenderable>());

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), view, new VdomDiffService());
        using var session = manager.BeginSession(context, view, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, view);

        manager.RegisterFocusScope("shared");
        await manager.ActivateFocusScope("shared", session.Token);
        manager.CurrentFocusKey.ShouldBe("m1");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("m2");

        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("m1"); // wraps
    }

    [Fact]
    public async Task NestedScopeKeys_InnerScopeExcludesFromOuter()
    {
        var manager = new FocusManager(null, scopesEnabled: true);

        // Build: outer scope has o1, inner scope (nested in outer) has i1
        var root = VNode.CreateElement("div");

        var outerContainer = VNode.CreateElement("div");
        outerContainer.SetAttribute("data-focus-scope-key", "outer");

        var o1 = VNode.CreateElement("button");
        o1.SetKey("o1");
        o1.SetAttribute("data-focusable", "true");
        o1.SetEvent("onclick", NextHandlerId());
        o1.AddChild(VNode.CreateText("o1"));
        outerContainer.AddChild(o1);

        var innerContainer = VNode.CreateElement("div");
        innerContainer.SetAttribute("data-focus-scope-key", "inner");
        var i1 = VNode.CreateElement("button");
        i1.SetKey("i1");
        i1.SetAttribute("data-focusable", "true");
        i1.SetEvent("onclick", NextHandlerId());
        i1.AddChild(VNode.CreateText("i1"));
        innerContainer.AddChild(i1);
        outerContainer.AddChild(innerContainer);

        root.AddChild(outerContainer);

        var view = ConsoleViewResult.Create("nested", root, new FakeRenderable("nested"), Array.Empty<IAnimatedConsoleRenderable>());

        using var context = ConsoleLiveDisplayContext.CreateForTesting(new TestCanvas(), view, new VdomDiffService());
        using var session = manager.BeginSession(context, view, CancellationToken.None);
        await session.InitializationTask;
        PushSnapshot(manager, view);

        manager.RegisterFocusScope("outer");
        manager.RegisterFocusScope("inner");

        // Activate outer — inner element should NOT be in outer's targets
        await manager.ActivateFocusScope("outer", session.Token);
        manager.CurrentFocusKey.ShouldBe("o1");

        // Tab should stay on o1 (only element in outer scope)
        await manager.FocusNextAsync(session.Token);
        manager.CurrentFocusKey.ShouldBe("o1");
    }

    // --- Helper Methods ---

    private static void PushSnapshot(FocusManager manager, ConsoleViewResult view)
    {
        if (view.VdomRoot is null)
        {
            return;
        }

        var snapshot = new ConsoleRenderer.RenderSnapshot(view.VdomRoot, view.Renderable, view.AnimatedRenderables);
        ((IObserver<ConsoleRenderer.RenderSnapshot>)manager).OnNext(snapshot);
    }

    private static ConsoleViewResult CreateView(IReadOnlyList<string> keys)
    {
        var root = VNode.CreateElement("div");
        foreach (var key in keys)
        {
            var element = VNode.CreateElement("button");
            element.SetKey(key);
            element.SetAttribute("data-focusable", "true");
            element.SetEvent("onclick", NextHandlerId());
            element.AddChild(VNode.CreateText(key));
            root.AddChild(element);
        }

        return ConsoleViewResult.Create("view", root, new FakeRenderable("view"), Array.Empty<IAnimatedConsoleRenderable>());
    }

    private static ConsoleViewResult CreateScopedView(
        IReadOnlyList<string> rootKeys,
        Dictionary<string, IReadOnlyList<string>> scopeKeys)
    {
        var root = VNode.CreateElement("div");

        // Add root-level focusable elements
        foreach (var key in rootKeys)
        {
            var element = VNode.CreateElement("button");
            element.SetKey(key);
            element.SetAttribute("data-focusable", "true");
            element.SetEvent("onclick", NextHandlerId());
            element.AddChild(VNode.CreateText(key));
            root.AddChild(element);
        }

        // Add scoped containers
        foreach (var (scopeKey, elementKeys) in scopeKeys)
        {
            var container = VNode.CreateElement("div");
            container.SetAttribute("data-focus-scope-key", scopeKey);

            foreach (var key in elementKeys)
            {
                var element = VNode.CreateElement("button");
                element.SetKey(key);
                element.SetAttribute("data-focusable", "true");
                element.SetEvent("onclick", NextHandlerId());
                element.AddChild(VNode.CreateText(key));
                container.AddChild(element);
            }

            root.AddChild(container);
        }

        return ConsoleViewResult.Create("scoped-view", root, new FakeRenderable("scoped-view"), Array.Empty<IAnimatedConsoleRenderable>());
    }

    private sealed class TestCanvas : ConsoleLiveDisplayContext.ILiveDisplayCanvas
    {
        public void UpdateTarget(IRenderable? renderable) { }
        public bool TryReplaceNode(IReadOnlyList<int> path, IRenderable renderable) => false;
        public bool TryUpdateText(IReadOnlyList<int> path, string? text) => false;
        public bool TryUpdateAttributes(IReadOnlyList<int> path, IReadOnlyDictionary<string, string?> attributes) => false;
        public void Refresh() { Refreshed?.Invoke(); }
        public event Action? Refreshed;
    }

    private sealed class FakeRenderable : IRenderable
    {
        private readonly string _content;
        public FakeRenderable(string content) => _content = content;
        public Measurement Measure(RenderOptions options, int maxWidth) => new(0, maxWidth);
        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth) => new[] { new Segment(_content) };
    }
}