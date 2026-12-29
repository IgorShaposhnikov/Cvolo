using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Core.AST.Declarations;

/// <summary>
/// A function or extension method declaration with its signature, body, and binding metadata.
/// </summary>
public sealed class FunctionDeclarationSyntax(
	TextSpan span,
	string returnType,
	string name,
	IReadOnlyList<string> genericParameters,
	IReadOnlyList<ParameterSyntax> parameters,
	BlockStatementSyntax? body,
	IReadOnlyList<AttributeSyntax>? attributes = null,
	SafetyTier? modifier = null,
	ReceiverContract receiver = ReceiverContract.None,
	Visibility? visibility = null,
	TextSpan? nameSpan = null,
	TextSpan? returnTypeSpan = null,
	string? callingConvention = null,
	FunctionBindingKind bindingKind = FunctionBindingKind.Default,
	IReadOnlyDictionary<string, List<string>>? genericParameterConstraints = null,
	IReadOnlyDictionary<string, string>? genericParameterDefaults = null) : SyntaxNode(span)
{
	/// <summary>
	/// The syntax kind of a function declaration.
	/// </summary>
	public override SyntaxKind Kind => SyntaxKind.FunctionDeclaration;

	/// <summary>
	/// The declared return type as written in source.
	/// </summary>
	public string ReturnType { get; } = returnType;

	/// <summary>
	/// The declared function name.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// Span of just the declared name token, for diagnostics that should highlight the name
	/// rather than the whole declaration (falls back to <see cref="SyntaxNode.Span"/>).
	/// </summary>
	public TextSpan NameSpan { get; } = nameSpan ?? span;

	/// <summary>
	/// Span of just the return-type clause, for diagnostics that should highlight the type
	/// rather than the whole declaration (falls back to <see cref="SyntaxNode.Span"/>).
	/// </summary>
	public TextSpan ReturnTypeSpan { get; } = returnTypeSpan ?? span;

	/// <summary>
	/// The generic parameter names declared by the function.
	/// </summary>
	public IReadOnlyList<string> GenericParameters { get; } = genericParameters;

	/// <summary>
	/// Per-parameter constraint bounds, e.g. <c>T</c> : <c>IFoo</c> (retained from <c>where</c> clauses).
	/// </summary>
	public IReadOnlyDictionary<string, List<string>> GenericParameterConstraints { get; } = genericParameterConstraints ?? new Dictionary<string, List<string>>();

	/// <summary>
	/// Per-parameter default type arguments, e.g. <c>where DEFAULT T : int</c>.
	/// </summary>
	public IReadOnlyDictionary<string, string> GenericParameterDefaults { get; } = genericParameterDefaults ?? new Dictionary<string, string>();

	/// <summary>
	/// The function parameters in declaration order.
	/// </summary>
	public IReadOnlyList<ParameterSyntax> Parameters { get; } = parameters;

	/// <summary>
	/// The function body block.
	/// </summary>
	public BlockStatementSyntax? Body { get; } = body;

	/// <summary>
	/// True when the declaration carries a body.
	/// </summary>
	public bool HasBody => Body is not null;

	/// <summary>
	/// Attributes applied to the function declaration.
	/// </summary>
	public IReadOnlyList<AttributeSyntax> Attributes { get; } = attributes ?? [];

	/// <summary>
	/// The optional safety modifier written on the function.
	/// </summary>
	public SafetyTier? Modifier { get; } = modifier;

	/// <summary>
	/// The receiver contract declared by this extension function.
	/// </summary>
	public ReceiverContract Receiver { get; } = receiver;

	/// <summary>
	/// The effective visibility used by binding and emission.
	/// </summary>
	public Visibility Visibility { get; } = visibility ?? Visibility.Internal;

	/// <summary>
	/// The visibility explicitly written in source, or null when implied.
	/// </summary>
	public Visibility? SyntacticVisibility { get; } = visibility;

	/// <summary>
	/// The declared calling convention ("C" or "system") for a native-ABI function written as
	/// 'unsafe "C" R F(...) { ... }'. Null for ordinary Cvolo functions.
	/// </summary>
	public string? CallingConvention { get; } = callingConvention;

	/// <summary>
	/// How the declared function binds to its receiver. <see cref="FunctionBindingKind.Default"/>
	/// is an ordinary free function or an instance extension method (extension members without a
	/// leading dot, which receive a synthetic 'this'). <see cref="FunctionBindingKind.Associated"/>
	/// is an associated function written with a leading dot ('.Name'); it has no receiver at all.
	/// </summary>
	public FunctionBindingKind BindingKind { get; } = bindingKind;

	/// <summary>
	/// True when this function is an associated (receiverless) extension member.
	/// </summary>
	public bool IsAssociated => BindingKind == FunctionBindingKind.Associated;

	/// <summary>
	/// True when the function was generated as a builtin declaration.
	/// </summary>
	public bool IsBuiltin { get; set; }

	/// <summary>
	/// The source span of the builtin declaration when this node is synthetic.
	/// </summary>
	public TextSpan? BuiltinSpan { get; set; }

	/// <summary>
	/// Returns the parameters and optional body as child nodes.
	/// </summary>
	public override IEnumerable<SyntaxNode> GetChildren()
	{
		foreach (var parameter in Parameters)
		{
			yield return parameter;
		}

		if (Body is not null)
		{
			yield return Body;
		}
	}
}
