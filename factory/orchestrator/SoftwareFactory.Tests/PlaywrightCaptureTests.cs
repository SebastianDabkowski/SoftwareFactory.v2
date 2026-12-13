using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class PlaywrightCaptureTests
{
    [Fact]
    public async Task ExtraReporterSeparatesRunsAndPreservesRetriesWithoutLogsOrAttachments()
    {
        using var fixture = new Fixture();
        var root = fixture.Store.ProjectPath("proj1");
        string directory;
        using (var capture = PlaywrightCapture.Start(root))
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PW_TEST_REPORTER")))
            {
                Assert.Null(capture); // A caller-supplied observer must not be replaced.
                return;
            }
            Assert.NotNull(capture);
            directory = Path.GetDirectoryName(capture.Environment["PW_TEST_REPORTER"])!;
            // Exercise the real JavaScript observer via its Playwright callbacks. No browser or npm install required.
            const string driver = """
                const Reporter = require(process.env.PW_TEST_REPORTER);
                const sample = {
                  titlePath: () => ['', 'chromium', 'orders.spec.ts', 'Orders', 'Create'],
                  location: { file: require('node:path').resolve('tests/browser/orders.spec.ts') },
                  annotations: [
                    {type:'description', description:'Klient składa zamówienie.'},
                    {type:'requirement', description:'task-101#2'},
                    {type:'issue', description:'private-note'}
                  ],
                  parent: { project: () => ({name:'chromium'}) },
                  expectedStatus: 'passed', outcome: () => 'flaky',
                  results: [
                    {status:'failed', startTime:new Date(10000), duration:200, error:{message:'private-failure'}},
                    {status:'passed', startTime:new Date(12000), duration:100, attachments:['private-attachment']}
                  ]
                };
                for (const [seconds, count] of [[90, 501], [10, 1]]) {
                  const observer = new Reporter();
                  observer.onBegin({}, {allTests:() => Array(count).fill(sample)});
                  observer.onEnd({status:'passed', startTime:new Date(seconds * 1000)});
                }
                """;
            var result = await new ProcessCommandRunner().RunAsync(new("node", ["-e", driver]), root, default, capture.Environment);
            Assert.True(result.ExitCode == 0, result.Output);
            File.WriteAllText(Path.Combine(directory, "run-invalid.json"), "{");
            File.WriteAllText(Path.Combine(directory, "run-oversized.json"), new string('x', 525000));
            var runs = capture.Read();
            Assert.Equal(2, runs.Count);
            Assert.True(runs[0].Complete);
            var test = Assert.Single(runs[0].Scenarios);
            Assert.Equal("Orders › Create", test.Title);
            Assert.Equal("Klient składa zamówienie.", test.Description);
            Assert.Equal("task-101#2", test.RequirementId);
            Assert.Equal("tests/browser/orders.spec.ts", test.File);
            Assert.Equal("chromium", test.Project);
            Assert.Equal(TestScenario.StableId(test.File!, test.Project, test.Title), test.Id);
            Assert.Equal("flaky", test.Status);
            Assert.Equal(300, test.DurationMs);
            Assert.Equal(["failed", "passed"], test.Attempts.Select(a => a.Status));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(10), test.Attempts[0].At);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(12), test.At);
            Assert.False(runs[1].Complete);
            Assert.Equal(500, runs[1].Scenarios.Count);
            Assert.DoesNotContain("private-", Json.Serialize(runs));
            Assert.DoesNotContain(root, Json.Serialize(runs));
        }
        Assert.False(Directory.Exists(directory));
    }
}
