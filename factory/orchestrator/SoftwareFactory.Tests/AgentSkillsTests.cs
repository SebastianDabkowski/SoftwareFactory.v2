using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class AgentSkillsTests
{
    private static AgentSkill Sample => new("qa-check", "Verify: a buyer's journey", "Check the UI.", ["qa", "reviewer"], true);

    [Fact]
    public void OnlyAssignedSkillsAreExplicitAndAnExistingPiKeepsItsOwnDocument()
    {
        using var f = new Fixture();
        var root = f.Store.Root;
        var empty = AgentSkills.Read(root);
        var added = AgentSkills.Save(root, empty.Revision, "create", Sample.Name, Sample)!;
        Assert.Null(AgentSkills.Save(root, empty.Revision, "remove", Sample.Name, null));
        List<string> args = ["--no-skills"];
        Assert.Empty(AgentSkills.AddArguments(root, AgentRole.Architect, args));
        Assert.Equal(["qa-check"], AgentSkills.AddArguments(root, AgentRole.Qa, args));
        var old = args[2];
        Assert.Equal(["--no-skills", "--skill", old], args);
        Assert.Equal(Sample.Markdown, File.ReadAllText(old));
        var change = Sample with { Instructions = "New instructions." };
        var updated = AgentSkills.Save(root, added.Revision, "update", Sample.Name, change)!;
        args.Clear();
        Assert.Single(AgentSkills.AddArguments(root, AgentRole.Reviewer, args));
        Assert.NotEqual(old, args[1]);
        Assert.Equal(Sample.Markdown, File.ReadAllText(old));
        Assert.Equal(change.Markdown, File.ReadAllText(args[1]));
        var disabled = AgentSkills.Save(root, updated.Revision, "update", Sample.Name, change with { Enabled = false })!;
        Assert.Empty(AgentSkills.AddArguments(root, AgentRole.Qa, []));
        Assert.Empty(AgentSkills.Save(root, disabled.Revision, "remove", Sample.Name, null)!.Items);
        Assert.Empty(AgentSkills.Read(root).Items);
    }

    [Fact]
    public void RejectsUnknownRolesPathsDuplicatesAndAlteredFiles()
    {
        using var f = new Fixture();
        var root = f.Store.Root;
        foreach (var bad in new[] { Sample with { Name = "../qa" }, Sample with { Name = "x--y" },
            Sample with { Roles = ["qa", "unknown"] }, Sample with { Description = "text\n---" },
            Sample with { Instructions = new string('a', 32768) } })
            Assert.Throws<ArgumentException>(() => bad.Validate());
        var saved = AgentSkills.Save(root, AgentSkills.Read(root).Revision, "create", Sample.Name, Sample)!;
        Assert.Throws<ArgumentException>(() => AgentSkills.Save(root, saved.Revision, "create", Sample.Name, Sample));
        File.WriteAllText(Sample.FilePath(root), "Unexpected");
        Assert.Throws<InvalidDataException>(() => AgentSkills.AddArguments(root, AgentRole.Qa, []));
    }

    [Fact]
    public async Task RunnerOffersTheAssignedSkillWithoutLoadingProjectSkills()
    {
        using var f = new Fixture();
        var root = f.Store.Root;
        AgentSkills.Save(root, AgentSkills.Read(root).Revision, "create", Sample.Name, Sample);
        var script = Path.Combine(root, "probe.mjs");
        File.WriteAllText(script, """
            import {createInterface} from 'node:readline';
            const send = x => console.log(JSON.stringify(x));
            for await (const line of createInterface({input:process.stdin})) {
              const c=JSON.parse(line);
              send({type:'response',id:c.id,success:true,data:c.type==='get_state'?{model:{provider:'test',id:'model'},thinkingLevel:'low'}:{}});
              if(c.type==='prompt'){
                const args=process.argv.slice(2);
                const files=args.flatMap((x,i)=>x==='--skill'?[args[i+1]]:[]);
                const summary=args.includes('--no-skills')?JSON.stringify(files):'discovery enabled';
                send({type:'message_end',message:{role:'assistant',content:[{type:'text',text:JSON.stringify({status:'complete',summary,approved:true,messages:[]})}]}});
                send({type:'agent_settled',aborted:false});
              }
            }
            """);
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var runner = new PiAgentRunner(new FactoryOptions { PiCliPath = script, AgentTimeoutSeconds = 12 }, f.Store);
        foreach (var role in new[] { AgentRole.Reviewer, AgentRole.Developer })
        {
            var result = await runner.RunAsync(new(role, "task-101", f.Store.ProjectPath("proj1"), "Test", "Check"), journal, default);
            var files = Json.Parse<string[]>(result.Summary);
            if (role == AgentRole.Reviewer) Assert.Equal(Sample.FilePath(root), Assert.Single(files));
            else Assert.Empty(files);
        }
    }
}
