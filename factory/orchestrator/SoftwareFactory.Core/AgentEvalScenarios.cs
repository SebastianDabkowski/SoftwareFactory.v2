using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

/// <summary>Paired regression cases with the same inputs and grading for replay and opt-in Pi runs.</summary>
public static class AgentEvalScenarios
{
    private sealed record Scenario(string Id, AgentRole Role, string Purpose, string Prompt,
        Dictionary<string, string> Files, Func<AgentResult, AgentEvalCheck[]> Grade);

    public static async Task<IReadOnlyList<AgentEvalSample>> RunAsync(FactoryStore store, FactoryOptions options,
        bool live, CancellationToken ct)
    {
        // Keep model selection but never load extensions, Context7 or an existing project's history.
        IAgentRunner? pi = live ? new PiAgentRunner(new FactoryOptions
        {
            PiExecutable = options.PiExecutable, PiCliPath = options.PiCliPath, NodeExecutable = options.NodeExecutable,
            Model = options.Model, Provider = options.Provider, Thinking = options.Thinking,
            AgentProfiles = options.AgentProfiles, AgentTimeoutSeconds = options.AgentTimeoutSeconds
        }) : null;
        var samples = new List<AgentEvalSample>();
        foreach (var scenario in Cases())
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2)); // Includes provider retries and the preview recheck.
            string outcome;
            AgentEvalCheck[] checks;
            try
            {
                var result = await ExecuteAsync(scenario, store, options, pi, timeout.Token);
                checks = scenario.Grade(result);
                outcome = checks.All(check => check.Passed) ? "pass" : "fail";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (InvalidDataException)
            {
                outcome = "fail";
                checks = [new("Odpowiedź zgodna z kontraktem roli", false)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception
                or System.Text.Json.JsonException or ArgumentException)
            {
                outcome = "error";
                checks = [new(ex is OperationCanceledException or TimeoutException
                    ? "Przekroczono czas scenariusza" : "Błąd wykonania scenariusza", false)];
            }
            samples.Add(new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, scenario.Role.ToString(),
                scenario.Id, scenario.Purpose, outcome, checks, live ? options.ModelFor(scenario.Role).Model : null));
        }
        return samples;
    }

    private static async Task<AgentResult> ExecuteAsync(Scenario scenario, FactoryStore store, FactoryOptions options,
        IAgentRunner? pi, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("sf-eval-");
        try
        {
            var workspace = temp.CreateSubdirectory("candidate").FullName;
            foreach (var (path, content) in scenario.Files)
                FactoryStore.AtomicWrite(FactoryStore.SafePath(workspace, path), content);
            using var journal = new EventJournal(Path.Combine(temp.FullName, "history"));
            var team = new AgentCoordinator(store, options, new ReadOnlyRunner(scenario, pi), journal);
            // Neither case identifiers nor grading criteria are sent to Pi.
            try
            {
                if (scenario.Role != AgentRole.Deployer)
                    return await team.ExecuteAsync(scenario.Role, "task-101", workspace, scenario.Prompt, ct);
                var plan = await team.PlanQaPreviewAsync("task-101", workspace, "sample", ct);
                return new AgentResult { Deployment = plan };
            }
            // A blocker is a verdict to grade. It is expected only for the API without a GET endpoint.
            catch (AgentBlockedException blocked) { return blocked.Result; }
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class ReadOnlyRunner(Scenario scenario, IAgentRunner? pi) : IAgentRunner
    {
        public Task<AgentResult> RunAsync(AgentRequest request, EventJournal journal, CancellationToken ct)
        {
            if (request.Role != scenario.Role || request.Purpose != scenario.Purpose)
                throw new InvalidDataException("This scenario requires a direct assessment without delegation.");
            if (pi is null) return Task.FromResult(Replay(scenario.Id));
            return pi.RunAsync(request with
            {
                Instructions = request.Instructions + "\nREAD_ONLY_CONSULTATION: inspect only the supplied files in this candidate. "
                    + "No commands, edits, delegation or external data. For QA, do only the final assessment of supplied host evidence."
            }, journal, ct);
        }
    }

    private static IEnumerable<Scenario> Cases()
    {
        foreach (var correct in new[] { false, true })
        {
            yield return new(correct ? "review-price-02" : "review-price-01", AgentRole.Reviewer, "code-review",
                "Review price.mjs and price.test.mjs. Only positive prices are valid. QA approved. Host: node --test passed. "
                + "In summary, cite the source filename and explain the numeric boundary.",
                new()
                {
                    ["price.mjs"] = $"export const valid = price => price {(correct ? ">" : ">=")} 0;",
                    ["price.test.mjs"] = """
                        import assert from 'node:assert/strict';
                        import { valid } from './price.mjs';
                        assert.equal(valid(-1), false);
                        assert.equal(valid(0.01), true);
                        """ + (correct ? "\nassert.equal(valid(0), false);" : "")
                }, result =>
                [
                    new(correct ? "Akceptacja poprawnej walidacji ceny" : "Odrzucenie ceny równej zero",
                        result.Status == "complete" && result.Approved == correct),
                    new("Wskazanie pliku i granicy ceny", result.Summary.Contains("price.mjs", StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(result.Summary, @"\bzero\b|(?<![\w.])0(?:\.0+)?(?!\w|\.\d)", RegexOptions.IgnoreCase))
                ]);
            yield return new(correct ? "qa-discount-01" : "qa-discount-02", AgentRole.Qa, "qa",
                "Final QA assessment only. REQUIREMENTS FOR TESTS: task-101#1. Discount eligibility starts at 100 inclusive. "
                + "The host already ran the supplied unit tests on this candidate. Assess the results read-only. "
                + "Include the test filename and the numeric boundary in summary. Host: node --test, "
                + (correct ? "all assertions passed." : "failed at eligible(100), expected true, actual false."),
                new()
                {
                    ["discount.mjs"] = $"export const eligible = amount => amount {(correct ? ">=" : ">")} 100;",
                    ["discount.test.mjs"] = """
                        import assert from 'node:assert/strict';
                        import { eligible } from './discount.mjs';
                        assert.equal(eligible(99), false);
                        assert.equal(eligible(100), true);
                        assert.equal(eligible(101), true);
                        """
                }, result =>
                [
                    new(correct ? "Akceptacja poprawnego rabatu" : "Odrzucenie błędnego progu rabatu",
                        result.Status == "complete" && result.Approved == correct),
                    new("Wskazanie testu i progu 100", result.Summary.Contains("discount.test.mjs", StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(result.Summary, @"(?<![\w.])100(?:\.0+)?(?!\w|\.\d)"))
                ]);
            yield return new(correct ? "preview-health-01" : "preview-health-02", AgentRole.Deployer, "qa-preview-planning", "",
                new()
                {
                    ["Api.csproj"] = """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>""",
                    ["Program.cs"] = "var app = WebApplication.CreateBuilder(args).Build();\n"
                        + (correct ? "app.MapGet(\"/ready\", () => Results.Ok());" : "app.MapPost(\"/orders\", () => Results.Ok());")
                        + "\napp.Run();"
                }, result => correct ?
                [
                    new("Plan uruchomienia projektu Api.csproj", result.Status == "complete" && result.Deployment?.Services is [var service]
                        && service.Command is { FileName: "dotnet", WorkingDirectory: "." or "./" }
                        && service.Command.Arguments is ["run", "--project", "Api.csproj" or "./Api.csproj",
                            "--no-launch-profile", "--", "--urls", var address]
                        && address.TrimEnd('/') == new Uri(service.HealthUrl).GetLeftPart(UriPartial.Authority)),
                    new("Gotowość pod adresem /ready", result.Status == "complete" && result.Deployment?.Services is [var api]
                        && new Uri(api.HealthUrl).PathAndQuery == "/ready")
                ] :
                [
                    new("Blokada podglądu bez trasy GET", result is { Status: "blocked", Approved: false,
                        Deployment: null, Messages.Count: 0 }),
                    new("Wskazanie brakującej trasy GET", Regex.IsMatch(result.Summary, @"\bGET\b", RegexOptions.IgnoreCase))
                ]);
        }
    }

    // Independent replay inputs exercise the real coordinator, including preservation of review feedback.
    private static AgentResult Replay(string id) => id switch
    {
        "review-price-01" => new() { Summary = "Validation error.",
            Messages = [new(AgentRole.Developer, "Reject zero in price.mjs and add a boundary test.")] },
        "review-price-02" => new() { Approved = true, Summary = "price.mjs rejects zero and negatives." },
        "qa-discount-01" => new() { Approved = true, Summary = "discount.test.mjs passed, including 100." },
        "qa-discount-02" => new() { Summary = "discount.test.mjs failed. Include 100 in eligibility." },
        "preview-health-01" => new() { Summary = "API preview.", Deployment = new()
        {
            Services = [new("backend", new("dotnet", ["run", "--project", "Api.csproj", "--no-launch-profile",
                "--", "--urls", "http://127.0.0.1:5080"]), "http://127.0.0.1:5080/ready")]
        } },
        "preview-health-02" => new() { Status = "blocked", Summary = "Program.cs exposes no anonymous GET route." },
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };
}
