# Model Removed (KI-18, #255)

> This model was part of the inert stub services and has been **removed**. This page is kept only so existing links do not break.

`ActionContext` (`VyralBot.Core/Models/ActionContext.cs`) was only used by the stub `TriggerEngine`/`ActionDispatcher` pair, which never executed a real action. It was deleted with them in #255 (KI-18). Workflow execution context now lives in `VyralBot.Workflows` (see `WorkflowRuntime` and its node-context types). See [Known Issues KI-18](../../AppDocs/reference/known-issues.md).
