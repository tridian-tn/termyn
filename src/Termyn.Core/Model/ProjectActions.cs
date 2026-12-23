namespace Termyn.Core.Model;

/// <summary>
/// What the account may do in a project, or to something in one.
/// </summary>
[Flags]
public enum ProjectActions
{
    /// <summary>Only look at it.</summary>
    None = 0,

    /// <summary>Complete and reopen the tasks assigned to the account.</summary>
    CompleteAssigned = 1 << 0,

    /// <summary>Complete and reopen any task.</summary>
    CompleteTasks = 1 << 1,

    /// <summary>Add, change, move and delete tasks and sections.</summary>
    EditTasks = 1 << 2,

    /// <summary>Comment on the project and its tasks.</summary>
    Comment = 1 << 3,

    /// <summary>Rename the project.</summary>
    Rename = 1 << 4,

    /// <summary>Change what else there is to the project, its description among it.</summary>
    EditProject = 1 << 5,

    /// <summary>Delete the project.</summary>
    Delete = 1 << 6,

    /// <summary>Set and remove reminders on its tasks.</summary>
    Remind = 1 << 7,

    /// <summary>Everything.</summary>
    All = CompleteAssigned | CompleteTasks | EditTasks | Comment | Rename | EditProject | Delete | Remind,
}

/// <summary>
/// Works out what a project lets the account do.
/// </summary>
/// <remarks>
/// Todoist refuses a change the account's role doesn't allow, but only once it syncs, by which time
/// it's been on screen as though it were made. This is so it can be refused before that.
///
/// Written out by role here rather than read from the list Todoist syncs. That list gives three of
/// the five roles the same name, so there's no telling from it which is whose.
/// </remarks>
public static class ProjectAccess
{
    private const ProjectActions EditOnly = ProjectActions.CompleteAssigned | ProjectActions.CompleteTasks
        | ProjectActions.EditTasks | ProjectActions.Comment | ProjectActions.Rename | ProjectActions.Remind;

    private const ProjectActions CompleteOnly = ProjectActions.CompleteAssigned | ProjectActions.Comment | ProjectActions.Remind;

    /// <summary>What a workspace's admins may do to its projects whatever their role in each.</summary>
    private const ProjectActions WorkspaceAdmin = ProjectActions.Rename | ProjectActions.EditProject | ProjectActions.Delete;

    /// <summary>
    /// What the account may do in a project.
    /// </summary>
    /// <remarks>
    /// Anything Todoist hasn't said, or says in a way this doesn't know, is allowed. Allowing too
    /// much leaves the change to Todoist to refuse, as every change was before; allowing too little
    /// would stop someone doing what they're entitled to, with no way round it.
    ///
    /// A role only counts in a workspace's project. Todoist gives one for the account's own as well,
    /// but nothing there goes by it.
    /// </remarks>
    /// <param name="project">The project, or null for one that isn't held</param>
    /// <param name="workspaceRole">The account's role in the workspace it belongs to, or null when that isn't known</param>
    /// <returns>Everything it may do</returns>
    public static ProjectActions Of(Project? project, string? workspaceRole)
    {
        if (project is null) return ProjectActions.All;

        var allowed = ProjectActions.All;

        if (project.WorkspaceId is not null)
        {
            allowed = project.Role switch
            {
                "ADMIN" or "READ_WRITE" => ProjectActions.All & ~ProjectActions.Delete,
                "EDIT_ONLY" => EditOnly,
                "COMPLETE_ONLY" => CompleteOnly,
                _ => ProjectActions.All,
            };

            if (workspaceRole is not ("MEMBER" or "GUEST")) allowed |= WorkspaceAdmin;
        }

        if (!project.CanComment) allowed &= ~ProjectActions.Comment;

        // Left over from a plan that has ended, and there to be looked at. Todoist still lets it be
        // deleted, which is one of the ways to be rid of it.
        if (project.IsFrozen) allowed &= ProjectActions.Delete;

        return allowed;
    }

    /// <summary>
    /// What the account may do to one of a project's tasks: the same, except that being assigned it
    /// can be what lets the account complete it.
    /// </summary>
    /// <param name="inProject">What it may do in the project, from <see cref="Of"/></param>
    /// <param name="assigned">Whether the task is assigned to the account</param>
    /// <returns>Everything it may do to the task</returns>
    public static ProjectActions OnTask(ProjectActions inProject, bool assigned)
        => assigned && inProject.HasFlag(ProjectActions.CompleteAssigned)
            ? inProject | ProjectActions.CompleteTasks
            : inProject;
}
