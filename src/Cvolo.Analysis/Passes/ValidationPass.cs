using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes;

public sealed class ValidationPass(BindingContext context)
{
	private ClassificationAnalyzer Classification => context.Classification;

	private OverloadResolver? _overloadResolver;
	/// <summary>Shared overload candidate discovery and signature scoring service.</summary>
	private OverloadResolver Overloads => _overloadResolver ??= new OverloadResolver(context);
	private CallResolver? _callResolver;
	/// <summary>Shared callable-target resolver for ordinary, synthetic enum, and delegate-value calls.</summary>
	private CallResolver Calls => _callResolver ??= new CallResolver(context, Overloads);

	private InlineAsmValidator? _inlineAsmValidator;
	/// <summary>Shared inline-assembly semantic validator.</summary>
	private InlineAsmValidator InlineAsm => _inlineAsmValidator ??= new InlineAsmValidator(
		context,
		_validation,
		CheckExpression,
		GetExpressionType);

	private IntrinsicValidator? _intrinsicValidator;
	/// <summary>Shared compiler-intrinsic declaration and expression validator.</summary>
	private IntrinsicValidator Intrinsics => _intrinsicValidator ??= new IntrinsicValidator(
		context,
		CheckExpression,
		GetExpressionType,
		GetBaseIdentifierName);

	private ExpressionValidator? _expressionValidator;
	/// <summary>Shared expression semantic validator used by the single validation traversal.</summary>
	private ExpressionValidator Expressions => _expressionValidator ??= new ExpressionValidator(
		context,
		_validation,
		Classification,
		Overloads,
		Calls,
		InlineAsm,
		Intrinsics,
		CheckBlock,
		Generics,
		node => BodyReturnQueries.EndsWithReturn(context.SemanticQueries, node));

	private SwitchValidator? _switchValidator;
	/// <summary>Shared enum/union switch semantic validator.</summary>
	private SwitchValidator Switches => _switchValidator ??= new SwitchValidator(
		context,
		_validation,
		CheckExpression,
		GetExpressionType,
		CheckBlock);

	private StatementValidator? _statementValidator;
	/// <summary>Shared statement validator used by the single validation traversal.</summary>
	private StatementValidator Statements => _statementValidator ??= new StatementValidator(
		context,
		_validation,
		Classification,
		Overloads,
		Calls,
		CheckExpression,
		Expressions.CheckPreboundAssignment,
		GetExpressionType,
		CheckTargetTypedLambda,
		CheckFunctionGroupConversion,
		CheckDelegateValue,
		IsMethodGroupReference,
		CheckMustUseDiscard,
		() => Switches);

	private VisibilityValidator? _visibilityValidator;
	/// <summary>Shared declaration-level visibility validator.</summary>
	private VisibilityValidator Visibility => _visibilityValidator ??= new VisibilityValidator(context);

	private FunctionBodyValidator? _functionBodyValidator;
	/// <summary>Shared ordinary/extension function-body validator.</summary>
	private FunctionBodyValidator FunctionBodies => _functionBodyValidator ??= new FunctionBodyValidator(
		context,
		_validation,
		Statements,
		Intrinsics,
		Visibility,
		GetBaseIdentifierName);

	private InterfaceConformance? _interfaceConformance;
	/// <summary>Shared nominal interface-conformance service.</summary>
	private InterfaceConformance Interfaces => _interfaceConformance ??= new InterfaceConformance(context);
	private ProtocolConformance? _protocolConformance;
	/// <summary>Shared structural protocol-conformance and ambiguity service.</summary>
	private ProtocolConformance Protocols => _protocolConformance ??= new ProtocolConformance(context, Interfaces);
	private ProtocolDefaultMaterializer? _protocolDefaults;
	/// <summary>Shared materializer for inherited protocol default implementations.</summary>
	private ProtocolDefaultMaterializer ProtocolDefaults => _protocolDefaults ??= new ProtocolDefaultMaterializer(context);

	private GenericFunctionInstantiator? _genericFunctionInstantiator;
	/// <summary>Shared explicit-generic and contract-dispatch monomorphization service.</summary>
	private GenericFunctionInstantiator Generics => _genericFunctionInstantiator ??= new GenericFunctionInstantiator(
		context,
		Interfaces,
		Protocols,
		ProtocolDefaults,
		CheckBlock);

	private ConstructorValidator? _constructorValidator;
	/// <summary>Constructor-specific validation service used by the single validation traversal.</summary>
	private ConstructorValidator Constructors => _constructorValidator ??= new ConstructorValidator(
		context,
		Overloads,
		(extendedTypeName, method, forceMutableThis, owner) => FunctionBodies.ValidateExtensionBody(extendedTypeName, method, forceMutableThis, owner),
		CheckExpression,
		GetExpressionType);

	/// <summary>
	/// Mutable traversal state for the validation run. The state object is kept separate from the
	/// semantic services owned by <see cref="BindingContext"/> so later validators can share the same
	/// single-pass traversal state without depending on <see cref="ValidationPass"/> itself.
	/// </summary>
	private readonly ValidationContext _validation = new();

	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		_validation.Units = units as IReadOnlyList<CompilationUnitSyntax> ?? units.ToList();
		foreach (var unit in _validation.Units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;
			foreach (var member in members)
			{
				// Global constant expressions are emitted without a function frame, but their binary
				// operations still belong to the same semantic authority. DeclarationPass only performs
				// syntax-level constant-shape checks; bind binary nodes here, after the complete declaration
				// universe (including cross-file operators) is stable.
				if (member is GlobalVariableDeclarationSyntax { IsForeign: false } global)
				{
					var symbol = context.GlobalVariables.FirstOrDefault(entry => ReferenceEquals(entry.Node, global)).Symbol;
					if (symbol is null)
						continue;

					// Imported globals are external declarations; their storage
					// formation was performed by the producer.
					if (context.ExternalPackageUnits.Contains(unit))
						continue;

					var diagnosticStart = context.Diagnostics.Diagnostics.Count;
					if (global.Initializer is not null)
						BindGlobalInitializerBinaries(global.Initializer);

					Expressions.ValidateGlobalDefaultSlots(symbol.Type, global.Initializer, global.Span);
					if (context.Diagnostics.Diagnostics.Skip(diagnosticStart).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
						continue;

					if (symbol.Type is DelegateTypeSymbol delegateType && global.Initializer is IdentifierExpressionSyntax group)
					{
						if (BindStaticFunctionInitializer(delegateType, group) is { } relocation)
							context.PublishGlobalInitializer(global, symbol, relocation);
					}
					else
					{
						if (new StaticInitializerPlanner(context).Build(symbol.Type, global.Initializer) is { } plan)
							context.PublishGlobalInitializer(global, symbol, plan);
					}
				}
				else if (member is FunctionDeclarationSyntax func)
				{
					var isTemplate = func.GenericParameters.Count > 0;

					// Interface-parameterized functions are implicit generic templates: their bodies are
					// validated at each call site (monomorphized), never here with an abstract interface type.
					var ifaceTemplateName = context.GetMangledName(func.Name, context.CurrentNamespace);
					var isInterfaceTemplate = context.InterfaceFunctionTemplates.ContainsKey(ifaceTemplateName);

					if (isInterfaceTemplate)
						continue;

					// Protocol-parameterized functions are likewise implicit templates: a protocol name has
					// no value representation, so the body is validated when monomorphized at a call site.
					var isProtocolTemplate = context.ProtocolFunctionTemplates.ContainsKey(ifaceTemplateName);

					if (isProtocolTemplate)
						continue;

					if (!isTemplate)
						FunctionBodies.ValidateFunctionBody(func);
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportFunc in exportBlock.Functions)
					{
						var isTemplate = exportFunc.GenericParameters.Count > 0;
						var ifaceTemplateName = context.GetMangledName(exportFunc.Name, context.CurrentNamespace);
						var isInterfaceTemplate = context.InterfaceFunctionTemplates.ContainsKey(ifaceTemplateName);
						var isProtocolTemplate = context.ProtocolFunctionTemplates.ContainsKey(ifaceTemplateName);
						if (isTemplate || isInterfaceTemplate || isProtocolTemplate)
							continue;

						// Exposed functions are never generic; fall back to direct body validation.
						FunctionBodies.ValidateFunctionBody(exportFunc);
					}
				}
				else if (member is ExtensionDeclarationSyntax extDecl)
				{
					var extendedType = context.ResolveType(extDecl.ExtendedTypeName);
					// The declaration itself is the primary authority for an open extension scope: if the AST
					// carries T/E/... on `extension Result<T, E>`, those names must resolve while its body is
					// validated regardless of how an imported short owner name re-resolves at this later stage.
					// Registration/type lookup remain defensive fallbacks for rewritten/template-owned blocks.
					var genericExtendedType = extDecl.GenericParameters.Count > 0
						|| context.GenericExtensionTemplateUnits.ContainsKey(extDecl)
						|| (extendedType != null
							&& (context.GenericStructTemplates.ContainsKey(extendedType.Name)
								|| context.GenericUnionTemplates.ContainsKey(extendedType.Name)));

					// A body that extends an open generic type can still be bound: the extension's own
					// type parameters name the same parameters the extended declaration uses, so pushing
					// their scope lets the members be checked instead of silently skipped.
					var extensionScopeDepth = context.GenericParameterScopes.Count;
					if (genericExtendedType)
						context.PushGenericScope("extension", extDecl.ExtendedTypeName, extDecl.GenericParameters, extDecl);

					var destructorMethods = extDecl.Destructors.ToDictionary(declaration => declaration.ToFunctionDeclaration());
					var operatorMethods = extDecl.Operators.ToDictionary(declaration => declaration.ToFunctionDeclaration());
					foreach (var method in extDecl.Methods
						.Concat(destructorMethods.Keys)
						.Concat(operatorMethods.Keys))
					{
						// A method's own type parameters are not registered while the pass walks the
						// declaration, so push their scope before deciding whether the body is still a
						// template. Only parameters inherited from an unresolved enclosing template keep
						// the body uninstantiable (and therefore skipped); a method that introduces its
						// own parameters can still be bound and checked.
						var genericScopeDepth = context.GenericParameterScopes.Count;
						if (method.GenericParameters.Count > 0)
							context.PushGenericScope("method", method.Name, method.GenericParameters, method);

						try
						{
							var isMethodTemplate = method.GenericParameters.Count > 0 && method.GenericParameters.Any(p => context.ResolveType(p) == null);
							if (isMethodTemplate)
								continue;

							// Associated functions are receiverless: no `this`, no lifted fields, and no
							// mutability contract, so they take a separate body-validation path.
							if (method.IsAssociated)
								FunctionBodies.ValidateAssociatedFunctionBody(extDecl.ExtendedTypeName, method);
							else
								FunctionBodies.ValidateExtensionBody(extDecl.ExtendedTypeName, method);

							if (destructorMethods.TryGetValue(method, out var destructor))
								context.PublishDestructorHir(destructor, method);
							else if (operatorMethods.TryGetValue(method, out var declaredOperator))
								context.PublishOperatorHir(declaredOperator, method);
						}
						finally
						{
							while (context.GenericParameterScopes.Count > genericScopeDepth)
								context.PopGenericScope();
						}
					}

					foreach (var ctorDecl in extDecl.Constructors)
					{
						Constructors.ValidateBody(extDecl.ExtendedTypeName, ctorDecl);
					}

					while (context.GenericParameterScopes.Count > extensionScopeDepth)
						context.PopGenericScope();
				}
			}
		}

		// Queue entries own their original demand ancestry and bound callable. The
		// queue may grow during validation, but an expanding chain cannot reset its budget.
		for (var index = 0; index < context.MonomorphizedExtensionDecls.Count; index++)
		{
			var declaration = context.MonomorphizedExtensionDecls[index];
			var symbol = context.GetGeneratedFunctionSymbol(declaration);
			var owner = context.FindGeneratedExtensionOwner(declaration)!;
			var unit = symbol.DeclaringUnit ?? context.SymbolUnits.GetValueOrDefault(symbol.Name)
				?? throw new InvalidOperationException($"Generated extension '{symbol.Name}' has no declaring unit.");
			using var resolution = context.EnterResolutionEnvironment(unit);

			try
			{
				if (!context.TryEnterDeferredExtensionBody(declaration))
				{
					context.SetMonomorphizationState(symbol, MonomorphizationState.Rejected);
					continue;
				}

				try
				{
					using var substitutionScope = context.EnterGeneratedGenericSubstitution(declaration);
					context.SetMonomorphizationState(symbol, MonomorphizationState.BodyComputing);
					context.SpecializationBodyValidationObserver?.Invoke(symbol);
					var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
					if (declaration is FunctionDeclarationSyntax method)
					{
						if (method.IsAssociated)
							FunctionBodies.ValidateAssociatedFunctionBody(owner.Name, method);
						else
							FunctionBodies.ValidateExtensionBody(owner.Name, method);
					}
					else if (declaration is ConstructorDeclarationSyntax constructor)
					{
						Constructors.ValidateBody(owner.Name, constructor);
					}

					var state = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore
						? MonomorphizationState.Failed
						: MonomorphizationState.BodyBound;
					context.SetMonomorphizationState(symbol, state);
				}
				finally
				{
					context.ExitDeferredExtensionBody();
				}
			}
			catch (OperationCanceledException)
			{
				context.SetMonomorphizationState(symbol, MonomorphizationState.Cancelled);
				throw;
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				context.SetMonomorphizationState(symbol, MonomorphizationState.Failed);
				throw;
			}
			finally
			{
				var lifecycle = context.GetSpecializationLifecycle(symbol);
				if (lifecycle is MonomorphizationState.DefinitionRegistered or MonomorphizationState.SignatureComputing
					or MonomorphizationState.SignatureReady or MonomorphizationState.BodyComputing)
					context.SetMonomorphizationState(symbol, MonomorphizationState.Failed);
			}
		}

		context.RejectSpecializationsWithFailedDependencies();
		context.PromoteValidatedSpecializations();
		context.PublishReadyGeneratedHir();
		context.PublishValidatedConstructorHir();
		_validation.NoAlias.Complete(context);
	}

	/// <summary>
	/// Resolves a global function group with the ordinary delegate conversion
	/// rules. Only context-free internal functions can form safe static thunks.
	/// Native addresses require the existing explicit unsafe executable path.
	/// </summary>
	private StaticInitializerPlan? BindStaticFunctionInitializer(DelegateTypeSymbol delegateType, IdentifierExpressionSyntax group)
	{
		CompilationContext? fileContext = null;
		if (context.CurrentUnit is { } unit && context.FileContexts.TryGetValue(unit, out var current))
			fileContext = current;
		else
			fileContext = context.FileContexts.Values.FirstOrDefault();

		if (delegateType.IsNative)
		{
			if (fileContext is not null)
				context.Diagnostics.Report(fileContext, group.Span, "A native delegate global requires executable explicit function-address initialization.", DiagnosticIds.InvalidFunctionConversion);

			return null;
		}

		CheckFunctionGroupConversion(group, delegateType, new SymbolTable());
		if (!context.ResolvedFunctionConversions.TryGetValue(group, out var selected))
			return null;

		if (selected.IsNativeAbi || selected.IsExtern || selected.IntrinsicName is not null
			|| selected.SafetyTier != SafetyTier.Safe || selected.Parameters.Any(parameter => parameter.Name == "this"))
		{
			if (fileContext is not null)
				context.Diagnostics.Report(fileContext, group.Span, "A static safe delegate must refer to a context-free safe internal function.", DiagnosticIds.InvalidFunctionConversion);

			return null;
		}

		return new StaticInitializerPlan(new StaticFunctionInitializer(delegateType.Identity, selected.Name));
	}

	/// <summary>
	/// Binds binary operations that occur in the restricted compile-time global-initializer grammar.
	/// This deliberately runs in ValidationPass, never DeclarationPass, so an incomplete early probe
	/// cannot poison the final binary-binding cache before operator declarations are registered.
	/// </summary>
	private void BindGlobalInitializerBinaries(ExpressionSyntax expression)
	{
		var globalScope = new SymbolTable();
		Bind(expression);

		void Bind(ExpressionSyntax current)
		{
			switch (current)
			{
				case BinaryExpressionSyntax binary:
					Expressions.Check(binary, globalScope);
					break;
				case UnaryExpressionSyntax unary:
					Bind(unary.Operand);
					break;
				case StructInitializationExpressionSyntax structInitializer:
					foreach (var member in structInitializer.Initializers)
						Bind(member.Expression);
					break;
			}
		}
	}

	/// <summary>Delegates block validation to the shared statement validator.</summary>
	private void CheckBlock(BlockStatementSyntax? block, SymbolTable scope, FunctionDeclarationSyntax currentFunction)
		=> Statements.CheckBlock(block, scope, currentFunction);

	/// <summary>Validates one expression through the shared expression semantic service.</summary>
	private void CheckExpression(ExpressionSyntax expr, SymbolTable scope) => Expressions.Check(expr, scope);

	/// <summary>Returns the semantic type of an expression through the shared expression semantic service.</summary>
	private TypeSymbol? GetExpressionType(ExpressionSyntax expr, SymbolTable scope) => Expressions.GetType(expr, scope);

	/// <summary>
	/// Validates one expression that sits in a position with a target type, forwarding it so
	/// context-typed forms can bind against it.
	/// </summary>
	private void CheckExpression(ExpressionSyntax expr, SymbolTable scope, TypeSymbol? expectedType)
		=> Expressions.Check(expr, scope, expectedType);

	/// <summary>Returns the semantic type of an expression that sits in a position with a target type.</summary>
	private TypeSymbol? GetExpressionType(ExpressionSyntax expr, SymbolTable scope, TypeSymbol? expectedType)
		=> Expressions.GetType(expr, scope, expectedType);


	/// <summary>Validates a lambda against an expected delegate type through the shared expression validator.</summary>
	private void CheckTargetTypedLambda(LambdaExpressionSyntax lambda, DelegateTypeSymbol delegateType, SymbolTable scope)
		=> Expressions.CheckTargetTypedLambda(lambda, delegateType, scope);

	/// <summary>Validates a function or bound-method group conversion through the shared expression validator.</summary>
	private void CheckFunctionGroupConversion(ExpressionSyntax expression, DelegateTypeSymbol delegateType, SymbolTable scope)
		=> Expressions.CheckFunctionGroupConversion(expression, delegateType, scope);

	/// <summary>Validates an expression against an expected delegate value type.</summary>
	private void CheckDelegateValue(ExpressionSyntax expression, DelegateTypeSymbol delegateType, SymbolTable scope)
		=> Expressions.CheckDelegateValue(expression, delegateType, scope);

	/// <summary>Returns whether a member access denotes a bound method group rather than data access.</summary>
	private bool IsMethodGroupReference(MemberAccessExpressionSyntax memberAccess, SymbolTable scope)
		=> Expressions.IsMethodGroupReference(memberAccess, scope);

	/// <summary>Returns the root identifier of a nested member/borrow expression when one exists.</summary>
	private string? GetBaseIdentifierName(ExpressionSyntax expr) => Expressions.GetBaseIdentifierName(expr);


	/// <summary>Checks that discarding an expression result does not violate must-use semantics.</summary>
	private void CheckMustUseDiscard(ExpressionSyntax expr, SymbolTable scope) => Expressions.CheckMustUseDiscard(expr, scope);
}
