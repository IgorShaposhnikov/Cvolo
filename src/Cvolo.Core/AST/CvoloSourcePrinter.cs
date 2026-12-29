using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Core.AST;

/// <summary>
/// Prints Cvolo syntax trees back into canonical source text for inspection and tooling.
/// </summary>
public sealed class CvoloSourcePrinter
{
	/// <summary>
	/// Provides bound effective call arguments when printing a lowered view.
	/// </summary>
	private readonly Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>>? _callArguments;

	/// <summary>
	/// Provides bound effective constructor arguments when printing a lowered view.
	/// </summary>
	private readonly Func<ConstructorDeclarationSyntax, IReadOnlyList<ExpressionSyntax>?>? _constructorArguments;

	/// <summary>
	/// Creates a printer that uses parser-published argument lists.
	/// </summary>
	public CvoloSourcePrinter()
	{
	}

	/// <summary>
	/// Creates a printer that overlays bound effective arguments for lowered inspection output.
	/// </summary>
	private CvoloSourcePrinter(Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>> callArguments, Func<ConstructorDeclarationSyntax, IReadOnlyList<ExpressionSyntax>?> constructorArguments)
	{
		_callArguments = callArguments;
		_constructorArguments = constructorArguments;
	}

	/// <summary>
	/// Prints a syntax node with its parser-published argument lists.
	/// </summary>
	public static string Print(SyntaxNode node, int indent = 0)
	{
		return new CvoloSourcePrinter().PrintNode(node, indent);
	}

	/// <summary>
	/// Prints the lowered inspection view with the bound effective argument lists,
	/// without inserting generated arguments into parser-published syntax.
	/// </summary>
	public static string PrintLowered(SyntaxNode node, Func<CallExpressionSyntax, IReadOnlyList<ExpressionSyntax>> callArguments, Func<ConstructorDeclarationSyntax, IReadOnlyList<ExpressionSyntax>?> constructorArguments)
	{
		return new CvoloSourcePrinter(callArguments, constructorArguments).PrintNode(node);
	}

	/// <summary>
	/// Formats one syntax node at the requested indentation depth.
	/// </summary>
	private string PrintNode(SyntaxNode node, int indent = 0)
	{
		var indentation = new string(' ', indent * 4);

		switch (node)
		{
			case CompilationUnitSyntax compilationUnit:
				var usings = string.Join("", compilationUnit.Usings.Select(usingDirective => PrintNode(usingDirective, indent)));
				var namespaceText = compilationUnit.NamespaceDeclaration != null
					? PrintNode(compilationUnit.NamespaceDeclaration, indent)
					: "";
				var members = string.Join("\n", compilationUnit.Members.Select(member => PrintNode(member, indent)));

				return $"{usings}{namespaceText}{members}";

			case UsingDirectiveSyntax usingDirective:
				if (usingDirective.IsAlias)
				{
					return $"{indentation}using {usingDirective.AliasName} = {usingDirective.NamespaceName};\n";
				}

				return $"{indentation}{(usingDirective.IsExposed ? "expose " : "")}using {usingDirective.NamespaceName};\n";

			case NamespaceDeclarationSyntax namespaceDeclaration:
				var namespaceUsings = string.Join("", namespaceDeclaration.Usings.Select(usingDirective => PrintNode(usingDirective, indent + 1)));
				var namespaceMembers = string.Join("\n", namespaceDeclaration.Members.Select(member => PrintNode(member, indent + 1)));

				return $"{indentation}namespace {namespaceDeclaration.Name};\n{namespaceUsings}{namespaceMembers}\n";

			case AttributeSyntax attribute:
				var attributeArguments = attribute.Arguments.Count == 0
					? ""
					: "(" + string.Join(", ", attribute.Arguments.Select((argument, index) => PrintAttributeArgument(argument, attribute.ArgumentNames, index))) + ")";

				return $"{indentation}[{attribute.Name}{attributeArguments}]";

			case FunctionDeclarationSyntax function:
				var functionAttributes = PrintAttributes(function.Attributes, indent);
				var functionGenerics = function.GenericParameters.Count > 0
					? $"<{string.Join(", ", function.GenericParameters)}>"
					: "";
				var functionParameters = string.Join(", ", function.Parameters.Select(PrintNode));
				var functionBody = function.Body != null
					? $" {PrintNode(function.Body, indent)}"
					: ";\n";
				var functionPrefix = FunctionPrefix(function);
				var functionBuiltin = function.IsBuiltin ? "builtin " : "";
				var functionDot = function.IsAssociated ? "." : " ";
				var functionWhere = WhereClauses(function.GenericParameters, function.GenericParameterConstraints, function.GenericParameterDefaults);

				return $"{functionAttributes}\n{indentation}{functionBuiltin}{functionPrefix}{function.ReturnType}{functionDot}{function.Name}{functionGenerics}({functionParameters}){functionWhere}{functionBody}";

			case ExternDeclarationSyntax externDeclaration:
				var externParameters = string.Join(", ", externDeclaration.Parameters.Select(PrintNode)) + (externDeclaration.IsVariadic ? ", ..." : "");

				return $"{indentation}extern {externDeclaration.ReturnType} {externDeclaration.Name}({externParameters});\n";

			case ParameterSyntax parameter:
				var parameterDefault = parameter.DefaultValue is null
					? string.Empty
					: $" = {PrintNode(parameter.DefaultValue)}";

				return $"{parameter.Type} {parameter.Name}{parameterDefault}";

			case StructFieldSyntax structField:
				return $"{structField.Type} {structField.Name};\n";

			case ExtensionDeclarationSyntax extension:
				var extensionGenerics = Generics(extension.GenericParameters);
				var extensionConformance = extension.ConformsTo != null
					? $" : {extension.ConformsTo}"
					: "";
				var extensionWhere = WhereClauses(extension.GenericParameters, extension.GenericParameterConstraints, extension.GenericParameterDefaults);
				var extensionConstructors = string.Join("\n", extension.Constructors.Select(constructor => PrintNode(constructor, indent + 1)));
				var extensionDestructors = string.Join("\n", extension.Destructors.Select(destructor => PrintNode(destructor, indent + 1)));
				var extensionOperators = string.Join("\n", extension.Operators.Select(operatorDeclaration => PrintNode(operatorDeclaration, indent + 1)));
				var extensionMethods = string.Join("\n", extension.Methods.Select(method => PrintNode(method, indent + 1)));
				var extensionMembers = string.Join("\n", new[] { extensionConstructors, extensionDestructors, extensionMethods, extensionOperators }.Where(section => section.Length > 0));

				return $"\n{indentation}extension {extension.ExtendedTypeName}{extensionGenerics}{extensionConformance}{extensionWhere} {{\n{extensionMembers}\n{indentation}}}";

			case StructDeclarationSyntax structDeclaration:
				var structFields = string.Join("", structDeclaration.Fields.Select(field => $"{indentation}    {PrintNode(field)}"));
				var structWhere = WhereClauses(structDeclaration.GenericParameters, structDeclaration.GenericParameterConstraints, structDeclaration.GenericParameterDefaults);

				return $"{PrintAttributes(structDeclaration.Attributes, indent)}\n{indentation}{(structDeclaration.IsBuiltin ? "builtin " : "")}struct {structDeclaration.Name}{Generics(structDeclaration.GenericParameters)}{(structDeclaration.EmbeddedType != null ? $" embed {structDeclaration.EmbeddedType}" : "")}{structWhere} {{\n{structFields}{indentation}}}\n";

			case ProtocolDeclarationSyntax protocol:
				var protocolMembers = string.Join("", protocol.Members.Select(protocolMember => $"{indentation}    {protocolMember.ReturnType} {protocolMember.Name}({string.Join(", ", protocolMember.Parameters.Select(PrintNode))});\n"));
				var protocolBases = protocol.Bases is { Count: > 0 } ? $" : {string.Join(", ", protocol.Bases)}" : "";
				var protocolFor = protocol.Constraint is not null ? $" for {protocol.Constraint}" : "";

				return $"{PrintAttributes(protocol.Attributes, indent)}\n{indentation}protocol {protocol.Name}{Generics(protocol.GenericParameters)}{protocolBases}{protocolFor} {{\n{protocolMembers}{indentation}}}\n";

			case InterfaceDeclarationSyntax interfaceDeclaration:
				var interfaceMembers = string.Join("", interfaceDeclaration.Members.Select(interfaceMember => $"{indentation}    {interfaceMember.ReturnType} {interfaceMember.Name}({string.Join(", ", interfaceMember.Parameters.Select(PrintNode))});\n"));
				var interfaceBases = interfaceDeclaration.Bases is { Count: > 0 } ? $" : {string.Join(", ", interfaceDeclaration.Bases)}" : "";
				var interfaceFor = interfaceDeclaration.Constraint is not null ? $" for {interfaceDeclaration.Constraint}" : "";

				return $"{PrintAttributes(interfaceDeclaration.Attributes, indent)}\n{indentation}interface {interfaceDeclaration.Name}{Generics(interfaceDeclaration.GenericParameters)}{interfaceBases}{interfaceFor} {{\n{interfaceMembers}{indentation}}}\n";

			case ProtocolMethodDeclarationSyntax protocolMethod:
				return $"{protocolMethod.ReturnType} {protocolMethod.Name}({string.Join(", ", protocolMethod.Parameters.Select(PrintNode))});\n";

			case InterfaceMethodDeclarationSyntax interfaceMethod:
				return $"{interfaceMethod.ReturnType} {interfaceMethod.Name}({string.Join(", ", interfaceMethod.Parameters.Select(PrintNode))});\n";

			case ConstructorDeclarationSyntax constructor:
				var constructorArguments = _constructorArguments?.Invoke(constructor) ?? constructor.ConstructorArguments;
				var constructorInitializer = constructorArguments is { Count: > 0 } constructorArgumentList
					? $" : {constructor.StructName}({string.Join(", ", constructorArgumentList.Select(PrintNode))})"
					: "";

				return $"{PrintAttributes(constructor.Attributes, indent)}\n{indentation}{(constructor.IsBuiltin ? "builtin " : "")}{constructor.StructName}({string.Join(", ", constructor.Parameters.Select(PrintNode))}){constructorInitializer}{(constructor.IsDeclarationOnly ? ";" : $" {PrintNode(constructor.Body, indent)}")}";

			case DestructorDeclarationSyntax destructor:
				return $"{PrintAttributes(destructor.Attributes, indent)}\n{indentation}{(destructor.IsBuiltin ? "builtin " : "")}~{destructor.StructName}(){(destructor.IsDeclarationOnly ? ";" : $" {PrintNode(destructor.Body, indent)}")}";

			case OperatorDeclarationSyntax operatorDeclaration:
				var operatorVisibility = operatorDeclaration.SyntacticVisibility is null
					? ""
					: $"{operatorDeclaration.Visibility.ToString().ToLowerInvariant()} ";
				var operatorBody = operatorDeclaration.Body != null
					? $" {PrintNode(operatorDeclaration.Body, indent)}"
					: ";\n";

				return $"{PrintAttributes(operatorDeclaration.Attributes, indent)}\n{indentation}{operatorVisibility}{operatorDeclaration.ReturnType} operator {operatorDeclaration.Operator}({string.Join(", ", operatorDeclaration.Parameters.Select(PrintNode))}){operatorBody}";

			case BlockStatementSyntax block:
				var statements = string.Join("", block.Statements.Select(statement => PrintNode(statement, indent + 1)));

				return $"{{\n{statements}{indentation}}}\n";

			case LabeledBlockStatementSyntax labeledBlock:
				return $"{indentation}{labeledBlock.Label}: {PrintNode(labeledBlock.Body, indent)}";

			case ExpressionStatementSyntax expressionStatement:
				return $"{indentation}{PrintNode(expressionStatement.Expression)};\n";

			case ReturnStatementSyntax returnStatement:
				return $"{indentation}return{(returnStatement.Expression != null ? " " + PrintNode(returnStatement.Expression) : "")};\n";

			case VariableDeclarationSyntax variableDeclaration:
				var declarationKeyword = variableDeclaration.IsMutable && !variableDeclaration.IsBareTyped ? "var" : "val";
				var typeText = variableDeclaration.Type != null ? $" {variableDeclaration.Type}" : "";
				var initializerText = variableDeclaration.Initializer != null ? $" = {PrintNode(variableDeclaration.Initializer)}" : "";

				return $"{indentation}{declarationKeyword}{typeText} {variableDeclaration.Name}{initializerText};\n";

			case IfStatementSyntax ifStatement:
				var elseText = ifStatement.ElseClause is { } elseBody ? $"else {PrintNode(elseBody.Body, indent)}" : "";

				return $"{indentation}if ({PrintNode(ifStatement.Condition)}) {PrintNode(ifStatement.ThenStatement, indent)}{elseText}";

			case ElseClauseSyntax elseClauseNode:
				return $"else {PrintNode(elseClauseNode.Body, indent)}";

			case WhileStatementSyntax whileStatement:
				return $"{indentation}{(whileStatement.Label is not null ? $"{whileStatement.Label}: " : "")}while ({PrintNode(whileStatement.Condition)}) {PrintNode(whileStatement.Body, indent)}";

			case ForStatementSyntax forStatement:
				var forInitializer = forStatement.Initializer is { } initializerDeclaration
					? $"{(initializerDeclaration.IsMutable && !initializerDeclaration.IsBareTyped ? "var" : "val")}{(initializerDeclaration.Type != null ? $" {initializerDeclaration.Type}" : "")} {initializerDeclaration.Name}{(initializerDeclaration.Initializer != null ? $" = {PrintNode(initializerDeclaration.Initializer)}" : "")}"
					: "";

				return $"{indentation}{(forStatement.Label is not null ? $"{forStatement.Label}: " : "")}for ({forInitializer}; {PrintNode(forStatement.Condition)}; {PrintNode(forStatement.Increment)}) {PrintNode(forStatement.Body, indent)}";

			case ForEachStatementSyntax forEachStatement:
				var bindingKeyword = forEachStatement.BindingKind == ForEachVariableKind.Var ? "var" : forEachStatement.BindingKind == ForEachVariableKind.RefVar ? "refvar" : "val";
				var explicitType = forEachStatement.ExplicitItemType != null ? $" {forEachStatement.ExplicitItemType}" : "";

				return $"{indentation}{(forEachStatement.Label is not null ? $"{forEachStatement.Label}: " : "")}foreach ({bindingKeyword}{explicitType} {forEachStatement.ItemName} in {PrintNode(forEachStatement.Collection)}) {PrintNode(forEachStatement.Body, indent)}";

			case UnsafeBlockStatementSyntax unsafeBlock:
				return $"{indentation}unsafe {PrintNode(unsafeBlock.Body, indent)}";

			case DeferStatementSyntax deferStatement:
				return $"{indentation}defer {PrintNode(deferStatement.Body, indent)}";

			case CallExpressionSyntax callExpression:
				var callGenerics = callExpression.TypeArguments.Count > 0 ? $"<{string.Join(", ", callExpression.TypeArguments)}>" : "";
				var arguments = string.Join(", ", (_callArguments?.Invoke(callExpression) ?? callExpression.Arguments).Select(PrintNode));

				return $"{callExpression.FunctionName}{callGenerics}({arguments})";

			case StringLiteralExpressionSyntax stringLiteral:
				return $"\"{stringLiteral.Value.Replace("\n", "\\n")}\"";

			case CharacterLiteralExpressionSyntax characterLiteral:
				return $"'{characterLiteral.Value}'";

			case IntegerLiteralExpressionSyntax integerLiteral:
				return integerLiteral.Value.ToString();

			case DoubleLiteralExpressionSyntax doubleLiteral:
				return doubleLiteral.Value.ToString();

			case BooleanLiteralExpressionSyntax booleanLiteral:
				return booleanLiteral.Value ? "true" : "false";

			case NullLiteralExpressionSyntax:
				return "null";

			case IdentifierExpressionSyntax identifier:
				return identifier.Name;

			case MemberAccessExpressionSyntax memberAccess:
				return $"{PrintNode(memberAccess.Expression)}.{memberAccess.MemberName}";

			case IndexExpressionSyntax indexExpression:
				return $"{PrintNode(indexExpression.Left)}[{PrintNode(indexExpression.Index)}]";

			case BorrowExpressionSyntax borrowExpression:
				return $"ref {PrintNode(borrowExpression.Expression)}";

			case HeapAllocationExpressionSyntax heapAllocation:
				return $"heap {PrintNode(heapAllocation.Expression)}";

			case HeapArrayAllocationExpressionSyntax heapArrayAllocation:
				return $"heap {heapArrayAllocation.ElementTypeName}[{PrintNode(heapArrayAllocation.CountExpression)}]";

			case ArrayInitializationExpressionSyntax arrayInitialization:
				return $"[{string.Join(", ", arrayInitialization.Elements.Select(PrintNode))}]";

			case ArrayReplicationExpressionSyntax arrayReplication:
				return $"[{PrintNode(arrayReplication.Value)}; {PrintNode(arrayReplication.Count)}]";

			case MemberInitializerSyntax memberInitializer:
				return $"{memberInitializer.MemberName}: {PrintNode(memberInitializer.Expression)}";

			case StructInitializationExpressionSyntax structInitialization:
				// Both accepted braced spellings print canonically as field = value.
				// Parenthesized contextual initializers remain colon-only.
				var structInitializers = string.Join(", ", structInitialization.Initializers.Select(initializer => $"{initializer.MemberName} = {PrintNode(initializer.Expression)}"));

				return $"{structInitialization.StructTypeName} {{ {structInitializers} }}";

			case ParenthesizedStructInitializerExpressionSyntax parenthesizedInitializer:
				var parenthesizedInitializers = string.Join(", ", parenthesizedInitializer.Initializers.Select(initializer => $"{initializer.MemberName}: {PrintNode(initializer.Expression)}"));

				return $"({parenthesizedInitializers})";

			case BinaryExpressionSyntax binaryExpression:
				return $"{PrintNode(binaryExpression.Left)} {binaryExpression.Operator} {PrintNode(binaryExpression.Right)}";

			case UnaryExpressionSyntax unaryExpression:
				return $"{unaryExpression.Operator}{PrintNode(unaryExpression.Operand)}";

			case TernaryExpressionSyntax ternaryExpression:
				return $"{PrintNode(ternaryExpression.Condition)} ? {PrintNode(ternaryExpression.ThenExpression)} : {PrintNode(ternaryExpression.ElseExpression)}";

			case CoalesceExpressionSyntax coalesceExpression:
				return $"{PrintNode(coalesceExpression.Left)} ?? {PrintNode(coalesceExpression.Right)}";

			case OptionalChainExpressionSyntax optionalChain:
				var optionalChainArguments = optionalChain.Arguments is null
					? ""
					: $"({string.Join(", ", optionalChain.Arguments.Select(PrintNode))})";

				return $"{PrintNode(optionalChain.Receiver)}?.{optionalChain.MemberName}{optionalChainArguments}";

			case IsPatternExpressionSyntax isPattern:
				return $"{PrintNode(isPattern.Operand)} is {isPattern.VariantName}{(isPattern.BoundName != null ? $" {isPattern.BoundName}" : "")}";

			case VoidLiteralExpressionSyntax:
				return "void";

			case DefaultExpressionSyntax defaultExpression:
				return defaultExpression.TypeName is null ? "default" : $"default({defaultExpression.TypeName})";

			case NameofExpressionSyntax nameofExpression:
				return $"nameof({PrintNode(nameofExpression.Argument)})";

			case TypeofExpressionSyntax typeofExpression:
				return $"typeof({typeofExpression.TypeName})";

			case SizeofExpressionSyntax sizeofExpression:
				return $"sizeof<{sizeofExpression.TypeName}>()";

			case AlignofExpressionSyntax alignofExpression:
				return $"alignof<{alignofExpression.TypeName}>()";

			case OffsetofExpressionSyntax offsetofExpression:
				return $"offsetof<{offsetofExpression.TypeName}>({string.Join(".", offsetofExpression.Members.Select(member => member.Name))})";

			case InterpolatedStringExpressionSyntax interpolatedString:
				return interpolatedString.RawText;

			case GlobalVariableDeclarationSyntax globalDeclaration:
				var globalKeyword = globalDeclaration.IsMutable ? "global var" : "global";
				var globalInitializer = globalDeclaration.Initializer != null ? $" = {PrintNode(globalDeclaration.Initializer)}" : "";

				return $"{indentation}{globalKeyword} {globalDeclaration.Type} {globalDeclaration.Name}{globalInitializer};\n";

			case UnionDeclarationSyntax unionDeclaration:
				var unionFields = string.Join("", unionDeclaration.Fields.Select(unionField => $"{indentation}    {PrintNode(unionField)}"));
				var unionWhere = WhereClauses(unionDeclaration.GenericParameters, unionDeclaration.GenericParameterConstraints, unionDeclaration.GenericParameterDefaults);

				return $"{PrintAttributes(unionDeclaration.Attributes, indent)}\n{indentation}{(unionDeclaration.IsBuiltin ? "builtin " : "")}{(unionDeclaration.IsUnsafe ? "unsafe " : "")}union {unionDeclaration.Name}{Generics(unionDeclaration.GenericParameters)}{unionWhere} {{\n{unionFields}{indentation}}}\n";

			case UnionFieldSyntax unionField:
				return $"{unionField.Type} {unionField.Name};\n";

			case EnumDeclarationSyntax enumDeclaration:
				var storage = enumDeclaration.StorageType != null ? $" : {enumDeclaration.StorageType}" : "";
				var variants = string.Join(", ", enumDeclaration.Variants.Select(variant => variant.Value != null ? $"{variant.Name} = {PrintNode(variant.Value)}" : variant.Name));

				return $"\n{indentation}{(enumDeclaration.IsBuiltin ? "builtin " : "")}enum {enumDeclaration.Name}{storage} {{ {variants} }}\n";

			case EnumVariantDeclarationSyntax enumVariant:
				return enumVariant.Value != null ? $"{enumVariant.Name} = {PrintNode(enumVariant.Value)}" : enumVariant.Name;

			case TypeAliasDeclarationSyntax typeAlias:
				return $"{indentation}alias {typeAlias.Name}{Generics(typeAlias.GenericParameters)} = {typeAlias.Type};\n";

			case DelegateDeclarationSyntax delegateDeclaration:
				var delegateNative = delegateDeclaration.IsNative ? $"unsafe \"{delegateDeclaration.CallingConvention}\" " : "";
				var delegateVisibility = delegateDeclaration.SyntacticVisibility is null ? "" : $"{delegateDeclaration.Visibility.ToString().ToLowerInvariant()} ";
				var delegateParameters = string.Join(", ", delegateDeclaration.Parameters.Select(PrintNode));

				return $"{indentation}{delegateVisibility}{delegateNative}delegate {delegateDeclaration.ReturnType} {delegateDeclaration.Name}{Generics(delegateDeclaration.GenericParameters)}({delegateParameters});\n";

			case DelegateBlockDeclarationSyntax delegateBlock:
				var delegateMembers = string.Join("", delegateBlock.Delegates.Select(delegateDeclarationMember => PrintDelegateBlockMember(delegateDeclarationMember, indent)));

				return $"{indentation}unsafe \"{delegateBlock.CallingConvention}\" {{\n{delegateMembers}{indentation}}}\n";

			case SwitchStatementSyntax switchStatement:
				var switchCases = string.Join("", switchStatement.Cases.Select(switchCase => PrintSwitchStatementCase(switchCase, indent)));

				return $"{indentation}switch ({PrintNode(switchStatement.Expression)}) {{\n{switchCases}{indentation}}}\n";

			case SwitchCaseSyntax switchCase:
				var caseLabel = SwitchCaseLabel(switchCase);
				var caseBody = string.Join("", switchCase.Body.Select(statement => PrintNode(statement, indent + 1)));

				return $"{indentation}case {caseLabel}:\n{caseBody}";

			case TryStatementSyntax tryStatement:
				var catchClauses = string.Join("", tryStatement.CatchClauses.Select(catchClause => PrintTryCatchClause(catchClause, indent)));
				var tryBody = string.Join("", tryStatement.Body.Statements.Select(statement => PrintNode(statement, indent + 1)));
				var finallyText = tryStatement.FinallyBody is { } finallyBody
					? $"{indentation}finally {{\n{string.Join("", finallyBody.Statements.Select(statement => PrintNode(statement, indent + 1)))}{indentation}}}\n"
					: "";

				return $"{indentation}try {{\n{tryBody}{indentation}}} {catchClauses}{finallyText}\n";

			case CatchClauseSyntax catchClause:
				var catchPattern = CatchClausePattern(catchClause);

				return $"{indentation}catch ({catchPattern}) {PrintNode(catchClause.Body, indent)}";

			case CatchExpressionSyntax catchExpression:
				var catchBodyText = catchExpression.Lambda != null
					? $"({catchExpression.Lambda.ErrorName}) => {PrintNode(catchExpression.Lambda.Body, indent)}"
					: PrintNode(catchExpression.Fallback!);

				return $"{PrintNode(catchExpression.Operand)} catch {catchBodyText}";

			case CatchLambdaExpressionSyntax catchLambda:
				return $"({catchLambda.ErrorName}) => {PrintNode(catchLambda.Body)}";

			case LambdaExpressionSyntax lambdaExpression:
				var capturePrefix = lambdaExpression.CaptureMode switch
				{
					LambdaCaptureMode.Move => "move ",
					LambdaCaptureMode.Ref => "ref ",
					LambdaCaptureMode.RefVar => "refvar ",
					_ => "",
				};
				var lambdaParameters = string.Join(", ", lambdaExpression.Parameters.Select(PrintNode));
				var lambdaBody = lambdaExpression.BlockBody is not null
					? PrintNode(lambdaExpression.BlockBody)
					: PrintNode(lambdaExpression.ExpressionBody!);

				return $"{capturePrefix}({lambdaParameters}) => {lambdaBody}";

			case LambdaParameterSyntax lambdaParameter:
				return lambdaParameter.ExplicitType != null ? $"{lambdaParameter.ExplicitType} {lambdaParameter.Name}" : lambdaParameter.Name;

			case BreakStatementSyntax breakStatement:
				return breakStatement.TargetLabel is not null ? $"{indentation}break {breakStatement.TargetLabel};\n" : $"{indentation}break;\n";

			case ContinueStatementSyntax continueStatement:
				return continueStatement.Label is not null ? $"{indentation}continue {continueStatement.Label};\n" : $"{indentation}continue;\n";

			case ExternBlockSyntax externBlock:
				var externFunctions = string.Join("", externBlock.Functions.Select(function => PrintExternBlockFunction(function, indent)));

				return $"{PrintAttributes(externBlock.Attributes, indent)}\n{indentation}extern {(externBlock.CallingConvention != null ? $"{externBlock.CallingConvention} " : "")}{{\n{externFunctions}{indentation}}}\n";

			case ExternBlockFunctionSyntax externBlockFunction:
				var externBlockParameters = string.Join(", ", externBlockFunction.Parameters.Select(PrintNode)) + (externBlockFunction.IsVariadic ? ", ..." : "");
				var externBlockVisibility = externBlockFunction.SyntacticVisibility is null ? "" : $"{externBlockFunction.Visibility.ToString().ToLowerInvariant()} ";

				return $"{indentation}{externBlockVisibility}{externBlockFunction.ReturnType} {externBlockFunction.Name}({externBlockParameters});\n";

			case ExposeExternBlockSyntax exposeExternBlock:
				var exportedFunctions = string.Join("", exposeExternBlock.Functions.Select(function => PrintNode(function, indent + 1)));

				return $"{PrintAttributes(exposeExternBlock.Attributes, indent)}\n{indentation}expose extern {(exposeExternBlock.CallingConvention != null ? $"{exposeExternBlock.CallingConvention} " : "")}{{\n{exportedFunctions}{indentation}}}\n";

			case AsmOperandSyntax asmOperand:
				return $"[{asmOperand.Constraint}]({PrintNode(asmOperand.Expression)})";

			case AsmExpressionSyntax asmExpression:
				var asmOptionNames = new List<string>();

				if (asmExpression.Options.HasFlag(AsmOptions.Volatile))
				{
					asmOptionNames.Add("volatile");
				}

				if (asmExpression.Options.HasFlag(AsmOptions.AlignStack))
				{
					asmOptionNames.Add("alignstack");
				}

				if (asmExpression.Options.HasFlag(AsmOptions.Intel))
				{
					asmOptionNames.Add("intel");
				}

				var asmOptionPrefix = asmOptionNames.Count > 0 ? string.Join(" ", asmOptionNames) + " " : "";
				var asmOperands = asmExpression.Operands.Count > 0
					? $" {string.Join(" ", asmExpression.Operands.Select(PrintNode))}"
					: "";

				return $"asm {asmOptionPrefix}\"{asmExpression.Template}\"{asmOperands}";

			default:
				return node?.ToString() ?? "";
		}
	}

	/// <summary>
	/// Formats the prefix that carries a native calling convention or safety modifier.
	/// </summary>
	private static string FunctionPrefix(FunctionDeclarationSyntax function)
	{
		if (function.CallingConvention is not null)
		{
			return $"unsafe \"{function.CallingConvention}\" ";
		}

		if (function.Modifier is not null)
		{
			return $"{function.Modifier.ToString()!.ToLowerInvariant()} ";
		}

		return "";
	}

	/// <summary>
	/// Formats one attribute argument with its optional named-argument prefix.
	/// </summary>
	private string PrintAttributeArgument(ExpressionSyntax argument, IReadOnlyList<string?>? argumentNames, int index)
	{
		var argumentName = argumentNames is { } names ? names.ElementAtOrDefault(index) : null;
		if (argumentName is null)
		{
			return PrintNode(argument);
		}

		return $"{argumentName}: {PrintNode(argument)}";
	}

	/// <summary>
	/// Formats one native delegate declaration inside a delegate ABI block.
	/// </summary>
	private string PrintDelegateBlockMember(DelegateDeclarationSyntax delegateDeclaration, int indent)
	{
		var indentation = new string(' ', indent * 4);
		var visibility = delegateDeclaration.SyntacticVisibility is null ? "" : $"{delegateDeclaration.Visibility.ToString().ToLowerInvariant()} ";
		var parameters = string.Join(", ", delegateDeclaration.Parameters.Select(PrintNode));

		return $"{indentation}    {visibility}delegate {delegateDeclaration.ReturnType} {delegateDeclaration.Name}{Generics(delegateDeclaration.GenericParameters)}({parameters});\n";
	}

	/// <summary>
	/// Formats one switch case clause using the indentation level of its enclosing switch statement.
	/// </summary>
	private string PrintSwitchStatementCase(SwitchCaseSyntax switchCase, int indent)
	{
		var indentation = new string(' ', indent * 4);
		var body = string.Join("", switchCase.Body.Select(statement => PrintNode(statement, indent + 2)));

		return $"{indentation}    case {SwitchCaseLabel(switchCase)}:\n{body}";
	}

	/// <summary>
	/// Formats the label of a switch case, including a payload binding when present.
	/// </summary>
	private static string SwitchCaseLabel(SwitchCaseSyntax switchCase)
	{
		if (switchCase.IsDefault)
		{
			return "default";
		}

		if (switchCase.VariableName != null)
		{
			return $"{switchCase.VariantName} {switchCase.VariableName}";
		}

		return switchCase.VariantName;
	}

	/// <summary>
	/// Formats one catch clause inside a try statement with its nested body indentation.
	/// </summary>
	private string PrintTryCatchClause(CatchClauseSyntax catchClause, int indent)
	{
		var indentation = new string(' ', indent * 4);
		var body = string.Join("", catchClause.Body.Statements.Select(statement => PrintNode(statement, indent + 2)));

		if (catchClause.IsBare)
		{
			return $"{indentation}    catch ( {{\n{body}{indentation}    }}\n";
		}

		if (catchClause.VariantName != null)
		{
			var pattern = catchClause.ErrorTypeName + "." + catchClause.VariantName + ") {";

			return $"{indentation}    catch ({pattern}\n{body}{indentation}    }}\n";
		}

		if (catchClause.BindingName != null)
		{
			var pattern = $"{catchClause.ErrorTypeName} {catchClause.BindingName}) {{";

			return $"{indentation}    catch ({pattern}\n{body}{indentation}    }}\n";
		}

		var fallbackPattern = $"{catchClause.ErrorTypeName}) {{";

		return $"{indentation}    catch ({fallbackPattern}\n{body}{indentation}    }}\n";
	}

	/// <summary>
	/// Formats the pattern text of a standalone catch clause.
	/// </summary>
	private static string CatchClausePattern(CatchClauseSyntax catchClause)
	{
		if (catchClause.IsBare)
		{
			return "";
		}

		if (catchClause.VariantName != null)
		{
			return catchClause.ErrorTypeName + "." + catchClause.VariantName;
		}

		if (catchClause.BindingName != null)
		{
			return $"{catchClause.ErrorTypeName} {catchClause.BindingName}";
		}

		return catchClause.ErrorTypeName ?? "";
	}

	/// <summary>
	/// Formats one function declaration inside an extern block with member indentation.
	/// </summary>
	private string PrintExternBlockFunction(ExternBlockFunctionSyntax function, int indent)
	{
		var indentation = new string(' ', indent * 4);
		var parameters = string.Join(", ", function.Parameters.Select(PrintNode)) + (function.IsVariadic ? ", ..." : "");
		var visibility = function.SyntacticVisibility is null ? "" : $"{function.Visibility.ToString().ToLowerInvariant()} ";

		return $"{indentation}    {visibility}{function.ReturnType} {function.Name}({parameters});\n";
	}

	/// <summary>
	/// Formats all attributes on a declaration, omitting the section when none are present.
	/// </summary>
	private string PrintAttributes(IReadOnlyList<AttributeSyntax>? attributes, int indent)
	{
		if (attributes is null || attributes.Count == 0)
		{
			return "";
		}

		return string.Join("\n", attributes.Select(attribute => PrintNode(attribute, indent)));
	}

	/// <summary>
	/// Formats a generic parameter list, or an empty string when no parameters are declared.
	/// </summary>
	private static string Generics(IReadOnlyList<string>? parameters)
	{
		if (parameters is null || parameters.Count == 0)
		{
			return "";
		}

		return $"<{string.Join(", ", parameters)}>";
	}

	/// <summary>
	/// Formats the where-clause constraints and defaults attached to generic parameters.
	/// </summary>
	private static string WhereClauses(
		IReadOnlyList<string> parameters,
		IReadOnlyDictionary<string, List<string>> constraints,
		IReadOnlyDictionary<string, string> defaults)
	{
		var clauses = new List<string>();

		foreach (var parameter in parameters)
		{
			var hasBounds = constraints.TryGetValue(parameter, out var bounds);
			if (hasBounds && bounds.Count > 0)
			{
				clauses.Add($" where {parameter} : {string.Join(", ", bounds)}");
			}

			var hasDefaultValue = defaults.TryGetValue(parameter, out var defaultValue);
			if (hasDefaultValue && !string.IsNullOrWhiteSpace(defaultValue))
			{
				clauses.Add($" where default {parameter} : {defaultValue}");
			}
		}

		return string.Concat(clauses);
	}
}
