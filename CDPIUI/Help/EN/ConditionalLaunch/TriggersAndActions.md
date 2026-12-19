# Triggers and actions

### Triggers

There are three trigger types:

| Trigger | Function |
| ------- | -------- |
| [Hot key] | Starts the task when you push the selected key combination. |
| [When process starts] | Starts the task after a process starts. |
| [When process stops] | Starts the task after a process stops. |

You can enter a process name with the `.exe` extension or without it. A delay makes sure that the process state did not change by accident.

More than one trigger operates with OR logic. Each trigger can start the task.

### Actions

Select an action. Then complete the fields that show. The application hides the fields that are not necessary.

The actions run from top to bottom. To change their sequence, use the arrow buttons.

Example:

1. Add a [Hot key] trigger.
2. Select a key combination.
3. Add the [Start component] action.
4. Select an installed component.
5. Save the task.
6. Select [Run] to test the task.

If [Stop task when an action fails] is selected, the actions after an error do not run.

[Stop network service] stops WinDivert and the components that use it. WinDivert remains registered.

In a protected installation, select the saved task and select [Run] to review the request in the tray dialog. The question appears above the task window with [No] selected. The message that the task was sent does not mean you approved it. Approval applies to that task and user. A change to the task, including enabling or disabling it, requires approval again. If approval is missing, the network service action fails and the tray reports that approval is required.

If you decline or the request times out, the tray skips all later service stops in that run. Other actions follow the task's error setting. Select [Run] again to review the request.
