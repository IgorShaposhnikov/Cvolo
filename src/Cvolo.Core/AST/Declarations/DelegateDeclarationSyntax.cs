using Cvolo.Core.AST.Base;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A delegate signature declaration, optionally carrying a native calling convention.
/// </summary>
public sealed class DelegateDeclarationSyntax(
	TextSpan span,
	string returnType,
	string name,
	IReadOnlyList<string> genericParameters,
	IReadOnlyList<ParameterSyntax> parameters,
	Visibility? visibility = null,
	bool isNative = false,
	string? callingConvention = null,
	TextSpan? nameSpan = null,
	TextSpan? returnTypeSpan = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a delegate declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.DelegateDeclaration;

	/// <summary>
	/// The delegate return type as written in source.
	/// </summary>
	public string ReturnType { get; } = returnType;

	/// <summary>
	/// The declared delegate name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// The span of the declared delegate name.
	/// </summary>
	public TextSpan NameSpan { get; } = nameSpan ?? span;

	/// <summary>
	/// The span of the return type clause.
	/// </summary>
	public TextSpan ReturnTypeSpan { get; } = returnTypeSpan ?? span;

	/// <summary>
	/// The generic parameter names declared by the delegate.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// The delegate parameters in declaration order.
	/// </summary>
	public IReadOnlyList<ParameterSyntax> Parameters { get; } = parameters;

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// The visibility explicitly written in source, or null when implied.
	/// </summary>
	public Visibility? SyntacticVisibility { get; } = visibility;

	/// <summary>
	/// True when the delegate uses a native calling convention.
	/// </summary>
	public bool IsNative { get; } = isNative;

	/// <summary>
	/// The native calling convention name, when <see cref="IsNative"/> is true.
	/// </summary>
	public string? CallingConvention { get; } = callingConvention;

	/// <summary>
	/// Returns the delegate parameters as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var parameter in Parameters)
		{
			yield return parameter;
		}
	}
}
