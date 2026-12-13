# Self Fix on the VPS

The systemd timer checks blocked sprints every minute when idle. It identifies each failure by project, sprint, task, attempt and category, including unclassified agent errors. It waits while a project is running or has a pending resume. The model receives a factory source snapshot and selected, truncated error messages with common secrets redacted. Keep credentials out of the project logs.

## Repair workflow

1. Diagnose the first failure using task and sprint evidence. Record what remains uncertain.
2. Plan the smallest correction and choose who can act. Operator and provider prerequisites stay visible for intervention.
3. For a factory defect, request a patch confined to the allowed factory files. Verify it in isolation. On a local VPS, the deployment hook builds a release and the panel validates the failed attempt before scheduling a retry. Router changes require operator approval.
4. For an application defect on an existing task, request an assignment for its Architect instead of a patch. The panel attaches it to the same task and open bugs. The Architect requests a binding decision from BA before authorizing a correction. The assigned developer implements the approved change through the usual review and QA process. A refusal or missing decision blocks the change.

The panel permits one ordinary handoff per task. If a later attempt encounters a conflict with an accepted change, the panel permits one additional handoff for that conflict. Repeating the same request reuses the saved comment. Another conflict requires operator review.

### Rejected workspace conflicts

The host compares the original and accepted file hashes with the orchestrator's most recent `task.done` record for another completed task. Unverified changes stop the retry. For a verified conflict, the review snapshot and the developer's workspace start with accepted files and restore the other edits from the rejected attempt. Previous versions of the overlapping files are available for comparison under `.artifacts/rejected-source/<path>.txt`. The host excludes this directory from integration. The developer reconciles the changes after business and technical approval. The original workspace remains intact.

Every new Architect assignment, including planning, consultation and scope review, requires its own BA decision. The journal links the question and reply under `business-decision`. A continuation of the same assignment reuses that decision.

The Self Fix history includes the diagnosis, plan and owner when available. The planner requests a text plan and can recover readable steps from a list or structured response. A rejected workspace conflict follows the project review path even if the plan field is missing. Up to three attempts share completed steps on the same base. A verified patch can be reused after a deployment failure. Failure reports include the phase, invalid response fields and selected diagnostic codes without copying raw child-process output.

Run `python3 factory/self-fix/test_self_fix.py` from the repository root for isolated workflow regression tests.

The service defaults to observation. To allow repairs, configure /etc/softwarefactory-self-fix.env with SELF_FIX_ENABLED=1, SELF_FIX_REPO, SELF_FIX_BRANCH, SELF_FIX_VERIFY and SELF_FIX_DEPLOY. Provision a Git identity and authorized write access for the target branch. The installed source must be reconciled with the repository before enabling deployment. Protection on the target branch must permit the normal update workflow.

The verifier and deployer are trusted, operator-managed executables. The verifier accepts the candidate directory and base SHA. It must verify the candidate in isolation from the live installation and publication credentials, run the applicable factory tests and Snyk scan, and return nonzero on any failure. The deployer accepts the candidate directory, base SHA, published SHA, project, sprint and task. It must verify that the revision was published, build and activate the exact revision with rollback, and verify panel health. It must then confirm the same blocked sprint still requires retry, and submit one retry through the factory control plane. A superseded or running sprint is not eligible. The deployed revision and the retry result belong in its own audit log.

## Local deployment on the VPS

Set `SELF_FIX_LOCAL=1`, point `SELF_FIX_REPO` and `SELF_FIX_BRANCH` at a local seed checkout, and set `SELF_FIX_DEPLOY` to an installed executable copy of `deploy-local.py`. Self Fix overlays the current factory source on the checkout before proposing and testing a patch. The seed checkout supplies the rest of the build context. The service needs write access to the factory agent and orchestrator source directories, plus its systemd state directory. Set `FACTORY_SELF_FIX_STATE` for the panel to the same state directory.

The local deployer checks the affected files against the verified base, builds an immutable CLI release and sends a resume request to the panel. NuGet uses a writable HTTP cache under `STATE_DIRECTORY/nuget-http-cache` so auditing can refresh vulnerability data with a read-only home directory. The panel checks the project, sprint, task and attempt before it queues a retry with that CLI. The active revision is stored in the Self Fix state directory. When an operator deploys a different CLI manually, remove the active revision marker to return selection to `FACTORY_CLI_DLL`.

An application with all planned tasks complete can also enter deployment recovery after it exhausts the normal sprint budget with a failed deployment quality gate. The scanner records the exact deployment attempt and the host's direct-service failure. After a factory fix is verified and installed locally, the panel can authorize one correction sprint with that revision. If it fails, the last sprint records that automatic deployment recovery was used and an operator must start any further run.

Failed repairs do not repeat every minute. Inspect journald for softwarefactory-self-fix.service. After resolving the cause, remove only that incident's repair receipt from /var/lib/softwarefactory-self-fix to permit one more attempt.

## Public router repairs

Self Fix can prepare changes to `factory/public-router/router.mjs` and `router.test.mjs`. It runs the router tests in a temporary directory, runs the configured verifier, and saves the tested patch as `candidate-<incident>.json` in the Self Fix state directory. The history shows `awaitingRouterApproval` and lists the changed files. The operator reviews the saved patch and deploys an approved version through the normal router release process. The GitHub synchronization setting does not publish router candidates.

In the administrator panel, open Settings → Agent models → Self Fix to set the provider, model and reasoning. Empty overrides inherit the factory defaults. The service reads the profile from factory.json before the next Pi invocation.

GitHub synchronization is off by default. A verified patch waits in the service state directory. Enable synchronization from the Self Fix profile to retry verification and push it during the next eligible scan. Publication requires the same base commit and a sprint that still needs retry. If GitHub has moved, the saved patch stays pending for operator review. To retry a failed publication after resolving the cause, remove only that candidate's .publish receipt.
