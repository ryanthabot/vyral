# Service Removed (KI-18, #255)

> This service was an inert stub and has been **removed**. This page is kept only so existing links do not break.

The former `ActionDispatcher` (`IActionDispatcher`) never executed real behaviour: `TriggerEngine`'s event handler matched nothing (TODO), `ActiveTriggerCount` was hard-set to 0, and `FireTriggerAsync` dispatched a placeholder GUID; `ActionDispatcher` simulated work with `Task.Delay(100)`. Both were registered and started at boot with no production consumers and no tests.

**Replacement:** trigger→action behaviour lives in the Workflows engine — `VyralBot.Workflows` `WorkflowRuntime`, driven by `WorkflowTriggerService` (`VyralBot.UI/Services/WorkflowTriggerService.cs`). Any future trigger-layer design should build on that runtime, not on the deleted stubs. See [Known Issues KI-18](../../AppDocs/reference/known-issues.md).
