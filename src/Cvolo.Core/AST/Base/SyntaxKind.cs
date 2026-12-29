namespace Cvolo.Core.AST.Base;

/// <summary>
/// Identifies the syntax node kind for every node in the Cvolo syntax tree.
/// </summary>
public enum SyntaxKind
{
	/// <summary>
	/// The root node of a parsed source file.
	/// </summary>
	CompilationUnit,

	/// <summary>
	/// An attribute applied to a declaration.
	/// </summary>
	Attribute,

	/// <summary>
	/// A function declaration.
	/// </summary>
	FunctionDeclaration,

	/// <summary>
	/// A standalone extern function declaration.
	/// </summary>
	ExternDeclaration,

	/// <summary>
	/// A function or method parameter declaration.
	/// </summary>
	Parameter,

	/// <summary>
	/// A statement block enclosed in braces.
	/// </summary>
	BlockStatement,

	/// <summary>
	/// A return statement with an optional expression.
	/// </summary>
	ReturnStatement,

	/// <summary>
	/// A statement that evaluates a single expression.
	/// </summary>
	ExpressionStatement,

	/// <summary>
	/// A function or method call expression.
	/// </summary>
	CallExpression,

	/// <summary>
	/// A string literal expression.
	/// </summary>
	StringLiteralExpression,

	/// <summary>
	/// A character literal expression.
	/// </summary>
	CharLiteralExpression,

	/// <summary>
	/// An integer literal expression.
	/// </summary>
	IntegerLiteralExpression,

	/// <summary>
	/// An identifier reference expression.
	/// </summary>
	IdentifierExpression,

	/// <summary>
	/// A local or global variable declaration.
	/// </summary>
	VariableDeclaration,

	/// <summary>
	/// An assignment to a variable.
	/// </summary>
	VariableAssignment,

	/// <summary>
	/// A binary operator expression.
	/// </summary>
	BinaryExpression,

	/// <summary>
	/// A unary operator expression.
	/// </summary>
	UnaryExpression,

	/// <summary>
	/// A conditional if statement with an optional else clause.
	/// </summary>
	IfStatement,

	/// <summary>
	/// A while loop statement.
	/// </summary>
	WhileStatement,

	/// <summary>
	/// A counted for loop statement.
	/// </summary>
	ForStatement,

	/// <summary>
	/// A foreach iteration statement.
	/// </summary>
	ForEachStatement,

	/// <summary>
	/// A struct type declaration.
	/// </summary>
	StructDeclaration,

	/// <summary>
	/// An extension block declaration.
	/// </summary>
	ExtensionDeclaration,

	/// <summary>
	/// A destructor declaration.
	/// </summary>
	DestructorDeclaration,

	/// <summary>
	/// An operator overload declaration.
	/// </summary>
	OperatorDeclaration,

	/// <summary>
	/// A global variable declaration.
	/// </summary>
	GlobalVariableDeclaration,

	/// <summary>
	/// A constructor declaration.
	/// </summary>
	ConstructorDeclaration,

	/// <summary>
	/// A floating-point literal expression.
	/// </summary>
	DoubleLiteralExpression,

	/// <summary>
	/// A boolean literal expression.
	/// </summary>
	BooleanLiteralExpression,

	/// <summary>
	/// A null literal expression.
	/// </summary>
	NullLiteralExpression,

	/// <summary>
	/// A member access expression.
	/// </summary>
	MemberAccessExpression,

	/// <summary>
	/// A struct initialization expression.
	/// </summary>
	StructInitializationExpression,

	/// <summary>
	/// A borrow expression.
	/// </summary>
	BorrowExpression,

	/// <summary>
	/// A heap allocation expression.
	/// </summary>
	HeapAllocationExpression,

	/// <summary>
	/// A heap array allocation expression.
	/// </summary>
	HeapArrayAllocationExpression,

	/// <summary>
	/// An index access expression.
	/// </summary>
	IndexExpression,

	/// <summary>
	/// An array initialization expression.
	/// </summary>
	ArrayInitializationExpression,

	/// <summary>
	/// An array replication expression.
	/// </summary>
	ArrayReplicationExpression,

	/// <summary>
	/// A parenthesized struct initializer expression.
	/// </summary>
	ParenthesizedStructInitializerExpression,

	/// <summary>
	/// An interpolated string expression.
	/// </summary>
	InterpolatedStringExpression,

	/// <summary>
	/// A conditional ternary expression.
	/// </summary>
	TernaryExpression,

	/// <summary>
	/// A coalescing fallback expression.
	/// </summary>
	CoalesceExpression,

	/// <summary>
	/// An optional chaining expression.
	/// </summary>
	OptionalChainExpression,

	/// <summary>
	/// A using directive.
	/// </summary>
	UsingDirective,

	/// <summary>
	/// An exposed using directive.
	/// </summary>
	ExposeUsingDirective,

	/// <summary>
	/// A namespace declaration.
	/// </summary>
	NamespaceDeclaration,

	/// <summary>
	/// An unsafe statement block.
	/// </summary>
	UnsafeBlockStatement,

	/// <summary>
	/// A union type declaration.
	/// </summary>
	UnionDeclaration,

	/// <summary>
	/// A field declaration inside a union.
	/// </summary>
	UnionField,

	/// <summary>
	/// An enum type declaration.
	/// </summary>
	EnumDeclaration,

	/// <summary>
	/// A variant declaration inside an enum.
	/// </summary>
	EnumVariant,

	/// <summary>
	/// A void literal expression.
	/// </summary>
	VoidLiteralExpression,

	/// <summary>
	/// A switch statement.
	/// </summary>
	SwitchStatement,

	/// <summary>
	/// A case clause inside a switch statement.
	/// </summary>
	SwitchCase,

	/// <summary>
	/// An interface type declaration.
	/// </summary>
	InterfaceDeclaration,

	/// <summary>
	/// A required method signature inside an interface.
	/// </summary>
	InterfaceMember,

	/// <summary>
	/// A protocol type declaration.
	/// </summary>
	ProtocolDeclaration,

	/// <summary>
	/// A required method signature inside a protocol.
	/// </summary>
	ProtocolMember,

	/// <summary>
	/// A default value expression.
	/// </summary>
	DefaultExpression,

	/// <summary>
	/// A pattern-match test expression.
	/// </summary>
	IsPatternExpression,

	/// <summary>
	/// A type alias declaration.
	/// </summary>
	TypeAliasDeclaration,

	/// <summary>
	/// A defer statement or block.
	/// </summary>
	DeferStatement,

	/// <summary>
	/// A break statement.
	/// </summary>
	BreakStatement,

	/// <summary>
	/// A continue statement.
	/// </summary>
	ContinueStatement,

	/// <summary>
	/// A labeled block statement.
	/// </summary>
	LabeledBlockStatement,

	/// <summary>
	/// A try statement with catch and optional finally clauses.
	/// </summary>
	TryStatement,

	/// <summary>
	/// A catch clause attached to a try statement.
	/// </summary>
	CatchClause,

	/// <summary>
	/// A catch expression providing a fallback or handler.
	/// </summary>
	CatchExpression,

	/// <summary>
	/// A lambda body used by a catch expression.
	/// </summary>
	CatchLambdaExpression,

	/// <summary>
	/// An extern block grouping native function declarations.
	/// </summary>
	ExternBlock,

	/// <summary>
	/// A function declaration inside an extern block.
	/// </summary>
	ExternBlockFunction,

	/// <summary>
	/// An expose extern block grouping exported native functions.
	/// </summary>
	ExposeExternBlock,

	/// <summary>
	/// An inline assembly expression.
	/// </summary>
	AsmExpression,

	/// <summary>
	/// An operand of an inline assembly expression.
	/// </summary>
	AsmOperand,

	/// <summary>
	/// A nameof compile-time expression.
	/// </summary>
	NameOfExpression,

	/// <summary>
	/// A typeof compile-time expression.
	/// </summary>
	TypeOfExpression,

	/// <summary>
	/// A sizeof compile-time expression.
	/// </summary>
	SizeOfExpression,

	/// <summary>
	/// An alignof compile-time expression.
	/// </summary>
	AlignOfExpression,

	/// <summary>
	/// An offsetof compile-time expression.
	/// </summary>
	OffsetOfExpression,

	/// <summary>
	/// A delegate declaration.
	/// </summary>
	DelegateDeclaration,

	/// <summary>
	/// A delegate block grouping native delegates.
	/// </summary>
	DelegateBlockDeclaration,

	/// <summary>
	/// A lambda expression.
	/// </summary>
	LambdaExpression,

	/// <summary>
	/// A parameter declared on a lambda expression.
	/// </summary>
	LambdaParameter,
}
