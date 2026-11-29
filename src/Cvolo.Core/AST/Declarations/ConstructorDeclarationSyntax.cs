using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

public sealed class ConstructorDeclarationSyntax : SyntaxNode
{
	private readonly List<ExpressionSyntax>? _constructorArguments;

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
		_constructorArguments = constructorArguments is null ? null : [.. constructorArguments];
		ConstructorInitializerSpan = constructorInitializerSpan;
		Attributes = attributes ?? [];
		Visibility = visibility ?? Visibility.Internal;
		SyntacticVisibility = visibility;
		NameSpan = nameSpan ?? span;
		WrittenConstructorArgumentCount = writtenConstructorArgumentCount
			?? _constructorArguments?.Count
			?? 0;
	}

	public override SyntaxKind Kind => SyntaxKind.ConstructorDeclaration;

	public string StructName { get; }

	/// <summary>
	/// Span of just the constructor name token, for diagnostics that should highlight the name
	/// rather than the whole declaration (falls back to <see cref="SyntaxNode.Span"/>).
	/// </summary>
	public TextSpan NameSpan { get; }
	public IReadOnlyList<ParameterSyntax> Parameters { get; }
	public BlockStatementSyntax Body { get; }

	/// <summary>
	/// Arguments to a delegating constructor initializer <c>: this(...)</c>. When
	/// non-null the constructor delegates to another constructor of the same type,
	/// which is invoked (with the implicit 'this' pointer) before this body runs.
	/// </summary>
	public IReadOnlyList<ExpressionSyntax>? ConstructorArguments => _constructorArguments;
	public TextSpan? ConstructorInitializerSpan { get; }

	/// <summary>Number of initializer arguments written in source before canonical defaults were appended.</summary>
	public int WrittenConstructorArgumentCount { get; }

	/// <summary>True when this constructor delegates via <c>: this(...)</c>.</summary>
	public bool HasConstructorInitializer => _constructorArguments is not null;

	public IReadOnlyList<AttributeSyntax> Attributes { get; }
	public Visibility Visibility { get; }
	public Visibility? SyntacticVisibility { get; }

	public bool IsBuiltin { get; set; }
	public bool IsDeclarationOnly { get; set; }
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>Appends canonical defaults after the delegated constructor has been selected.</summary>
	public void AppendConstructorDefaultArguments(IEnumerable<ExpressionSyntax> defaults)
	{
		if (_constructorArguments is null)
			return;

		foreach (var argument in defaults)
		{
			_constructorArguments.Add(argument);
		}
	}

	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var p in Parameters)
		{
			yield return p;
		}

		if (_constructorArguments is not null)
		{
			foreach (var a in _constructorArguments)
			{
				yield return a;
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
	public FunctionDeclarationSyntax ToFunctionDeclaration() =>
		new(Span, "void", StructName, [], Parameters, Body, Attributes, visibility: SyntacticVisibility, nameSpan: NameSpan);
}
