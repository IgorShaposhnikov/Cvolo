using System.CommandLine;
using Cvolo.Projects;

namespace Cvolo.Commands;

/// <summary>
/// Configures the <c>new</c> command that scaffolds a new Cvolo project from a template.
/// </summary>
internal sealed class NewCommand : Command
{
	/// <summary>
	/// Creates the new-project command and registers its argument and action.
	/// </summary>
	public NewCommand() : base("new", "Create a new template Cvolo project namespace.")
	{
		var nameArg = new Argument<string>("name") { Description = "The name of the new project directory" };
		Add(nameArg);

		SetAction(ExecuteNewCommand);

		// <summary>
		// Isolates the command action from option registration and maps creation failures to an exit code.
		// </summary>
		int ExecuteNewCommand(ParseResult parseResult)
		{
			var name = parseResult.GetValue(nameArg)!;

			try
			{
				CompilationProject.CreateNewProject(name);

				return 0;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Error: {ex.Message}");

				return 1;
			}
		}
	}
}
