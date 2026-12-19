## Problem

<!-- Explain the trigger, impact and expected result. -->

## Changes

<!-- List the resulting behavior and the affected boundaries. -->

## Verification

<!-- Give commands, results, tested SHA, environment and material limitations. -->

## Risk and recovery

<!-- Explain data, privilege, compatibility and rollout risks. Give a recovery procedure. -->

## Related work

<!-- Link a real issue in this fork, for example: Refs #123. -->

## Maintainer checks

- [ ] Link an open owning task with the complete contract in docs/task-lifecycle.md.
- [ ] Read back actual issue and Project fields; body classification alone is insufficient.
- [ ] Use exactly one canonical `type:` and one or more canonical `area:` labels. Remove unsupported labels with either prefix. See `docs/delivery-gates.md`.
- [ ] Set an assignee and the owning G1–G5 milestone.
- [ ] Add the PR to the delivery Project. Set Status, Priority, Area and Risk.
- [ ] Record dependencies and the previous status for blocked work.
- [ ] Complete independent review and resolve review conversations.
- [ ] Verify required checks on the final HEAD. Record native verification when relevant.
- [ ] Update EN/RU instructions and release notes when behavior changes.

An unchecked item is outstanding work. A merged PR does not complete a release gate by itself.

After acceptance, add the issue closing record and immediately close as completed with Project Status Done.
Keep broader integration or release work open when its own criteria remain incomplete.
