# Self Fix on the VPS

The systemd timer checks blocked sprints every minute when idle. It identifies each failure by project, sprint, task, attempt and category, including unclassified agent errors. It waits while a project is running or has a pending resume. The model receives a factory source snapshot and selected, truncated error messages with common secrets redacted. Keep credentials out of the project logs.

## Repair workflow

When a developer reports both a missing external API contract and missing failure diagnostics, Self Fix can request one project Architect decision for the same failed attempt and open bug. The host checks the current sprint, attempt and matching developer comment before submitting a fixed diagnostic brief. The ordinary review flow remains in force for access, quota or business blockers. A previous Self Fix assignment prevents another automatic diagnostic handoff.

The Architect and implementer receive counts of outgoing .NET HTTP events from the Dev log tail, grouped into 15-minute UTC intervals for the hour before the report. Dispatches and response codes are counted independently. They do not prove which call failed. The host includes no raw lines, URLs or response bodies in this summary. For invoice work involving inFakt, the CLI includes a [reviewed REST v3 reference](../orchestrator/SoftwareFactory.Core/ApiContracts/infakt-v3.md) so a documentation outage need not prevent offline contract testing. Review the reference when the vendor changes its API.

Use synthetic requests, local fake transports and mail capture. Keep a diagnostic-only candidate open until the functional correction passes host verification, QA and review. For a previously recorded operator `noChange`, a deliberate `apiDiagnostics` escalation for that exact incident is required. The timer never schedules old operator incidents in bulk.

After an isolated repair, a new QA or Reviewer finding can return to the Architect when QA has verified progress since the last handoff. A repeated finding does not count as progress. The panel compares the summaries of blocking findings across attempts, ignoring their order, severity and evidence text. Subsequent cycles also require an Architect review decision for the new rejection. The saved candidate, managed database and local integration stubs are checked again. Each repair needs its own Architect approval and independent verification.

The Architect decides technical changes and whether to resume the project. The BA decides business questions only. If the Architect blocks a DevOps assignment for that exact attempt, the worker can request one host-only review from Factory Developer. A BA refusal alone cannot trigger that review. A separate receipt prevents repeat reviews. This review cannot re-submit the same application assignment or approve the task.

The panel keeps the original `.done` acknowledgement. A value of `queued` only confirms queue admission. A separate `.pending` record tracks the retry job. The panel confirms startup when a later sprint for the requested work appears in project state during the job. A job that finishes without that evidence is reported as blocked. Lost tracking after a restart is reported as interrupted. The worker collects the `.result` record on the next enabled scan and retains it as `.observed`. These checks never submit another retry. Older acknowledgements without a corresponding observation remain unconfirmed.

The portal separates project participants from three factory repair roles. Self Fix diagnoses incidents. If a proposed factory repair cannot be implemented, DevOps reviews environment and preview problems. Factory Developer can propose exact edits for a supported factory defect. Code-only cases go directly to Factory Developer. Each specialist uses its own model profile and assigned skills. Both operate on the read-only snapshot. Only the existing verifier and deployment hooks can activate a patch.

### QA infrastructure and failed repairs

The host can request DevOps directly when account preflight fails or two equivalent QA infrastructure blocks occur on the same candidate. The worker checks the failed attempt and the host's `execution.qaDevOpsRequested` flag. For a test-runner block it also requires two QA reports from that attempt. DevOps investigates the environment and identifies who can resolve the prerequisite. The normal verification, isolation and approval gates still apply.

An exhausted factory implementation or verification failure queues one read-only Factory Architect consultation on the next timer invocation. The original `failed` receipt is retained. The worker claims `factory-architect-<key>` before calling the model. A failed or interrupted consultation requires intervention. A new host strategy goes to Factory Developer, a project correction goes to the project's Architect and unavailable prerequisites remain with the operator or provider. The Factory Architect uses the `factoryarchitect` model profile, falling back to `architect` and then the defaults. It has separate instructions and skills.

Historical failures stay closed by default. To request a single alternate plan for an eligible failed factory repair, create `escalate-<key>.json` next to `repair-mail-triage-<key>` with `action` set to `factoryArchitect` and `incident` set to the exact array of project, sprint, task, numeric attempt and category. Use the existing receipt key. The matching history row must have owner `factory`, diagnosis and plan, and no changed files. Pending verified candidates and publication receipts prevent this recovery.

After an operator fixes a missing disposable Dev account binding, the same request with `action` set to `architect` can ask the project Architect to recheck the saved QA candidate. The worker verifies the QA blocker, workspace, baseline and checkpoint. A previous assignment requires an approved verification, subsequent QA approval and Reviewer findings before the failed attempt. The panel validates eligibility again under lock. This grants no application approval, requires no credentials in the request and never skips host tests, independent QA or review.

The host sends application changes to the project Architect. Missing credentials, unavailable provider services and unconfirmed isolation must remain explicit blockers. The dashboard hides the repair team from the project communication graph and shows a notice while a repair is active.

### Technical review when no patch is available

When a Developer or QA reports a technical verification blocker and Self Fix has no safe change, the worker can request one Architect review on the existing task. The request requires the blocked agent's comment, one matching workspace and its baseline. Prior Self Fix assignments, explicit refusals, provider restrictions, missing credentials and requests for real services prevent this automatic handoff. The Architect decides whether the saved candidate can resume under the approved requirements. BA decides business questions. Host, QA, Reviewer and integration checks remain mandatory.

Existing `noChange` receipts stay closed after an upgrade. To request a single review of an eligible historical incident, create `escalate-<key>.json` alongside the original `repair-mail-triage-<key>` receipt. Set `action` to `architect` and `incident` to the exact array of project, sprint, task, numeric attempt and category. The most recent matching history entry must have owner `operator` or `factory` and no files. The panel validates the project state again under the project lock. The worker preserves the original receipt and records the outcome in `specialist-<key>`. A queued assignment only authorizes review. Check the subsequent sprint observation to confirm startup.

### Isolated Dev for integration repairs

On Linux, set `enableRepairDev` to `true` in the host's `factory.json` to let a project implementer diagnose a saved candidate during an Architect-approved repair. The project needs a managed PostgreSQL plan, a supported API service, and both local browser integration stubs. The specialist worker requests a project repair through the panel. It never needs a database password, a Docker socket or production access. A previous verification-only handoff permits one additional repair when a later QA or Reviewer rejection remains open on the saved implementation.

The host runs a separate copy on the project's Dev route, with a disposable database and private invoice and SMTP stubs. Look for `task.repair.dev.ready` or `task.repair.dev.unavailable` in the project journal. A failed diagnostic launch still allows local fixes. Independent QA receives a new lease after host checks. Stage and Prod keep their own sessions and databases.

The host passes `FACTORY_QA_BINDING_SOCKET` to the assigned Pi process only. The test runner connects to the private Unix socket, sends no data and reads a single JSON response through EOF. Each request checks both public routes, process ownership, current PostgreSQL port mapping and a live backend connection, and local stub listeners. Require version 1 and `verified=true`. Match `devUrl`, `session`, `invoiceOrigin`, `smtpHost`, `smtpPort` and `smtpControlOrigin` against the actual test targets and both session headers. Reject mixed targets, stale sessions and missing evidence before writes. A successful response alone does not establish application settings. Verify the effective integration settings and payment isolation separately, use synthetic accounts and confirm capture in the test sinks. Never persist a socket path or reuse a previous lease.

For a historical factory refusal, the original receipt stays in place. An operator may request specialist review of one still-blocked incident by writing a JSON file named `escalate-<key>.json` in the worker state directory. Use the same key as the original `repair-mail-triage-<key>` receipt. Set `incident` to the exact array of project, sprint, task, attempt number and category, and optionally include a short `context` string without credentials. A matching historical entry must have outcome `noChange`, owner `factory`, no files and no previous specialist. The worker stores a separate specialist receipt and ignores repeat requests for the same incident.

1. Diagnose the first failure using task and sprint evidence. Record what remains uncertain.
2. Plan the smallest correction and choose who can act. Operator and provider prerequisites stay visible for intervention.
3. For a factory defect, request a patch confined to the allowed factory files. Verify it in isolation. On a local VPS, the deployment hook builds a release and the panel validates the failed attempt before scheduling a retry. Router changes require operator approval.
4. For an application defect on an existing task, request an assignment for its Architect. The panel attaches it to the same task and open bugs. The Architect requests a binding decision from BA only for a business question. A refusal or missing business decision blocks the affected change. The Architect decides how to proceed within the approved scope. The assigned developer implements the authorized change through the usual review and QA process.

The panel permits one ordinary handoff per task. If a later attempt encounters a conflict with an accepted change, the panel permits one additional handoff for that conflict. Repeating the same request reuses the saved comment. Another conflict requires operator review.

### Rejected workspace conflicts

The host compares the original and accepted file hashes with the orchestrator's most recent `task.done` record for another completed task. Unverified changes stop the retry. For a verified conflict, the review snapshot and the developer's workspace start with accepted files and restore the other edits from the rejected attempt. Previous versions of the overlapping files are available for comparison under `.artifacts/rejected-source/<path>.txt`. The host excludes this directory from integration. The developer reconciles the changes after the Architect authorizes the correction. The original workspace remains intact.

The Self Fix history includes the diagnosis, plan and owner when available. The planner requests a text plan and can recover readable steps from a list or structured response. A rejected workspace conflict follows the project review path even if the plan field is missing. Up to three attempts share completed steps on the same base. A verified patch can be reused after a deployment failure. Failure reports include the phase, invalid response fields and selected diagnostic codes without copying raw child-process output.

Run `python3 -B -m unittest discover -s factory/self-fix` from the repository root for isolated workflow regression tests.

The service defaults to observation. To allow repairs, configure /etc/softwarefactory-self-fix.env with SELF_FIX_ENABLED=1, SELF_FIX_REPO, SELF_FIX_BRANCH, SELF_FIX_VERIFY and SELF_FIX_DEPLOY. Provision a Git identity and authorized write access for the target branch. The installed source must be reconciled with the repository before enabling deployment. Protection on the target branch must permit the normal update workflow.

The verifier and deployer are trusted, operator-managed executables. The verifier accepts the candidate directory and base SHA. It must verify the candidate in isolation from the live installation and publication credentials, run the applicable factory tests and Snyk scan, and return nonzero on any failure. The deployer accepts the candidate directory, base SHA, published SHA, project, sprint and task. It must verify that the revision was published, build and activate the exact revision with rollback, and verify panel health. It must then confirm the same blocked sprint still requires retry, and submit one retry through the factory control plane. A superseded or running sprint is not eligible. The deployed revision and the retry result belong in its own audit log.

## Local deployment on the VPS

Set `SELF_FIX_LOCAL=1`, point `SELF_FIX_REPO` and `SELF_FIX_BRANCH` at a local seed checkout, and set `SELF_FIX_DEPLOY` to an installed executable copy of `deploy-local.py`. Self Fix overlays the current factory source on the checkout before proposing and testing a patch. The seed checkout supplies the rest of the build context. The service needs write access to the factory agent and orchestrator source directories, plus its systemd state directory. Set `FACTORY_SELF_FIX_STATE` for the panel to the same state directory.

The local deployer checks the affected files against the verified base, builds an immutable CLI release and sends a resume request to the panel. NuGet uses a writable HTTP cache under `STATE_DIRECTORY/nuget-http-cache` so auditing can refresh vulnerability data with a read-only home directory. The panel checks the project, sprint, task and attempt before it queues a retry with that CLI. The active revision is stored in the Self Fix state directory. When an operator deploys a different CLI manually, remove the active revision marker to return selection to `FACTORY_CLI_DLL`.

An application with all planned tasks complete can also enter deployment recovery after it exhausts the normal sprint budget with a failed deployment quality gate. The scanner records the exact deployment attempt and the host's direct-service failure. After a factory fix is verified and installed locally, the panel can authorize one correction sprint with that revision. If it fails, the last sprint records that automatic deployment recovery was used and an operator must start any further run.

For incident recovery, keep the original receipt and inspect journald for softwarefactory-self-fix.service. The one-time review procedure above preserves the history and prevents duplicate paid runs.

### Multi-file repairs

The worker can split a repair across up to three groups of six distinct files. The combined patch must fit in 40,000 bytes. Exact replacements support up to 24 non-overlapping edits. The worker applies each group to a private Git index, verifies the combined tree and prepares a single release. If a group or the verification fails, the worker publishes nothing. The optional GitHub publisher creates the commits locally and pushes the complete series once.

## Public router repairs

Self Fix can prepare changes to `factory/public-router/router.mjs` and `router.test.mjs`. It runs the router tests in a temporary directory, runs the configured verifier, and saves the tested patch as `candidate-<incident>.json` in the Self Fix state directory. The history shows `awaitingRouterApproval` and lists the changed files. The operator reviews the saved patch and deploys an approved version through the normal router release process. The GitHub synchronization setting does not publish router candidates.

## Model and GitHub synchronization

In the administrator panel, open Settings → Agent models → Self Fix to set the provider, model and reasoning. Empty overrides inherit the factory defaults. The service reads the profile from factory.json before the next Pi invocation.

Open **Settings → Synchronizacja z GitHubem** to allow or pause publishing independently of the selected model. The switch is off by default and records permission to publish. It does not configure or test repository access.

### Publish after local verification and deployment preparation

Keep the local deployment configuration above. Enable `SELF_FIX_GITHUB_OUTBOX=1` in `/etc/softwarefactory-self-fix.env`. Create `/var/lib/softwarefactory-self-fix/github-outbox` as `factory:factory` with mode 0750. New verified repairs enter this queue after successful local deployment preparation. Previously saved candidates are excluded. Pausing publication leaves queued patches on the VPS and keeps local recovery running.

1. Create a separate branch, for example `self-fix/ovh`, from the corresponding factory release. Give a dedicated [GitHub deploy key](https://docs.github.com/en/authentication/connecting-to-github-with-ssh/managing-deploy-keys#deploy-keys) write access to this repository. GitHub grants access at repository scope. The publisher accepts only a `self-fix/<name>` target and never force-pushes.
2. Keep the key and verified GitHub host keys in `/etc/softwarefactory-github/id_ed25519` and `/etc/softwarefactory-github/known_hosts`. Restrict this directory to root. Create `publish.env` there with `SELF_FIX_GITHUB_REPO=git@github.com:owner/repository.git` and `SELF_FIX_GITHUB_BRANCH=self-fix/ovh`. The optional web build variable `VITE_SELF_FIX_GITHUB_TARGET=owner/repository/self-fix/ovh` displays a link to this public branch.
3. Install `github-publish.py` next to the worker in `/opt/softwarefactory/self-fix` and install the two `softwarefactory-github` units in `/etc/systemd/system`. Run `systemctl daemon-reload` and `systemctl enable --now softwarefactory-github.timer`. The separate service reads the current switch and key through systemd credentials. The model and build do not receive the key.
4. Review `journalctl -u softwarefactory-github.service` and the target branch. The publisher applies only the new delta to the remote branch, without the private baseline. A conflict or failed push keeps the patch pending and stops later patches in that run. Reconcile the branch before retrying. Receipts under `/var/lib/softwarefactory-github` prevent repeated publication.

Run `python3 factory/self-fix/test_github_publish.py` on Linux for isolated Git tests.

### Publish before deployment

For this alternative, set `SELF_FIX_ENABLED=1`, `SELF_FIX_LOCAL=0`, `SELF_FIX_REPO` and `SELF_FIX_BRANCH` in `/etc/softwarefactory-self-fix.env`. The service account needs non-interactive clone and push access to the factory branch. Configure absolute executable paths for `SELF_FIX_VERIFY`, `SELF_FIX_PREFLIGHT` (compare the live base before pushing) and `SELF_FIX_DEPLOY` (deploy the published commit). Check that `softwarefactory-self-fix.timer` is active.

When publishing is paused in GitHub mode, verified patches wait in the service state directory. Enabling synchronization allows verification and a direct push during the next eligible scan. Publication requires the same base commit and a sprint that still needs retry. If the branch has moved, the saved patch stays pending for operator review. Check Self Fix history and the target branch for the resulting commit.
