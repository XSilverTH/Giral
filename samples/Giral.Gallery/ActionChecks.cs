using System.Windows.Input;
using Giral;

internal static class ActionChecks
{
    private enum CheckMode
    {
        Alpha,
        Beta
    }

    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckCoreActionScopeAsync(window, dispatcher);
        await CheckDeclarativeViewAndModelReplacementAsync(window, dispatcher);
        await CheckRecycledCollectionCommandsAsync(window, dispatcher);
        await CheckMainWindowDeclarativeMenusAndActionsAsync(window, dispatcher);
        await CheckErgonomicActionAndAsyncCommandsAsync(window, dispatcher);
    }

    private static async Task CheckCoreActionScopeAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var reports = new List<ErrorReport>();
        var lifetime = new LifetimeScope(reports.Add);
        var actions = ActionScope.ForWidget(window, "gallery-checks", lifetime, dispatcher);

        try
        {
            // 1. Parameterless ICommand + CanExecuteChanged (including background thread)
            var command = new CheckCommand();
            var commandAction = actions.Add("command", command);
            Require(commandAction.Enabled, "An executable command action was disabled.");
            command.CanExecuteValue = false;
            command.RaiseCanExecuteChanged();
            Require(!commandAction.Enabled, "Action enabled state did not follow CanExecuteChanged.");
            await Task.Run(() =>
            {
                command.CanExecuteValue = true;
                command.RaiseCanExecuteChanged();
            });
            await dispatcher.InvokeAsync(static () => { });
            Require(commandAction.Enabled, "Action did not re-enable after background CanExecuteChanged.");
            commandAction.Activate(null);
            Require(command.ExecutionCount == 1, "Command action did not execute.");

            // 2. Parameterized ICommand where CanExecute(default(T)) == false!
            //    Must remain globally enabled while validating actual supplied arguments.
            var strictCmd = new StrictStringCommand();
            var strictAction = actions.Add("strict", ActionParameter<string>.String, strictCmd);
            Require(!strictCmd.CanExecute(null), "Precondition: CanExecute(default(string)) must be false.");
            Require(strictAction.Enabled, "Parameterized action was erroneously disabled because CanExecute(default(T)) is false.");

            using (var valid = ActionParameter.String.Encode("valid-item"))
                strictAction.Activate(valid);
            Require(strictCmd.Executed.Count == 1 && strictCmd.Executed[0] == "valid-item",
                "Valid parameterized activation did not execute.");

            // Invalid domain argument must NOT execute
            using (var blocked = ActionParameter.String.Encode("blocked"))
                strictAction.Activate(blocked);
            Require(strictCmd.Executed.Count == 1,
                "Parameterized command executed when CanExecute(actualArg) returned false.");

            // Null or wrong-type GVariant must reject cleanly and report ErrorSubsystem.Action without GLib criticals
            actions.Activate("strict", null);
            using (var wrongType = ActionParameter.Int32.Encode(99))
            {
                actions.Activate("strict", wrongType);
                Require(!actions.TryActivate("strict", wrongType), "TryActivate should return false for mismatched GVariant type.");
                var decodeThrew = false;
                try { ActionParameter.String.Decode(wrongType); }
                catch (ArgumentException) { decodeThrew = true; }
                Require(decodeThrew && !ActionParameter.String.TryDecode(wrongType, out _),
                    "ActionParameter.Decode did not reject mismatched GVariant type safely.");
            }
            Require(strictCmd.Executed.Count == 1 && reports.Count == 2 && reports.All(r => r.Subsystem == ErrorSubsystem.Action),
                $"Invalid GVariant parameters were not rejected and reported cleanly (executed={strictCmd.Executed.Count}, reports={reports.Count}).");
            reports.Clear();

            // Enum parameter codec validation
            CheckMode? pickedMode = null;
            var enumAction = actions.Add("mode", ActionParameter.Enum<CheckMode>(), m => pickedMode = m);
            using (var validEnum = ActionParameter.String.Encode("beta"))
                enumAction.Activate(validEnum);
            Require(pickedMode == CheckMode.Beta, "Enum ActionParameter did not decode case-insensitively.");
            using (var badEnum = ActionParameter.String.Encode("not-a-mode"))
                enumAction.Activate(badEnum);
            Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Action && pickedMode == CheckMode.Beta,
                "Invalid enum variant was not rejected cleanly.");
            reports.Clear();

            // 3. Target-specific sensitivity bindings + explicit global availability policy
            var globalAllowed = true;
            var allowOne = true;
            var targetCmd = new ActionCommand<int>(
                _ => { },
                id => id == 1 ? allowOne : id == 2,
                () => globalAllowed);
            var targetedAction = actions.Add("targeted", ActionParameter.Int32, targetCmd);
            var targetBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
            var btn1 = Gtk.Button.NewWithLabel("One");
            btn1.SetActionName("gallery-checks.targeted");
            btn1.SetActionTargetValue(ActionParameter.Int32.Encode(1));
            var btn2 = Gtk.Button.NewWithLabel("Two");
            btn2.SetActionName("gallery-checks.targeted");
            btn2.SetActionTargetValue(ActionParameter.Int32.Encode(2));
            var btn3 = Gtk.Button.NewWithLabel("Three");
            btn3.SetActionName("gallery-checks.targeted");
            btn3.SetActionTargetValue(ActionParameter.Int32.Encode(3));
            targetBox.Append(btn1);
            targetBox.Append(btn2);
            targetBox.Append(btn3);
            var group = (Gio.ActionGroup)actions.Group;
            btn1.InsertActionGroup("gallery-checks", group);
            btn2.InsertActionGroup("gallery-checks", group);
            btn3.InsertActionGroup("gallery-checks", group);

            actions.BindActionableSensitivity(btn1, "targeted", lifetime);
            actions.BindActionableSensitivity(btn2, "targeted", lifetime);
            actions.BindActionableSensitivity(btn3, "targeted", lifetime);

            Require(btn1.GetSensitive() && btn2.GetSensitive() && !btn3.GetSensitive(),
                $"Initial target sensitivity mismatch: btn1={btn1.GetSensitive()}, btn2={btn2.GetSensitive()}, btn3={btn3.GetSensitive()}.");

            // Disable globally -> all buttons disabled; re-enable globally -> btn3 MUST remain insensitive!
            globalAllowed = false;
            actions.Refresh("targeted");
            Require(!targetedAction.Enabled && !btn1.GetSensitive() && !btn2.GetSensitive() && !btn3.GetSensitive(),
                "Global availability disablement did not disable all target buttons.");
            globalAllowed = true;
            actions.Refresh("targeted");
            Require(targetedAction.Enabled && btn1.GetSensitive() && btn2.GetSensitive() && !btn3.GetSensitive(),
                "Global availability re-enablement clobbered target-specific sensitivity on btn3.");

            allowOne = false;
            targetCmd.RaiseCanExecuteChanged();
            Require(!btn1.GetSensitive() && btn2.GetSensitive(),
                "CanExecuteChanged did not update target-specific button sensitivity.");

            // 4. Command replacement via BindingEndpoint + ReplaceCommand
            var cmdA = new CheckCommand { CanExecuteValue = true };
            var cmdB = new CheckCommand { CanExecuteValue = false };
            var holder = new CommandHolder { Command = cmdA };
            var replaceableAction = actions.AddCommand(
                "replaceable",
                BindingEndpoint<ICommand?>.ForProperty(holder, static h => h.Command, null, nameof(CommandHolder.Command)));
            Require(replaceableAction.Enabled, "Initial replaceable command should be enabled.");
            replaceableAction.Activate(null);
            Require(cmdA.ExecutionCount == 1, "Initial replaceable command did not execute.");

            holder.Command = cmdB;
            await dispatcher.InvokeAsync(static () => { });
            Require(!replaceableAction.Enabled, "Replacing command did not update action enabled state.");
            cmdA.CanExecuteValue = false;
            cmdA.RaiseCanExecuteChanged();
            cmdB.CanExecuteValue = true;
            cmdB.RaiseCanExecuteChanged();
            Require(replaceableAction.Enabled, "New command CanExecuteChanged did not enable action.");
            replaceableAction.Activate(null);
            Require(cmdA.ExecutionCount == 1 && cmdB.ExecutionCount == 1, "Replaced command did not execute exclusively.");

            holder.Command = null;
            await dispatcher.InvokeAsync(static () => { });
            Require(!replaceableAction.Enabled, "Null command replacement did not disable action.");

            // 5. Stateful toggle & typed stateful action with validation
            var toggleState = false;
            var toggleAction = actions.AddToggle("toggle", toggleState, v => toggleState = v);
            toggleAction.Activate(null);
            using (var st = toggleAction.GetState())
                Require(st?.GetBoolean() == true && toggleState, "Toggle action did not flip false -> true.");
            toggleAction.Activate(null);
            using (var st = toggleAction.GetState())
                Require(st?.GetBoolean() == false && !toggleState, "Toggle action did not flip true -> false.");

            var stateExecutions = 0;
            var statefulAction = actions.AddStateful(
                "state",
                ActionParameter<int>.Int32,
                0,
                _ => stateExecutions++,
                canExecute: n => n is >= 0 and <= 10);
            using (var parameter = ActionParameter<int>.Int32.Encode(7))
                statefulAction.Activate(parameter);
            using (var state = statefulAction.GetState())
                Require(state?.GetInt32() == 7 && stateExecutions == 1,
                    "Stateful action did not execute and publish its new state.");
            using (var outOfRange = ActionParameter<int>.Int32.Encode(99))
                statefulAction.Activate(outOfRange);
            using (var state = statefulAction.GetState())
                Require(state?.GetInt32() == 7 && stateExecutions == 1,
                    "Stateful action executed with invalid out-of-range value.");
            using (var proposed = ActionParameter<int>.Int32.Encode(8))
                statefulAction.ChangeState(proposed);
            using (var state = statefulAction.GetState())
                Require(state?.GetInt32() == 8 && stateExecutions == 2,
                    "A native state change bypassed the command.");

            // 6. Async action exclusive disablement, completion, and error reporting
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var asyncDone = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var asyncAction = actions.AddAsync(
                "async",
                ActionParameter<string>.String,
                async (value, ct) =>
                {
                    await gate.Task.WaitAsync(ct);
                    asyncDone.TrySetResult(value);
                },
                OperationPolicy.Exclusive);
            using (var parameter = ActionParameter<string>.String.Encode("async-value"))
                asyncAction.Activate(parameter);
            Require(!asyncAction.Enabled, "Exclusive async action remained enabled while running.");
            gate.TrySetResult();
            Require(await asyncDone.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "async-value",
                "Async action did not execute its typed request.");
            await dispatcher.InvokeAsync(static () => { });
            Require(asyncAction.Enabled, "Exclusive async action did not re-enable after completion.");

            var asyncBoom = new InvalidOperationException("async-action-error");
            var failingAsync = actions.AddAsync("async-error", async _ =>
            {
                await Task.Yield();
                throw asyncBoom;
            }, OperationPolicy.Exclusive);
            failingAsync.Activate(null);
            await dispatcher.InvokeAsync(static () => { });
            await Task.Delay(30);
            await dispatcher.InvokeAsync(static () => { });
            Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Action && ReferenceEquals(reports[0].Exception, asyncBoom),
                $"Async action failure was not reported once to ErrorSubsystem.Action (count={reports.Count}).");
            Require(failingAsync.Enabled, "Exclusive async action did not re-enable after failure.");
            reports.Clear();

            // 7. Dynamic NativeMenu construction & BindItems
            var dynItems = new System.Collections.ObjectModel.ObservableCollection<string>(["First", "Second"]);
            var dynMenu = NativeMenu.Create()
                .Item("One", "gallery-checks.command")
                .Item("Typed", "gallery-checks.strict", ActionParameter.String, "valid-item")
                .Toggle("Toggle", "gallery-checks.toggle")
                .Section("Dynamic", sec =>
                {
                    NativeMenu.BindItems(sec.Menu, dynItems, (b, label) => b.Item(label, "gallery-checks.command"), lifetime, dispatcher);
                })
                .Submenu("More", sub => sub.Item("Nested", "gallery-checks.command"));
            Require(dynMenu.Menu.GetNItems() == 5, $"Expected 5 top-level NativeMenu items/sections, got {dynMenu.Menu.GetNItems()}.");
            var dynSection = dynMenu.Menu.GetItemLink(3, "section") as Gio.Menu
                ?? throw new InvalidOperationException("Dynamic menu section link missing.");
            Require(dynSection.GetNItems() == 2, "Initial bound menu section item count mismatch.");
            dynItems.Add("Third");
            Require(dynSection.GetNItems() == 3, "Dynamic menu section did not react to ObservableCollection.Add.");

            // 8. Runtime shortcut remapping
            var shortcuts = new Shortcuts(window, lifetime);
            shortcuts.Set("runtime-remap", "<Control><Alt>r", "win.command");
            shortcuts.Set("runtime-remap", "<Control><Alt>s", "win.typed");
            var invalidTriggerRejected = false;
            try
            {
                shortcuts.Set("runtime-remap", "not a shortcut", "win.command");
            }
            catch (ArgumentException)
            {
                invalidTriggerRejected = true;
            }
            Require(invalidTriggerRejected && shortcuts.TryGetTrigger("runtime-remap", out var retained) && retained == "<Control><Alt>s" && shortcuts.Remove("runtime-remap"),
                "Shortcut remapping did not parse and retain its valid mapping.");

            // 9. Lifetime release disables and blocks execution
            var releasedCommand = new CheckCommand();
            var releasedAction = actions.Add("released", releasedCommand);
            await lifetime.DisposeAsync();
            Require(!releasedAction.Enabled, "Action remained enabled after its owner lifetime was released.");
            releasedAction.Activate(null);
            Require(releasedCommand.ExecutionCount == 0,
                "A command route executed after its owning lifetime was released.");
        }
        finally
        {
            await lifetime.DisposeAsync();
        }
    }

    private static async Task CheckDeclarativeViewAndModelReplacementAsync(Gtk.Window parentWindow, IUiDispatcher dispatcher)
    {
        var reports = new List<ErrorReport>();
        await using var scope = new LifetimeScope(reports.Add);
        var services = EmptyServices.Instance;

        var vm1 = new CommandCheckViewModel(1);
        var view = new CommandCheckView(vm1);
        view.AttachContext(new ViewContext(services, scope, dispatcher));
        var root = view.CreateWidget();

        var hostWindow = Gtk.Window.New();
        hostWindow.SetTransientFor(parentWindow);
        hostWindow.SetChild(root);
        hostWindow.Present();

        try
        {
            await dispatcher.InvokeAsync(static () => { });

            // Verify static Blueprint menu + dynamic section + declarative actions
            Require(view.CheckMenuModel.GetNItems() == 2 && view.DynamicItemsMenu.GetNItems() == 2,
                "Declarative Blueprint menu and dynamic section were not exposed or populated.");
            vm1.MenuEntries.Add("Three");
            Require(view.DynamicItemsMenu.GetNItems() == 3,
                "View.BindMenuItems did not update dynamic Blueprint menu section.");

            // Verify automatic Blueprint actionable target sensitivity!
            Require(view.TargetValidButtonControl.GetSensitive() && !view.TargetInvalidButtonControl.GetSensitive(),
                $"Automatic Blueprint target sensitivity failed: valid={view.TargetValidButtonControl.GetSensitive()}, invalid={view.TargetInvalidButtonControl.GetSensitive()}.");

            // Verify declarative toggle property syncs two-way
            Require(!vm1.ShowGrid && !view.GridToggleControl.GetActive(), "Initial toggle state should be false.");
            root.ActivateAction("view.show-grid", null);
            Require(vm1.ShowGrid && view.GridToggleControl.GetActive(), "Activating declarative toggle did not update ViewModel and ToggleButton.");
            vm1.ShowGrid = false;
            await dispatcher.InvokeAsync(static () => { });
            Require(!view.GridToggleControl.GetActive(), "Updating ViewModel toggle property did not update ToggleButton.");

            // Verify active-view shortcut + editing-safe focus behavior!
            // Before Activate(): active-view shortcut controller should NOT be attached
            Require(CountShortcutControllers(root) == 0, "Active-view shortcut controller was attached before Activate().");

            view.Activate();
            await dispatcher.InvokeAsync(static () => { });
            var activeController = FindManagedShortcutController(root)
                ?? throw new InvalidOperationException("Active-view shortcut controller was not attached on Activate().");
            var shortcut = activeController.GetObject(0) as Gtk.Shortcut
                ?? throw new InvalidOperationException("Active-view shortcut was missing from ShortcutController.");

            // Focus non-editable button -> playback shortcut ("space") must activate
            view.PingButtonControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var firedOnButton = shortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, shortcut.GetArguments());
            Require(firedOnButton && vm1.PlayToggleCount == 1,
                $"Active-view playback shortcut did not fire when button had focus (fired={firedOnButton}, count={vm1.PlayToggleCount}).");

            // Focus Gtk.Entry -> playback shortcut MUST NOT interfere with typing!
            view.EditorEntryControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var firedInEntry = shortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, shortcut.GetArguments());
            Require(!firedInEntry && vm1.PlayToggleCount == 1,
                "Playback shortcut fired while a Gtk.Entry had focus!");

            // Focus Gtk.TextView -> playback shortcut MUST NOT interfere with typing!
            view.EditorTextViewControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var firedInTextView = shortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, shortcut.GetArguments());
            Require(!firedInTextView && vm1.PlayToggleCount == 1,
                "Playback shortcut fired while a Gtk.TextView had focus!");

            // Deactivate view -> active-view shortcut controller must be removed!
            await view.DeactivateAsync();
            await dispatcher.InvokeAsync(static () => { });
            Require(FindManagedShortcutController(root) is null,
                "Active-view shortcut controller remained attached after DeactivateAsync().");

            // Re-activate view -> active-view shortcut must work again
            view.Activate();
            view.PingButtonControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var reController = FindManagedShortcutController(root)
                ?? throw new InvalidOperationException("Active-view shortcut controller did not reattach on Activate().");
            var reShortcut = (Gtk.Shortcut)reController.GetObject(0)!;
            Require(reShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, reShortcut.GetArguments()) && vm1.PlayToggleCount == 2,
                "Active-view shortcut did not fire after re-activation.");

            // Verify ViewModel replacement tears down old VM actions & cancels old VM async command!
            root.ActivateAction("view.run-async", null);
            var vm2 = new CommandCheckViewModel(2);
            vm2.SetMinValidTarget(10); // now target "5" becomes invalid!
            await view.ReplaceViewModelAsync(vm2);
            await Task.Delay(150);
            await dispatcher.InvokeAsync(static () => { });

            Require(vm1.AsyncCount == 0, "Replacing ViewModel did not cancel in-flight async action from old ViewModel.");
            Require(!view.TargetValidButtonControl.GetSensitive(),
                "Target sensitivity did not update for the replaced ViewModel.");

            root.ActivateAction("view.ping", null);
            Require(vm1.PingCount == 0 && vm2.PingCount == 1,
                $"ViewModel replacement did not reroute actions (vm1={vm1.PingCount}, vm2={vm2.PingCount}).");

            // Mutating old VM must not affect new ViewModel bindings
            vm1.MenuEntries.Add("Stale");
            Require(view.DynamicItemsMenu.GetNItems() == 2,
                "Old ViewModel collection changes still affected the replaced view menu.");
        }
        finally
        {
            hostWindow.Close();
            await view.DisposeAsync();
        }
    }

    private static async Task CheckRecycledCollectionCommandsAsync(Gtk.Window parentWindow, IUiDispatcher dispatcher)
    {
        await using var owner = new LifetimeScope();
        var items = Enumerable.Range(1, 200)
            .Select(i => new RecycledCmdItem(i, $"Item {i}"))
            .ToArray();
        var executedIds = new List<int>();
        var allowOdd = false;
        var itemCmd = new ActionCommand<RecycledCmdItem>(
            item => executedIds.Add(item.Id),
            item => item is not null && (allowOdd || item.Id % 2 == 0));

        var listView = Gtk.ListView.New(null, null);
        var scrolled = Gtk.ScrolledWindow.New();
        scrolled.SetSizeRequest(240, 200);
        scrolled.SetChild(listView);

        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(parentWindow);
        testWindow.SetChild(scrolled);

        var createdWidgets = new List<(Gtk.Box Row, Gtk.Button Button, Gtk.ToggleButton Toggle)>();
        var model = new CollectionModel<RecycledCmdItem, int>(owner, static i => i.Id);
        model.SetItems(items);
        var bindingScope = new BindingScope(owner, dispatcher);
        var itemsBinding = bindingScope.BindItems(listView)
            .ItemsSource(model)
            .Action("run", itemCmd)
            .ActionToggle("flag", static i => i.Flagged, static (i, v) => i.Flagged = v)
            .Template(
                () =>
                {
                    var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
                    var btn = Gtk.Button.NewWithLabel("Run");
                    btn.SetActionName("item.run");
                    var toggle = Gtk.ToggleButton.NewWithLabel("Flag");
                    toggle.SetActionName("item.flag");
                    row.Append(btn);
                    row.Append(toggle);
                    createdWidgets.Add((row, btn, toggle));
                    return row;
                },
                static (row, ctx) =>
                {
                    if (row.GetFirstChild() is Gtk.Button b)
                        b.SetLabel($"Run {ctx.Item.Id}");
                })
            .Connect();

        testWindow.Present();
        try
        {
            await dispatcher.InvokeAsync(static () => { });
            await Task.Delay(50);
            await dispatcher.InvokeAsync(static () => { });

            Require(createdWidgets.Count > 0, "Collection list did not realize item rows.");
            var oddRow = createdWidgets.FirstOrDefault(w => w.Button.GetLabel() == "Run 1");
            var evenRow = createdWidgets.FirstOrDefault(w => w.Button.GetLabel() == "Run 2");
            Require(oddRow.Button is not null && evenRow.Button is not null, "Expected initial odd and even rows.");
            Require(!oddRow.Button!.GetSensitive() && evenRow.Button!.GetSensitive(),
                $"Item-local ICommand CanExecute failed: odd={oddRow.Button.GetSensitive()}, even={evenRow.Button!.GetSensitive()}.");

            evenRow.Row.ActivateAction("item.run", null);
            oddRow.Row.ActivateAction("item.run", null);
            Require(executedIds.SequenceEqual([2]),
                $"Item-local command executed unexpected items: [{string.Join(", ", executedIds)}].");

            evenRow.Row.ActivateAction("item.flag", null);
            Require(items[1].Flagged && evenRow.Toggle.GetActive(), "Item-local toggle did not update item state.");

            // RaiseCanExecuteChanged enables odd row!
            allowOdd = true;
            itemCmd.RaiseCanExecuteChanged();
            Require(oddRow.Button.GetSensitive(), "Item-local action did not re-enable on CanExecuteChanged.");

            // Recycle by replacing items with a disjoint set where only odd items are disabled again
            allowOdd = false;
            itemCmd.RaiseCanExecuteChanged();
            var nextItems = Enumerable.Range(1001, 200)
                .Select(i => new RecycledCmdItem(i, $"Item {i}"))
                .ToArray();
            model.SetItems(nextItems);
            await dispatcher.InvokeAsync(static () => { });
            await Task.Delay(50);
            await dispatcher.InvokeAsync(static () => { });

            var recycledOdd = createdWidgets.FirstOrDefault(w => w.Button.GetLabel() == "Run 1001");
            var recycledEven = createdWidgets.FirstOrDefault(w => w.Button.GetLabel() == "Run 1002");
            Require(recycledOdd.Button is not null && recycledEven.Button is not null, "Expected recycled rows 1001/1002.");
            Require(!recycledOdd.Button!.GetSensitive() && recycledEven.Button!.GetSensitive(),
                "Recycled item-local ICommand CanExecute state was stale.");
        }
        finally
        {
            testWindow.Close();
        }
    }

    private static async Task CheckMainWindowDeclarativeMenusAndActionsAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        // Verify app-scoped action and accelerator exist on Gtk.Application
        if (window.GetApplication() is { } gtkApp)
        {
            Require(gtkApp.HasAction("app-ping"), "Application-scoped action 'app.app-ping' was not registered.");
            Require(gtkApp.GetAccelsForAction("app.app-ping").Contains("<Shift><Control>p"),
                "Application accelerator for 'app.app-ping' was not registered.");
        }

        if (window is Adw.ApplicationWindow adwWin &&
            adwWin.GetContent() is Adw.ToolbarView toolbar &&
            toolbar.GetContent() is Adw.ToastOverlay overlay &&
            overlay.GetChild() is Gtk.Box rootBox &&
            rootBox.GetLastChild() is Gtk.Label statusLabel)
        {
            // Verify static Blueprint menu + dynamic section on HeaderBar MenuButton
            var actionsMenuButton = FindDescendant<Gtk.MenuButton>(toolbar, b => b.GetLabel() == "Actions");
            Require(actionsMenuButton is not null, "MainWindow HeaderBar 'Actions' MenuButton is missing.");
            var menuModel = actionsMenuButton!.GetMenuModel();
            Require(menuModel is Gio.Menu && menuModel.GetNItems() == 3,
                $"Expected 3 sections in MainWindow Blueprint menu, got {menuModel?.GetNItems()}.");
            var dynamicSection = menuModel!.GetItemLink(2, "section") as Gio.Menu;
            Require(dynamicSection is not null && dynamicSection.GetNItems() == 2,
                $"Expected 2 items in MainWindow dynamic presets section, got {dynamicSection?.GetNItems()}.");

            // Verify parameterized menu action + CanExecute validation on MainWindow
            var previousStatus = statusLabel.GetLabel();
            using (var blocked = ActionParameter.String.Encode("Blocked"))
                window.ActivateAction("view.apply-preset", blocked);
            Require(statusLabel.GetLabel() == previousStatus,
                "MainWindow 'view.apply-preset' executed for blocked parameter.");

            using (var core = ActionParameter.String.Encode("Core"))
                window.ActivateAction("view.apply-preset", core);
            Require(statusLabel.GetLabel() == "Preset applied: Core",
                $"MainWindow 'view.apply-preset' did not update status for valid parameter: '{statusLabel.GetLabel()}'.");

            // Verify stateful window toggle synchronized two-way with CollectionModel.EngineeringOnly
            var filterButton = FindDescendant<Gtk.Button>(rootBox, b => b.GetLabel() is "Filter engineering" or "Show all records");
            Require(filterButton is not null, "MainWindow collection filter button not found.");
            var wasFiltered = filterButton!.GetLabel() == "Show all records";
            window.ActivateAction("win.engineering-only", null);
            await dispatcher.InvokeAsync(static () => { });
            Require((filterButton.GetLabel() == "Show all records") == !wasFiltered,
                "MainWindow 'win.engineering-only' stateful toggle did not toggle collection filter.");
            window.ActivateAction("win.engineering-only", null);
            await dispatcher.InvokeAsync(static () => { });
            Require((filterButton.GetLabel() == "Show all records") == wasFiltered,
                "MainWindow 'win.engineering-only' stateful toggle did not restore collection filter.");
        }

        await dispatcher.InvokeAsync(static () => { });
    }

    private static async Task CheckErgonomicActionAndAsyncCommandsAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var context = new ViewContext(EmptyServices.Instance, lifetime, dispatcher);
        var actions = ActionScope.ForWidget(window, "ergo-checks", lifetime, dispatcher);

        string? receivedText = null;
        int receivedNumber = 0;
        CheckMode? receivedMode = null;

        var shortcutTriggered = 0;
        actions.Add("with-shortcut", () => shortcutTriggered++, shortcut: "<Control><Alt>k");
        actions.Add("str", (string v) => receivedText = v);
        actions.Add("num", (int v) => receivedNumber = v);
        actions.Add<CheckMode>("enum", v => receivedMode = v);

        var shortcuts = new Shortcuts(window, lifetime);
        shortcuts.Set("ergo-enum", "<Alt>m", "ergo-checks.enum", CheckMode.Beta);
        Require(shortcuts.TryGetTrigger("ergo-enum", out var t) && t == "<Alt>m",
            "Typed Shortcuts.Set enum overload did not record trigger.");

        using (var sv = GLib.Variant.NewString("hello"))
            window.ActivateAction("ergo-checks.str", sv);
        using (var iv = GLib.Variant.NewInt32(42))
            window.ActivateAction("ergo-checks.num", iv);
        using (var ev = GLib.Variant.NewString("Beta"))
            window.ActivateAction("ergo-checks.enum", ev);
        actions.Activate("with-shortcut");

        Require(receivedText == "hello" && receivedNumber == 42 && receivedMode == CheckMode.Beta && shortcutTriggered == 1,
            "Typed ActionScope.Add convenience overloads or shortcut parameter did not execute cleanly.");

        var asyncValue = 0;
        var asyncCmd = context.Async.Command<int>(async (arg, ct) =>
        {
            await Task.Delay(5, ct);
            asyncValue = arg;
        });
        await asyncCmd.ExecuteAsync(77);
        Require(asyncValue == 77, "AsyncScope.Command<T> did not execute.");

        var ctorCmd = new AsyncActionCommand<string>(context, async (arg, ct) =>
        {
            await Task.Yield();
            receivedText = arg;
        });
        await ctorCmd.ExecuteAsync("from-context");
        Require(receivedText == "from-context", "AsyncActionCommand<T>(ViewContext, ...) did not execute.");

        await lifetime.DisposeAsync();
    }

    private static T? FindDescendant<T>(Gtk.Widget root, Func<T, bool> predicate) where T : Gtk.Widget
    {
        for (var child = root.GetFirstChild(); child is not null; child = child.GetNextSibling())
        {
            if (child is T match && predicate(match))
                return match;
            if (FindDescendant(child, predicate) is { } nested)
                return nested;
        }
        return null;
    }

    private static int CountShortcutControllers(Gtk.Widget widget)
    {
        var count = 0;
        var list = widget.ObserveControllers();
        for (uint i = 0; i < list.GetNItems(); i++)
        {
            if (list.GetObject(i) is Gtk.ShortcutController)
                count++;
        }
        return count;
    }

    private static Gtk.ShortcutController? FindManagedShortcutController(Gtk.Widget widget)
    {
        var list = widget.ObserveControllers();
        for (uint i = 0; i < list.GetNItems(); i++)
        {
            if (list.GetObject(i) is Gtk.ShortcutController sc && sc.GetScope() == Gtk.ShortcutScope.Managed)
                return sc;
        }
        return null;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class CheckCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecuteValue { get; set; } = true;
        public int ExecutionCount { get; private set; }
        public object? LastParameter { get; private set; }

        public bool CanExecute(object? parameter) => CanExecuteValue;

        public void Execute(object? parameter)
        {
            ExecutionCount++;
            LastParameter = parameter;
        }

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class StrictStringCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public List<string> Executed { get; } = [];

        public bool CanExecute(object? parameter) =>
            parameter is string s && !string.IsNullOrEmpty(s) && s != "blocked";

        public void Execute(object? parameter)
        {
            if (parameter is string s)
                Executed.Add(s);
        }
    }

    private sealed class CommandHolder : System.ComponentModel.INotifyPropertyChanged
    {
        private ICommand? command;
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public ICommand? Command
        {
            get => command;
            set
            {
                if (ReferenceEquals(command, value)) return;
                command = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Command)));
            }
        }
    }

    private sealed class RecycledCmdItem(int id, string name)
    {
        public int Id { get; } = id;
        public string Name { get; } = name;
        public bool Flagged { get; set; }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}
