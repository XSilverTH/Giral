# How Giral creates and retires a view

A managed view is a C# controller. Its `Root` is a native widget. This distinction explains why the controller can take constructor dependencies, why GTK can display the widget without knowing the controller type, and why removing a widget and stopping managed work are different operations.

## From Blueprint to a live object

Suppose `MainWindow.blp` contains a label named `status_label`. Two consumers need to know about that label:

1. **The C# compiler** needs a typed `StatusLabel` member. During the build, Giral runs the official Blueprint compiler and prepares XML metadata with the extension `.giralbp`. The source generator matches that metadata to the partial `[View]` class, selects the root, resolves widget types and generates accessors and wiring. The separate extension keeps unrelated XML generators from consuming the metadata.
2. **GTK** needs the actual widget tree. The build packages the runtime `.ui` and application assets in a GResource. At runtime Giral registers the resource, loads the UI through GtkBuilder and resolves the objects by ID. The generated member refers to the label in that tree. Reading it doesn't construct another label.

A compiler error about a missing member and a GtkBuilder error about an unknown native type therefore call for different fixes. For the first, check the view/file match and the object ID. For the second, check that the native library and type are available when GTK loads the resource. See [Build and tooling](build.md).

## Choose the boundary GTK needs

| What needs to use the UI? | Representation | What GTK sees |
| --- | --- | --- |
| Application code that opens a window | Managed `Window<TRoot>` | A native window associated with the application |
| A C# controller, page or item template | Managed `View<TRoot>` or `View<TRoot, TViewModel>` | The root widget |
| Another Blueprint file that embeds a managed view | Composable `[View]` | A generated native host for the controller |
| Native code that needs a widget type with its own properties or signals | `[Component]` with `[GObject.Subclass<…>]` | A registered GType with a composite template |

Use a [managed view](views.md) unless the native type itself is part of your contract. A component's GObject construction path isn't a substitute for a dependency-injection scope.

## Who owns what?

Gio runs the application loop and handles activation. `RunningApplication` coordinates the managed host, dispatcher, services and windows. Each managed window has a separate service scope. Two windows can share a singleton cache while using independent scoped editors. A child view doesn't imply a new window scope.

A service scope determines **which instance** you get. A lifetime determines **when work must stop**. Choose the shortest lifetime that covers the work:

| Work | End it when… |
| --- | --- |
| An application service listens for changes | The application shuts down |
| A window owns an editing session | That window closes |
| A view listens to a service independently of its model | The view is disposed |
| A binding or thumbnail request refers to the current model | The model is replaced or the item is recycled |
| A page refreshes while visible in navigation | The page deactivates |

For example, GTK can reuse the same row widget for another result. A request tied to the permanent row view could complete after the swap and display the previous result's image. Associate the request with the item binding instead. Cancellation tells the producer to stop; the producer still needs to observe its token. See [Bindings and asynchronous work](bindings.md) and [Collections](collections.md).

GTK owns native parent/child relationships. Gir.Core manages wrappers and native references. Use GTK's container and window operations to change the tree, not `Dispose()` on wrappers borrowed from the view. Keep widget access on the GTK thread. A background operation can fetch data, but it shouldn't mutate the widget tree from a worker thread.

## Closing and shutdown

When a managed window closes, Giral retires its lifetime, drains tracked work and tears down the controller and its service scope. A task started outside Giral's tracking isn't automatically part of that drain. Avoid blocking the GTK thread waiting for work that needs the dispatcher to finish.

For application-wide shutdown use `RunningApplication.RequestStop()`. Calling native `Quit()` bypasses managed draining. A `RunningApplication` runs once; build a new one for a separate run. See [Application hosting](hosting.md) for startup, activation and error handling.

[Back to Giral](../README.md)
