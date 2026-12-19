# Create and edit a task

Open [Conditional Launch] on the [Utils] page.

### Create a task

1. Select [New task] on the toolbar.
2. On the [General] page, enter a name.
3. Select a priority.
4. To make the task active, keep [Run this task when a trigger is matched] selected.
5. Select if the task must stop after an error.
6. On the [Triggers] page, add a start condition.
7. On the [Actions] page, add the necessary actions.
8. Put the actions in the correct sequence.
9. Select [OK].

The application automatically gives a unique name. You can change this name.

### Edit and test a task

To edit a task, double-click it.

To test a task without a trigger:

1. Select the task.
2. Select [Run].

### Import and export

Select [Import task from file] or [Export selected task] on the toolbar. Each task is in one `.cdpitask` file.

Each import creates a new, disabled task. If the task stops the network service, save the task and select [Run] to review the request. Approval for a previous copy does not apply.

### Task reload limits

Each task file can use up to 1 MiB. When the tray reloads tasks for execution, it can load up to 256 files, 8 MiB and 4,096 task objects in total. Task objects include tasks, triggers, actions and parameters.

If a reload exceeds a limit, the tray keeps the last accepted tasks and logs the reason. You can still open the task editor and use valid files to reduce the size or number of tasks.

Next: [Triggers and actions](cdpiui://Help/ConditionalLaunch/TriggersAndActions/).
