using System.Windows.Input;
using Giral;

internal static class ActionChecks
{
    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        var lifetime = new LifetimeScope();
        var actions = ActionScope.ForWidget(window, "gallery-checks", lifetime, dispatcher);

        try
        {
            var command = new CheckCommand();
            var commandAction = actions.Add("command", command);
            Require(commandAction.Enabled, "An executable command action was disabled.");
            command.CanExecuteValue = false;
            command.RaiseCanExecuteChanged();
            Require(!commandAction.Enabled, "Action enabled state did not follow CanExecuteChanged.");
            command.CanExecuteValue = true;
            command.RaiseCanExecuteChanged();
            Require(commandAction.Enabled, "Action did not re-enable after CanExecuteChanged.");
            commandAction.Activate(null);
            Require(command.ExecutionCount == 1, "Command action did not execute.");

            var typedCommand = new CheckCommand();
            var typedAction = actions.Add("typed", ActionParameter<string>.String, typedCommand);
            using (var parameter = ActionParameter<string>.String.Encode("typed-value"))
                typedAction.Activate(parameter);
            Require(typedCommand.LastParameter is string { } text && text == "typed-value",
                "Typed action did not deliver its decoded parameter to ICommand.");

            var stateExecutions = 0;
            var statefulAction = actions.AddStateful("state", ActionParameter<int>.Int32, 0,
                _ => stateExecutions++);
            using (var parameter = ActionParameter<int>.Int32.Encode(7))
                statefulAction.Activate(parameter);
            using (var state = statefulAction.GetState())
                Require(state?.GetInt32() == 7 && stateExecutions == 1,
                    "Stateful action did not execute and publish its new state.");
            using (var proposed = ActionParameter<int>.Int32.Encode(8))
                statefulAction.ChangeState(proposed);
            using (var state = statefulAction.GetState())
                Require(state?.GetInt32() == 8 && stateExecutions == 2,
                    "A native state change bypassed the command.");

            var asyncCompleted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var asyncAction = actions.AddAsync("async", ActionParameter<string>.String,
                (value, _) =>
                {
                    asyncCompleted.TrySetResult(value);
                    return ValueTask.CompletedTask;
                });
            using (var parameter = ActionParameter<string>.String.Encode("async-value"))
                asyncAction.Activate(parameter);
            Require(await asyncCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "async-value",
                "Async action did not execute its typed request.");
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
            Require(invalidTriggerRejected && shortcuts.Remove("runtime-remap"),
                "Shortcut remapping did not parse and retain its valid mapping.");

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

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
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
}
