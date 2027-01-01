# Software Factory v2

Software Factory coordinates AI agents that turn a project goal into a running application. Start with a description or import an existing codebase. The agents define requirements, plan sprints, implement changes, write tests, and review each other’s work. The orchestrator tracks progress, merges accepted changes, and checks that each runnable release starts. Operators decide which release runs on Stage and Prod.

[More info (in Polish)](https://softwarestudio.dev)

[Quick start](#quick-start) · [Ubuntu installation](install.md) · [Control panel](control-panel/README.md) · [Architecture](#architecture) · [Agent roles](#agent-roles) · [Grafana](observability/README.md)

![Software Factory dashboard showing agent communication, token usage, costs, and project progress](docs/images/centrum-operacyjne.png)

*In this local example, QA is checking a task from the Frontend Developer while the Developer works on another task.*

The sidebar and project table show **work completed**. In the example, 11 of 17 tasks are done and 11 of 12 bugs are resolved. Together they account for **22 of 29 Kanban items (75.9%)**. The Application column shows runtime status separately.

## Quick start

You need a .NET SDK that supports `net10.0`, Git 2.38 or newer on `PATH`, Node.js, and Pi with a configured model and credentials. React projects also need npm. Use PowerShell on Windows or Bash on Unix. See [configuration](#configuration) for platform and model settings.

> [!IMPORTANT]
> Running `start` authorizes model usage, code execution, web research, and local services. The checked-in configuration enables `allowUnattendedStart` and sets `maxSprints` to `null`. A run can consume tokens across any number of sprints without prompting. Use `--max-sprints 1` to limit your first run to one sprint. Set `allowUnattendedStart` to `false` to require confirmation unless you pass `--allow-exec`.

### Create a project

From the repository root in PowerShell, check the installation and create a project.

```powershell
.\factory init
.\factory doctor
.\create my-project
notepad .\factory\projects\my-project\goal.md
```

Replace the entire template in `goal.md` with your goal and save it. For example, try a small task manager.

```markdown
Build a local task manager for one person.
Use ASP.NET Core on .NET 10 with C# and a React frontend in TypeScript.
Let me list tasks, add a task, mark it complete, and delete it.
Keep data in memory on the backend. Skip authentication and a database.
Reject blank titles and show useful errors and loading states.
Include backend and frontend tests and instructions for running the app.
Keep the first version simple and minimize dependencies.
```

### Run and inspect the project

```powershell
.\start my-project --max-sprints 1
.\factory status my-project
.\factory history my-project --agent ba --tail 10
```

Run `.\start my-project` to continue through the remaining sprints and launch the app. A single sprint may finish before the application is ready. You can also use `.\factory create my-project` and `.\factory start my-project`. Planning and implementation run automatically.

On Linux or macOS, use the shell launcher. See [platform support](#platform-support) for launch limitations.

```sh
./factory.sh create my-project
# Replace the template in factory/projects/my-project/goal.md and save it.
./factory.sh start my-project --max-sprints 1
```

The launchers require no PATH changes. In PowerShell, use `.\start` because `start` is a shell alias. When invoked from inside a project, `start` can infer the project name. The Node launcher in `factory/cli-bootstrap.mjs` hashes the sources, builds the CLI in `.artifacts/factory-cli/<hash>/` only when needed, and runs its DLL with `dotnet`. Each build has its own output directory.

## Import an existing application

1. In the control panel, select **New project**, name the project, describe the changes you want, and attach a ZIP archive from Software Factory or your repository.
2. Select **Create project** to save the sources and goal for later. To start immediately, enable the option to run after creation, confirm code execution and model usage, and select **Create and run**.
3. The Business Analyst (BA) inspects existing features, rules, and tests. The imported code analysis links findings to source files. The BA then defines the target requirements and the Architect plans the changes.
4. Agents implement, test, and review the changes. Check the quality panel for available Snyk results. QA tests on Dev. Select a verified release in **Wersje aplikacji** to deploy it to Stage or Prod.

Each import creates a new project. Limits are **50 MiB compressed, 200 MiB extracted, 32 MiB per file, and 10,000 entries**. The importer skips factory history, the previous goal, `.git`, `node_modules`, `bin`, `obj`, and `.env` files, among other exclusions. It rejects encrypted archives and links.

> [!WARNING]
> Only upload trusted code. Remove passwords, keys, and customer data from file contents as well as filenames. The filename filter cannot detect embedded secrets. Starting the factory can run project scripts and send code to model providers and Snyk.

## Architecture

The control panel submits commands to an API that starts the CLI. You can also invoke the CLI directly. Both paths use the same orchestrator and project files.

```mermaid
flowchart TD
    Panel["Control panel · React and TypeScript"] --> API["Panel API · ASP.NET Core"]
    API --> CLI["Factory CLI"]
    Terminal["Operator terminal"] --> CLI
    CLI --> Engine["Orchestrator · C# / .NET 10"]
    Engine <--> State[("Project state and history")]
    Engine <--> Team["AgentCoordinator"]
    Team <--> Pi["Pi RPC processes and AI models"]
    Engine --> Work["Git worktrees and QA preview"]
    Work --> Gate{"Tests, QA, and review"}
    Gate -->|Changes requested| Engine
    Gate -->|Approved| Merge["Local Git merge and verification"]
    Merge -->|Tasks remaining| Engine
    Merge -->|Scope complete| Release["Regression tests and service plan checks"]
    Release -->|Approved| Runtime["Dev"]
    Release -->|Verified| Versions["Application releases"]
    Merge -->|Runnable and verified increment| Versions
    Versions -->|Operator selects a version| Stage["Stage"]
    Versions -->|Administrator selects a version| Prod["Prod"]
    State -.->|Sprint blocked| Fix["Self Fix monitor"]
    Fix -.->|Repair decision| Engine
    State -.-> Collector["Observability collector"]
    Collector --> PG[("PostgreSQL")] --> Grafana["Grafana"]
```

The [interactive architecture guide](docs/architektura.html) maps the components, describes ten roles, and walks through sample tasks. Open the file in a browser after cloning the repository. It works offline and supports PDF export.

### How agents work together

1. **Plan.** The BA defines requirements and acceptance criteria. The Design System agent prepares the project's visual requirements. The Architect consults the BA on business decisions, splits the work into tasks, defines dependencies, and assigns file ownership.
2. **Implement.** Developers and Frontend Developers share up to five slots per project. Each implementation attempt has its own Git worktree. Handoff to QA frees a developer slot, while the files stay reserved through verification and integration.
3. **Verify.** A single QA slot per project checks the criteria and records scenario results, including Playwright tests. The Reviewer independently evaluates the changes. When enabled, Code Quality interprets analysis results.
4. **Release.** The Deployer prepares the service plan and scripts. After verification, the host starts the environments and checks HTTP readiness. The Log Analyst examines selected runtime events. Automatic runs stop short of production.
5. **Resolve blockers.** Self Fix investigates factory failures and proposes fixes for verification. The Architect decides how to repair a task and whether to resume the project. The BA decides business questions such as changes to user journeys or acceptance criteria. Technical retries, infrastructure and file ownership stay with the Architect.

### Planning large projects

If the initial plan exceeds the model’s response limit, the orchestrator asks the Architect for an outline with dependencies and final test commands. The Architect then expands three tasks at a time. If a batch still exceeds the limit, the orchestrator reduces it to two tasks and then one. All batches use the same BA decision.

The orchestrator saves validated batches in `.factory/planning-parts.json`. On resume, the BA checks the outline against the requirements. Changes to the goal or planning context invalidate the saved batches. If even one task exceeds the response limit, completed batches remain available for the next attempt. The first sprint starts only after the entire plan passes validation.

### Source map

| Area | Entry points |
|---|---|
| Panel and command queue | [React UI](control-panel/web/src/main.tsx) · [CommandQueue](control-panel/Api/CommandQueue.cs) |
| Startup and sprints | [Factory CLI](factory/orchestrator/SoftwareFactory.Cli/Program.cs) · [FactorySprints](factory/orchestrator/SoftwareFactory.Core/FactorySprints.cs) |
| Roles and communication | [Agent instructions](factory/agents/) · [AgentCoordinator](factory/orchestrator/SoftwareFactory.Core/AgentCoordinator.cs) · [PiAgentRunner](factory/orchestrator/SoftwareFactory.Core/PiAgentRunner.cs) |
| Concurrency and integration | [ProjectTaskPipeline](factory/orchestrator/SoftwareFactory.Core/ProjectTaskPipeline.cs) · [WorkspaceManager](factory/orchestrator/SoftwareFactory.Core/WorkspaceManager.cs) |
| Repairs and observability | [Self Fix](factory/self-fix/README.md) · [Collector and Grafana](observability/README.md) |

The orchestrator stores the goal in `factory/projects/<project>/goal.md`. Within that project, `.factory/state.json` holds current state and `.factory/history/events.jsonl` records events. Working copies live in `factory/workspaces/<project>/`. A separate PostgreSQL database stores metadata for Grafana.

The preferred application stack is **ASP.NET Core, React, TypeScript, and Vite**. The previous version in `../SoftwareFactory` runs independently.

## Configuration

`.\factory init` creates missing directories, configuration, and role definitions while preserving existing files. The `start` command also adds missing role definitions. Run `.\factory doctor` to check configuration, role files, the Git version, and Pi startup. Verify your Pi credentials and model separately with `pi --version`, `pi --list-models`, and interactive Pi or `pi auth login <provider>`.

These example settings illustrate the structure of [factory/factory.json](factory/factory.json). Check that file for the active role profiles and limits.

```json
{
  "maxParallelDevelopers": 5,
  "maxAttempts": 3,
  "maxQaRetries": 3,
  "maxSprints": null,
  "maxTasksPerSprint": 5,
  "maxConversationRounds": 3,
  "agentTimeoutSeconds": 14400,
  "maxLogAnalysesPerRun": 3,
  "logAnalysisIntervalSeconds": 30,
  "logAnalysisTimeoutSeconds": 90,
  "piExecutable": "pi",
  "piCliPath": null,
  "nodeExecutable": "node",
  "provider": null,
  "model": null,
  "thinking": "low",
  "agentProfiles": {
    "frontendDeveloper": { "thinking": "medium" }
  }
}
```

The Agents view and `factory agents` show the model, provider, and reasoning level for each role. A profile inherits global settings and can override `model`, `thinking`, or `provider` together with `model`. Supported levels are `off`, `minimal`, `low`, `medium`, `high`, `xhigh`, and `max`. Pi or the model may limit the effective level. The panel separately shows the last recorded model and the Pi session level when available. Private reasoning stays hidden.

With both `provider` and `model` set to `null`, roles without overrides use Pi’s real defaults. Pin a specific model for reproducibility. Keep keys out of the repository and command arguments. On Windows, `piCliPath` can point to `pi-launcher.js` or `dist/cli.js`. Relative paths resolve from `factory/`.

### Platform support

The generated scripts use `pwsh` or `powershell` on Windows and Bash on Unix. The detached supervisor supports Windows and Linux. Linux requires `setsid` for its separate session and process groups. On other platforms use `--foreground`. Strict startup script checks currently require Windows or Linux. Record any platform that was left untested.

### Context7 documentation

With `context7Enabled: true`, agents can use `context7_resolve` and `context7_docs`. The extension limits access to two read operations at `https://mcp.context7.com/mcp`. Other MCP servers and automatically loaded Pi extensions remain disabled. LogAnalyst and CodeQuality have no Context7 access. For gaps in the public index, agents should consult vendor documentation or state that a source was unavailable.

Optionally set `CONTEXT7_API_KEY` in your private shell environment **before** starting the CLI or panel. Keep it out of configuration and source files. The key goes only in the Context7 request header. Anonymous access may be rate-limited. Queries go to an external service. Use public library names, versions, and brief technical questions. Exclude secrets, private code, logs, and customer data. Set `context7Enabled: false` to disable queries.

For mail and payment integrations, agents check SDK versions and official APIs. Local runs and verification use mocks or provider test modes. Real recipients, charges, and production keys stay out of these runs. The operator chooses the provider and separately authorizes live operation.

## Agent roles

| Role | Instructions | Responsibility |
|---|---|---|
| Business Analyst (BA) | [ba.md](factory/agents/ba.md) | Comparable products, users, value, MVP scope, sources, risks, and metrics |
| Design System | [designsystem.md](factory/agents/designsystem.md) | Project-specific UI requirements, visual preferences, semantic colors, components, and accessibility |
| Architect | [architect.md](factory/agents/architect.md) | Technical decisions, task dependencies, scope of repairs and project resumption within approved requirements |
| Developer | [developer.md](factory/agents/developer.md) | Backend, integration, and cross-cutting changes with tests |
| Frontend Developer | [frontenddeveloper.md](factory/agents/frontenddeveloper.md) | React, TypeScript, reusable components, and responsive interfaces |
| QA | [qa.md](factory/agents/qa.md) | Acceptance criteria, test execution, and defect reports |
| Reviewer | [reviewer.md](factory/agents/reviewer.md) | Independent read-only review of changes, including deployment scripts |
| Deployer | [deployer.md](factory/agents/deployer.md) | Local startup and test scripts, runbook, and service plan |
| LogAnalyst | [loganalyst.md](factory/agents/loganalyst.md) | Read-only runtime log analysis for evidence-backed bug reports |
| CodeQuality | [codequality.md](factory/agents/codequality.md) | Read-only assessment of Roslyn, test, and Snyk results |
| Self Fix | [selffix.md](factory/agents/selffix.md) | Investigation of factory failures and proposed repairs |

### Project design system

On a new project, `start` runs Design System after business analysis and before architecture planning. It reads the goal, any existing application styles, and your answers. Each project has its own design. An API-only project without a visual interface can skip the palette.

Include both style and colors in the goal to avoid an extra question. For example, “Use a compact editorial layout with navy text, white surfaces, and teal actions.” If either decision is missing, the factory pauses. The agent can choose for you if you explicitly ask it to.

- In the control panel, open the project, answer the design question, save the reply, and start the sprint. Under **Project requirements → Design system**, review the visual direction, color swatches, typography, spacing, responsive layout, component states, and accessibility checks.
- In an interactive terminal, answer the question to continue or press Enter to pause. In unattended mode, the command returns exit code 2. Run `factory status my-project` for the request ID, then `factory design-answer my-project --request <id> --answer "Choose the colors for me"`. Resume with the original `start` or `run` command.

Waiting for a reply consumes no further model calls. After you answer, the agent completes the brief using the saved BA analysis. The factory stores it in the project state and publishes `docs/business/design-system.md`. A goal change before implementation resets the brief. The host supplies the saved requirements to planning, implementation, QA, and review across subsequent sprints and retries. For advanced or older plans without a design, the factory checks for frontend tasks before implementation.

### Frontend design and review

The Frontend Developer receives tasks whose source files are entirely under `src/frontend`. These tasks may include tests and documentation. The Developer handles backend and mixed tasks. Both roles use isolated copies and go through the same host checks, QA, and review.

Follow the project's saved design system. Reuse shared theme tokens and components across screens. Respect existing branding and use original layouts and assets. Product pages can feature large images. Dashboards and task-based applications should prioritize efficient workflows.

Use consistent design tokens, reusable components, complete screen states, responsive layouts, and accessible forms and navigation. The target is WCAG 2.2 AA. The Architect specifies testable UI criteria. QA and the Reviewer assess consistency, responsiveness, and accessibility. When browser tools are available, developers and QA check mobile, tablet, and desktop layouts. Document any missing checks. A successful build alone cannot verify the UI or establish accessibility compliance.

Role definitions take effect on subsequent calls. To refresh existing screens, stop the application, describe the scope in `docs/feedback.md`, and run `start` again. For a custom `--root`, update its `agents/` files directly. The `init` command preserves existing definitions.

### Business research

The BA uses read tools and Bash to fetch public pages, for example with `curl`. It has no dedicated write or edit tools and must leave the application unchanged. Bash can still write files. The BA runs in a separate snapshot and the host publishes only its structured result.

- `docs/business/context.md` explains the business context, constraints, and sources.
- `docs/business/research.json` contains structured findings.
- `.factory/history/ba.jsonl` records prompts, public responses, and tool activity.

Each source includes a URL, title, findings, and retrieval time. The BA should cite only pages fetched during the current run, distinguish facts from hypotheses and recommendations, and disclose any offline analysis without sources. The host checks citation format. Operators should still verify claims against the pages. Treat external content as untrusted data.

## Pi agent skills

As an administrator, open **Settings → Agent skills**. Choose **Add skill** or **Import SKILL.md**, review the instructions, select roles, and choose **Save skill**. You can save an unassigned skill in the library or disable it while keeping its role assignments. The Playwright example is an editable draft.

Import a single UTF-8 Markdown file up to 32 KiB. Its header has two fields. The name must contain 1–64 lowercase Latin letters, digits, or single hyphens. The description should explain what the skill does and when to use it. Here is an example for QA and the Reviewer.

```markdown
---
name: acceptance-coverage
description: When reviewing tests, compare coverage against the task’s acceptance criteria.
---

For each criterion, identify the test and the evidence that it ran.
List any cases you could not verify separately and explain why.
```

All projects share the same library. At startup, the orchestrator passes Pi only the enabled skills assigned to the role. Pi reads each description and decides when to load the instructions. Assignments leave role permissions and mandatory verification steps unchanged. Self Fix reads assignments at the start of each attempt. Processes already running during an engine update finish with the earlier code.

Use only trusted instructions and keep credentials out of them. Importing a skill installs no scripts or packages. The library in `factory/.agent-skills/` stays outside Git and project archives. Back up this directory with its version history. Removing a skill ends its assignments, but active processes may still need earlier versions.

## How a run works

The `start` command reads the current goal, runs BA research, prepares the project design system, and asks the Architect for contracts, tasks, and dependencies. Independent tasks run in parallel. Each change passes through **host build and tests → QA → host build and tests → Reviewer → integration**.

After integration, the host verifies the entire project. The Code Quality Engine combines Roslyn, recorded test results, and applicable Snyk scans. The Deployer prepares scripts and instructions. The host tests the scripts and service plan before review and again after integration. The supervisor then starts the services, checks HTTP readiness, and reports addresses and log locations. LogAnalyst can flag potential defects.

### Goals and older projects

Both `start` and `plan` reread `factory/projects/<project>/goal.md`. A blank file or unchanged template stops execution before any model call. Synchronization updates `docs/goal.md`. Older projects without a root goal file continue to use that copy. Missing BA and deployment fields in older state files default to `pending`.

Changing the goal before the first implementation attempt resets the plan and BA context on synchronization. After work begins, restore the original goal or create a new project. Use feedback for incremental changes.

For a previously completed project, stop any manually launched frontend or backend to free the ports, then run `.\start my-project`. The BA fills in missing context. Accepted tasks and completed architecture remain intact. The Deployer prepares any missing scripts and the host launches the application.

### MVP and correction sprints

1. The BA and Architect prepare the initial context and ordered MVP backlog. Later sprints reuse that work. The Architect reviews the backlog, open bugs, and new feedback to select a coherent result, such as a catalog API, screen, and tests.
2. The host checks dependencies and the task cap. New configurations default to six tasks per sprint. The checked-in configuration sets five. If the proposed scope omits every ready fix, the host selects one and records the adjustment. When only foundations fit, the report identifies the next demonstrable feature.
3. QA or Reviewer rejection opens a bug with specific feedback. By default the host stops after **three consecutive attempts without progress on the same task**. A first implementation change or regression test with an assertion in a given scope, an improved host check with preserved coverage, or advancing from QA rejection to review resets the streak. Restoring a saved file or rephrasing a blocker earns no credit. The lifetime attempt count stays visible.
4. The host carries the streak across automatic correction sprints in the same run. It records `noProgressAttempts` and `progressEvidence` in the task journal. A blocked developer can continue from a valid partial change. Every candidate still needs verification, QA and review. Scope, infrastructure and safety failures can stop work earlier.
5. After all tasks pass, the host runs final regression tests. A failure opens a bug and a scoped task such as `repair-0001`. The next sprint takes it through implementation, tests, QA, review, and integration.
6. Rejected deployment scripts or failed script checks go back to the Deployer in a new sprint. When all checks pass, the CLI starts Dev and leaves the selected Stage and Prod releases in place.

By default, the next sprint starts automatically. With `maxSprints: null`, corrections can continue consuming tokens until completion, manual intervention, or a safety stop. Limit a single run to 1–20 sprints with `--max-sprints N`.

```powershell
.\start web-shop1
.\factory sprints web-shop1
.\factory sprints web-shop1 --id sprint-0002
.\factory bugs web-shop1

# Override the task limit for one run.
.\start web-shop1 --tasks-per-sprint 6
```

### Requests for additional files

If a fix requires access beyond `ownedPaths`, the Developer, QA, or Reviewer can submit a justified `scopeRequest`. The Architect assesses it in a read-only consultation. The host can grant up to three specific files from the accepted snapshot under `src/`, `tests/`, or `docs/`, including an existing Playwright configuration or test entry point.

Directories, hidden paths, factory metadata, and files outside the project are excluded. Prior ownership and an open bug are optional. Any supplied `bugId` must identify an open bug for that task. Existing test coverage must be preserved.

If another owner has yet to start and is outside the current parallel group, the host can make that task wait for the fix. Started tasks and checkpoints retain their dependencies. Grants appear in history and take effect on the next attempt, or in the next correction sprint if the last attempt was used. All verification steps still apply. After a persistent block, `--retry-failed` checks the blocker before scheduling parallel work.

### Submit feedback

Append requests to the project’s **`docs/feedback.md`** below the last `____` marker.

```markdown
- Let me filter catalog items by category.
- Update the cart total immediately when I change a quantity.
```

Before each sprint, the Architect receives the unread portion together with the code and backlog. Each line becomes a new task, a link to existing work, an explanation of why the request is already covered or obsolete, or a request for a missing decision. Script issues become bugs on the virtual `deployment` task.

The host validates tasks, dependencies, acceptance criteria, verification commands, and ownership. It protects accepted tasks and final checks. After saving the plan and analysis, it adds a marker with an ID and a link such as `docs/feedback/feedback-0001.md`. **A marker confirms analysis only.** Accepted feedback travels with the task to the Developer, QA, and Reviewer.

You can append requests while agents work. During analysis, the marker goes before any new unread text. Feedback detected before the run ends can trigger another sprint within the remaining budget. Later additions wait for the next `start`.

- Append corrections below the marker. Editing text under analysis prevents plan acceptance. LF and CRLF conversions are tolerated.
- A saved receipt lets the host restore a missing acknowledgment after a crash without duplicating tasks. Backups live in `.factory/feedback/`. Invalid Architect responses leave the feedback unread.
- Each analysis accepts up to 32,000 characters and 100 nonblank lines. The file limit is 512 KB. Sprints with tasks or new feedback incur an additional Architect call.
- Keep secrets out of feedback. The model and public project history receive the text and analysis.

### Bug tickets

An `approved=false` decision creates a persistent `type=bug` ticket linked to the task and sprint. It records the report, files, missing test evidence, author, attempt, and dates. This includes Reviewer rejections of scripts. The host files its own tickets for failed verification commands and deduplicates identical open reports.

```powershell
.\factory bugs web-shop1
.\factory bugs web-shop1 --id bug-0001
# Import earlier QA and Reviewer rejections without a model call.
.\factory bugs web-shop1 --sync
# Resume after reviewing the tickets.
.\start web-shop1
```

Tickets live in `.factory/state.json` and `docs/tasks/bugs/bug-0001.md` with a corresponding JSON file. The lifecycle is **Open → InProgress → Resolved**. The Developer receives every open ticket for the task. Resolution requires fresh tests, QA and Reviewer approval, and successful integration. A failed attempt reopens the ticket. Exhausting the attempt budget leaves dependent work blocked.

Fixes normally stay with the original task. A final regression after all tasks pass gets its own `repair-*` task. On a quality retry, the host restores the previous code, tests, and comments in a fresh workspace after ownership and conflict checks. This also works for older records with an identifiable attempt workspace. Conflicts or unauthorized changes stop restoration. Databases, `node_modules`, and external command effects are outside recovery.

## Reports

### Sprint summaries and application versions

Each sprint writes state to `.factory/state.json` and reports to `docs/sprints/sprint-0001.md` and `.json`. Start with **`docs/summary-sprint1.md`**, then `summary-sprint2.md`, and so on. History records include `sprintId`. The `status` command shows the latest sprint and version.

Even failed or interrupted sprints receive a Markdown summary. It includes the goal, demo steps, scope, feedback, bugs, task results, Developer report, QA and Reviewer comments, changed files, commands and exit codes, blockers, remaining work, and instructions for seeing the result. Rejected work stays out of the delivered feature list.

Versions such as `0.1.1` identify accepted sources by a SHA-256 fingerprint of `src/`, `tests/`, and `scripts/`, excluding build and runtime artifacts. Only source changes advance the version. The host stores it in `docs/application-version.json` and leaves project and package versions alone. This identifier provides neither a binary archive nor deployment rollback.

Reports distinguish configured addresses, HTTP-confirmed URLs, failed launches, and stopped applications. The CLI records the version, URL, and observation time after launch and `Stopped` after Ctrl+C. Reports flag URLs from previous versions and sprints without deployment. A demo plan describes what to try. Browser test results provide separate evidence.

To regenerate old reports from recorded data without a model call, run the following command while the project lock is free.

```powershell
.\factory sprints web-shop1 --sync
```

Missing historical test results, versions, and URLs stay unknown.

### Final report

After all tasks and deployment checks pass, `start` writes **`factory/projects/<project>/docs/raport-koncowy.html`**. Open it locally for task, sprint, and bug counts, verification history, commands, script paths, and local addresses. Test counts come from recognized VSTest, Vitest, and Playwright summaries. Repeated executions count separately. Host commands have their own count. Missing or unsupported results stay unknown.

Refresh a completed project’s report with `.\factory.cmd report my-project` or `./factory.sh report my-project`. This runs without agents or application startup.

### Application test report

Expand the application test report in project details. It opens the latest complete final verification with test results, even if some failed. Run history includes task checks, QA sessions, and interrupted verifications. The panel retains up to 30 entries in the view, including the latest complete run and the latest available E2E results.

- **Pass rate** divides passed tests by executed tests. Skipped tests are excluded. A test that passes on retry counts once. Expand a scenario for failed attempt dates and retry history.
- **Traceability.** QA writes Playwright scenarios in `tests/browser` for browser-verifiable criteria. The `requirement` annotation combines the task ID and one-based criterion number, such as `task-101#2`. The `description` annotation describes the action and expected result in Polish. See the [QA instructions](factory/agents/qa.md). Other criteria use unit or integration tests.
- **Evidence.** When recording is enabled, the host checks new `*.spec.*` and `*.test.*` files in `tests/browser`. A missing passing result, description, or valid link gives QA one additional attempt on the same copy. An executed failing test counts toward E2E coverage and still shows a failure.
- **Sources.** The panel uses Playwright Test runs by QA or the host and supported tool summaries. An operator’s `PW_TEST_REPORTER` takes precedence. Custom reporters and older projects may lack scenario details. Totals alone cannot recover names or descriptions.

See `.factory/history/test-runs.jsonl` and `.factory/history/last-full-test-run.json`. Keep the file, Playwright project, and test title stable so the history can match scenarios across changes.

## Code Quality Engine

With `codeQuality.enabled=true`, the host analyzes integrated code after each accepted sprint. Final verification adds Snyk scans before the Deployer runs. If final tests fail, the report keeps available test and Roslyn results and skips Snyk and deployment preparation. The optional CodeQuality agent (`agentEnabled`) recommends improvements based on measurements. It cannot run commands, edit files, or decide whether deployment proceeds.

| Check | What the report measures |
|---|---|
| Roslyn and MSBuild | Compiler diagnostics, project references, and semantic dependencies between analyzed classes in `.csproj` projects at the root and under `src/` and `tests/`. Analysis uses the project default configuration, usually Debug. Restore packages during normal verification. An incomplete load yields `partial`. |
| Complexity and size | Complexity starts at one and increases with branches, loops, switch cases, catches, and logical or null-coalescing operators. Lines with tokens count, including braces. Blank lines and comment-only lines are excluded. Nesting tracks control structures. Parameter counts come from declarations. |
| Tests | Recorded host exit codes and recognized .NET/VSTest, Vitest, or Playwright counts. Check the recorded timestamp. Missing summaries cannot establish a pass. |
| Snyk | Dependency scans and, for imported projects or C# sources under `src/`, source analysis. The report lists each result separately. |

Metrics cover methods, constructors, operators, and local functions with bodies, plus each class declaration, including separate partial declarations. Generated files are excluded. Default advisory thresholds are complexity 10, 60 lines per method, 400 lines per class, five parameters, and four nesting levels.

`failOnCompilerErrors: true` blocks deployment on compiler errors in a complete C# analysis. `requireCompleteRoslyn: true` also blocks partial results. Host verification, QA, and review remain mandatory.

### Architecture dashboard

Open **Architektura projektu** on the project page. **Jakość kodu projektu** keeps the compiler diagnostics, complexity, test and Snyk results. The host checks architecture rules against integrated code after each sprint, even with `codeQuality.enabled=false`.

For new projects the Architect defines `plan.fitness` from the goal, ADRs and production folders. For a legacy plan without rules, the Architect adds them at the next sprint planning session. To request them sooner, [refresh the report](#refresh-the-report) with both `codeQuality.enabled` and `codeQuality.agentEnabled` set to `true`. This can incur Architect and CodeQuality agent costs and run configured Snyk scans. Until a project policy is available, the host applies advisory baseline rules.

#### Project fitness functions

The Architect supplies 1–64 named folders and 3–32 rules, including a module-specific rule. The longest matching folder wins. For files outside these folders the host infers modules from paths. This example shows the `fitness` field of a project plan.

```json
{
  "fitness": {
    "modules": [
      { "name": "Domain", "path": "src/Domain" },
      { "name": "Infra", "path": "src/Infrastructure" }
    ],
    "rules": [
      { "id": "FF-01", "title": "Domain must not depend on Infra", "kind": "forbiddenDependency", "from": "Domain", "to": "Infra", "severity": "error" },
      { "id": "FF-02", "title": "No module cycles", "kind": "cycles", "limit": 0 },
      { "id": "FF-03", "title": "Checkout P95 within 300 ms", "kind": "performanceP95", "limit": 300 }
    ]
  }
}
```

| Scope | Rule kinds |
|---|---|
| Dependencies | `forbiddenDependency`, `forbiddenNamespace` (external C# namespace prefix), `cycles`, `stableDependencies` |
| Module thresholds, optionally scoped by `from` | `maxCe`, `distance`, `minCohesion`, `publicApi` |
| Change and risk | `regression`, `apiCompatibility` (removed C# signatures), `criticalVulnerabilities` (both Snyk scans), `changeImpact`, `reworkRate`, `defectDensity`, `churn` |
| Test evidence | `databaseOwnership`, `isolation`, `performanceP95` (ms), `coverage`, `observability`, `adrCompliance`, `technology` |

For test evidence, a successful host verification of integrated code must print `SF_FITNESS <id> <value>` on its own line, e.g. `SF_FITNESS FF-03 245.7`. Use nonnegative numbers, a dot for decimals and a fraction from 0 to 1 for coverage. The host takes the worst observed value. `coverage` and `minCohesion` set minimums. Other limits are maximums.

Reserve `severity: "error"` for owner-required deployment gates. A measured breach produces `FAIL` and blocks deployment. The default severity produces an advisory `WARNING`.

#### Reading the dashboard

- **Fitness functions** shows each rule, evidence and advice. The score is the percentage of measured rules that pass. Missing evidence, incomplete graphs or a missing comparison can yield `NOT MEASURED`, excluded from the score. New violations count previously passing rules that now fail or warn.
- **Moduły** and **Macierz DSM** show production dependencies. Afferent coupling (Ca) counts other modules that depend on this module. Efferent coupling (Ce) counts modules it uses. Instability I is `Ce / (Ca + Ce)`. For C# modules, abstractness A is the fraction of abstract classes and interfaces. Main Sequence distance is `abs(A + I − 1)`. Cohesion estimates the share of references that stay inside the module. Each matrix row depends on the marked columns.
- **Ewolucja** uses up to 100 accepted tasks affecting C# or JS/TS production code under `src/`. Change frequency counts tasks per file. Churn counts lines added and deleted where available. Temporal coupling divides tasks changing both modules by tasks changing either, with at least two shared tasks.
- **Klasy i pliki** tracks cycles and direct dependencies. Efferent Coupling (Ce, fan-out) counts the distinct classes or files an element depends on. Afferent Coupling (Ca, fan-in) counts those that depend on it. The graph covers Roslyn C# classes including tests, and relative static JS/TS imports and re-exports under `src/`. Aliases, packages, dynamic imports and CommonJS are outside the web graph. Only complete graphs enter `.factory/history/architecture.json`.

The host writes the policy to `docs/architecture/fitness-functions.md` and the latest report to `docs/quality/fitness.md`. It keeps up to 30 measurements in `.factory/history/fitness.json`. A changed policy starts a new series.

### Snyk setup

Install the [Snyk CLI](https://github.com/snyk/cli) as a standalone executable or with `npm install -g snyk`. Use **Settings → Snyk** in the operator panel to store a factory-wide token. The process environment variable `SNYK_TOKEN` takes priority, followed by the factory token and then an available `snyk auth` session. Keep tokens out of `factory.json`.

The host runs `snyk test --all-projects` and, where applicable, `snyk code test`. These can send dependency information and source code to Snyk. Set `snykMode` to `"disabled"` to skip both. The `"report"` mode records results or missing scans without blocking. The `"required"` mode requires a clean dependency result. Review source findings separately.

### Refresh the report

Project reports are in `docs/quality/code-quality.md` and `docs/quality/code-quality.json`. Accepted task cards link to `docs/tasks/<id>.quality.md` for findings in the task’s current files. The panel shows metrics, test results, Snyk status, and the latest agent summary.

When the project lock is free, refresh quality analysis in operator mode or use the command below. It reuses recorded tests and leaves the application stopped.

```powershell
.\factory.cmd quality web-shop1 --allow-exec
```

## Project domain glossary

The Architect establishes the project's vocabulary during planning, using the owner's requirements and the Business Analyst's decision. For an existing plan without a glossary, the Architect creates it at the next sprint planning session. The host merges new and revised definitions by preferred term, keeps existing entries, and stores the glossary in `docs/domain-glossary.md` and `.factory/history/domain-glossary.json`.

Each new architecture decision record (ADR) lists its canonical `domainTerms` and uses them in the title, context or decision. The host checks both the names and their use before accepting the record. Past ADRs remain unchanged.

Open **Słownik domenowy** in the project panel to search names, aliases and definitions or follow links to related decisions. To refresh the vocabulary between sprints, choose **Aktualizuj słownik** or run the command below while the project lock is free. This can incur BA and Architect model charges. It leaves the plan and sprint unchanged.

```powershell
.\factory.cmd glossary web-shop1 --allow-exec
```

## Deployment verification

The Deployer writes a time-limited test harness in `scripts/verify-launch.mjs` and returns `status=needsVerification`, `messages=[]`, and a `deployment.launchVerification` command of `node scripts/verify-launch.mjs`. The host runs the harness **before review**, records the results, and passes them to the Reviewer with open bugs. Each harness command has a maximum of 900 seconds. Missing tests, missing evidence, or a nonzero result prevent acceptance.

The host independently tests the exact `services` declarations used by the supervisor, including the executable, arguments, working directory, and `healthUrl`. After readiness it observes process IDs, liveness, and HTTP 2xx responses for 90 seconds. It also records stderr, stop requests, and observed process exits. Both the script tests and direct service checks run again after integration.

For a frontend that proxies API requests, keep `healthUrl` pointed at the UI and add a same-origin `proxyHealthUrl` such as `http://127.0.0.1:5173/api/health`. Command arguments resolve relative to `command.workingDirectory`. For Vite, use `workingDirectory: "src/frontend"` with `node_modules/vite/bin/vite.js --host 127.0.0.1 --port 5173 --strictPort`. Starting a nested Vite script from the project root can produce a ready message while serving 404s or missing the proxy configuration.

### Startup script tests

Test the actual wrappers from an unrelated working directory containing spaces. Cover UI, API, proxy, and loopback access, Ctrl+C during startup and operation, individual service failures, process and port cleanup, an occupied port whose owner must survive, and immediate failure after a forced native command error.

The harness enforces deadlines and cleans up in `finally`. Windows Job Objects or Linux `setsid` process groups provide additional cleanup. Leftover supervised processes cause exit code 125 in launch tests. A forced host cleanup cannot demonstrate graceful Ctrl+C handling. The scripts still run as trusted code.

The harness may write one `LAUNCH_RESULT` line to stdout with a JSON object, up to 16 Ki characters including the prefix. The Reviewer receives it separately from the truncated log and still makes the approval decision.

### Failed launch checks

A later `start` checks any previously accepted service plan. Failures create a Deployer bug and correction sprint while completed source tasks stay accepted. A `Deployer blocked` response prevents launch. Diagnose infrastructure issues or ambiguous evidence before using `start --retry-failed`. The host keeps valid script checkpoints and checks ownership and SHA conflicts on resume.

If the Deployer reproduces a Playwright regression in an existing `tests/` file named in an open host ticket, it can return `blocked` with `sourceRegression:{bugId,testPath}`. The host compares the result with saved wrapper evidence and the accepted plan. A match creates a source repair task, including for unambiguous older records on a normal `start`.

The Deployer preserves the application and test. The original ticket and script checkpoint remain until the fix passes QA, review, and all deployment checks. Keep tests intact and avoid increasing timeouts to hide regressions.

## Running the application

After successful preparation, the Deployer provides these files for the generated application.

| File | Purpose |
|---|---|
| `scripts/start.ps1` and `scripts/start.sh` | Standalone local startup in PowerShell or Bash |
| `scripts/test.ps1` and `scripts/test.sh` | Build and test the application |
| `scripts/verify-launch.mjs` | Time-limited tests of the actual wrappers on the current OS |
| `docs/run.md` | Requirements, addresses, commands, and limitations |

The host runs the declared service commands directly, validates loopback addresses, rejects occupied ports, and saves process IDs and logs. By default, the supervisor runs in its own console on Windows or a separate `setsid` session with file logging on Linux.

**Detached `start` and `launch` return success only after every service reports HTTP readiness.** The initial `starting` handshake is insufficient. The CLI waits within each declared startup limit. Failure returns a nonzero code and the path to `console.log`. HTTP 2xx confirms endpoint readiness at that moment. Later failures appear in status and logs.

Stop services with Ctrl+C in the application console or `factory stop <project>`. Use `start --foreground` to keep the current terminal occupied until Ctrl+C. The supervisor provides local monitoring only. It does not install a system service or restart after reboot. Stop legacy sessions in their original terminal before switching to the new supervisor.

```powershell
# Relaunch an accepted application without planning or generating code.
.\factory launch web-shop1
# Alternatively, launch without paid log analysis.
.\factory launch web-shop1 --no-log-agent

# Inspect the running application from the factory terminal.
.\factory status web-shop1
.\factory logs web-shop1 --tail 50
.\factory bugs web-shop1
.\factory history web-shop1 --agent loganalyst --tail 10

# Stop the application before changing the project.
.\factory stop web-shop1
# Optional paid analysis of saved logs.
.\factory analyze-logs web-shop1 --allow-exec
# Start a correction sprint after analysis finishes.
.\start web-shop1
```

The supervisor holds the project lock. You can read status, logs, bugs, and history or append feedback while it runs. Stop it before running another sprint or analyzing saved logs. A stop request targets the specific session after the host verifies the supervisor PID and creation time. If the supervisor died abruptly, `alive=False` may reflect historical state. Check logs and ports for leftover services. Never rely on a stale PID alone.

### Persistent data and isolated tests

For ASP.NET Core with PostgreSQL, the Deployer can declare `deployment.postgres` with `connectionStringEnv` (`ConnectionStrings__…`) and `majorVersion` (15–18). Docker must support Linux containers. The factory starts a container on an available `127.0.0.1` port and supplies the connection string dynamically. The plan needs no fixed port or password.

- **Supervised applications** use a named Docker volume per project. `factory stop` removes the container and preserves the volume for the next launch. The `app.postgres.ready` event records the volume name and container ID without the password. Keep both `sf-pg-data-*` volumes and `FACTORY_ROOT/.secrets/postgres/` metadata. Windows uses current-user DPAPI and Unix uses owner permissions. A missing existing volume or major version change blocks startup. Maintain independent backups.
- **Direct service tests and startup diagnostics** use disposable databases. The host removes their containers and anonymous volumes. Wrapper tests must use their own isolated data.
- **SQLite and file storage** can use `FACTORY_DATA_DIR`. Supervised runs receive `<project>/.factory/data` outside code snapshots. Direct checks get temporary directories. Apps that ignore the variable or use external databases keep their existing storage.

> [!WARNING]
> Older sessions may still use anonymous volumes with `--rm`. Stopping one can delete its data. Before stopping, identify the project container and database, pause writes, and export with `pg_dump` to a private directory outside the container. Check the backup with `pg_restore --list` for custom format and plan a restore into a separate empty database. Upgrading leaves old session data in place without migrating it.

### Runtime log analysis

LogAnalyst reads service stdout, stderr, and supervisor diagnostics. Browser DevTools and historical agent messages are outside automatic collection. The host selects new suspicious events such as failures, exceptions, HTTP 5xx responses, and warnings for triage. Normal informational, SQL, and HTTP 200 entries do not trigger analysis. A warning or stderr output alone cannot open a bug.

The agent treats logs as untrusted data and has only `read`, `grep`, `find`, and `ls`. It receives up to 20 suspicious records and 30 context records, each limited to 1,200 characters. Keep secrets out of logs because excerpts go to the model and public history.

The default is **three calls per session**, at least 30 seconds apart, with a 90-second deadline. Failed calls count. Model or protocol failure disables automatic analysis. Set `--log-reviews 0..20` or disable model calls with `--no-log-agent`. Launch consent covers these calls. The limit controls call count only. Log collection continues after the limit, but further analysis requires an explicit request or a new session.

The host checks the response structure and cited record IDs. A ticket records a suspected defect for reproduction, including the session, version, excerpts, and correlation data. Matching signatures join an existing open bug. Known issues go to their source task. Unclear issues get a scoped `repair-*` task with full checks, or a blocking `runtime-triage` item if an operator must assign the work. Silence in later logs leaves the ticket open. Changes go through a correction sprint after shutdown.

| Location | Contents |
|---|---|
| `.factory/runtime/<session>/logs.jsonl` | Recorded lines up to 16,000 characters each. The `logs` command reads up to the last 512 KB without a model call. |
| `.factory/runtime/<session>/reviews/*.json` | Analysis results |
| `.factory/history/loganalyst.jsonl` | Role history |

### Automatic runtime repairs

With the CLI configured and `FACTORY_AUTO_RUNTIME_REPAIR=1`, the panel can start **paid correction sprints across all projects**. A completed project needs a LogAnalyst bug backed by current Dev session evidence. Routine warnings are insufficient.

The panel reserves the project operation, requests shutdown of that Dev session, and waits for the lock. The factory reopens the related task, sends evidence to the Developer, runs QA and review, and archives the approved version. Stage and Prod retain their selected releases. Manually stopped Dev sessions and blocked sprints stay stopped.

Project controls show the ticket and repair stage. Use the resume repair action to retry a failed attempt. See the [control panel documentation](control-panel/README.md) for safeguards against duplicate agent runs.

- For projects configured in `.factory/public-vite-build.json`, QA preview restores missing Vite dependencies and builds the frontend with its Dev path in the task copy before the first HTTP check.
- When a disposable preview defines a bootstrap account, the QA process receives `FACTORY_QA_LOGIN` and `FACTORY_QA_PASSWORD` for that task. Each new preview generates a fresh pair. Playwright must inherit the environment. Keep values out of commands, prompts, screenshots, traces and reports.
- The optional host file [qa-runner-profiles.json](factory/qa-runner-profiles.json) maps exact project IDs to approved environment prefixes. Use this profile only for applications with the managed PostgreSQL and private inFakt/SMTP stub contract and an email-based `POST api/admin/auth/login` endpoint returning the signed-in email. Before QA runs, the host verifies the Dev session and isolated services, then verifies an actual login. The assigned QA process also receives `<PREFIX>_PREVIEW_EMAIL` and `<PREFIX>_PREVIEW_PASSWORD`. Other applications use the generic pair without this application-specific login probe.
- If browsers keep sending old CRM cookies with `Path=/`, set `FACTORY_ISOLATE_CRM_COOKIES=CRM-v3` on the public router service. Use a comma-separated list of project IDs. The router separates `crm_session` and `crm_csrf` names across Dev, QA, and Stage for those projects. Users must sign in again there. The router separately scopes HttpOnly cookies for published releases.

## History and recovery

```powershell
.\factory status my-project
.\factory history my-project --tail 20
.\factory history my-project --agent ba --tail 10
.\factory history my-project --agent deployer --tail 10
.\factory history my-project --messages --tail 20
.\factory history my-project --tokens --agent developer --tail 20

# Diagnose the failure and fix the environment before retrying.
.\start my-project --retry-failed

# Explicit consent for an unattended run with five developer slots.
.\start my-project --allow-exec --parallel 5
```

A normal `start` reuses completed research, accepted implementations, and valid scripts. It repeats final verification and starts a fresh application session. Known quality rejections enter automatic correction sprints, including those from older state files.

**Investigate before using `--retry-failed`.** BA failures, unknown transport or model errors, timeouts, ownership violations, and interrupted `running` work require explicit recovery. For runtime problems such as an occupied port, fix the cause and run `start` again. The factory avoids regenerating code solely because a service failed to start.

### QA environment failures

A QA response of `blocked` without a scope request allows up to `maxQaRetries` additional QA attempts on the same workspace. The checked-in limit is three. This avoids calling the Developer or opening a new application bug for an environment failure. If evidence remains insufficient, repair the environment and use `start --retry-failed`. The host restores the candidate, reruns checks, and returns it to QA. Review and integration are still required.

Read-only Docker or containerd metadata, such as a write failure on `meta.db`, stops automatic QA retries. If the QA workspace survives, a normal `start` checks that it can create, run, and remove a disposable container before creating a sprint or calling agents. This also handles older blocks. Success returns the candidate to QA without replanning or calling the Developer. The current Docker block appears in `status` and the earlier attempt remains in history.

Run `factory doctor --docker` for the same check without a model. It uses a local `postgres:17-alpine` image without pulling, networking, or publishing ports. The check requires confirmed container removal because `docker info` alone cannot verify writes.

On Windows, start Docker Desktop if `dockerDesktopLinuxEngine` is unavailable. For persistent `meta.db` errors, check disk space. Explicitly running `factory doctor --docker --repair` can restart local Docker Desktop (`desktop-linux`) once when no other containers are running, then repeat the write check. This leaves data and unrelated containers intact. The `start` command never restarts Docker automatically. Browser tests are still required.

### Startup issues assigned to the wrong task

Supervisor HTTP readiness failures go to the Deployer. Before selecting a sprint, `start` briefly probes the declared service commands and records HTTP results, working directories, and process outcomes.

For older states, the host reassigns an open LogAnalyst ticket to `deployment` only with a matching host readiness failure from the same session. A purely diagnostic `repair-*` task created solely for that ticket leaves the active dependency graph as `Retired`. Its task, attempt, status, checkpoint, and evidence stay in `retiredTasks` and historical reports. The task page in `docs/tasks/<id>.md` records the redirect.

Accepted tasks, tasks with dependents, and actual QA or Reviewer findings stay intact. The ticket stays open through deployment checks and approval. The same historical session cannot reopen the repaired deployment. For this legacy `Developer blocked` case, run `start <project>`. Preserve state and task statuses. Other infrastructure failures may still require an explicit retry.

### Windows file locks

**DLL build errors (`MSB3026`, `MSB3027`, `MSB3021`).** Windows locks libraries loaded by a running .NET process. The launcher hashes Core and CLI sources, role definitions, and project properties. Each version has independent intermediate files via `--artifacts-path`. Only successful builds are published. A failed build never silently falls back to an older version.

Each supervisor gets private files under `.factory/runtime/<session>/host/`, including dependencies, runtime configuration, and roles. This keeps `bin/Debug`, `bin/Release`, and the shared CLI cache free. Building or reading status leaves services running and uses no model calls. Old copies consume disk space. Remove them only after their processes stop and preserve logs needed for diagnosis.

For legacy sessions, press Ctrl+C in the old console, then use `factory launch <project>`. Avoid deleting active DLLs or killing all `dotnet` processes. Direct `dotnet run --project ...` bypasses the launcher cache.

**Access denied after integration.** A panel read can briefly interfere with atomic state replacement. The host retries the write and reports the path if access remains denied. For an approved and integrated attempt, `--retry-failed` checks the exact files and reruns host tests. It can finish recording the task without another Developer call. History retains the original block and a separate `integration.commit-recovery.completed` event. Keep the saved attempt and metadata.

### Advanced CLI commands

You can run the CLI directly from the repository root.

```powershell
$cli = "factory/orchestrator/SoftwareFactory.Cli"
dotnet run --project $cli -- create my-project
dotnet run --project $cli -- start my-project
```

To supply a goal immediately or review the plan before execution, use the individual commands.

```sh
dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- create --project proj1 --goal "Build a task manager"
# Alternatively, supply --goal-file ./goal.md

dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- plan proj1
dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- run proj1 --allow-exec
```

The `plan` command runs the Architect only. The `run` command performs a single implementation pass. Use `start` for the complete BA, sprint, deployment, and launch workflow. Import a reviewed plan with `plan proj1 --file docs/examples/todo-plan.json`. The [example plan](docs/examples/todo-plan.json) is a specification. You can replace an imported plan only before the first task attempt.

All commands support `--root <factory>`. Supply a project name positionally or with `--project`. Noninteractive `start` requires `--allow-exec` or `allowUnattendedStart: true` in a trusted configuration.

## Project files and execution

```text
factory/
├── factory.json
├── agents/
├── projects/<project>/
│   ├── goal.md
│   ├── src/
│   ├── tests/
│   ├── scripts/{start,test}.{ps1,sh}
│   ├── docs/business/{context.md,research.json}
│   ├── docs/architecture.md
│   ├── docs/tasks/
│   ├── docs/sprints/{sprint-0001.md,sprint-0001.json}
│   ├── docs/summary-sprint1.md
│   ├── docs/feedback.md
│   ├── docs/feedback/{feedback-0001.md,feedback-0001.json}
│   ├── docs/application-version.json
│   ├── docs/run.md
│   └── .factory/
│       ├── state.json
│       ├── source.git/
│       ├── deployment.json
│       ├── project.lock
│       ├── runtime/<session>/{logs.jsonl,console.log,ack.json,stop.request}
│       ├── runtime/<session>/host/
│       ├── runtime/<session>/reviews/<id>.json
│       └── history/
├── workspaces/<project>/<task-or-phase>/attempt-<number>-<id>/
└── orchestrator/{SoftwareFactory.Core,SoftwareFactory.Cli,SoftwareFactory.Tests}/
```

The host publishes Markdown and JSON views from the authoritative `.factory/state.json`. The previous Software Factory version needs no code or metadata changes.

### Delete a project

With project controls enabled, an administrator can open **Sterowanie → Usuń projekt** in the project view. Stop Dev, Stage and Prod and wait for pending jobs and sprints to finish. Enter the exact project ID, including capitalization, to confirm. If the project changes during confirmation, reopen the dialog and review it again.

Deletion permanently removes the local project, its history, Dev, Stage and Prod files, and agent workspaces. External repositories, services and database volumes remain intact. Factory archives PostgreSQL credentials under `factory/.secrets/postgres/deleted/` so a new project cannot silently inherit them. Use a different project ID for a fresh database. If cleanup is incomplete, check the panel server logs for the directory under `factory/.deleting-*` that needs attention.

### Local Git history and cleanup

The orchestrator keeps a private bare Git repository in `factory/projects/<project>/.factory/source.git`. The `main` branch records accepted source versions. Each implementation or deployment attempt gets a separate worktree and a branch named `factory/<task>/<attempt>`. The orchestrator creates a descriptive commit whenever a Developer, QA or Deployer handoff changes source files. A handoff without changes adds no commit. The factory manages this history locally and never pushes it to a remote.

After review, the host uses `git merge-tree --write-tree` to combine compatible changes. It verifies the integrated project before accepting the merge. Once the host saves the result and records completion, it removes the completed worktree, its branch and obsolete attempts for the same task. The host can discard `bin`, `obj` and `node_modules` from failed attempts while retaining source files for inspection and retry. Each active worktree still needs space for its own build outputs.

Inspect the history of `my-project` from the factory root with these read-only commands.

```sh
git --git-dir=factory/projects/my-project/.factory/source.git log --graph --oneline main
git --git-dir=factory/projects/my-project/.factory/source.git worktree list
git --git-dir=factory/projects/my-project/.factory/source.git for-each-ref refs/factory/archive/
```

Back up the project directory including `.factory/source.git` if you need the commit history. The source ZIP excludes factory metadata. Removing a worktree leaves accepted commits accessible from `main` and preserves unmerged checkpoints under `refs/factory/archive/`. Keep credentials and sensitive data out of source files and commit descriptions.

### Concurrency and file ownership

- The host validates the task graph and rejects cycles, unknown dependencies, duplicates, empty criteria, and missing commands.
- `maxParallelDevelopers` limits the shared pool to five. Use `--parallel 1` for sequential work or `--parallel 2` through `--parallel 5` for a single run. Legacy limits of 6–16 are capped at five.
- Tasks wait for accepted dependencies and available files and directories. Implementation slots reopen at test handoff. QA checks one candidate at a time while other tasks can proceed through development or review. With parallelism above one, up to two extra tasks can be in post-implementation stages.
- Integration is sequential. Git can combine edits to different parts of a file. If concurrent edits conflict, the host protects the accepted version. For recognized conflicts within the same run and attempt budget, it restores nonconflicting changes, supplies the current file to the Developer, and repeats tests, QA, and review.
- Implementation tasks normally write only their `ownedPaths` under `src/`, `tests/`, and `docs/`. The host reserves `docs/business`, `docs/sprints`, `docs/summary-sprint*`, `docs/feedback/`, and `docs/application-version.json`. The user owns `docs/feedback.md`. The Deployer writes only `scripts/` and `docs/run.md`.
- SHA-256 checks detect changes since the snapshot. The undo manifest supports recovery after a failed or interrupted integration.

Snapshots exclude `bin`, `obj`, `node_modules`, `dist`, `build`, `.git`, `.factory`, `.pi`, `coverage`, `.next`, `App_Data`, `.artifacts`, `test-results`, `playwright-report`, `docs/tasks`, and `docs/sprints`. Keep permanent sources elsewhere.

### Agent communication and usage history

Agents request consultations through `status=needsInput` and `messages:[{to,body}]`. Agent replies, scope consultations, and technical handoffs use English. The host preserves user data and the requested language of deliverables. It records sent and delivered events, runs a read-only consultation, and returns the correlated reply between turns. Each turn allows eight messages, up to `maxConversationRounds` rounds. Consulted agents cannot delegate further.

Project history under `.factory/history/` includes the general event log, role logs, and two additional JSONL files created as new events arrive. Existing records remain unchanged.

| File | How to read it |
|---|---|
| `agent-messages.jsonl` | `history --messages` shows time, sprint, task, sender, recipient, body, purpose, and `replyTo`. Each message, including scope consultations and QA or review handoffs, has one record. The `--agent` filter matches both directions. |
| `token-usage.jsonl` | `history --tokens` shows time, sprint, task, role, purpose, available model and provider, `invocationId`, input, output, cache, and `totalTokens`. Newer records include Pi’s `costUsd` and `costFromProvider`. |

Usage records cover model responses and available tool, context summary, and cache warm-up data without prompt bodies. `reported: false` means token counters were unavailable. A `null` value means unknown. The `outputTokens` total already includes `reasoningTokens`. Panel estimates by project and task may also use older Pi event amounts. Check provider billing for actual charges. Reading history uses no model calls.

Event records include `id`, `runId`, `sprintId`, `time`, `taskId`, `role`, `kind`, and `data`. They can contain public prompts and replies, tools, commands, statuses, service output, PIDs, and health check results. Private thinking blocks and signatures are removed. Pi runs with `--no-session`. The `status` command checks supervisor identity and displays recorded state without making an independent HTTP health request.

## Safety and limitations

**Run trusted code in a dedicated non-administrator account, VM, or container without production secrets.** The factory provides no OS sandbox. Bash, MSBuild, and npm scripts can execute arbitrary code and access the network. Disabling automatic extensions, standard MCP servers, and Pi context still leaves those capabilities available.

- `start` authorizes the full local workflow, including commands generated later. Use `plan` and `run` separately to review scope first. The factory has no automatic push, pull request, or production deployment step. Untrusted scripts can still access external systems.
- Protect project directories, logs, and retention settings. Prompts and process output can contain code or sensitive data. Citation checks and successful exit codes alone cannot establish research accuracy or test completeness.
- The host rejects symbolic links, junctions, and path traversal in its own operations. Avoid editing canonical project files during execution except for the documented feedback workflow. Undo covers the integration manifest only. Installations, database changes, external effects, and unrelated script writes remain outside it.
- Give concurrent projects separate ports. A controlled Ctrl+C cleans up processes. Abrupt termination of the factory or system can leave services behind. The host avoids terminating processes based solely on old PIDs.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | Success. Detached startup requires HTTP readiness for every service. |
| `1` | Command, configuration, or launch failure |
| `2` | Waiting for design preferences, implementation blocked, or stop cleanup pending |
| `130` | Cancellation or Ctrl+C |

After a normal stop, implementation remains `completed` and runtime changes to `stopped`.

## Agent evaluations

Open **Agent evaluations** (`#/evals`) in the control panel. All signed-in users can see results across all projects. The view refreshes every 15 seconds. Select a role and a 7-, 30-, or 90-day period. Online results can be filtered by project. Both online and live model results can be filtered by model. Hover over a day or use the arrow keys to explore the chart. Expand a result to see the criteria checked.

| View | What it measures |
|---|---|
| Online | New orchestrator calls and change verification results. Observation adds no model calls and never blocks a sprint. |
| Offline tests | Regression scenarios with recorded responses that exercise the coordinator and evaluator without using tokens. |
| Live model tests | The same tasks and criteria run against configured models. Each live run requires explicit approval for model costs. |

### Run the evaluation suite

From the repository root, run `.\factory eval` on Windows or `./factory.sh eval` on Linux. A standard in-repository run of `dotnet test SoftwareFactory.v2.slnx` also records offline results. To run just those xUnit scenarios, add `--filter FullyQualifiedName~ReplayUsesCoordinatorAndPublishesOnlySyntheticResults`.

**Live evaluations consume Pi tokens.** Run `.\factory eval --live --allow-exec` on Windows or `./factory.sh eval --live --allow-exec` on Linux. Each of six cases gets a separate temporary directory, synthetic code, read-only tools, and a two-minute limit. The Reviewer checks price validation, QA assesses discount test results, and the Deployer plans an API preview. Each role gets two cases with opposite expected decisions.

The scoring criteria stay outside the agent’s directory. Checks include the decision and the evidence cited in the response. The `eval` command returns `0` when the entire suite passes and `2` if any case fails or encounters an execution error.

### Interpret the results

The pass rate is **passed evaluations divided by all passed and failed evaluations**. Execution errors and unscored cases, such as reported blockers, have separate counters. The daily chart uses UTC and leaves gaps for missing data. The period total counts individual evaluations, so days with more evaluations carry more weight.

Online checks cover response format, consistency, and selected role requirements. Examples include references to actual log events, the QA preview plan, and agreement between QA approval and observed Playwright results. A well-formed rejection can pass a response check. A separate evaluation of a developer change covers file scope, host checks, QA, and review before integration. One task can generate several evaluations. A high pass rate cannot guarantee every decision was correct. Result details show the model configured for the role.

Online history lives in `factory/projects/<project>/.factory/history/agent-evals.jsonl`. Offline and live runs write to `factory/evals/results/test.jsonl` and `factory/evals/results/live.jsonl` under the factory installation read by the panel. Git ignores these results. The panel reads the last 4 MiB of each file, shows details for the latest 50 results, and flags incomplete or truncated history. Self Fix uses up to 60 monitor history entries. Runs on other machines require separate synchronization.

## Build and test Software Factory

```sh
dotnet build SoftwareFactory.v2.slnx --configuration Release
dotnet test SoftwareFactory.v2.slnx --configuration Release
```

The tests use deterministic agents, real Node processes with a simulated Pi RPC endpoint, real .NET builds and runs, and a local HTTP server. They cover readiness, occupied ports, and process cleanup without a paid model. Evaluating real model research and generated code requires a separate live run.

See the [implementation plan](docs/IMPLEMENTATION-PLAN.md) for the development backlog.
