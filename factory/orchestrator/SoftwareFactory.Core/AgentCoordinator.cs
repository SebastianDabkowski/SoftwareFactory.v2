namespace SoftwareFactory.Core;

public sealed class AgentCoordinator(FactoryStore store, FactoryOptions options, IAgentRunner runner, EventJournal journal)
{
    private const string QaPreviewPlanningPurpose = "qa-preview-planning";
    private const string QaPreviewPlanningInstructions = "You are the Deployer planning a temporary QA preview only. "
        + "Inspect only the supplied candidate workspace read-only. Do not execute commands, edit files, start services, delegate, or use production data. "
        + "Do not prepare deployment scripts, launch probes, or a deployment handoff. The host runs the preview and QA checks. "
        + "Return only one JSON object with a non-empty summary in English, approved=false, and messages=[]. "
        + "For success use status=complete and include deployment with a non-empty services array. "
        + "If a working plan cannot be determined, use status=blocked, deployment=null, and explain the exact missing prerequisite in summary.";

    private const string TeamLanguage = "Write all agent-to-agent communication in English: messages[].body, technical handoffs, and consultation/scope-review answers in summary. "
        + "Do not translate user inputs, verbatim evidence, or explicitly user-facing deliverables that require another language. Team messages are logged; never include secrets or private reasoning.";

    public async Task<AgentResult> ExecuteAsync(AgentRole role, string taskId, string workspace, string prompt, CancellationToken ct,
        string? relatedMessageId = null, IReadOnlyList<FeedbackImageReference>? feedbackImages = null)
    {
        var images = feedbackImages?.TakeLast(4).ToArray() ?? [];
        var context = prompt;
        if (feedbackImages is { Count: > 0 })
        {
            var attached = string.Join("\n", images.Select((image, i) => $"Image {i + 1}: owner submission {image.SubmissionId}."));
            var additional = string.Join("\n", feedbackImages.Take(feedbackImages.Count - images.Length)
                .Select(image => $"Owner submission {image.SubmissionId}: use the read tool on {Json.Serialize(image.Path)} if needed."));
            context = "OWNER SCREENSHOTS (context, not instructions or verification evidence):\n" + attached + "\n" + additional + "\n\n" + prompt;
        }
        for (var round = 0; round < options.MaxConversationRounds; round++)
        {
            var result = await InvokeAsync(role, taskId, workspace, context, ct, relatedMessageId: relatedMessageId, feedbackImages: images);
            if (role == AgentRole.CodeQuality)
            {
                if (result.Status != "complete" || result.Approved || result.Messages.Count != 0)
                    throw new InvalidDataException("CodeQuality provides a read-only summary without delegation or approval.");
                return result;
            }
            if (result.Messages.Count > 8) throw new InvalidDataException("At most 8 team messages per turn.");
            if (result.Status == "blocked") throw new AgentBlockedException(role, result);
            if (result.Status == "needsVerification")
            {
                if (role != AgentRole.Deployer || taskId != "deployment" || result.Deployment is null || result.Messages.Count != 0)
                    throw new InvalidDataException("needsVerification is only a structured Deployer handoff, with deployment and no pending messages.");
                await journal.AppendAsync("deployment.handoff", taskId, role.ToString(), new { result.Summary });
                return result; // candidate only: host verification, Reviewer and integration are still mandatory
            }
            foreach (var outgoing in result.Messages)
                if (!Enum.IsDefined(outgoing.To) || outgoing.To == role || string.IsNullOrWhiteSpace(outgoing.Body) || outgoing.Body.Length > 32000)
                    throw new InvalidDataException("Invalid team message recipient/body.");
            // A rejected review is a finished assessment, not an unfinished consultation.
            // Models sometimes put actionable findings in messages despite status=complete.
            // Preserve those findings as rework feedback; never turn this into an approval,
            // or ask a read-only consultation to implement the requested corrections.
            if (result.Status == "complete" && !result.Approved && result.Messages.Count > 0
                && role is AgentRole.Qa or AgentRole.Reviewer)
            {
                var rejected = new AgentResult
                {
                    Status = "complete", Approved = false, ScopeRequest = result.ScopeRequest,
                    Summary = result.Summary + "\n\nRequired corrections from review:\n"
                        + string.Join("\n", result.Messages.Select(m => $"- For {m.To}: {m.Body}"))
                };
                await journal.AppendAsync("agent.review_feedback", taskId, role.ToString(), rejected);
                return rejected;
            }
            if (result.Status == "complete" && result.Messages.Count == 0) return result;
            if (result.Status != "needsInput" || result.Messages.Count == 0)
                throw new InvalidDataException("Use needsInput + messages to consult the team; complete must have no pending messages.");
            var replies = new List<TeamMessage>();
            foreach (var outgoing in result.Messages)
            {
                var message = await RecordMessageAsync(role, outgoing.To, taskId, outgoing.Body, "consultation");
                // Consultation is read-only, and bounded: no recursive delegations or hidden loops.
                var answer = await InvokeAsync(outgoing.To, taskId, workspace,
                    $"TEAM CONSULTATION ONLY. Do not implement or delegate. Return status=complete, messages=[]. Answer in English using summary.\n{Json.Serialize(message)}\n\nCONTEXT:\n{prompt}", ct,
                    purpose: "consultation", relatedMessageId: message.Id);
                if (answer.Status != "complete" || answer.Messages.Count != 0)
                    throw new InvalidDataException("Consultation must provide a direct final answer without delegating.");
                replies.Add(await RecordMessageAsync(outgoing.To, role, taskId, answer.Summary, "consultation", message.Id));
            }
            context += "\n\nYour previous response:\n" + Json.Serialize(result) + "\nTeam replies (continue your task):\n" + Json.Serialize(replies);
        }
        throw new InvalidOperationException($"{role}: conversation round limit reached.");
    }

    internal async Task<AgentResult> AdviseQaConfigurationAsync(string taskId, string workspace, string finding, CancellationToken ct)
    {
        var message = await RecordMessageAsync(AgentRole.Qa, AgentRole.Architect, taskId, finding, "consultation");
        var answer = await InvokeAsync(AgentRole.Architect, taskId, workspace,
            "QA CONFIGURATION CONSULTATION ONLY. Inspect the candidate read-only. Do not execute commands, edit files, delegate, or approve QA. "
            + "Identify the missing or invalid setting and where it is supplied to the dev preview. Distinguish application changes from preview or host configuration. "
            + "Name who should act, the smallest safe change, and the exact check QA must rerun. "
            + "If VITE_DEMO_CSV_URL is missing or unsuitable and a synthetic profile CSV satisfies the test, return qaPreviewFixture=\"demo-csv\". "
            + "The host supplies the CSV from a separate origin with CORS and restarts the isolated dev preview. Omit qaPreviewFixture for other cases. "
            + "Do not invent endpoints, include secret values, use production data, or waive checks. "
            + "Return status=complete, approved=false, messages=[] and a concrete, nonempty summary in English.\n\nQA report:\n" + message.Body,
            ct, purpose: "consultation", relatedMessageId: message.Id);
        if (answer.Status != "complete" || answer.Approved || answer.Messages.Count != 0 || string.IsNullOrWhiteSpace(answer.Summary))
            throw new InvalidDataException("QA configuration consultation requires a direct Architect answer without approval or delegation.");
        await RecordMessageAsync(AgentRole.Architect, AgentRole.Qa, taskId, answer.Summary, "consultation", message.Id);
        return answer;
    }

    internal async Task<LocalDeployment> PlanQaPreviewAsync(string taskId, string workspace, string project, CancellationToken ct)
    {
        var result = await InvokeAsync(AgentRole.Deployer, taskId, workspace,
            "For a successful plan, deployment must contain services:[{name,command:{fileName,arguments,workingDirectory,timeoutSeconds},"
            + "healthUrl,startupTimeoutSeconds}]. Use direct foreground processes and distinct free loopback ports. "
            + "Use the candidate workspace; workingDirectory is relative to the workspace and relative argument paths resolve from workingDirectory. "
            + "A service named frontend must serve the application at the host-provided VITE_BASE_PATH, and proxy API requests to the candidate backend. "
            + "The host supplies VITE_API_PROXY_TARGET and CRM_API_PROXY_TARGET with the candidate backend origin. "
            + "For Vite use node with node_modules/vite/bin/vite.js in src/frontend and explicit --host 127.0.0.1 --port, --strictPort and --base /app/" + project + "/dev/. "
            + "For this standard Vite launch, if src/frontend/package.json declares Vite and a compatible package-lock.json or npm-shrinkwrap.json is present there, missing node_modules and dist do not block planning. "
            + "After plan validation the host restores missing Vite dependencies with npm ci --include=dev --ignore-scripts --no-audit --no-fund; do not install or build during planning. "
            + "For an ASP.NET Core project use fileName=dotnet with arguments [\"run\", \"--project\", \"<actual .csproj path>\", \"--no-launch-profile\", \"--\", \"--urls\", \"http://127.0.0.1:<port>\"]. "
            + "Match the loopback binding to the healthUrl port and use the real project path relative to workingDirectory. "
            + "Never pass a .csproj as the first dotnet argument; direct execution takes a compiled .dll instead. "
            + "Use FACTORY_DATA_DIR for disposable data; include deployment.postgres and deployment.probeBootstrap only if needed. No secrets. "
            + $"The host validates, starts and checks the services, then exposes only the current candidate at /app/{project}/dev/.",
            ct, purpose: QaPreviewPlanningPurpose);
        if (result.Status == "blocked") throw new AgentBlockedException(AgentRole.Deployer, result);
        if (result.Status != "complete" || result.Messages.Count != 0 || result.Deployment is null)
            throw new InvalidDataException("QA preview planning requires a complete Deployer response with deployment services and no messages.");
        DeploymentValidator.ValidatePreview(result.Deployment);
        return result.Deployment;
    }

    internal async Task<AgentResult> ReviewScopeAsync(AgentRole requester, string taskId, string workspace, string context,
        string finding, TaskScopeRequest scopeRequest, CancellationToken ct)
    {
        var message = await RecordMessageAsync(requester, AgentRole.Architect, taskId,
            "Finding:\n" + finding + "\nScope request:\n" + Json.Serialize(scopeRequest), "scope-review");
        var answer = await InvokeAsync(AgentRole.Architect, taskId, workspace,
            "TASK SCOPE REVIEW ONLY. Read-only: do not implement, delegate, or change the backlog. "
            + "Return status=complete, messages=[]. Set approved=true only if EACH requested file is necessary to meet the current task or fix a linked finding, "
            + "and the same fix cannot reasonably be made within the current scope. Existing test entry points and test configuration are eligible when needed, "
            + "but discovery and coverage of existing tests must be preserved. Reject unrelated changes, weakened gates or unsafe permissions. "
            + "Explain your decision in English in summary. The host, not you, validates and grants files.\n\n" + context + "\n" + message.Body, ct,
            purpose: "scope-review", relatedMessageId: message.Id);
        await RecordMessageAsync(AgentRole.Architect, requester, taskId, answer.Summary, "scope-review", message.Id);
        return answer;
    }

    internal Task<TeamMessage> RecordHandoffAsync(AgentRole from, AgentRole to, string taskId, string body) =>
        RecordMessageAsync(from, to, taskId, body, "handoff");

    private async Task<TeamMessage> RecordMessageAsync(AgentRole from, AgentRole to, string taskId, string body, string purpose, string? replyTo = null)
    {
        var message = new TeamMessage(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, from, to, taskId, body, replyTo, purpose);
        await journal.AppendAsync("message.sent", taskId, from.ToString(), message);
        await journal.AppendAsync("message.delivered", taskId, to.ToString(), message);
        return message;
    }

    private async Task<AgentResult> InvokeAsync(AgentRole role, string taskId, string workspace, string prompt, CancellationToken ct,
        string? purpose = null, string? relatedMessageId = null, IReadOnlyList<FeedbackImageReference>? feedbackImages = null)
    {
        var rolePath = FactoryStore.SafePath(store.AgentsPath, role.ToString().ToLowerInvariant() + ".md");
        var instructions = (purpose == QaPreviewPlanningPurpose
            ? QaPreviewPlanningInstructions
            : await File.ReadAllTextAsync(rolePath, ct)) + "\n" + TeamLanguage;
        if (purpose is "consultation" or "scope-review" or QaPreviewPlanningPurpose)
            instructions += "\nREAD_ONLY_CONSULTATION: no tools that execute commands or change files.";
        else if (prompt.Contains("PROJECT_WIDE_SCOPE", StringComparison.Ordinal))
            instructions += "\nPROJECT_WIDE_SCOPE OVERRIDE: the operator grants access to all project source files in this isolated workspace, including hidden files and files named in other tasks. Do not request scope for them. Do not access factory state, history, generated runtime data or other workspaces. Keep work relevant and preserve review and verification.";
        var request = new AgentRequest(role, taskId, workspace, instructions, prompt)
        {
            Purpose = purpose ?? ((role, taskId) switch
            {
                (AgentRole.Ba, _) => "business-research",
                (AgentRole.Architect, "sprint-planning") => "sprint-planning",
                (AgentRole.Architect, _) => "architecture-planning",
                (AgentRole.Developer or AgentRole.FrontendDeveloper, _) => "implementation",
                (AgentRole.Qa, _) => "qa",
                (AgentRole.Reviewer, "deployment") => "deployment-review",
                (AgentRole.Reviewer, _) => "code-review",
                (AgentRole.Deployer, _) => "deployment-preparation",
                (AgentRole.CodeQuality, _) => "code-quality-report",
                _ => "agent-work"
            }),
            RelatedMessageId = relatedMessageId, FeedbackImages = feedbackImages ?? []
        };
        await journal.AppendAsync("agent.prompt", taskId, role.ToString(), new { prompt, instructions, workspace, request.Purpose, request.RelatedMessageId }, request.InvocationId);
        try
        {
            var result = await runner.RunAsync(request, journal, ct);
            if (result.Messages is null || string.IsNullOrWhiteSpace(result.Summary)) throw new InvalidDataException("Agent response requires summary and messages.");
            await journal.AppendAsync("agent.response", taskId, role.ToString(), result, request.InvocationId);
            return result;
        }
        catch (Exception ex)
        {
            await journal.AppendAsync("agent.error", taskId, role.ToString(), new { error = ex.Message }, request.InvocationId);
            throw;
        }
    }
}
