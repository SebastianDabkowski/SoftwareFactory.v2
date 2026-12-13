using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("SoftwareFactory.Tests")]

namespace SoftwareFactory.Core;

internal sealed record PlaywrightRun(DateTimeOffset At, bool Complete, List<TestScenario> Scenarios);

/// <summary>One isolated observer per host command or QA invocation, including nested Playwright calls.</summary>
internal sealed class PlaywrightCapture : IDisposable
{
    private readonly DirectoryInfo _directory;
    public IReadOnlyDictionary<string, string> Environment { get; }

    private PlaywrightCapture(DirectoryInfo directory, string workspace)
    {
        _directory = directory;
        var reporter = Path.Combine(directory.FullName, "factory-reporter.cjs");
        File.WriteAllText(reporter, Reporter);
        Environment = new Dictionary<string, string>
        {
            ["PW_TEST_REPORTER"] = reporter,
            ["FACTORY_PLAYWRIGHT_ROOT"] = workspace
        };
    }

    public static PlaywrightCapture? Start(string workspace)
    {
        // PW_TEST_REPORTER is an extra reporter, independent of the project's config and --reporter.
        if (!string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("PW_TEST_REPORTER"))) return null;
        DirectoryInfo? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("sf-playwright-");
            return new(directory, Path.GetFullPath(workspace));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (directory is not null) Cleanup(directory);
            return null;
        }
    }

    public List<PlaywrightRun> Read()
    {
        var runs = new List<PlaywrightRun>();
        try
        {
            if (File.GetAttributes(_directory.FullName).HasFlag(FileAttributes.ReparsePoint)) return runs;
            foreach (var file in _directory.EnumerateFiles("run-*.json").Take(256).OrderByDescending(f => f.Name).Take(16))
            {
                try
                {
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > 524288) continue;
                    using var input = file.OpenRead();
                    var bytes = new byte[(int)file.Length];
                    input.ReadExactly(bytes);
                    var run = JsonSerializer.Deserialize<PlaywrightRun>(bytes, Json.Options);
                    if (run?.Scenarios is not { Count: > 0 } || run.At == default) continue;
                    var cases = new List<TestScenario>();
                    foreach (var item in run.Scenarios.Take(500))
                    {
                        if (item?.File is null || item.Title is null) continue;
                        var scenario = item with { Id = TestScenario.StableId(item.File, item.Project, item.Title) };
                        if (scenario.Sanitize() is { } safe) cases.Add(safe);
                    }
                    if (cases.Count > 0)
                        runs.Add(new(run.At, run.Complete && cases.Count == run.Scenarios.Count, cases));
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // A broken or partial report must not change the command's exit status or hide other runs.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return runs.OrderBy(r => r.At).ToList();
    }

    public void Dispose() => Cleanup(_directory);

    private static void Cleanup(DirectoryInfo directory)
    {
        try { directory.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Whitelist scenario metadata only. Never copy errors, stdout, attachments, traces or test data.
    private const string Reporter = """
        const fs = require('node:fs');
        const path = require('node:path');
        const { randomUUID } = require('node:crypto');
        const clean = (value, limit) => typeof value === 'string' ? value.slice(0, 2048)
          .replace(/[\u0000-\u001f\s]+/g, ' ')
          .replace(/(?:https?:\/\/|[a-z]:[\\/]|(?:^|\s)[\\/])\S+/gi, '…')
          .replace(/(?:\bbearer\s+|\b(?:password|passwd|secret|token|api[_-]?key|cookie|authorization|hasło|haslo)\s*[:=]).*/gi, '…')
          .trim().slice(0, limit) || null : null;
        const outcome = status => status === 'passed' ? 'passed'
          : status === 'skipped' || status === 'interrupted' ? 'skipped' : 'failed';
        module.exports = class {
          printsToStdio() { return false; }
          onBegin(config, suite) { this.suite = suite; }
          onError() { this.incomplete = true; }
          onEnd(result) {
            try {
              const tests = this.suite?.allTests() ?? [];
              if (!tests.some(t => t.results.length)) return; // --list is not a test execution.
              let complete = !this.incomplete && ['passed', 'failed'].includes(result.status);
              let size = 0;
              const scenarios = [];
              for (const t of tests) {
                if (scenarios.length === 500) { complete = false; break; }
                const file = path.relative(process.env.FACTORY_PLAYWRIGHT_ROOT, t.location.file).split(path.sep).join('/');
                if (file.length > 240 || file.startsWith('../') || path.isAbsolute(file)) { complete = false; continue; }
                const title = clean(t.titlePath().slice(3).join(' › ') || t.title, 240);
                const annotation = type => t.annotations.find(a => a.type === type)?.description;
                const attempts = t.results.slice(-12).map(r => ({
                  status: outcome(r.status), at: r.startTime, durationMs: Math.max(0, r.duration)
                }));
                const last = attempts.at(-1);
                if (!last || t.results.length > 12 || t.results.some(r => r.status === 'interrupted')
                  || (last.status === 'skipped' && t.expectedStatus !== 'skipped')) complete = false;
                const status = t.outcome() === 'flaky' ? 'flaky' : t.outcome() === 'unexpected' ? 'failed' : last?.status ?? 'skipped';
                const scenario = { title, file, project: clean(t.parent.project()?.name, 80),
                  requirementId: clean(annotation('requirement'), 80), description: clean(annotation('description'), 360),
                  status, at: last?.at ?? result.startTime, durationMs: attempts.reduce((n, a) => n + a.durationMs, 0), attempts };
                size += Buffer.byteLength(JSON.stringify(scenario)) + 1;
                if (size > 524000) { complete = false; break; }
                scenarios.push(scenario);
              }
              const name = 'run-' + Date.now() + '-' + randomUUID() + '.json';
              fs.writeFileSync(path.join(__dirname, name), JSON.stringify({ at: result.startTime, complete, scenarios }), { flag: 'wx' });
            } catch { /* Reporting cannot override Playwright's result. */ }
          }
        };
        """;
}
