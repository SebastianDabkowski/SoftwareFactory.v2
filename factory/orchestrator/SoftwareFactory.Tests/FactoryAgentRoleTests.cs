using SoftwareFactory.Core;
using Xunit;

namespace SoftwareFactory.Tests;

public sealed class FactoryAgentRoleTests
{
    [Fact]
    public void RepairProfilesAreIndependentAndUseSharedDefaults()
    {
        var options = Json.Parse<FactoryOptions>("""
            {
                "provider": "base", "model": "shared", "thinking": "low",
                "agentProfiles": {
                    "devOps": { "model": "infrastructure", "thinking": "high" },
                    "factoryDeveloper": { "provider": "factory", "model": "worker" },
                    "selfFix": { "model": "diagnostics" }
                }
            }
            """);
        options.Validate();
        var saved = Json.Parse<FactoryOptions>(Json.Serialize(options));
        Assert.Equal(new("base", "infrastructure", "high", true), saved.ModelFor(AgentRole.DevOps));
        Assert.Equal(new("factory", "worker", "low", true), saved.ModelFor(AgentRole.FactoryDeveloper));
        Assert.Equal(new("base", "diagnostics", "low", true), saved.ModelFor(AgentRole.SelfFix));
        Assert.Equal(new("base", "shared", "low", false), saved.ModelFor(AgentRole.Developer));
    }

    [Theory]
    [InlineData(AgentRole.DevOps, "devops")]
    [InlineData(AgentRole.FactoryDeveloper, "factorydeveloper")]
    [InlineData(AgentRole.SelfFix, "selffix")]
    public void RepairSkillsAreAssignedToOneRoleOnly(AgentRole role, string id)
    {
        using var f = new Fixture();
        var root = f.Store.Root;
        var skill = new AgentSkill("repair-check", "Review incidents", "Inspect test logs.", [id], true);
        AgentSkills.Save(root, AgentSkills.Read(root).Revision, "create", skill.Name, skill);
        Assert.Equal([skill.Name], AgentSkills.AddArguments(root, role, []));
        foreach (var other in Enum.GetValues<AgentRole>().Where(r => r != role))
            Assert.Empty(AgentSkills.AddArguments(root, other, []));
    }

    [Theory]
    [InlineData(AgentRole.DevOps)]
    [InlineData(AgentRole.FactoryDeveloper)]
    [InlineData(AgentRole.SelfFix)]
    public async Task ProjectCannotInvokeOrConsultRepairWorkers(AgentRole role)
    {
        using var f = new Fixture();
        var workspace = f.Store.ProjectPath("proj1");
        using var journal = new EventJournal(f.Store.HistoryPath("proj1"));
        var options = new FactoryOptions();
        var team = new AgentCoordinator(f.Store, options, f.Agents, journal);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            team.ExecuteAsync(role, "task-101", workspace, "Run this project task", default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PiAgentRunner(options).RunAsync(new(role, "task-101", workspace, "work", "run"), journal, default));
        Assert.Empty(f.Agents.Calls);
        f.Agents.OnRun = _ => Task.FromResult(new AgentResult
        {
            Status = "needsInput", Summary = "Question", Messages = [new(role, "Please deploy changes")]
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            team.ExecuteAsync(AgentRole.Developer, "task-101", workspace, "Implement", default));
        Assert.Equal(AgentRole.Developer, Assert.Single(f.Agents.Calls).Role);
    }
}
