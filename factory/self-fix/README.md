# Self Fix on the VPS

The systemd timer checks blocked sprints every minute when idle. It records each recognized incident once in its state directory and journals the project, sprint, task and category. It detects factory failures in the agent response contract, QA preview setup and contradictory scope decisions. Other errors still belong to ordinary sprint triage. No project error text is forwarded to the model.

The service defaults to observation. To allow repairs, configure /etc/softwarefactory-self-fix.env with SELF_FIX_ENABLED=1, SELF_FIX_REPO, SELF_FIX_BRANCH, SELF_FIX_VERIFY and SELF_FIX_DEPLOY. Provision a Git identity and authorized write access for the target branch. The installed source must be reconciled with the repository before enabling deployment. Protection on the target branch must permit the normal update workflow.

The verifier and deployer are trusted, operator-managed executables. The verifier accepts the candidate directory and base SHA. It must verify the candidate in isolation from the live installation and publication credentials, run the applicable factory tests and Snyk scan, and return nonzero on any failure. The deployer accepts the candidate directory, base SHA, published SHA, project, sprint and task. It must verify that the revision was published, build and activate the exact revision with rollback, and verify panel health. It must then confirm the same blocked sprint still requires retry, and submit one retry through the factory control plane. A superseded or running sprint is not eligible. The deployed revision and the retry result belong in its own audit log.

Failed repairs do not repeat every minute. Inspect journald for softwarefactory-self-fix.service. After resolving the cause, remove only that incident's repair receipt from /var/lib/softwarefactory-self-fix to permit one more attempt.


In the administrator panel, open Settings → Agent models → Self Fix to set the provider, model and reasoning. Empty overrides inherit the factory defaults. The service reads the profile from factory.json before the next Pi invocation.

GitHub synchronization is off by default. A verified patch waits in the service state directory. Enable synchronization from the Self Fix profile to retry verification and push it during the next eligible scan. Publication requires the same base commit and a sprint that still needs retry. If GitHub has moved, the saved patch stays pending for operator review. To retry a failed publication after resolving the cause, remove only that candidate's .publish receipt.
