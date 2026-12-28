using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes;

/// <summary>
/// Runs the single validation traversal over declarations and expressions,
/// sharing the semantic validator services owned by the pass instance.
/// </summary>
public sealed class ValidationPass(BindingContext context)
{
	/// <summary>
	/// Shared copy-classification analyzer used by validation services.
	/// </summary>
	private ClassificationAnalyzer Classification
	{
		get => context.Classification;
	}

	private OverloadResolver? _overloadResolver;

	/// <summary>
	/// Shared overload candidate discovery and signature scoring service.
	/// </summary>
	private OverloadResolver Overloads
	{
		get => _overloadResolver ??= new OverloadResolver(context);
	}

	private CallResolver? _callResolver;

	/// <summary>
	/// Shared callable-target resolver for ordinary, synthetic enum, and delegate-value calls.
	/// </summary>
	private CallResolver Calls
	{
		get => _callResolver ??= new CallResolver(context, Overloads);
	}

	private InlineAsmValidator? _inlineAsmValidator;

	/// <summary>
	/// Shared inline-assembly semantic validator.
	/// </summary>
	private InlineAsmValidator InlineAsm
	{
		get => _inlineAsmValidator ??= new InlineAsmValidator(
			context,
			_validation,
			CheckExpression,
			GetExpressionType);
	}

	private IntrinsicValidator? _intrinsicValidator;

	/// <summary>
	/// Shared compiler-intrinsic declaration and expression validator.
	/// </summary>
	private IntrinsicValidator Intrinsics
	{
		get => _intrinsicValidator ??= new IntrinsicValidator(
			context,
			CheckExpression,
			GetExpressionType,
			GetBaseIdentifierName);
	}

	private ExpressionValidator? _expressionValidator;

	/// <summary>
	/// Shared expression semantic validator used by the single validation traversal.
	/// </summary>
	private ExpressionValidator Expressions
	{
		get => _expressionValidator ??= new ExpressionValidator(
			context,
			_validation,
			Classification,
			Overloads,
			Calls,
			InlineAsm,
			Intrinsics,
			CheckBlock,
			Generics,
			body => BodyReturnQueries.EndsWithReturn(context.SemanticQueries, body));
	}

	private SwitchValidator? _switchValidator;

	/// <summary>
	/// Shared enum/union switch semantic validator.
	/// </summary>
	private SwitchValidator Switches
	{
		get => _switchValidator ??= new SwitchValidator(
			context,
			_validation,
			CheckExpression,
			GetExpressionType,
			CheckBlock);
	}

	private StatementValidator? _statementValidator;

	/// <summary>
	/// Shared statement validator used by the single validation traversal.
	/// </summary>
	private StatementValidator Statements
	{
		get => _statementValidator ??= new StatementValidator(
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
	}

	private VisibilityValidator? _visibilityValidator;

	/// <summary>
	/// Shared declaration-level visibility validator.
	/// </summary>
	private VisibilityValidator Visibility
	{
		get => _visibilityValidator ??= new VisibilityValidator(context);
	}

	private FunctionBodyValidator? _functionBodyValidator;

	/// <summary>
	/// Shared ordinary/extension function-body validator.
	/// </summary>
	private FunctionBodyValidator FunctionBodies
	{
		get => _functionBodyValidator ??= new FunctionBodyValidator(
			context,
			_validation,
			Statements,
			Intrinsics,
			Visibility,
			GetBaseIdentifierName);
	}

	private InterfaceConformance? _interfaceConformance;

	/// <summary>
	/// Shared nominal interface-conformance service.
	/// </summary>
	private InterfaceConformance Interfaces
	{
		get => _interfaceConformance ??= new InterfaceConformance(context);
	}

	private ProtocolConformance? _protocolConformance;

	/// <summary>
	/// Shared structural protocol-conformance and ambiguity service.
	/// </summary>
	private ProtocolConformance Protocols
	{
		get => _protocolConformance ??= new ProtocolConformance(context, Interfaces);
	}

	private ProtocolDefaultMaterializer? _protocolDefaults;

	/// <summary>
	/// Shared materializer for inherited protocol default implementations.
	/// </summary>
	private ProtocolDefaultMaterializer ProtocolDefaults
	{
		get => _protocolDefaults ??= new ProtocolDefaultMaterializer(context);
	}

	private GenericFunctionInstantiator? _genericFunctionInstantiator;

	/// <summary>
	/// Shared explicit-generic and contract-dispatch monomorphization service.
	/// </summary>
	private GenericFunctionInstantiator Generics
	{
		get => _genericFunctionInstantiator ??= new GenericFunctionInstantiator(
			context,
			Interfaces,
			Protocols,
			ProtocolDefaults,
			CheckBlock);
	}

	private ConstructorValidator? _constructorValidator;

	/// <summary>
	/// Constructor-specific validation service used by the single validation traversal.
	/// </summary>
	private ConstructorValidator Constructors
	{
		get => _constructorValidator ??= new ConstructorValidator(
			context,
			Overloads,
			(extendedTypeName, method, forceMutableThis, owner) => FunctionBodies.ValidateExtensionBody(extendedTypeName, method, forceMutableThis, owner),
			CheckExpression,
			GetExpressionType);
	}

	/// <summary>
	/// Mutable traversal state for the validation run. The state object is kept separate from the
	/// semantic services owned by <see cref="BindingContext"/> so later validators can share the same
	/// single-pass traversal state without depending on <see cref="ValidationPass"/> itself.
	/// </summary>
	private readonly ValidationContext _validation = new();

	/// <summary>
	/// Runs validation over every compilation unit, validates global initializers
	/// and concrete function or extension bodies, then binds deferred generic
	/// specializations.
	/// </summary>
	public void Process(IEnumerable<CompilationUnitSyntax> units)
	{
		_validation.Units = units as IReadOnlyList<CompilationUnitSyntax> ?? units.ToList();

		foreach (var unit in _validation.Units)
		{
			using var resolution = context.EnterResolutionEnvironment(unit);

			var members = context.CurrentNamespace is not null ? unit.NamespaceDeclaration!.Members : unit.Members;

			foreach (var member in members)
			{
				// Global constant expressions are emitted without a function frame, but their binary
				// operations still belong to the same semantic authority. DeclarationPass only performs
				// syntax-level constant-shape checks; bind binary nodes here, after the complete declaration
				// universe (including cross-file operators) is stable.
				if (member is GlobalVariableDeclarationSyntax { IsForeign: false } global)
				{
					var symbol = context.GlobalVariables
						.FirstOrDefault(globalVariable => ReferenceEquals(globalVariable.Node, global))
						.Symbol;
					if (symbol is null)
						continue;

					// Imported globals are external declarations; their storage
					// formation was performed by the producer.
					if (context.ExternalPackageUnits.Contains(unit))
						continue;

					var diagnosticStart = context.Diagnostics.Diagnostics.Count;

					if (global.Initializer is not null)
					{
						BindGlobalInitializerBinaries(global.Initializer);
					}

					Expressions.ValidateGlobalDefaultSlots(symbol.Type, global.Initializer, global.Span);
					var hasNewErrors = context.Diagnostics.Diagnostics
						.Skip(diagnosticStart)
						.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
					if (hasNewErrors)
						continue;

					if (symbol.Type is DelegateTypeSymbol delegateType && global.Initializer is IdentifierExpressionSyntax group)
					{
						if (BindStaticFunctionInitializer(delegateType, group) is { } relocation)
						{
							context.PublishGlobalInitializer(global, symbol, relocation);
						}
					}
					else
					{
						var staticInitializerPlanner = new StaticInitializerPlanner(context);
						if (staticInitializerPlanner.Build(symbol.Type, global.Initializer) is { } plan)
						{
							context.PublishGlobalInitializer(global, symbol, plan);
						}
					}
				}
				else if (member is FunctionDeclarationSyntax function)
				{
					var isGenericTemplate = function.GenericParameters.Count > 0;

					// Interface-parameterized functions are implicit generic templates: their bodies are
					// validated at each call site (monomorphized), never here with an abstract interface type.
					var mangledFunctionName = context.GetMangledName(function.Name, context.CurrentNamespace);
					var isInterfaceTemplate = context.InterfaceFunctionTemplates.ContainsKey(mangledFunctionName);
					if (isInterfaceTemplate)
						continue;

					// Protocol-parameterized functions are likewise implicit templates: a protocol name has
					// no value representation, so the body is validated when monomorphized at a call site.
					var isProtocolTemplate = context.ProtocolFunctionTemplates.ContainsKey(mangledFunctionName);
					if (isProtocolTemplate)
						continue;

					if (!isGenericTemplate)
					{
						FunctionBodies.ValidateFunctionBody(function);
					}
				}
				else if (member is ExposeExternBlockSyntax exportBlock)
				{
					foreach (var exportedFunction in exportBlock.Functions)
					{
						var isGenericTemplate = exportedFunction.GenericParameters.Count > 0;
						var mangledFunctionName = context.GetMangledName(exportedFunction.Name, context.CurrentNamespace);
						var isInterfaceTemplate = context.InterfaceFunctionTemplates.ContainsKey(mangledFunctionName);
						var isProtocolTemplate = context.ProtocolFunctionTemplates.ContainsKey(mangledFunctionName);

						if (isGenericTemplate)
							continue;

						if (isInterfaceTemplate)
							continue;

						if (isProtocolTemplate)
							continue;

						// Exposed functions are never generic; fall back to direct body validation.
						FunctionBodies.ValidateFunctionBody(exportedFunction);
					}
				}
				else if (member is ExtensionDeclarationSyntax extensionDeclaration)
				{
					var extendedType = context.ResolveType(extensionDeclaration.ExtendedTypeName);
					// The declaration itself is the primary authority for an open extension scope: if the AST
					// carries T/E/... on `extension Result<T, E>`, those names must resolve while its body is
					// validated regardless of how an imported short owner name re-resolves at this later stage.
					// Registration/type lookup remain defensive fallbacks for rewritten/template-owned blocks.
					var isGenericExtension = IsOpenGenericExtension(extensionDeclaration, extendedType);

					// A body that extends an open generic type can still be bound: the extension's own
					// type parameters name the same parameters the extended declaration uses, so pushing
					// their scope lets the members be checked instead of silently skipped.
					var extensionScopeDepth = context.GenericParameterScopes.Count;

					if (isGenericExtension)
					{
						context.PushGenericScope(
							"extension",
							extensionDeclaration.ExtendedTypeName,
							extensionDeclaration.GenericParameters,
							extensionDeclaration);
					}

					var destructorMethods = extensionDeclaration.Destructors
						.ToDictionary(declaration => declaration.ToFunctionDeclaration());
					var operatorMethods = extensionDeclaration.Operators
						.ToDictionary(declaration => declaration.ToFunctionDeclaration());
					var extensionMethods = extensionDeclaration.Methods
						.Concat(destructorMethods.Keys)
						.Concat(operatorMethods.Keys);

					foreach (var method in extensionMethods)
					{
						// A method's own type parameters are not registered while the pass walks the
						// declaration, so push their scope before deciding whether the body is still a
						// template. Only parameters inherited from an unresolved enclosing template keep
						// the body uninstantiable (and therefore skipped); a method that introduces its
						// own parameters can still be bound and checked.
						var genericScopeDepth = context.GenericParameterScopes.Count;

						if (method.GenericParameters.Count > 0)
						{
							context.PushGenericScope(
								"method",
								method.Name,
								method.GenericParameters,
								method);
						}

						try
						{
							var isMethodTemplate = IsMethodTemplate(method);
							if (isMethodTemplate)
								continue;

							// Associated functions are receiverless: no `this`, no lifted fields, and no
							// mutability contract, so they take a separate body-validation path.
							if (method.IsAssociated)
							{
								FunctionBodies.ValidateAssociatedFunctionBody(extensionDeclaration.ExtendedTypeName, method);
							}
							else
							{
								FunctionBodies.ValidateExtensionBody(extensionDeclaration.ExtendedTypeName, method);
							}

							if (destructorMethods.TryGetValue(method, out var destructor))
							{
								context.PublishDestructorHir(destructor, method);
							}
							else if (operatorMethods.TryGetValue(method, out var declaredOperator))
							{
								context.PublishOperatorHir(declaredOperator, method);
							}
						}
						finally
						{
							while (context.GenericParameterScopes.Count > genericScopeDepth)
							{
								context.PopGenericScope();
							}
						}
					}

					foreach (var constructorDeclaration in extensionDeclaration.Constructors)
					{
						Constructors.ValidateBody(
							extensionDeclaration.ExtendedTypeName,
							constructorDeclaration);
					}

					while (context.GenericParameterScopes.Count > extensionScopeDepth)
					{
						context.PopGenericScope();
					}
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
			var unit = symbol.DeclaringUnit
				?? context.SymbolUnits.GetValueOrDefault(symbol.Name)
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
					var errorsBefore = CountErrorDiagnostics();

					if (declaration is FunctionDeclarationSyntax method)
					{
						if (method.IsAssociated)
						{
							FunctionBodies.ValidateAssociatedFunctionBody(owner.Name, method);
						}
						else
						{
							FunctionBodies.ValidateExtensionBody(owner.Name, method);
						}
					}
					else if (declaration is ConstructorDeclarationSyntax constructor)
					{
						Constructors.ValidateBody(owner.Name, constructor);
					}

					var state = CountErrorDiagnostics() > errorsBefore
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
				if (lifecycle is MonomorphizationState.DefinitionRegistered
					or MonomorphizationState.SignatureComputing
					or MonomorphizationState.SignatureReady
					or MonomorphizationState.BodyComputing)
				{
					context.SetMonomorphizationState(symbol, MonomorphizationState.Failed);
				}
			}
		}

		context.RejectSpecializationsWithFailedDependencies();
		context.PromoteValidatedSpecializations();
		context.PublishReadyGeneratedHir();
		context.PublishValidatedConstructorHir();
		_validation.NoAlias.Complete(context);
	}

	/// <summary>
	/// Reports whether an extension declaration operates on an open generic type
	/// through its own parameters, registered template metadata, or extended type name.
	/// </summary>
	private bool IsOpenGenericExtension(
		ExtensionDeclarationSyntax extensionDeclaration,
		TypeSymbol? extendedType)
	{
		if (extensionDeclaration.GenericParameters.Count > 0)
			return true;

		if (context.GenericExtensionTemplateUnits.ContainsKey(extensionDeclaration))
			return true;

		if (extendedType is null)
			return false;

		if (context.GenericStructTemplates.ContainsKey(extendedType.Name))
			return true;

		return context.GenericUnionTemplates.ContainsKey(extendedType.Name);
	}

	/// <summary>
	/// Reports whether an extension method is still an unresolved template because
	/// its own generic parameters could not be bound in the current declaration scope.
	/// </summary>
	private bool IsMethodTemplate(FunctionDeclarationSyntax method)
	{
		if (method.GenericParameters.Count == 0)
			return false;

		return method.GenericParameters.Any(parameter => context.ResolveType(parameter) is null);
	}

	/// <summary>
	/// Counts error-severity diagnostics currently recorded in the binding context
	/// so deferred specialization validation can detect newly reported errors.
	/// </summary>
	private int CountErrorDiagnostics()
	{
		return context.Diagnostics.Diagnostics.Count(
			diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
	}

	/// <summary>
	/// Reports whether a converted function target cannot form a safe static
	/// delegate because it is native, external, intrinsic, unsafely tiered, or
	/// carries a receiver parameter.
	/// </summary>
	private static bool IsInvalidStaticDelegateTarget(FunctionSymbol target)
	{
		if (target.IsNativeAbi)
			return true;

		if (target.IsExtern)
			return true;

		if (target.IntrinsicName is not null)
			return true;

		if (target.SafetyTier != SafetyTier.Safe)
			return true;

		return target.Parameters.Any(parameter => parameter.Name == "this");
	}

	/// <summary>
	/// Resolves a global function group with the ordinary delegate conversion
	/// rules. Only context-free internal functions can form safe static thunks.
	/// Native addresses require the existing explicit unsafe executable path.
	/// </summary>
	private StaticInitializerPlan? BindStaticFunctionInitializer(DelegateTypeSymbol delegateType, IdentifierExpressionSyntax group)
	{
		CompilationContext? fileContext = null;
		var hasCurrentContext = false;

		if (context.CurrentUnit is { } unit)
		{
			if (context.FileContexts.TryGetValue(unit, out var currentContext))
			{
				fileContext = currentContext;
				hasCurrentContext = true;
			}
		}

		if (!hasCurrentContext)
		{
			fileContext = context.FileContexts.Values.FirstOrDefault();
		}

		if (delegateType.IsNative)
		{
			if (fileContext is not null)
			{
				var nativeDelegateMessage = "A native delegate global requires executable explicit function-address initialization.";
				context.Diagnostics.Report(
					fileContext,
					group.Span,
					nativeDelegateMessage,
					DiagnosticIds.InvalidFunctionConversion);
			}

			return null;
		}

		CheckFunctionGroupConversion(group, delegateType, new SymbolTable());

		if (!context.Facts.FunctionConversions.TryGetValue(group, out var selected))
			return null;

		if (IsInvalidStaticDelegateTarget(selected))
		{
			if (fileContext is not null)
			{
				var staticDelegateMessage = "A static safe delegate must refer to a context-free safe internal function.";
				context.Diagnostics.Report(
					fileContext,
					group.Span,
					staticDelegateMessage,
					DiagnosticIds.InvalidFunctionConversion);
			}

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

		// <summary>
		// Walks the restricted global-initializer syntax and binds each binary
		// operation through the shared expression validator.
		// </summary>
		void Bind(ExpressionSyntax current)
		{
			if (current is BinaryExpressionSyntax binary)
			{
				Expressions.Check(binary, globalScope);
			}
			else if (current is UnaryExpressionSyntax unary)
			{
				Bind(unary.Operand);
			}
			else if (current is StructInitializationExpressionSyntax structInitializer)
			{
				foreach (var member in structInitializer.Initializers)
				{
					Bind(member.Expression);
				}
			}
		}
	}

	/// <summary>
	/// Delegates block validation to the shared statement validator.
	/// </summary>
	private void CheckBlock(BlockStatementSyntax? block, SymbolTable scope, FunctionDeclarationSyntax currentFunction)
	{
		Statements.CheckBlock(block, scope, currentFunction);
	}

	/// <summary>
	/// Validates one expression through the shared expression semantic service.
	/// </summary>
	private void CheckExpression(ExpressionSyntax expression, SymbolTable scope)
	{
		Expressions.Check(expression, scope);
	}

	/// <summary>
	/// Returns the semantic type of an expression through the shared expression semantic service.
	/// </summary>
	private TypeSymbol? GetExpressionType(ExpressionSyntax expression, SymbolTable scope)
	{
		return Expressions.GetType(expression, scope);
	}

	/// <summary>
	/// Validates one expression that sits in a position with a target type, forwarding it so
	/// context-typed forms can bind against it.
	/// </summary>
	private void CheckExpression(ExpressionSyntax expression, SymbolTable scope, TypeSymbol? expectedType)
	{
		Expressions.Check(expression, scope, expectedType);
	}

	/// <summary>
	/// Returns the semantic type of an expression that sits in a position with a target type.
	/// </summary>
	private TypeSymbol? GetExpressionType(ExpressionSyntax expression, SymbolTable scope, TypeSymbol? expectedType)
	{
		return Expressions.GetType(expression, scope, expectedType);
	}

	/// <summary>
	/// Validates a lambda against an expected delegate type through the shared expression validator.
	/// </summary>
	private void CheckTargetTypedLambda(
		LambdaExpressionSyntax lambda,
		DelegateTypeSymbol delegateType,
		SymbolTable scope)
	{
		Expressions.CheckTargetTypedLambda(lambda, delegateType, scope);
	}

	/// <summary>
	/// Validates a function or bound-method group conversion through the shared expression validator.
	/// </summary>
	private void CheckFunctionGroupConversion(
		ExpressionSyntax expression,
		DelegateTypeSymbol delegateType,
		SymbolTable scope)
	{
		Expressions.CheckFunctionGroupConversion(expression, delegateType, scope);
	}

	/// <summary>
	/// Validates an expression against an expected delegate value type.
	/// </summary>
	private void CheckDelegateValue(
		ExpressionSyntax expression,
		DelegateTypeSymbol delegateType,
		SymbolTable scope)
	{
		Expressions.CheckDelegateValue(expression, delegateType, scope);
	}

	/// <summary>
	/// Returns whether a member access denotes a bound method group rather than data access.
	/// </summary>
	private bool IsMethodGroupReference(MemberAccessExpressionSyntax memberAccess, SymbolTable scope)
	{
		return Expressions.IsMethodGroupReference(memberAccess, scope);
	}

	/// <summary>
	/// Returns the root identifier of a nested member/borrow expression when one exists.
	/// </summary>
	private string? GetBaseIdentifierName(ExpressionSyntax expression)
	{
		return Expressions.GetBaseIdentifierName(expression);
	}

	/// <summary>
	/// Checks that discarding an expression result does not violate must-use semantics.
	/// </summary>
	private void CheckMustUseDiscard(ExpressionSyntax expression, SymbolTable scope)
	{
		Expressions.CheckMustUseDiscard(expression, scope);
	}
}
