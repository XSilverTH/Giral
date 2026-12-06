# Giral implementation status

A feature is complete only when its public API runs in a consumer and its relevant checks pass. The Linux x64 development stack is .NET 10, Gir.Core 0.8.1, GTK 4.24.2, Libadwaita 1.10.0, GLib 2.90.2, and Blueprint 0.22.2. These versions do not imply compatibility with other configurations.

## Ownership and build decisions

- Gio owns the process and main loop. The managed host owns its hold, its DI scopes, its dispatcher and the logical window lifetime. Request managed shutdown instead of calling native `Quit()`; the native call bypasses holds. GLib 2.80 introduced `ApplicationCommandLine.Done()`, needed by the confirmed Gir.Core 0.8.1 forwarding path.
- Keep Libadwaita in a separate integration assembly. Native GTK widgets are the UI surface. A DI-created managed view is a controller, not a GType subclass; a hosted window already owns GTK close/destroy, and DI disposes the controller.
- The UI thread owns GTK and iterates the global-default GLib context. An idle source provides managed dispatch; `g_main_context_invoke()` can otherwise invoke synchronously. Admission for new work is distinct from continuations during teardown.
- Gir.Core shares wrapper identities. Remove/destroy through the GTK owner, not by disposing every wrapper. Its signal cache can retain disconnected delegates; generated relays need independently clearable targets. Binding and activation are replaceable lifetimes, not aliases for mapping, visibility, or parenting.
- Use the official Blueprint compiler and one final C# compilation per project. MSBuild owns native processes and artifacts; Roslyn generators are peers. Early semantic reading of declarations and references must not depend on the final assembly or another generator's same-compilation output. Treat the declaration-to-typelib path as an early verification risk. Tooling typelibs are not native runtime libraries.
- Use an explicitly identified assembly for resources, including templates. Gir.Core 0.8.1's stock template loader using `Assembly.GetCallingAssembly()` was reported to fail under NativeAOT. Keep Gir.Core private and ABI-sensitive hooks behind a single compatibility boundary.
- Use native list virtualization. Start with `Gio.ListStore` and `Gtk.SignalListItemFactory`; native rows represent occurrences, not just CLR references. Consider a custom `GListModel` only when measurements justify its extra ownership and ABI surface.
- Prior projects and all seven experiments are read-only evidence, not code dependencies. SilverScreen demonstrates demand for framework-owned view wiring, navigation and presentation, not the application architecture to reproduce.
- The Blueprint build and view generator consume separate XML outputs: GtkBuilder loads the compiled markup from an assembly GResource; Roslyn reads the equivalent XML plus source/resource identity. IDs assigned to anonymous top-level objects are internal. Views remain DI-owned controllers, separate from future native subclass and composite template support.

## Delivery checklist

Each line names a deliverable surface; unmarked work is not claimed. The gallery is the consumer throughout. Add targeted build, diagnostics, native ownership and NativeAOT checks with the relevant increment.

`tests/hosting-smoke.sh` exercises real GTK/Adwaita windows, local and remote command status, repeat activation, independent window scopes, async disposal, UI-thread dispatch from a worker, queued cancellation, and awaited exceptions. The Gallery is run both managed and Linux x64 NativeAOT. Desktop portal file access is not part of this test.

`tests/blueprint-smoke.sh` verifies the compiler and generator diagnostics, builds in a path containing spaces, stable incremental outputs, added/renamed/removed inputs, cached design-time metadata, and source asset preservation through clean. Both sample apps load their own compiled Blueprint GResources. The Gallery smoke also checks the typed label updated in `OnInitialized`.

The Gallery signal smoke covers native button activation, ordinary and after-handler ordering, typed sender and connect-object identity (both swapped and non-swapped), a scoped async handler, detailed property notifications, and the synchronous close result. The same smoke checks independent child cancellation, parent gating, early release collectibility, and task draining. Native templates and computed-expression CScope callbacks are not implemented.

The Gallery builds a strict typelib from ordinary CLR declarations and exercises native entry-to-model-to-label binding, a separate formatted managed binding, and replacement of the model under the same native window. Managed binding smoke covers all four synchronous modes, explicit write-back, conversion, null fallback, validation, nested replacement, combined values, worker delivery, and disposed callbacks. The tooling typelib is not a runtime introspection library. Nested native projections, cross-project typedef exports, async binding values and typed GTK selection adapters remain open.

The Gallery's async preview uses the latest source value and releases superseded results. Smoke checks cover latest-wins, exclusive, sequential, concurrent, owner cancellation and drain, GLib timers/idle, debounce/throttle, Gio enabled and typed state changes, and GTK shortcut remapping. The host retires its controller on the GTK context before invoking Microsoft DI's async scope disposal, whose later service callbacks are not guaranteed UI-affine.

- [x] Repository and Gallery: centrally versioned .NET 10 solution, GTK and optional Adwaita builder startup, Adw gallery and separate GTK-only example.
- [ ] Application lifecycle: metadata/ID, initialization, resources, GTypes, CSS/icons, single instance, forwarded commands and statuses, repeated activation, multiple independently scoped windows, async startup/shutdown, exception reporting, native escape hatch.
- [ ] Build pipeline: discovery and overrides, early C# contract extraction, GType declarations, matching GIR/typelibs, official Blueprint compilation, generator inputs, resources and assets, parallel peer generators, and project-reference metadata.
- [ ] Build changes: clean, incremental, add/remove/rename, paths with spaces, parallel projects, configurations and RIDs, design-time build, multiple resource assemblies, package consumption.
- [ ] Views: generated typed root, PascalCase widget and auxiliary members, DI and ViewModels, registration, post-wiring initialization, declared bindings/signals, child ownership.
- [ ] Signals: parameterless, typed sender/payload, synchronous result, detail, ordering/after, multiple handlers, connect object/swapped, async void-signal adaptation, ABI diagnostics, clearable relays, native CScope for templates and computed expressions.
- [ ] Lifetime: app/window/feature/view, independent binding and activation, explicit detach/reparent/release, callback gates, subscriptions, native leases, commands, tasks, scheduling and DI cleanup.
- [ ] Threading: UI access checks, posting, awaiting, cancellation, error propagation, shutdown admission/drain, coalesced state and lossless event delivery.
- [ ] Native interop: GType/property/signal registration, GValue and native instance state, callback dispatch, template initialization, native/managed construction and disposal, wrapper identity, floating-reference normalization and exceptions.
- [ ] Native projection: ordinary CLR/Toolkit ViewModels, typed name and property generation, conversions, replacement, nested/immutable state, stale rejection, UI notification, diagnostics.
- [ ] Managed binding: one-way, two-way, one-time, write-back, typed paths, conversion, formatting, multi-value, null/fallback, validation, selection, triggers, custom targets, reentrancy, async values.
- [ ] Composition: native templates and typed children, custom properties/signals/bindings, cross-assembly instances and inheritance, declarative DI-created managed children, lazy/nested contexts, ownership transfer.
- [ ] Scoped operations: latest/exclusive/sequential/concurrent, debouncing/throttling, cancellation and stale results, result ownership and UI delivery; delayed/repeating/idle/frame work.
- [ ] Actions: app/window/view/component/item scopes, ICommand and async policies, enabled/state/parameters/cancellation, static/dynamic menus, scoped/remappable shortcuts and editing-safe behavior.
- [ ] Collections: observable and immutable sources, replacement, all deltas, batched keyed reconciliation, duplicate identities, selection/position, filtering/sorting, setup/bind/unbind/teardown, recycled async work and commands, pagination, scroll preservation, reordering.
- [ ] Collection surfaces: GTK ListView, GridView, ColumnView, Box, ListBox and Adwaita PreferencesGroup.
- [ ] Contextual DI: explicit/generated activation, inherited window/feature context, lazy feature and shared state, independent window scopes.
- [ ] Navigation: typed parameters/results, GTK Stack, Adwaita NavigationView/ViewStack/TabView and modal flows; nested hosts, native back/history, recreate/retain/cache and independent state, guards/cancellation/restoration, optional scroll/focus/selection.
- [ ] Desktop: dialogs/results, file/folder pickers, toast, clipboard, URI, appearance, window state, metadata/resources/CSS/icons/localization and scoped presentation/logging/errors.
- [ ] Developer experience: source diagnostics, typed design-time IntelliSense, project/item templates, Blueprint metadata and navigation, binding/lifetime/interop inspection, CSS and compatible UI reload.
- [ ] Gallery scenarios: base binding, forms/validation, immutable and nested models, native/managed composition, DI, actions/menus, thousands of virtualized items, reconciliation, async/recycling/pagination, navigation/state, desktop services, multiple windows, contextual state, frequent updates, timers/shortcuts and shutdown.
- [ ] Release checks: valid and invalid generators, real GTK integration, managed/native collectibility, subscription counts, stale work, cancellation, repetition and thread affinity, clean/incremental builds, executed NativeAOT and fresh NuGet consumer.
