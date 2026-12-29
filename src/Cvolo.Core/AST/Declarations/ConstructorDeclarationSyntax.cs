using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A constructor declaration of a struct or extension block.
/// </summary>
public sealed class ConstructorDeclarationSyntax : SyntaxNode
{
	/// <summary>
	/// Stores the delegating constructor arguments, or null when no initializer is written.
	/// </summary>
	private readonly IReadOnlyList<ExpressionSyntax>? _constructorArguments;

	/// <summary>
	/// Creates a constructor declaration with its parameters, body, and optional delegating initializer.
	/// </summary>
	public ConstructorDeclarationSyntax(
		TextSpan span,
		string structName,
		IReadOnlyList<ParameterSyntax> parameters,
		BlockStatementSyntax body,
		IReadOnlyList<ExpressionSyntax>? constructorArguments = null,
		TextSpan? constructorInitializerSpan = null,
		IReadOnlyList<AttributeSyntax>? attributes = null,
		Visibility? visibility = null,
		TextSpan? nameSpan = null,
		int? writtenConstructorArgumentCount = null)
		: base(span)
	{
		StructName = structName;
		Parameters = parameters;
		Body = body;
		_constructorArguments = constructorArguments is null ? null : Array.AsReadOnly(constructorArguments.ToArray());
		ConstructorInitializerSpan = constructorInitializerSpan;
		Attributes = attributes ?? [];
		Visibility = visibility ?? Visibility.Internal;
		SyntacticVisibility = visibility;
		NameSpan = nameSpan ?? span;
		WrittenConstructorArgumentCount = writtenConstructorArgumentCount
			?? _constructorArguments?.Count
			?? 0;
	}

	/// <summary>
	/// The syntax kind of a constructor declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.ConstructorDeclaration;

	/// <summary>
	/// The name of the struct this constructor initializes.
	/// </summary>
	public string StructName { get; }

	/// <summary>
	/// Span of just the constructor name token, for diagnostics that should highlight the name
	/// rather than the whole declaration (falls back to <see cref="SyntaxNode.Span"/>).
	/// </summary>
	public TextSpan NameSpan { get; }

	/// <summary>
	/// The constructor parameters in declaration order.
	/// </summary>
	public IReadOnlyList<ParameterSyntax> Parameters { get; }

	/// <summary>
	/// The executable constructor body.
	/// </summary>
	public BlockStatementSyntax Body { get; }

	/// <summary>
	/// Arguments to a delegating constructor initializer <c>: this(...)</c>. When
	/// non-null the constructor delegates to another constructor of the same type,
	/// which is invoked (with the implicit 'this' pointer) before this body runs.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax>? ConstructorArguments
	{
		get => _constructorArguments;
	}

	/// <summary>
	/// The source span of the delegating constructor initializer, when present.
	/// </summary>
	public TextSpan? ConstructorInitializerSpan { get; }

	/// <summary>
	/// Number of initializer arguments written in source.
	/// </summary>
	public int WrittenConstructorArgumentCount { get; }

	/// <summary>
	/// True when this constructor delegates via <c>: this(...)</c>.
	/// </summary>
	public bool HasConstructorInitializer => _constructorArguments is not null;

	/// <summary>
	/// Attributes applied to the constructor declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; }

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; }

	/// <summary>
	/// The visibility explicitly written in source, or null when implied.
	/// </summary>
	public Visibility? SyntacticVisibility { get; }

	/// <summary>
	/// True when the constructor was generated as a builtin declaration.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// True when the constructor is a declaration-only builtin without a source body.
	/// </summary>
	public bool IsDeclarationOnly { get; set; }

	/// <summary>
	/// The source span of the builtin declaration when this node is synthetic.
	/// </summary>
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>
	/// Returns the parameters, delegating arguments, and body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var parameter in Parameters)
		{
			yield return parameter;
		}

		if (_constructorArguments is not null)
		{
			foreach (var argument in _constructorArguments)
			{
				yield return argument;
			}
		}

		yield return Body;
	}

	/// <summary>
	/// Constructors flow through validation and emission as ordinary void extension
	/// methods named after the struct ("T"), with the destination storage passed as
	/// the implicit "this" pointer at every call site. The body reference is shared,
	/// keeping diagnostics spans accurate.
	/// </summary>
	public FunctionDeclarationSyntax ToFunctionDeclaration()
	{
		return new FunctionDeclarationSyntax(Span, "void", StructName, [], Parameters, Body, Attributes, visibility: SyntacticVisibility, nameSpan: NameSpan);
	}
}
