using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace AiChatApp.Endpoints;

public static class ProjectEndpoints
{
    public static void MapProjectEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/projects").RequireAuthorization();

        group.MapGet("/", async (ProjectService projectService, ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var projects = await projectService.GetUserProjectsAsync(userId);
            return Results.Ok(projects);
        });

        group.MapPost("/", async ([FromForm] string name, [FromForm] string rootPath, ProjectService projectService, ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var p = await projectService.CreateProjectAsync(name, rootPath, userId);

            var html = $@"
                <div class='flex items-center group w-full mb-1'>
                    <button onclick='selectProject({p.Id}, ""{p.Name}"", ""{p.RootPath}"")' 
                            class='btn btn-ghost btn-sm h-auto py-2 flex-1 justify-start font-normal text-left whitespace-normal break-all'>
                        <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4 mr-2 shrink-0""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""M2.25 12.75V12A2.25 2.25 0 0 1 4.5 9.75h15A2.25 2.25 0 0 1 21.75 12v.75m-19.5 0A2.25 2.25 0 0 0 4.5 15h15a2.25 2.25 0 0 0 2.25-2.25m-19.5 0v.25A2.25 2.25 0 0 0 4.5 17.5h15a2.25 2.25 0 0 0 2.25-2.25v-.25"" /></svg>
                        <span class='flex-1'>{p.Name}</span>
                    </button>
                    <button onclick='openProjectEditModal({p.Id}, ""{p.Name}"", ""{p.RootPath}"")' title='Edit' class='btn btn-ghost btn-xs opacity-0 group-hover:opacity-60 px-1'>
                        <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""m16.862 4.487 1.687-1.688a1.875 1.875 0 1 1 2.652 2.652L6.832 19.82a4.5 4.5 0 0 1-1.897 1.13l-2.685.8.8-2.685a4.5 4.5 0 0 1 1.13-1.897L16.863 4.487Zm0 0L19.5 7.125"" /></svg>
                    </button>
                    <button hx-delete='/api/projects/{p.Id}' hx-target='closest div' hx-swap='outerHTML' class='btn btn-ghost btn-xs opacity-0 group-hover:opacity-60 px-1'>
                        <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""m14.74 9-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 0 1-2.244 2.077H8.084a2.25 2.25 0 0 1-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 0 0-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 0 1 3.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 0 0-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 0 0-7.5 0"" /></svg>
                    </button>
                </div>";
            return Results.Content(html, "text/html");
        }).DisableAntiforgery();

        group.MapPut("/{id}", async (
            int id,
            [FromForm] string name,
            [FromForm] string rootPath,
            [FromForm] string? pulseGoal,
            [FromForm] string? systemPrompt,
            [FromForm] string? preferredProvider,
            [FromForm] string? preferredModel,
            [FromForm] string? preferredVariant,
            ProjectService projectService,
            ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var project = await projectService.UpdateProjectAsync(
                id, name, rootPath, userId, pulseGoal,
                systemPrompt, preferredProvider, preferredModel, preferredVariant);
            if (project == null) return Results.NotFound();
            return Results.Ok(new
            {
                project.Id,
                project.Name,
                project.RootPath,
                project.PulseGoal,
                project.SystemPrompt,
                project.PreferredProvider,
                project.PreferredModel,
                project.PreferredVariant
            });
        }).DisableAntiforgery();

        group.MapDelete("/{id}", async (int id, ProjectService projectService, ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            await projectService.DeleteProjectAsync(id, userId);
            return Results.Ok();
        }).DisableAntiforgery();

        // HTMX components for UI
        group.MapGet("/list-html", async (ProjectService projectService, ClaimsPrincipal user, [FromQuery] int? page, [FromQuery] int? pageSize) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var pg = page ?? 1;
            var ps = pageSize ?? 100;
            var allProjects = await projectService.GetUserProjectsAsync(userId);
            var paged = allProjects.Skip((pg - 1) * ps).Take(ps + 1).ToList();

            if (!allProjects.Any() && pg == 1)
                return Results.Content("<div class='text-center py-4 opacity-40 text-sm'>No projects yet.</div>", "text/html");

            var hasMore = paged.Count > ps;
            var projects = paged.Take(ps).ToList();

            var html = string.Concat(projects.Select((p, index) => {
                var isLast = index == projects.Count - 1 && hasMore;
                var scrollAttr = isLast ? $"hx-get='/api/projects/list-html?page={pg + 1}&pageSize={ps}' hx-trigger='revealed' hx-swap='afterend'" : "";
                return $@"
                <div class='flex items-center group w-full mb-1' {scrollAttr}>
                    <button onclick='selectProject({p.Id}, ""{p.Name}"", ""{p.RootPath}"")'
                            class='btn btn-ghost btn-sm h-auto py-2 flex-1 justify-start font-normal text-left whitespace-normal break-all'>
                        <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4 mr-2 shrink-0""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""M2.25 12.75V12A2.25 2.25 0 0 1 4.5 9.75h15A2.25 2.25 0 0 1 21.75 12v.75m-19.5 0A2.25 2.25 0 0 0 4.5 15h15a2.25 2.25 0 0 0 2.25-2.25m-19.5 0v.25A2.25 2.25 0 0 0 4.5 17.5h15a2.25 2.25 0 0 0 2.25-2.25v-.25"" /></svg>
                        <span class='flex-1'>{p.Name}</span>
                    </button>
                    <button onclick='openProjectEditModal({p.Id}, ""{p.Name}"", ""{p.RootPath}"")' title='Edit' class='btn btn-ghost btn-xs opacity-0 group-hover:opacity-60 px-1'>
                        <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""m16.862 4.487 1.687-1.688a1.875 1.875 0 1 1 2.652 2.652L6.832 19.82a4.5 4.5 0 0 1-1.897 1.13l-2.685.8.8-2.685a4.5 4.5 0 0 1 1.13-1.897L16.863 4.487Zm0 0L19.5 7.125"" /></svg>
                    </button>
                    <button hx-delete='/api/projects/{p.Id}' hx-target='closest div' hx-swap='outerHTML' class='btn btn-ghost btn-xs opacity-0 group-hover:opacity-60 px-1'>
                        <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""m14.74 9-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 0 1-2.244 2.077H8.084a2.25 2.25 0 0 1-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 0 0-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 0 1 3.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 0 0-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 0 0-7.5 0"" /></svg>
                    </button>
                </div>";
            }));
            return Results.Content(html, "text/html");
        });
    }
}
