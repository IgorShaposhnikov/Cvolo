using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Validates constructor bodies, constructor delegation, and defensive field initialization while
/// reusing the validation pass's existing expression and extension-body traversal.
/// </summary>
/// <remarks>
/// The validator deliberately does not perform an independent AST pass. It is invoked by
/// <see cref="ValidationPass"/> during the existing validation traversal and delegates general
/// expression/body checks back to that traversal so constructor-specific semantics are isolated
/// without changing validation order or behavior.
/// </remarks>
internal sealed class ConstructorValidator(
	BindingContext context,
	OverloadResolver overloads,
	Action<string, FunctionDeclarationSyntax, bool, TypeSymbol?> validateExtensionBody,
	Action<ExpressionSyntax, SymbolTable> validateExpression,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> getExpressionType)
{
	/// <summary>
	/// Validates a constructor as a mutable extension body, then checks constructor delegation or
	/// verifies that every field is definitely assigned by the constructor body.
	/// </summary>
	/// <param name="extendedTypeName">
	/// Semantic name of the struct being constructed.
	/// </param>
	/// <param name="ctor">
	/// Constructor declaration encountered by the validation traversal.
	/// </param>
	public void ValidateBody(string extendedTypeName, ConstructorDeclarationSyntax ctor)
	{
		var extendedType = context.FindGeneratedExtensionOwner(ctor) ?? context.ResolveExtensionBodyOwner(extendedTypeName);
		if (extendedType is not (StructTypeSymbol or UnionTypeSymbol))
			return;

		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
		var wrapper = ctor.ToFunctionDeclaration();

		// Validate the body like any extension method, but "this" is always mutable:
		// a constructor's purpose is to populate fields.
		validateExtensionBody(extendedTypeName, wrapper, true, extendedType);

		// Constructor chaining via ': this(...)': the delegating constructor forwards
		// to a sibling constructor of the same type, which is responsible for
		// initialising all fields. The delegating body should therefore be empty.
		if (ctor.HasConstructorInitializer)
		{
			ValidateInitializer(extendedType, ctor);
			RecordValidatedBody();

			return;
		}

		// Defensive Initialization: every field of 'this' must be populated before
		// the constructor exits, preventing uninitialized-memory bugs. Union
		// constructors initialize one active variant rather than every field.
		if (extendedType is StructTypeSymbol structure)
		{
			var assignedFields = new HashSet<string>();
			CollectFieldAssignments(ctor.Body, assignedFields);

			foreach (var field in structure.Fields)
			{
				if (!assignedFields.Contains(field.Name))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Defensive initialization: constructor '{extendedTypeName}' does not initialize field '{field.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						ctor.NameSpan,
						message,
						DiagnosticIds.DefensiveInitializationConstructorDoesNotInitializeField);
				}
			}
		}

		RecordValidatedBody();

		// <summary>
		// Records the constructor as validated only when its validation introduced no new errors.
		// </summary>
		void RecordValidatedBody()
		{
			var errorCount = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
			if (errorCount == errorsBefore)
			{
				context.RecordValidatedConstructor(ctor);
			}
		}
	}

	/// <summary>
	/// Validates a <c>: this(...)</c> initializer, records its resolved sibling constructor, checks
	/// accessibility and delegation cycles, and warns when the delegating body is non-empty.
	/// </summary>
	private void ValidateInitializer(TypeSymbol extendedType, ConstructorDeclarationSyntax ctor)
	{
		// 1. Build a scope mirroring the delegating constructor's own parameters plus
		//    the mutable 'this' destination storage, then type-check the initializer args.
		var scope = new SymbolTable(context.Globals);
		scope.Declare(new VariableSymbol("this", context.GetReferenceType(extendedType, true), isMutable: true)
		{
			IsInitialized = true,
			Origin = OriginKind.Parameter
		});

		var ctorParamTypes = new List<TypeSymbol>();

		foreach (var parameter in ctor.Parameters)
		{
			var parameterType = context.ResolveType(parameter.Type);
			if (parameterType is null)
				continue;

			ctorParamTypes.Add(parameterType);
			scope.Declare(new VariableSymbol(parameter.Name, parameterType, isMutable: false)
			{
				IsInitialized = true,
				Origin = OriginKind.Parameter
			});
		}

		var argTypes = new List<TypeSymbol>();

		foreach (var argument in ctor.ConstructorArguments!)
		{
			validateExpression(argument, scope);
			argTypes.Add(getExpressionType(argument, scope) ?? TypeSymbol.Int);
		}

		// An open generic constructor has no concrete sibling-constructor signature yet. For example,
		// `Buffer<T, A>(int size) : this(default(A), size)` produces the semantic argument types
		// `(A, int)`, while the constructor table only contains concrete monomorphizations. Binding that
		// initializer now would therefore manufacture CVL4083. The expressions above are still fully
		// validated; target selection, accessibility and cycle checks run again on the substituted
		// monomorphized constructor where A/T are concrete.
		if (HasOpenTypeParameterArgument(argTypes, ctorParamTypes))
		{
			WarnOnNonEmptyDelegatingBody(ctor);

			return;
		}

		// 2. Overload resolution: pick the sibling constructor (same type, by
		//    construction) whose signature best matches the initializer arguments.
		var writtenArgTypes = argTypes
			.Take(ctor.WrittenConstructorArgumentCount)
			.ToList();
		var initializerSpan = ctor.ConstructorInitializerSpan ?? ctor.NameSpan;
		var call = new CallExpressionSyntax(
			initializerSpan,
			ctor.StructName,
			[],
			ctor.ConstructorArguments!,
			initializerSpan,
			ctor.WrittenConstructorArgumentCount);
		var target = ResolveInitializerTarget(extendedType, writtenArgTypes, call, out var ambiguous);
		if (ambiguous)
		{
			var message = $"Constructor initializer for '{extendedType.Name}' is ambiguous between multiple overloads.";
			context.Diagnostics.Report(
				context.FileContexts[context.CurrentUnit!],
				ctor.ConstructorInitializerSpan ?? ctor.NameSpan,
				message,
				DiagnosticIds.AmbiguousFunctionConversion);

			return;
		}

		// 3. The delegating constructor's own registerable name (for the code generator).
		var callerParams = new List<TypeSymbol> { context.GetReferenceType(extendedType, true) };
		callerParams.AddRange(ctorParamTypes);
		var callerName = context.GetOverloadedMangledName(extendedType.Name, callerParams);

		if (target is not null)
		{
			var defaults = CallDefaultQueries.Get(context.SemanticQueries, target, call.WrittenArgumentCount);
			var expressions = defaults
				.Select(argument => argument.CreateExpression(initializerSpan))
				.ToArray();

			foreach (var expression in expressions)
			{
				validateExpression(expression, scope);
			}

			context.PublishConstructorDelegation(
				callerName,
				ctor,
				call,
				target,
				defaults,
				expressions,
				writtenArgTypes);

			// 4. Accessibility: the target must be visible from the delegating constructor.
			if (target.Visibility == Visibility.Private)
			{
				if (target.DeclaringUnit is not null && target.DeclaringUnit != context.CurrentUnit)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Constructor '{ctor.StructName}' is not accessible from the current constructor.";
					context.Diagnostics.Report(
						currentFileContext,
						ctor.ConstructorInitializerSpan ?? ctor.NameSpan,
						message,
						DiagnosticIds.ConstructorIsNotAccessibleFromTheCurrentConstructor);
				}
			}

			// 5. Cycle detection: follow the delegation chain; if it loops back onto
			//    this constructor's chain, report cyclic delegation.
			if (HasDelegationCycle(callerName))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = "Constructor initializer `this(...)` cannot call itself (cyclic delegation).";
				context.Diagnostics.Report(
					currentFileContext,
					ctor.ConstructorInitializerSpan ?? ctor.NameSpan,
					message,
					DiagnosticIds.CyclicConstructorDelegation);

				return;
			}
		}
		else
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var sigString = string.Join(", ", writtenArgTypes.Select(type => type.Name));
			var message = $"No constructor of '{extendedType.Name}' matches initializer argument types ({sigString}).";
			context.Diagnostics.Report(
				currentFileContext,
				ctor.ConstructorInitializerSpan ?? ctor.NameSpan,
				message,
				DiagnosticIds.NoConstructorOfMatchesInitializerArgumentTypes);

			return;
		}

		// 6. Empty-body warning: a delegating constructor's body should defer all logic.
		WarnOnNonEmptyDelegatingBody(ctor);
	}

	/// <summary>
	/// Returns whether either initializer argument types or constructor parameter types contain
	/// an open type parameter that prevents sibling overload binding.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when a type parameter is present; otherwise <see langword="false"/>.
	/// </returns>
	private static bool HasOpenTypeParameterArgument(
		IReadOnlyList<TypeSymbol> argTypes,
		IReadOnlyList<TypeSymbol> ctorParamTypes)
	{
		if (argTypes.Any(ExpressionValidator.ContainsTypeParameter))
			return true;

		return ctorParamTypes.Any(ExpressionValidator.ContainsTypeParameter);
	}

	/// <summary>
	/// Reports the existing style warning for a non-empty delegating constructor body.
	/// </summary>
	private void WarnOnNonEmptyDelegatingBody(ConstructorDeclarationSyntax ctor)
	{
		if (ctor.Body.Statements.Count == 0)
			return;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = "Constructor body is not empty after `this(...)`; consider moving logic to the target constructor.";
		context.Diagnostics.ReportWarning(
			currentFileContext,
			ctor.Body.Span,
			message,
			DiagnosticIds.NonEmptyDelegatingConstructorBody);
	}

	/// <summary>
	/// Follows only already selected delegation edges. A forward edge will be
	/// checked when its constructor publishes its own selection; the last edge
	/// of any cycle necessarily closes that cycle without a speculative type probe.
	/// </summary>
	private bool HasDelegationCycle(string callerName)
	{
		var visiting = new HashSet<string>(StringComparer.Ordinal);
		var current = callerName;

		while (context.GetConstructorDelegationCall(current) is { } call)
		{
			if (!visiting.Add(current))
				return true;

			current = context.Facts.Calls[call].Name;
		}

		return false;
	}

	/// <summary>
	/// Uses the ordinary callable ranking contract for sibling constructors.
	/// </summary>
	private FunctionSymbol? ResolveInitializerTarget(
		TypeSymbol extendedType,
		IReadOnlyList<TypeSymbol> argTypes,
		CallExpressionSyntax call,
		out bool ambiguous)
	{
		ambiguous = false;

		if (!context.Constructors.TryGetValue(extendedType.Name, out var registeredCtors))
			return null;

		var adjustedArguments = new List<TypeSymbol> { context.GetReferenceType(extendedType, true) };
		adjustedArguments.AddRange(argTypes);

		return overloads.SelectBestCandidate(
			registeredCtors,
			adjustedArguments,
			adjustedArguments.Count,
			call,
			out ambiguous);
	}

	/// <summary>
	/// Recursively collects fields assigned by a constructor, accepting both explicit
	/// <c>this.field = ...</c> syntax and the existing flat-field extension scope syntax.
	/// </summary>
	private void CollectFieldAssignments(SyntaxNode node, HashSet<string> assigned)
	{
		if (node is BinaryExpressionSyntax assignment && assignment.Operator == "=")
		{
			if (assignment.Left is MemberAccessExpressionSyntax member && GetBaseIdentifierName(member.Expression) == "this")
			{
				assigned.Add(member.MemberName);
			}
			else
			{
				var baseName = GetBaseIdentifierName(assignment.Left);
				if (baseName is not null && baseName != "this")
				{
					assigned.Add(baseName);
				}
			}
		}

		foreach (var child in node.GetChildren())
		{
			CollectFieldAssignments(child, assigned);
		}
	}

	/// <summary>
	/// Returns the left-most identifier underlying an identifier/member/borrow expression chain.
	/// </summary>
	private static string? GetBaseIdentifierName(ExpressionSyntax expression)
	{
		if (expression is IdentifierExpressionSyntax identifier)
			return identifier.Name;

		if (expression is MemberAccessExpressionSyntax member)
			return GetBaseIdentifierName(member.Expression);

		if (expression is BorrowExpressionSyntax borrow)
			return GetBaseIdentifierName(borrow.Expression);

		return null;
	}
}
