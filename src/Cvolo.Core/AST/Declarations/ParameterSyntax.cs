using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A parameter declaration with its type, attributes, and optional default value.
/// </summary>
public sealed class ParameterSyntax(
	TextSpan span,
	string type,
	string name,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	ExpressionSyntax? defaultValue = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a parameter declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.Parameter;

	/// <summary>
	/// The declared parameter type as written in source.
	/// </summary>
	public string Type { get; } = type;

	/// <summary>
	/// The declared parameter name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// Attributes applied to the parameter declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The declaration-default expression, when the source explicitly wrote one. It is bound in
	/// the declaration scope and never re-bound in a caller's scope.
	/// </summary>
	public ExpressionSyntax? DefaultValue { get; } = defaultValue;

	/// <summary>
	/// Producer facts attached to synthetic package declarations. Source
	/// defaults do not carry this contract.
	/// </summary>
	public ImportedDefaultContract? ImportedDefault { get; init; }

	/// <summary>
	/// Returns the parameter attributes and default value as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var attribute in Attributes)
		{
			yield return attribute;
		}

		if (DefaultValue is not null)
		{
			yield return DefaultValue;
		}
	}
}

/// <summary>
/// The producer's destination type and, for native integers, its exact
/// mathematical payload before consumer-side target conversion.
/// </summary>
public sealed record ImportedDefaultContract(string TypeName, string? NativeIntegerValue)
{
	/// <summary>
	/// Stable identity of the producer's enum and exact variant bits,
	/// independent of a consumer's declaration tokens.
	/// </summary>
	public string? EnumIdentity { get; init; }

	/// <summary>
	/// The exact variant bits of the producer's enum for this imported default.
	/// </summary>
	public string? EnumBits { get; init; }
}
