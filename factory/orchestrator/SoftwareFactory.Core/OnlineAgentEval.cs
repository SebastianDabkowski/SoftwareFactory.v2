namespace SoftwareFactory.Core;

// Evaluate the final runner output once, after Pi's internal retries. Observation does not
// approve work, schedule a retry, change the response, or call another model.
internal static class OnlineAgentEval
{
    internal static async Task<AgentResult> RunAsync(IAgentRunner runner, AgentRequest request, FactoryOptions options,
        EventJournal journal, CancellationToken ct, IReadOnlyList<RuntimeLogLine>? logs = null)
    {
        AgentEvalSample Sample(string outcome, AgentEvalCheck[] checks) => new(request.InvocationId,
            DateTimeOffset.UtcNow, request.Role.ToString(), request.TaskId, request.Purpose ?? "agent-work",
            outcome, checks, options.ModelFor(request.Role).Model);

        AgentResult result;
        try { result = await runner.RunAsync(request, journal, ct); }
        catch (Exception ex)
        {
            await journal.ObserveAsync(() => ex switch
            {
                OperationCanceledException when ct.IsCancellationRequested => Sample("skip", [new("Przerwane wywołanie", false)]),
                InvalidDataException or System.Text.Json.JsonException => Sample("fail", [new("Poprawna struktura odpowiedzi", false)]),
                _ => Sample("error", [new("Zakończenie wywołania agenta", false)])
            });
            throw;
        }

        await journal.ObserveAsync(() =>
        {
            var checks = Check(request, result, logs).ToArray();
            var outcome = checks.Any(check => !check.Passed) ? "fail"
                : result.Status is "blocked" or "needsInput" ? "skip" : "pass";
            return Sample(outcome, checks);
        });
        return result;
    }

    private static IEnumerable<AgentEvalCheck> Check(AgentRequest request, AgentResult result, IReadOnlyList<RuntimeLogLine>? logs)
    {
        if (result.Status is "blocked" or "needsInput")
        {
            var question = result.Status == "needsInput";
            yield return new(question ? "Pytanie do zespołu bez zatwierdzenia" : "Zgłoszenie blokady bez zatwierdzenia",
                !result.Approved && !string.IsNullOrWhiteSpace(result.Summary)
                && (question ? result.Messages is { Count: > 0 and <= 8 }
                    && result.Messages.All(m => ProjectAgentPolicy.ValidMessage(request.Role, m))
                    && request.Purpose is not ("consultation" or "business-decision" or "qa-preview-planning")
                    && (request.Purpose is not ("scope-review" or "review-escalation" or "technical-decision" or "resume-verification" or "resume-repair")
                        || request.Role == AgentRole.Architect && AgentCoordinator.IsBusinessQuestion(result))
                    : result.Messages is { Count: 0 }));
            yield break;
        }

        var handoff = request is { Role: AgentRole.Deployer, Purpose: "deployment-preparation" };
        yield return new("Końcowy status i podsumowanie bez otwartych pytań",
            (result.Status == "complete" || handoff && result.Status == "needsVerification")
            && !string.IsNullOrWhiteSpace(result.Summary) && result.Messages is { Count: 0 });

        if (request.Role == AgentRole.Architect)
        {
            yield return new("Kompletne uzasadnienia decyzji architektonicznych", ArchitectureDecision.ValidReport(request, result));
            if (request.Glossary != null)
                yield return new("Słownik projektu i pojęcia domenowe w ADR", DomainGlossary.ValidResponse(request, result));
        }
        switch (request.Purpose)
        {
            case "business-research" or "import-requirements":
                var research = result.BusinessResearch;
                yield return new("Opis wymagań i kontekstu biznesowego", !string.IsNullOrWhiteSpace(research?.Context));
                yield return new("Źródła analizy lub opis ograniczeń", research?.Sources is { Count: <= 20 } sources
                    && (sources.Count > 0 || !string.IsNullOrWhiteSpace(research.Limitations))
                    && sources.All(s => s is not null && !string.IsNullOrWhiteSpace(s.Findings)
                        && Uri.TryCreate(s.Url, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && !url.IsLoopback));
                break;
            case "import-analysis":
                yield return new("Wskazanie istniejących plików źródłowych bez zatwierdzania zmian",
                    !result.Approved && result.Evidence is { Count: > 0 and <= 40 } paths
                    && paths.Distinct(StringComparer.Ordinal).Count() == paths.Count
                    && paths.All(path => IsSource(request.WorkingDirectory, path)));
                break;
            case "architecture-planning" when request.TaskId == "planning":
                yield return new("Plan z kryteriami akceptacji i weryfikacją każdego zadania",
                    result.Plan is { Tasks.Count: > 0, Verification.Count: > 0 } plan && plan.Tasks.All(task =>
                        task is { OwnedPaths.Count: > 0, AcceptanceCriteria.Count: > 0, Verification.Count: > 0 }));
                break;
            case SplitPlanning.Outline:
                yield return new("Zarys planu z zależnościami i końcową weryfikacją",
                    result.Plan is { Tasks.Count: > 0, Verification.Count: > 0 } outline
                    && !string.IsNullOrWhiteSpace(outline.Architecture)
                    && outline.Tasks.All(t => !string.IsNullOrWhiteSpace(t?.Id) && !string.IsNullOrWhiteSpace(t.Title)));
                break;
            case SplitPlanning.Part:
                yield return new("Szczegóły zadań z kryteriami i poleceniami testów",
                    result.Plan is { Tasks.Count: > 0 } part && part.Tasks.All(t =>
                        t is { OwnedPaths.Count: > 0, AcceptanceCriteria.Count: > 0, Verification.Count: > 0 }));
                break;
            case "sprint-planning":
                yield return new("Cel sprintu, zadania i kroki demonstracji", result.SprintProposal is { } sprint
                    && !string.IsNullOrWhiteSpace(sprint.Goal) && sprint.DemoSteps is { Count: > 0 }
                    && (sprint.TaskIds is { Count: > 0 } || sprint.NewTasks is { Count: > 0 }));
                break;
            case "qa-preview-planning":
                yield return new("Plan podglądu QA zgodny z regułami hosta", ValidPreview(result.Deployment) && !result.Approved);
                break;
            case "implementation":
                yield return new("Przekazanie do niezależnego QA bez zatwierdzania własnej zmiany", !result.Approved);
                break;
            case "deployment-preparation":
                yield return new("Plan uruchomienia usług", result.Deployment is { Services.Count: > 0 } or { StageServices.Count: > 0 });
                break;
            case "code-quality-report":
                yield return new("Raport doradczy bez zatwierdzenia wydania", !result.Approved);
                break;
            case "runtime-log-analysis":
                yield return new("Diagnoza oparta na przekazanych zdarzeniach",
                    result.LogReview is { Findings.Count: <= 10 } review && !string.IsNullOrWhiteSpace(review.Analysis)
                    && review.Findings.All(f => f is { EvidenceIds.Count: > 0 and <= 20 } && !string.IsNullOrWhiteSpace(f.Description)
                        && logs is not null && f.EvidenceIds.All(id => logs.Any(l => l.Id == id))
                        && logs.Any(l => l.Suspicious && f.EvidenceIds.Contains(l.Id))));
                break;
            case "qa" or "code-review" or "deployment-review":
                // A rejection is a valid review. Only grade the decision against independently available evidence.
                yield return new("Spójna decyzja i zakres wymaganych poprawek", result.ScopeRequest is null
                    || !result.Approved && result.ScopeRequest.Paths is { Count: > 0 } && !string.IsNullOrWhiteSpace(result.ScopeRequest.Reason));
                if (request.Purpose == "qa" && result.Approved && result.PlaywrightRuns is { Count: > 0 } runs)
                {
                    var latest = runs.OrderBy(r => r.At).SelectMany(r => r.Scenarios).GroupBy(s => s.Id).Select(g => g.Last()).ToArray();
                    yield return new("Akceptacja QA poparta wynikami Playwright", runs.MaxBy(r => r.At)!.Complete
                        && latest.Any(s => s.Status is "passed" or "flaky") && latest.All(s => s.Status != "failed"));
                }
                break;
        }
    }

    private static bool IsSource(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !PlanValidator.IsImportSource(path)) return false;
        try { return File.Exists(FactoryStore.SafePath(root, path)); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or UnauthorizedAccessException)
        { return false; }
    }

    private static bool ValidPreview(LocalDeployment? plan)
    {
        if (plan is null) return false;
        try { DeploymentValidator.ValidatePreview(plan); return true; }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return false; }
    }

    internal static Task DeliveryAsync(EventJournal journal, FactoryOptions options, AgentRole role, string taskId,
        bool passed, string criterion) => journal.ObserveAsync(() => new(Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow, role.ToString(), taskId, "implementation-verification", passed ? "pass" : "fail",
            [new(criterion, passed)], options.ModelFor(role).Model));
}
