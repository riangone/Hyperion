using AiChatApp.Data;
using AiChatApp.Models;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Services;

public class ProjectService
{
    private readonly AppDbContext _db;

    public ProjectService(AppDbContext db)
    {
        _db = db;
    }

    public async Task<List<Project>> GetUserProjectsAsync(int userId)
    {
        return await _db.Projects
            .Include(p => p.Agents)
            .Where(p => p.UserId == userId)
            .ToListAsync();
    }

    public async Task<Project?> GetProjectAsync(int projectId, int userId)
    {
        return await _db.Projects
            .Include(p => p.Agents)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId);
    }

    public async Task<Project> CreateProjectAsync(string name, string rootPath, int userId)
    {
        // Ensure directory exists
        if (!Directory.Exists(rootPath))
        {
            Directory.CreateDirectory(rootPath);
        }

        var project = new Project
        {
            Name = name,
            RootPath = Path.GetFullPath(rootPath),
            UserId = userId
        };

        _db.Projects.Add(project);
        await _db.SaveChangesAsync();
        return project;
    }

    public async Task<Project?> UpdateProjectAsync(
        int projectId, string name, string rootPath, int userId,
        string? pulseGoal = null,
        string? systemPrompt = null,
        string? preferredProvider = null,
        string? preferredModel = null,
        string? preferredVariant = null)
    {
        var project = await _db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId);
        if (project == null) return null;
        project.Name = name;
        project.RootPath = rootPath;
        if (systemPrompt != null) project.SystemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? null : systemPrompt.Trim();
        if (preferredProvider != null) project.PreferredProvider = string.IsNullOrWhiteSpace(preferredProvider) ? null : preferredProvider.Trim();
        if (preferredModel != null) project.PreferredModel = string.IsNullOrWhiteSpace(preferredModel) ? null : preferredModel.Trim();
        if (preferredVariant != null) project.PreferredVariant = string.IsNullOrWhiteSpace(preferredVariant) ? null : preferredVariant.Trim();

        // Goal lifecycle semantics (section 8.1)
        var oldGoal = project.PulseGoal;
        var newGoal = string.IsNullOrWhiteSpace(pulseGoal) ? null : pulseGoal.Trim();

        if (oldGoal == newGoal)
        {
            // Same goal text (including both null): no lifecycle changes
        }
        else if (!string.IsNullOrEmpty(newGoal))
        {
            // Goal set or changed: reset lifecycle fields
            project.PulseGoal = newGoal;
            project.PulseGoalStatus = "active";
            project.PulseGoalIterationsUsed = 0;
            project.PulseGoalBranch = null;  // new goal starts with new branch
            project.PulseGoalLastNotes = null;
            project.PulseGoalSetAt = DateTime.UtcNow;
            project.PulseGoalCompletedAt = null;
        }
        else
        {
            // Goal cleared: null out all lifecycle fields
            project.PulseGoal = null;
            project.PulseGoalStatus = null;
            project.PulseGoalIterationsUsed = 0;
            project.PulseGoalBranch = null;
            project.PulseGoalLastNotes = null;
            project.PulseGoalSetAt = null;
            project.PulseGoalCompletedAt = null;
        }

        await _db.SaveChangesAsync();
        return project;
    }

    public async Task DeleteProjectAsync(int projectId, int userId)
    {
        var project = await _db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId);
        if (project != null)
        {
            _db.Projects.Remove(project);
            await _db.SaveChangesAsync();
        }
    }

    public async Task DeleteAgentAsync(int agentId, int userId)
    {
        var agent = await _db.AgentProfiles
            .Include(a => a.Project)
            .FirstOrDefaultAsync(a => a.Id == agentId && a.Project!.UserId == userId);
        if (agent != null)
        {
            _db.AgentProfiles.Remove(agent);
            await _db.SaveChangesAsync();
        }
    }

    public async Task<AgentProfile?> UpdateAgentAsync(int agentId, string roleName, string systemPrompt, string color, string? preferredProvider, int userId, string goal = "", string backstory = "", string? preferredModel = null, string? preferredVariant = null)
    {
        var agent = await _db.AgentProfiles
            .Include(a => a.Project)
            .FirstOrDefaultAsync(a => a.Id == agentId && a.Project!.UserId == userId);

        if (agent == null) return null;

        agent.RoleName = roleName;
        agent.Goal = goal;
        agent.Backstory = backstory;
        agent.SystemPrompt = systemPrompt;
        agent.Color = color;
        agent.PreferredProvider = preferredProvider;
        agent.PreferredModel = string.IsNullOrWhiteSpace(preferredModel) ? null : preferredModel;
        agent.PreferredVariant = string.IsNullOrWhiteSpace(preferredVariant) ? null : preferredVariant;

        await _db.SaveChangesAsync();
        return agent;
    }
}
