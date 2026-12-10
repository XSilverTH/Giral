using System.Windows.Input;
using Giral;
using Giral.Adwaita;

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
        await CheckMultiTriggerShortcutsAndRegistryAsync(window, dispatcher);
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
            for (var i = 0; i < 20 && !asyncAction.Enabled; i++)
            {
                await Task.Delay(10);
                await dispatcher.InvokeAsync(static () => { });
            }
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

            // Focus non-editable button -> playback shortcut ("space|k") must have 2 leaves and BOTH must activate
            Require(activeController.GetNItems() == 2,
                $"Expected 2 leaf shortcuts for 'space|k', got {activeController.GetNItems()}.");
            view.PingButtonControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var firedOnButton = shortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, shortcut.GetArguments());
            var secondShortcut = (Gtk.Shortcut)activeController.GetObject(1)!;
            var firedSecondOnButton = secondShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, secondShortcut.GetArguments());
            Require(firedOnButton && firedSecondOnButton && vm1.PlayToggleCount == 2,
                $"Active-view multi-trigger playback shortcut did not fire both leaves when button had focus (first={firedOnButton}, second={firedSecondOnButton}, count={vm1.PlayToggleCount}).");

            // Focus Gtk.Entry -> NEITHER 'space' NOR 'k' may interfere with typing!
            view.EditorEntryControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var firedInEntry = shortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, shortcut.GetArguments());
            var firedSecondInEntry = secondShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, secondShortcut.GetArguments());
            Require(!firedInEntry && !firedSecondInEntry && vm1.PlayToggleCount == 2,
                "Playback shortcut fired while a Gtk.Entry had focus!");

            // Focus Gtk.TextView -> NEITHER 'space' NOR 'k' may interfere with typing!
            view.EditorTextViewControl.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var firedInTextView = shortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, shortcut.GetArguments());
            var firedSecondInTextView = secondShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, secondShortcut.GetArguments());
            Require(!firedInTextView && !firedSecondInTextView && vm1.PlayToggleCount == 2,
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
            Require(reShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, root, reShortcut.GetArguments()) && vm1.PlayToggleCount == 3,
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

        var createdWidgets = new List<(Gtk.Box Row, Gtk.Button Button, Gtk.ToggleButton Toggle, Gtk.MenuButton MenuButton)>();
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
                    var nested = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
                    var menu = Gio.Menu.New();
                    menu.Append("Run from menu", "item.run");
                    var menuButton = Gtk.MenuButton.New();
                    menuButton.SetMenuModel(menu);
                    nested.Append(menuButton);
                    row.Append(btn);
                    row.Append(toggle);
                    row.Append(nested);
                    createdWidgets.Add((row, btn, toggle, menuButton));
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

            // Descendant MenuButton popover must resolve item-local actions even when attached after rooting (GIRAL-017)
            Require(evenRow.MenuButton.GetPopover()?.ActivateAction("item.run", null) == true,
                "Descendant MenuButton popover could not activate item-local action 'item.run'.");
            Require(executedIds.SequenceEqual([2, 2]),
                $"MenuButton popover did not execute item-local command: [{string.Join(", ", executedIds)}].");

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
            Require(recycledEven.MenuButton.GetPopover()?.ActivateAction("item.run", null) == true,
                "Recycled descendant MenuButton popover could not activate item-local action 'item.run'.");
            Require(executedIds[^1] == 1002,
                $"Recycled MenuButton popover executed wrong item id: {executedIds[^1]}.");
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

    private static async Task CheckMultiTriggerShortcutsAndRegistryAsync(Gtk.Window parentWindow, IUiDispatcher dispatcher)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "giral-shortcuts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var overridePath = Path.Combine(tempDir, "shortcuts.json");

        await using var lifetime = new LifetimeScope();
        var store = new JsonShortcutOverrideStore(overridePath);
        var registry = new CommandRegistry(store, includeCatalog: false);
        var context = new ViewContext(EmptyServices.Instance, lifetime, dispatcher).With(registry);

        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(parentWindow);
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        var button = Gtk.Button.NewWithLabel("Focus Target");
        var entry = Gtk.Entry.New();
        var textView = Gtk.TextView.New();
        box.Append(button);
        box.Append(entry);
        box.Append(textView);
        testWindow.SetChild(box);
        testWindow.Present();

        try
        {
            await dispatcher.InvokeAsync(static () => { });

            // 1. Multi-trigger validation matrix (bare alphanumerics, multi bare, mixed, Shift-only, navigation, function, malformed)
            var actions = ActionScope.ForWidget(box, "sc", lifetime, dispatcher, registry);
            var hitCount = 0;
            actions.Add("hit", () => hitCount++);

            var shortcuts = new Shortcuts(box, lifetime, Gtk.ShortcutScope.Local, registry, CommandScopeKind.View, typeof(ActionChecks));

            static void AssertRejected(Action action, string label)
            {
                var threw = false;
                try { action(); }
                catch (ArgumentException) { threw = true; }
                Require(threw, $"Expected ArgumentException for {label}.");
            }

            AssertRejected(() => shortcuts.Set("k1", "k", "sc.hit"), "single bare alphanumeric 'k'");
            AssertRejected(() => shortcuts.Set("k2", "0", "sc.hit"), "single bare digit '0'");
            AssertRejected(() => shortcuts.Set("k3", "space|k", "sc.hit"), "multi bare 'space|k' without AllowBareKeys");
            AssertRejected(() => shortcuts.Set("k4", "j|k", "sc.hit"), "multi bare 'j|k' without AllowBareKeys");
            AssertRejected(() => shortcuts.Set("k5", "<Control>r|k", "sc.hit"), "mixed '<Control>r|k' without AllowBareKeys");
            AssertRejected(() => shortcuts.Set("k6", "<Shift>k", "sc.hit"), "Shift-only alphanumeric '<Shift>k' without AllowBareKeys");
            AssertRejected(() => shortcuts.Set("k7", "space", "sc.hit"), "bare 'space' without AllowBareKeys");
            AssertRejected(() => shortcuts.Set("k8", "slash", "sc.hit"), "bare punctuation 'slash' without AllowBareKeys");
            AssertRejected(() => shortcuts.Set("k9", "<Control>r|", "sc.hit"), "trailing pipe '<Control>r|'");
            AssertRejected(() => shortcuts.Set("k10", "|k", "sc.hit"), "leading pipe '|k'");
            AssertRejected(() => shortcuts.Set("k11", "a||b", "sc.hit"), "empty segment 'a||b'");
            AssertRejected(() => shortcuts.Set("k12", "not a shortcut", "sc.hit"), "malformed trigger");
            AssertRejected(() => shortcuts.Set("k13", "<Control>", "sc.hit"), "modifier-only trigger");

            // Navigation keys, Shift+navigation, and function keys allowed without AllowBareKeys
            shortcuts.Set("nav", "Left|<Shift>Right|F5", "sc.hit");
            var localController = FindLocalShortcutController(box)
                ?? throw new InvalidOperationException("Local shortcut controller missing.");
            Require(localController.GetNItems() == 3, $"Expected 3 leaf shortcuts for 'Left|<Shift>Right|F5', got {localController.GetNItems()}.");

            // Verify per-leaf editing guard on nav + function key:
            // Under Auto, Left & <Shift>Right are blocked in Entry/TextView, while F5 STILL fires!
            entry.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            var navLeft = FindShortcutByTrigger(localController, "Left");
            var navShiftRight = FindShortcutByTrigger(localController, "<Shift>Right");
            var navF5 = FindShortcutByTrigger(localController, "F5");
            Require(!navLeft.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, navLeft.GetArguments()),
                "'Left' fired while Entry had focus!");
            Require(!navShiftRight.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, navShiftRight.GetArguments()),
                "'<Shift>Right' fired while Entry had focus!");
            Require(navF5.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, navF5.GetArguments()) && hitCount == 1,
                "'F5' did not fire while Entry had focus!");
            shortcuts.Remove("nav");

            // 2. Mixed modified + bare trigger ('<Control>r|k') with AllowBareKeys = true and EditingPolicy.Auto:
            //    '<Control>r' MUST still work while editing; 'k' MUST be blocked while editing; BOTH work on Button!
            shortcuts.Set(
                "sc.hit",
                "<Control>r|k",
                "sc.hit",
                new ShortcutOptions(Gtk.ShortcutScope.Local, AllowBareKeys: true, ShortcutEditingPolicy.Auto),
                new CommandMetadata
                {
                    Id = "sc.hit",
                    Title = "Refresh Or Hit",
                    Description = "Test mixed modified and bare alternatives",
                    Category = "Playback",
                    CategoryOrder = 1,
                    Order = 1,
                    AllowBareKeys = true,
                    ContextGroup = "player"
                });

            var ctrlR = FindShortcutByTrigger(localController, "<Control>r");
            var bareK = FindShortcutByTrigger(localController, "k");

            button.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            Require(ctrlR.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, ctrlR.GetArguments()) && hitCount == 2,
                "'<Control>r' did not activate when button had focus.");
            Require(bareK.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, bareK.GetArguments()) && hitCount == 3,
                "Bare 'k' did not activate when button had focus.");

            entry.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            Require(ctrlR.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, ctrlR.GetArguments()) && hitCount == 4,
                "Modified '<Control>r' alternative was erroneously blocked in Entry!");
            Require(!bareK.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, bareK.GetArguments()) && hitCount == 4,
                "Bare 'k' alternative leaked into Entry under mixed '<Control>r|k'!");

            textView.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            Require(ctrlR.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, ctrlR.GetArguments()) && hitCount == 5,
                "Modified '<Control>r' alternative was erroneously blocked in TextView!");
            Require(!bareK.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, bareK.GetArguments()) && hitCount == 5,
                "Bare 'k' alternative leaked into TextView under mixed '<Control>r|k'!");

            // 3. Command discovery, deduplication across multiple instances, and scope-aware conflict detection
            var defHit = registry.Commands.Single(c => c.Id == "sc.hit");
            Require(defHit.InstantiatedScopeCount == 1 && defHit.ActiveShortcutCount == 1,
                $"Expected scope=1, active=1 for sc.hit, got scope={defHit.InstantiatedScopeCount}, active={defHit.ActiveShortcutCount}.");
            Require(defHit.DisplayAccelerators == "<Control>r k" && defHit.PrimaryDisplayAccelerator == "<Control>r",
                $"Unexpected display accelerators: '{defHit.DisplayAccelerators}' / '{defHit.PrimaryDisplayAccelerator}'.");

            // Register a second window/view instance with the same command ID -> MUST NOT duplicate definition!
            var secondBox = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
            var secondWindow = Gtk.Window.New();
            secondWindow.SetTransientFor(parentWindow);
            secondWindow.SetChild(secondBox);
            await using var secondLifetime = lifetime.CreateChild();
            var secondActions = ActionScope.ForWidget(secondBox, "sc", secondLifetime, dispatcher, registry);
            secondActions.Add("hit", () => hitCount++);
            var secondShortcuts = new Shortcuts(secondBox, secondLifetime, Gtk.ShortcutScope.Local, registry, CommandScopeKind.View, typeof(ActionChecks));
            secondShortcuts.Set("sc.hit", "<Control>r|k", "sc.hit", new ShortcutOptions(Gtk.ShortcutScope.Local, AllowBareKeys: true), new CommandMetadata { Id = "sc.hit", Title = "Refresh Or Hit", Category = "Playback", AllowBareKeys = true, ContextGroup = "player" });

            Require(registry.Commands.Count(c => c.Id == "sc.hit") == 1, "CommandDefinition was duplicated across multiple windows!");
            Require(defHit.InstantiatedScopeCount == 2 && defHit.ActiveShortcutCount == 2,
                $"Expected scope=2, active=2 across two windows, got scope={defHit.InstantiatedScopeCount}, active={defHit.ActiveShortcutCount}.");

            // Register mutually exclusive ContextGroup command with SAME shortcut 'k' -> MUST NOT conflict!
            registry.RegisterDefinition(
                "view.editor-mark",
                new CommandMetadata
                {
                    Id = "view.editor-mark",
                    Title = "Editor Mark",
                    Category = "Editor",
                    DefaultShortcut = "k",
                    AllowBareKeys = true,
                    ActiveOnly = true,
                    ContextGroup = "editor"
                },
                CommandScopeKind.Activation,
                typeof(string));
            Require(registry.GetConflicts("view.editor-mark", "k").Count == 0,
                "Mutually exclusive ContextGroup views were falsely reported as conflicting!");

            // Register overlapping window command -> MUST detect conflict with '<Control>r'!
            registry.RegisterDefinition(
                "win.reload",
                new CommandMetadata
                {
                    Id = "win.reload",
                    Title = "Reload Window",
                    Category = "General",
                    DefaultShortcut = "<Control>l"
                },
                CommandScopeKind.Window,
                typeof(ActionChecks));
            var conflicts = registry.GetConflicts("win.reload", "<Control>r");
            Require(conflicts.Count == 1 && conflicts[0].ConflictingCommand.Id == "sc.hit",
                $"Expected conflict with 'sc.hit' for '<Control>r', got {conflicts.Count}.");
            var conflictAttempt = registry.TrySetShortcut("win.reload", "<Control>r", allowConflicts: false);
            Require(!conflictAttempt.Succeeded && conflictAttempt.Conflicts.Count == 1,
                "TrySetShortcut should reject conflicting trigger when allowConflicts=false.");

            // GTK canonical modifier & case normalization conflict check: '<Primary>l' == '<Control>l', '<Control><Shift>K' == '<Control><Shift>k'
            Require(registry.GetConflicts("sc.hit", "<Primary>l").Any(c => c.ConflictingCommand.Id == "win.reload"),
                "Normalized conflict detection failed between '<Control>l' and '<Primary>l'.");
            registry.RegisterDefinition(
                "win.shift-a",
                new CommandMetadata { Id = "win.shift-a", Title = "Shift A", Category = "General", DefaultShortcut = "<Control><Shift>k" },
                CommandScopeKind.Window);
            registry.RegisterDefinition(
                "win.shift-b",
                new CommandMetadata { Id = "win.shift-b", Title = "Shift B", Category = "General" },
                CommandScopeKind.Window);
            Require(registry.GetConflicts("win.shift-b", "<Control><Shift>K").Any(c => c.ConflictingCommand.Id == "win.shift-a"),
                "Normalized conflict detection failed between '<Control><Shift>k' and '<Control><Shift>K'.");

            // 4. Menu accelerator synchronization (pure Gio.MenuItem 'accel', NEVER leaking to Gtk.Application.SetAccelsForAction!)
            var syncedMenu = NativeMenu.Create(registry)
                .Item("Hit", "sc.hit")
                .Item("Reload", "win.reload")
                .Menu;
            using var menuSync = NativeMenu.SyncAccelerators(syncedMenu, registry, lifetime, dispatcher);

            static string? ReadMenuAccel(Gio.Menu m, int idx)
            {
                using var vt = GLib.VariantType.New("s");
                using var v = m.GetItemAttributeValue(idx, "accel", vt);
                return v?.GetString(out _);
            }

            Require(ReadMenuAccel(syncedMenu, 0) == "<Control>r", $"Initial synced menu accel was '{ReadMenuAccel(syncedMenu, 0)}', expected '<Control>r'.");
            Require(ReadMenuAccel(syncedMenu, 1) == "<Control>l", $"Initial synced menu accel was '{ReadMenuAccel(syncedMenu, 1)}', expected '<Control>l'.");

            var gtkApp = parentWindow.GetApplication();
            if (gtkApp is not null)
            {
                Require(gtkApp.GetAccelsForAction("sc.hit").Length == 0,
                    "View-local shortcut leaked into Gtk.Application.SetAccelsForAction!");
                Require(gtkApp.GetAccelsForAction("win.reload").Length == 0,
                    "Window-local shortcut leaked into Gtk.Application.SetAccelsForAction!");
            }

            // 5. Runtime remapping, observable notifications, multi-window live update, menu sync, persistence, clear, reset
            var observedChanges = 0;
            var observedInpc = new List<string>();
            registry.ShortcutChanged += (_, _) => observedChanges++;
            defHit.PropertyChanged += (_, e) => { if (e.PropertyName is not null) observedInpc.Add(e.PropertyName); };

            registry.SetShortcut("sc.hit", "<Control><Shift>r|j");
            Require(observedChanges == 1 && observedInpc.Contains(nameof(CommandDefinition.EffectiveShortcut)),
                "Remapping did not raise ShortcutChanged and INotifyPropertyChanged.");
            Require(defHit.HasOverride && defHit.EffectiveShortcut == "<Control><Shift>r|j" && defHit.DisplayAccelerators == "<Shift><Control>r j",
                $"Remapped definition mismatch: effective='{defHit.EffectiveShortcut}', display='{defHit.DisplayAccelerators}'.");
            Require(ReadMenuAccel(syncedMenu, 0) == "<Shift><Control>r",
                $"Menu accel did not update on remap (got '{ReadMenuAccel(syncedMenu, 0)}').");
            // Both windows updated!
            Require(shortcuts.TryGetTrigger("sc.hit", out var w1Trig) && w1Trig == "<Control><Shift>r|j",
                "Window 1 Shortcuts did not live-update on CommandRegistry remap.");
            Require(secondShortcuts.TryGetTrigger("sc.hit", out var w2Trig) && w2Trig == "<Control><Shift>r|j",
                "Window 2 Shortcuts did not live-update on CommandRegistry remap.");
            var newJ = FindShortcutByTrigger(localController, "j");
            button.GrabFocus();
            await dispatcher.InvokeAsync(static () => { });
            Require(newJ.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, newJ.GetArguments()) && hitCount == 6,
                "Remapped 'j' trigger did not activate on Window 1.");

            // Persistence round-trip check
            var reloadedRegistry = new CommandRegistry(new JsonShortcutOverrideStore(overridePath), includeCatalog: false);
            reloadedRegistry.RegisterDefinition("sc.hit", new CommandMetadata { Id = "sc.hit", Title = "Refresh Or Hit", DefaultShortcut = "<Control>r|k", AllowBareKeys = true });
            Require(reloadedRegistry.TryGetCommand("sc.hit", out var reloadedDef) && reloadedDef!.EffectiveShortcut == "<Control><Shift>r|j" && reloadedDef.HasOverride,
                "JsonShortcutOverrideStore did not persist and reload remapped shortcut.");

            // Clear shortcut -> removes native shortcuts and menu accel
            registry.ClearShortcut("sc.hit");
            Require(defHit.HasOverride && defHit.EffectiveShortcut is null && localController.GetNItems() == 0,
                "ClearShortcut did not detach native shortcuts.");
            Require(ReadMenuAccel(syncedMenu, 0) is null, "ClearShortcut did not clear menu item 'accel'.");

            // Reset shortcut -> restores default '<Control>r|k'
            Require(registry.ResetShortcut("sc.hit") && !defHit.HasOverride && defHit.EffectiveShortcut == "<Control>r|k",
                "ResetShortcut did not restore default shortcut.");
            Require(localController.GetNItems() == 2 && ReadMenuAccel(syncedMenu, 0) == "<Control>r",
                "ResetShortcut did not re-attach native shortcuts and menu accel.");

            // Close second window -> counts drop cleanly to 1
            secondWindow.Close();
            await secondLifetime.DisposeAsync();
            Require(defHit.InstantiatedScopeCount == 1 && defHit.ActiveShortcutCount == 1,
                $"Closing second window did not decrement counts (scope={defHit.InstantiatedScopeCount}, active={defHit.ActiveShortcutCount}).");

            // 6. Native Libadwaita Adw.ShortcutsDialog generation, localization, effective triggers & presentation
            var localizedDialog = testWindow.CreateShortcutsDialog(context, new Giral.Adwaita.AdwaitaShortcutsOptions
            {
                Localize = text => "[L]" + text
            });
            Require(localizedDialog is Adw.ShortcutsDialog, "CreateShortcutsDialog did not produce a native Adw.ShortcutsDialog.");
            var presentedDialog = testWindow.PresentShortcutsDialog(context);
            await dispatcher.InvokeAsync(static () => { });
            presentedDialog.ForceClose();
            await dispatcher.InvokeAsync(static () => { });

            // 7. Capture-phase shortcuts (Local + Capture and Managed + Capture / ActivePlayback)
            var captureHits = 0;
            var windowCaptureBefore = CountCaptureShortcutControllers(testWindow);
            Gtk.ShortcutController? rootCaptureController = null;
            await using (var captureLifetime = lifetime.CreateChild())
            {
                var captureActions = ActionScope.ForWidget(box, "cap", captureLifetime, dispatcher, registry);
                captureActions.Add("seek", () => captureHits++);
                var captureShortcuts = new Shortcuts(box, captureLifetime, Gtk.ShortcutScope.Managed, registry, CommandScopeKind.Activation, typeof(ActionChecks));

                // Managed + Capture (ActivePlayback) attaches a Capture controller on the root window
                captureShortcuts.Set("cap.seek", "Left|space", "cap.seek", ShortcutOptions.ActivePlayback);
                Require(CountCaptureShortcutControllers(testWindow) == windowCaptureBefore + 1,
                    "Managed + Capture shortcut did not attach a Capture controller to the root window.");
                rootCaptureController = FindCaptureShortcutControllerWithTrigger(testWindow, "Left");
                Require(rootCaptureController is not null, "Managed + Capture controller did not contain 'Left' trigger.");
                var leftShortcut = FindShortcutByTrigger(rootCaptureController!, "Left");
                var spaceShortcut = FindShortcutByTrigger(rootCaptureController!, "space");

                // Fires when widget is mapped and a button has focus
                button.GrabFocus();
                await dispatcher.InvokeAsync(static () => { });
                Require(leftShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, testWindow, leftShortcut.GetArguments()) && captureHits == 1,
                    "Root-capture 'Left' did not fire while mapped with Button focused.");
                Require(spaceShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, testWindow, spaceShortcut.GetArguments()) && captureHits == 2,
                    "Root-capture 'space' did not fire while mapped with Button focused.");

                // Blocked when a text input has focus
                entry.GrabFocus();
                await dispatcher.InvokeAsync(static () => { });
                Require(!leftShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, testWindow, leftShortcut.GetArguments()) && captureHits == 2,
                    "Root-capture 'Left' leaked into focused Entry!");
                Require(!spaceShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, testWindow, spaceShortcut.GetArguments()) && captureHits == 2,
                    "Root-capture 'space' leaked into focused Entry!");

                // Blocked when widget is unmapped/hidden
                button.GrabFocus();
                box.SetVisible(false);
                await dispatcher.InvokeAsync(static () => { });
                Require(!leftShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, testWindow, leftShortcut.GetArguments()) && captureHits == 2,
                    "Root-capture 'Left' fired while owning widget was unmapped!");
                box.SetVisible(true);
                await dispatcher.InvokeAsync(static () => { });

                // Local + Capture attaches a Capture controller directly to the widget
                captureShortcuts.Set("cap.local", "Right", "cap.seek", ShortcutOptions.Playback);
                var localCaptureController = FindCaptureShortcutControllerWithTrigger(box, "Right");
                Require(localCaptureController is not null, "Local + Capture shortcut did not attach a Capture controller to the widget.");
                var rightShortcut = FindShortcutByTrigger(localCaptureController!, "Right");
                button.GrabFocus();
                await dispatcher.InvokeAsync(static () => { });
                Require(rightShortcut.GetAction()!.Activate((Gtk.ShortcutActionFlags)0, box, rightShortcut.GetArguments()) && captureHits == 3,
                    "Local + Capture 'Right' did not fire.");
            }
            Require(CountCaptureShortcutControllers(testWindow) == windowCaptureBefore &&
                    FindCaptureShortcutControllerWithTrigger(testWindow, "Left") is null,
                $"Disposing Managed + Capture shortcuts did not detach the Capture controller from the root window (before={windowCaptureBefore}, after={CountCaptureShortcutControllers(testWindow)}).");
        }
        finally
        {
            testWindow.Close();
            try { Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    private static int CountCaptureShortcutControllers(Gtk.Widget widget)
    {
        var count = 0;
        var list = widget.ObserveControllers();
        for (uint i = 0; i < list.GetNItems(); i++)
        {
            if (list.GetObject(i) is Gtk.ShortcutController sc &&
                sc.GetScope() == Gtk.ShortcutScope.Local &&
                sc.GetPropagationPhase() == Gtk.PropagationPhase.Capture)
            {
                count++;
            }
        }
        return count;
    }

    private static Gtk.ShortcutController? FindCaptureShortcutControllerWithTrigger(Gtk.Widget widget, string expectedTrigger)
    {
        var list = widget.ObserveControllers();
        for (uint i = 0; i < list.GetNItems(); i++)
        {
            if (list.GetObject(i) is Gtk.ShortcutController sc &&
                sc.GetScope() == Gtk.ShortcutScope.Local &&
                sc.GetPropagationPhase() == Gtk.PropagationPhase.Capture)
            {
                for (uint j = 0; j < sc.GetNItems(); j++)
                {
                    if (sc.GetObject(j) is Gtk.Shortcut shortcut &&
                        string.Equals(shortcut.GetTrigger()?.ToString(), expectedTrigger, StringComparison.Ordinal))
                    {
                        return sc;
                    }
                }
            }
        }
        return null;
    }

    private static Gtk.ShortcutController? FindLocalShortcutController(Gtk.Widget widget)
    {
        var list = widget.ObserveControllers();
        for (uint i = 0; i < list.GetNItems(); i++)
        {
            if (list.GetObject(i) is Gtk.ShortcutController sc && sc.GetScope() == Gtk.ShortcutScope.Local)
                return sc;
        }
        return null;
    }

    private static Gtk.Shortcut FindShortcutByTrigger(Gtk.ShortcutController controller, string expectedTrigger)
    {
        for (uint i = 0; i < controller.GetNItems(); i++)
        {
            if (controller.GetObject(i) is Gtk.Shortcut sc &&
                string.Equals(sc.GetTrigger()?.ToString(), expectedTrigger, StringComparison.Ordinal))
            {
                return sc;
            }
        }
        throw new InvalidOperationException($"Expected shortcut with trigger '{expectedTrigger}' in ShortcutController.");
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
