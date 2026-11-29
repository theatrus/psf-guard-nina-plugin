using System.Windows.Input;
using PsfGuard.Nina.Sync.TargetScheduler;

namespace PsfGuard.Nina.Plugin;

public sealed partial class PsfGuardPlugin
{
    public sealed record ProjectToMove(ProfileProject Project, string Label);

    public ICommand RefreshProjectsCommand { get; }
    public ICommand MoveProjectCommand { get; }
    public string MoveDestinationName => profileService.ActiveProfile?.Name ?? string.Empty;
    public IReadOnlyList<ProjectToMove> ProjectsToMove { get; private set; } = [];
    private ProjectToMove? selectedProject;
    private (string Path, Guid Profile)? listedDestination;

    public ProjectToMove? SelectedProjectToMove
    {
        get => selectedProject;
        set
        {
            selectedProject = value;
            RaisePropertyChanged();
            RaiseCommandStates();
        }
    }

    private void ClearProjectList()
    {
        listedDestination = null;
        ProjectsToMove = [];
        SelectedProjectToMove = null;
        RaisePropertyChanged(nameof(ProjectsToMove));
        RaisePropertyChanged(nameof(MoveDestinationName));
    }

    private (string Path, Guid Profile) ProjectDestination() =>
        (TargetSchedulerDatabase, profileService.ActiveProfile.Id);

    private async Task<string> RefreshProjectsAsync(CancellationToken token)
    {
        ClearProjectList();
        var destination = ProjectDestination();
        var projects = await new TargetSchedulerCatalogWriter(destination.Path, destination.Profile)
            .ListProjectsToMoveAsync(token);
        if (ProjectDestination() != destination)
        {
            return "The destination changed. Refresh the project list.";
        }
        var names = profileService.Profiles.ToDictionary(profile => profile.Id, profile => profile.Name);
        ProjectsToMove = projects.Select(project =>
        {
            var source = Guid.TryParse(project.ProfileId, out var id) && names.TryGetValue(id, out var name)
                ? name : project.ProfileId;
            return new ProjectToMove(project, $"{project.Name}  ({source}, project {project.Id})");
        }).ToArray();
        listedDestination = destination;
        RaisePropertyChanged(nameof(ProjectsToMove));
        return projects.Count == 0 ? "No projects found in other profiles." : "Choose a project to move.";
    }

    private async Task<string> MoveProjectAsync(CancellationToken token)
    {
        var destination = ProjectDestination();
        var selected = SelectedProjectToMove;
        if (listedDestination != destination || selected is null || !ProjectsToMove.Contains(selected))
        {
            throw new InvalidOperationException("Refresh the project list and select a project.");
        }
        var name = MoveDestinationName;
        await new TargetSchedulerCatalogWriter(destination.Path, destination.Profile)
            .MoveProjectHereAsync(selected.Project, token);
        if (listedDestination == destination)
        {
            ProjectsToMove = ProjectsToMove.Where(item => item != selected).ToArray();
            SelectedProjectToMove = null;
            RaisePropertyChanged(nameof(ProjectsToMove));
        }
        return $"Moved {selected.Project.Name} to {name}.";
    }
}
