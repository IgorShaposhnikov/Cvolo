namespace Cvolo.Compiler.Tooling;

/// <summary>
/// Opaque, workspace-session-local identifier for a project.
/// Instances are created only by a <see cref="CvoloWorkspace"/>; the underlying value and
/// session token make IDs across workspaces structurally distinct.
/// </summary>
public readonly record struct ProjectId
{
	/// <summary>
	/// The workspace-local numeric identity of the project.
	/// </summary>
	internal int Value { get; }

	/// <summary>
	/// The token of the workspace session that allocated this identifier.
	/// </summary>
	internal Guid WorkspaceSession { get; }

	/// <summary>
	/// Creates an identifier scoped to one workspace session.
	/// </summary>
	internal ProjectId(Guid workspaceSession, int value)
	{
		WorkspaceSession = workspaceSession;
		Value = value;
	}
}
