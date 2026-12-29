using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Establishes function-level validation state and validates ordinary and extension function bodies.
/// </summary>
/// <remarks>
/// The validator owns function entry/exit state, parameter and receiver scope construction, extension
/// receiver mutability rules, and required-return checks. Statement traversal remains in
/// <see cref="StatementValidator"/> so each function body is traversed only once.
/// </remarks>
internal sealed class FunctionBodyValidator(
	BindingContext context,
	ValidationContext validation,
	StatementValidator statements,
	IntrinsicValidator intrinsics,
	VisibilityValidator visibility,
	Func<ExpressionSyntax, string?> getBaseIdentifierName)
{
	/// <summary>
	/// Validates one ordinary function body and establishes its function-local validation state.
	/// </summary>
	public void ValidateFunctionBody(FunctionDeclarationSyntax func)
	{
		using var bodyReads = context.SemanticQueries.BeginReadCapture();

		// 0. Check for generic parameter visibility leaks (CVL1038) on public functions.
		if (func.Visibility == Visibility.Public)
		{
			var returnType = context.ResolveType(func.ReturnType);
			visibility.CheckGenericVisibilityLeak(func.NameSpan, returnType);

			foreach (var parameter in func.Parameters)
			{
				var parameterType = context.ResolveType(parameter.Type);
				visibility.CheckGenericVisibilityLeak(parameter.Span, parameterType);
			}
		}

		// 1. Guard for bodyless functions: they must have [Intrinsic].
		if (!func.HasBody)
		{
			if (IsCurrentUnitExternalPackageUnit())
				return;

			if (!intrinsics.IsIntrinsicDeclaration(func))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Function '{func.Name}' must declare a body unless decorated with '[Intrinsic]'.";
				context.Diagnostics.Report(
					currentFileContext,
					func.NameSpan,
					message,
					DiagnosticIds.FunctionMustDeclareABodyUnlessDecoratedWithIntrinsic);
			}

			return;
		}

		var baseUnsafeDepth = validation.UnsafeDepth;
		var baseInUnbound = validation.InUnbound;
		var baseCallableBody = validation.CurrentCallableBody;
		validation.UnsafeDepth = IsUnsafeFunction(func) ? 1 : 0;
		validation.InUnbound = func.Modifier == SafetyTier.Unbound;
		var baseEnclosingFunction = validation.EnclosingFunction;
		validation.EnclosingFunction = func;
		validation.CurrentCallableBody = func;
		var errorCountBefore = ErrorCount;
		var localScope = new SymbolTable(context.Globals);

		foreach (var parameter in func.Parameters)
		{
			var parameterType = context.ResolveType(parameter.Type);
			if (parameterType is not null)
			{
				var variableSymbol = new VariableSymbol(parameter.Name, parameterType, isMutable: false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter
				};
				localScope.Declare(variableSymbol);
			}
		}

		// Both admitted and rejected fast-path demands are actual binding observations.
		if (!ScalarBodyBindingQueries.TryBind(
				context,
				func,
				localScope,
				() => statements.CheckBlock(func.Body!, localScope, func),
				out var bindingMode))
		{
			statements.CheckBlock(func.Body!, localScope, func);
		}

		// Guard: Ensure non-void functions end with a return statement.
		CheckRequiredReturn(func, isMethod: false);

		CheckUnsafeBodyEffectiveness(func, errorCountBefore);
		context.RecordBodyBinding(func, bindingMode, ErrorCount > errorCountBefore, bodyReads.Complete());

		validation.UnsafeDepth = baseUnsafeDepth;
		validation.InUnbound = baseInUnbound;
		validation.EnclosingFunction = baseEnclosingFunction;
		validation.CurrentCallableBody = baseCallableBody;
	}

	/// <summary>
	/// Returns whether the current compilation unit belongs to an external package surface.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when a current unit exists and is part of the external package units;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private bool IsCurrentUnitExternalPackageUnit()
	{
		if (context.CurrentUnit is null)
			return false;

		return context.ExternalPackageUnits.Contains(context.CurrentUnit);
	}

	/// <summary>
	/// Returns whether a function body executes under the existing unsafe validation tier.
	/// </summary>
	private static bool IsUnsafeFunction(FunctionDeclarationSyntax func)
	{
		if (func.Modifier == SafetyTier.Unsafe)
			return true;

		if (func.CallingConvention is not null)
			return true;

		return func.Attributes.Any(static attribute =>
			string.Equals(attribute.Name, "UnsafeBody", StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>
	/// Gets the number of error-severity diagnostics currently recorded for the compilation.
	/// </summary>
	private int ErrorCount
	{
		get => context.Diagnostics.Diagnostics.Count(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
	}

	/// <summary>
	/// Emits CVL1001 once a <c>[UnsafeBody]</c> body has been fully validated. The decision consumes
	/// the canonical unsafe-usage registry populated by semantic validation: if any operation that
	/// requires unsafe capability was recorded for this exact callable body, the attribute is
	/// effective. The warning is suppressed for incomplete analysis (new blocking errors) so it never
	/// speculates on a body the compiler could not reliably classify.
	/// </summary>
	private void CheckUnsafeBodyEffectiveness(FunctionDeclarationSyntax decl, int errorCountBefore)
	{
		if (decl.Body is null || !IsUnsafeBodyDeclaration(decl))
			return;

		// Blocking errors introduced while validating this body mean unsafe-effect analysis did
		// not complete; do not emit a misleading no-effect warning.
		if (ErrorCount > errorCountBefore)
			return;

		if (SuppressesCvl1001(decl))
			return;

		if (validation.HasUnsafeUsage(decl))
			return;

		// Syntax-level unsafe operations that do not (yet) have a dedicated semantic validation
		// site remain covered by the shared scanner. It is an implementation aid only and never
		// overrides the semantic registry above.
		if (UnsafeOperationScanner.ContainsUnsafeOperations(decl.Body))
			return;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = "'[UnsafeBody]' attribute has no effect because function contains no unsafe operations.";
		context.Diagnostics.ReportWarning(
			currentFileContext,
			decl.NameSpan,
			message,
			DiagnosticIds.UnsafeBodyNoEffect);
	}

	/// <summary>
	/// Returns whether the declaration carries the <c>[UnsafeBody]</c> attribute.
	/// </summary>
	private static bool IsUnsafeBodyDeclaration(FunctionDeclarationSyntax decl)
	{
		return decl.Attributes.Any(static attribute =>
			NormalizeAttributeName(attribute.Name) == "UnsafeBody");
	}

	/// <summary>
	/// Returns whether the declaration suppresses CVL1001 through <c>[SuppressWarning("CVL1001")]</c>.
	/// </summary>
	private static bool SuppressesCvl1001(FunctionDeclarationSyntax decl)
	{
		return decl.Attributes.Any(IsCvl1001Suppression);
	}

	/// <summary>
	/// Returns whether one attribute suppresses the unsafe-body no-effect warning.
	/// </summary>
	private static bool IsCvl1001Suppression(AttributeSyntax attribute)
	{
		if (NormalizeAttributeName(attribute.Name) != "SuppressWarning")
			return false;

		if (attribute.Arguments.Count == 0)
			return false;

		if (attribute.Arguments[0] is not StringLiteralExpressionSyntax literal)
			return false;

		return string.Equals(literal.Value, DiagnosticIds.UnsafeBodyNoEffect, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Normalizes a possibly namespace-qualified attribute name by dropping any qualifier and the
	/// optional <c>Attribute</c> suffix.
	/// </summary>
	private static string NormalizeAttributeName(string name)
	{
		var simpleName = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
		if (simpleName.EndsWith("Attribute", StringComparison.Ordinal))
			return simpleName[..^"Attribute".Length];

		return simpleName;
	}

	/// <summary>
	/// Applies a complete return-contract result to the current source origin.
	/// Binding of the rest of the body remains revision-local.
	/// </summary>
	private void CheckRequiredReturn(FunctionDeclarationSyntax declaration, bool isMethod)
	{
		if (declaration.ReturnType == "void")
			return;

		var file = context.FileContexts[context.CurrentUnit!];
		var result = BodyReturnQueries.Check(context.SemanticQueries, declaration, file.FilePath, isMethod);

		foreach (var diagnostic in result.Diagnostics)
		{
			context.Diagnostics.Report(file, diagnostic.Span, diagnostic.Message, diagnostic.Id);
		}
	}

	/// <summary>
	/// Returns the existing terminal-return fact without an active snapshot.
	/// </summary>
	public static bool EndsWithReturn(SyntaxNode node)
	{
		return BodyReturnQueries.Evaluate(node);
	}

	/// <summary>
	/// Validates an extension/default/destructor body and its receiver mutability contract.
	/// </summary>
	public void ValidateExtensionBody(string extendedTypeName, FunctionDeclarationSyntax method, bool forceMutableThis = false, TypeSymbol? owner = null)
	{
		using var bodyReads = context.SemanticQueries.BeginReadCapture();

		if (method.IsBuiltin)
			return;

		var extendedType = owner ?? context.FindGeneratedExtensionOwner(method) ?? context.ResolveExtensionBodyOwner(extendedTypeName);
		if (extendedType is not null && extendedType.GetType().Name == "ProtocolTypeSymbol")
		{
			// PROTOCOL DEFAULT BODIES: validated once at declaration against a
			// this-free scope (no receiver object or flat struct fields exist).
			// A default body may only reference globals/functions and its own
			// explicit parameters.
			var baseUnsafeDepthProtocol = validation.UnsafeDepth;
			validation.UnsafeDepth = IsUnsafeFunction(method) ? 1 : 0;
			var baseInUnboundProtocol = validation.InUnbound;
			validation.InUnbound = method.Modifier == SafetyTier.Unbound;
			var baseCallableBodyProtocol = validation.CurrentCallableBody;
			validation.CurrentCallableBody = method;
			var errorCountBeforeProtocol = ErrorCount;
			var protoScope = new SymbolTable(context.Globals);

			foreach (var parameter in method.Parameters)
			{
				var parameterType = context.ResolveType(parameter.Type);
				if (parameterType is not null)
				{
					protoScope.Declare(new VariableSymbol(parameter.Name, parameterType, isMutable: false)
					{
						IsInitialized = true,
						Origin = OriginKind.Parameter
					});
				}
			}

			statements.CheckBlock(method.Body, protoScope, method);
			CheckUnsafeBodyEffectiveness(method, errorCountBeforeProtocol);
			context.RecordBodyBinding(method, BodyBindingMode.Ordinary, ErrorCount > errorCountBeforeProtocol, bodyReads.Complete());
			validation.UnsafeDepth = baseUnsafeDepthProtocol;
			validation.InUnbound = baseInUnboundProtocol;
			validation.CurrentCallableBody = baseCallableBodyProtocol;

			return;
		}

		// EnumTypeSymbol is handled via a reflection-like fallback in case it belongs to another branch.
		if (!IsSupportedExtensionType(extendedType))
			return;

		if (!method.HasBody)
		{
			if (IsCurrentUnitExternalPackageUnit())
				return;

			if (!intrinsics.IsIntrinsicDeclaration(method))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Method '{method.Name}' must declare a body unless decorated with '[Intrinsic]'.";
				context.Diagnostics.Report(
					currentFileContext,
					method.NameSpan,
					message,
					DiagnosticIds.MethodMustDeclareABodyUnlessDecoratedWithIntrinsic);
			}

			return;
		}

		var baseUnsafeDepth = validation.UnsafeDepth;
		validation.UnsafeDepth = IsUnsafeFunction(method) ? 1 : 0;
		var baseInUnbound = validation.InUnbound;
		validation.InUnbound = method.Modifier == SafetyTier.Unbound;
		var baseCallableBody = validation.CurrentCallableBody;
		validation.CurrentCallableBody = method;
		var errorCountBefore = ErrorCount;

		var structType = extendedType as StructTypeSymbol;
		bool isMutating;
		var isCtorOrDtor = method.Name.Contains('~') || method.Name == extendedTypeName || method.Name.EndsWith($".{extendedTypeName}");

		// 1. StrictMutability Enforcement:
		// When [StrictMutability] is present, auto-inference is disabled.
		// Every method (excluding constructors and destructors) must explicitly declare 'ref this' or 'refvar this'.
		if (structType?.IsStrictMutability == true && !isCtorOrDtor)
		{
			if (method.Receiver == ReceiverContract.None)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Method '{method.Name}' must declare 'ref this' or 'refvar this' receiver in [StrictMutability] struct '{extendedTypeName}'.";
				context.Diagnostics.Report(
					currentFileContext,
					method.NameSpan,
					message,
					DiagnosticIds.MethodMustDeclareRefThisOrRefvarThisReceiverInStrictMutabili);
			}
		}

		// 2. Mutability Determination & Verification.
		if (method.Receiver == ReceiverContract.Refvar)
		{
			isMutating = true;
		}
		else if (method.Receiver == ReceiverContract.Ref)
		{
			isMutating = false;

			// Guard: 'ref this' methods are strictly forbidden from mutating fields.
			if (structType is not null && method.Body is { } body && DetectFieldMutation(body, structType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Extension method '{method.Name}' declares read-only 'ref this' receiver but mutates field(s) of '{extendedTypeName}'.";
				context.Diagnostics.Report(
					currentFileContext,
					method.NameSpan,
					message,
					DiagnosticIds.ExtensionMethodDeclaresReadOnlyRefThisReceiverButMutatesFiel);
			}
		}
		else
		{
			// Fallback: Auto-inference runs only when [StrictMutability] is NOT active.
			if (forceMutableThis)
			{
				isMutating = true;
			}
			else
			{
				isMutating = structType is not null && method.Body is { } body && DetectFieldMutation(body, structType);
			}

			// CVL1011 Warning: Notify developer when auto-inference infers mutability.
			if (isMutating && !forceMutableThis && !isCtorOrDtor)
			{
				if (structType?.IsStrictMutability != true)
				{
					// Check if this method symbol suppresses CVL1011.
					var warningBaseMangledName = context.GetMangledName($"{extendedTypeName}.{method.Name}", context.CurrentNamespace);
					var warningLookupThisType = context.GetReferenceType(extendedType!, false);
					var warningLookupParams = new List<TypeSymbol> { warningLookupThisType };

					foreach (var parameter in method.Parameters)
					{
						warningLookupParams.Add(context.ResolveType(parameter.Type)!);
					}

					var warningOverloadedName = context.GetOverloadedMangledName(warningBaseMangledName, warningLookupParams);
					var targetFunctionSymbol = context.Globals.Lookup(warningOverloadedName) as FunctionSymbol;
					if (!IsAutoInferenceWarningSuppressed(targetFunctionSymbol))
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						var message = $"Auto-inference chose mutability for method '{method.Name}'. Explicitly mark 'refvar this' to silence this warning.";
						context.Diagnostics.ReportWarning(
							currentFileContext,
							method.NameSpan,
							message,
							DiagnosticIds.AutoInferMutationWarning);
					}
				}
			}
		}

		// 3. Locate the registered function symbol using the base registration.
		var baseMangledName = context.GetMangledName($"{extendedTypeName}.{method.Name}", context.CurrentNamespace);
		var lookupThisType = context.GetReferenceType(extendedType!, false);
		var lookupParams = new List<TypeSymbol> { lookupThisType };

		foreach (var parameter in method.Parameters)
		{
			lookupParams.Add(context.ResolveType(parameter.Type)!);
		}

		var lookupOverloadedName = context.GetOverloadedMangledName(baseMangledName, lookupParams);
		var funcSymbol = context.FindGeneratedFunctionSymbol(method)
			?? context.FindDeclaredExtensionSymbol(method)
			?? context.Globals.Lookup(lookupOverloadedName) as FunctionSymbol;
		if (funcSymbol is not null)
		{
			// Upgrade the registered symbol's "this" parameter mutability.
			if (funcSymbol.Parameters[0].Type is PointerTypeSymbol thisParamType)
			{
				var upgradedReceiver = context.GetReferenceType(thisParamType.ReferencedType, isMutating);
				funcSymbol.Parameters[0].Type = upgradedReceiver;
				context.RefreshExtensionReceiverSelection(funcSymbol, upgradedReceiver);
			}
		}

		// 4. Populate local scope with fields/variants so they can be written as flat local variables.
		var localScope = new SymbolTable(context.Globals);

		// Declare 'this' explicitly in the local scope.
		var thisPointerType = context.GetReferenceType(extendedType!, isMutating);
		localScope.Declare(new VariableSymbol("this", thisPointerType, isMutable: false) { IsInitialized = true });

		if (extendedType is StructTypeSymbol structure)
		{
			var fields = structure.Fields;

			for (var index = 0; index < fields.Count; index++)
			{
				var field = fields[index];
				localScope.Declare(new VariableSymbol(field.Name, field.Type, isMutable: true)
				{
					IsInitialized = true,
					ReceiverField = (structure.Identity, field.Type.Identity, index)
				});
			}
		}
		else if (extendedType is UnionTypeSymbol union)
		{
			var variants = union.Fields.ToArray();

			for (var index = 0; index < variants.Length; index++)
			{
				var field = variants[index];
				localScope.Declare(new VariableSymbol(field.Name, field.Type, isMutable: true)
				{
					IsInitialized = true,
					ReceiverField = (union.Identity, field.Type.Identity, index)
				});
			}
		}
		else if (extendedType is EnumTypeSymbol enumType)
		{
			// Enum variants are lexically visible without qualification
			// inside an extension body on the enum.
			var variants = enumType.Variants.ToArray();

			for (var index = 0; index < variants.Length; index++)
			{
				localScope.Declare(new VariableSymbol(variants[index].Name, enumType, isMutable: false)
				{
					IsInitialized = true,
					EnumVariant = (enumType.Identity, index)
				});
			}
		}

		var generated = context.FindGeneratedFunctionSymbol(method);

		foreach (var methodParameter in method.Parameters)
		{
			var bound = generated?.Parameters.FirstOrDefault(parameter => parameter.Name == methodParameter.Name);
			var parameterType = bound?.Type ?? context.ResolveType(methodParameter.Type);
			if (parameterType is not null)
			{
				localScope.Declare(new VariableSymbol(methodParameter.Name, parameterType, isMutable: false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter,
					ProtocolProofs = bound?.ProtocolProofs ?? [],
					ProtocolWitnesses = bound?.ProtocolWitnesses ?? []
				});
			}
		}

		statements.CheckBlock(method.Body, localScope, method);

		if (!isCtorOrDtor)
		{
			CheckRequiredReturn(method, isMethod: true);
		}

		CheckUnsafeBodyEffectiveness(method, errorCountBefore);
		context.RecordBodyBinding(method, BodyBindingMode.Ordinary, ErrorCount > errorCountBefore, bodyReads.Complete());

		// Restore original depth context.
		validation.UnsafeDepth = baseUnsafeDepth;
		validation.InUnbound = baseInUnbound;
		validation.CurrentCallableBody = baseCallableBody;
	}

	/// <summary>
	/// Validates an associated (leading-dot) extension body.
	/// </summary>
	/// <remarks>
	/// An associated function has no receiver, so this path differs from
	/// <see cref="ValidateExtensionBody"/> in three ways: there is no <c>this</c> parameter, the
	/// extended type's fields are NOT lifted into scope as flat locals (that implicit instance scope
	/// is exactly what "no receiver" means), and no receiver mutability contract applies — which also
	/// exempts the function from <c>[StrictMutability]</c> and from the auto-inference warning.
	/// </remarks>
	public void ValidateAssociatedFunctionBody(string extendedTypeName, FunctionDeclarationSyntax method)
	{
		using var bodyReads = context.SemanticQueries.BeginReadCapture();

		if (method.IsBuiltin)
			return;

		if (!method.HasBody)
		{
			if (IsCurrentUnitExternalPackageUnit())
				return;

			if (!intrinsics.IsIntrinsicDeclaration(method))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Function '{method.Name}' must declare a body unless decorated with '[Intrinsic]'.";
				context.Diagnostics.Report(
					currentFileContext,
					method.NameSpan,
					message,
					DiagnosticIds.FunctionMustDeclareABodyUnlessDecoratedWithIntrinsic);
			}

			return;
		}

		var baseUnsafeDepth = validation.UnsafeDepth;
		validation.UnsafeDepth = IsUnsafeFunction(method) ? 1 : 0;
		var baseInUnbound = validation.InUnbound;
		validation.InUnbound = method.Modifier == SafetyTier.Unbound;
		var baseCallableBody = validation.CurrentCallableBody;
		validation.CurrentCallableBody = method;
		var errorCountBefore = ErrorCount;

		var localScope = new SymbolTable(context.Globals);
		var generated = context.FindGeneratedFunctionSymbol(method);

		foreach (var methodParameter in method.Parameters)
		{
			var bound = generated?.Parameters.FirstOrDefault(parameter => parameter.Name == methodParameter.Name);
			var parameterType = bound?.Type ?? context.ResolveType(methodParameter.Type);
			if (parameterType is not null)
			{
				localScope.Declare(new VariableSymbol(methodParameter.Name, parameterType, isMutable: false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter,
					ProtocolProofs = bound?.ProtocolProofs ?? [],
					ProtocolWitnesses = bound?.ProtocolWitnesses ?? []
				});
			}
		}

		// An associated function has no receiver, so naming one of the extended type's instance fields
		// is an error rather than a lifted local. Record the field names so the expression validator can
		// report that specific mistake instead of a generic "undefined variable".
		var previousAssociatedFields = validation.AssociatedInstanceFields;
		var extendedType = context.FindGeneratedExtensionOwner(method) ?? context.ResolveType(extendedTypeName);
		validation.AssociatedInstanceFields = AssociatedFieldNames(extendedType);

		statements.CheckBlock(method.Body, localScope, method);

		CheckRequiredReturn(method, isMethod: false);

		CheckUnsafeBodyEffectiveness(method, errorCountBefore);
		context.RecordBodyBinding(method, BodyBindingMode.Ordinary, ErrorCount > errorCountBefore, bodyReads.Complete());

		validation.UnsafeDepth = baseUnsafeDepth;
		validation.InUnbound = baseInUnbound;
		validation.CurrentCallableBody = baseCallableBody;
		validation.AssociatedInstanceFields = previousAssociatedFields;
	}

	/// <summary>
	/// Returns whether an extension owner is a struct, union, or enum supported by extension validation.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the type can own an extension body; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsSupportedExtensionType(TypeSymbol? extendedType)
	{
		if (extendedType is StructTypeSymbol or UnionTypeSymbol)
			return true;

		if (extendedType is null)
			return false;

		return extendedType.GetType().Name == "EnumTypeSymbol";
	}

	/// <summary>
	/// Returns whether the target function symbol suppresses the auto-inference mutability warning.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the symbol suppresses the warning; otherwise <see langword="false"/>.
	/// </returns>
	private static bool IsAutoInferenceWarningSuppressed(FunctionSymbol? targetFunctionSymbol)
	{
		if (targetFunctionSymbol is null)
			return false;

		return targetFunctionSymbol.SuppressedWarnings.Contains(DiagnosticIds.AutoInferMutationWarning);
	}

	/// <summary>
	/// Names of the instance fields an associated body is forbidden to touch implicitly, or null when
	/// the extended type is not an aggregate with fields.
	/// </summary>
	private static IReadOnlySet<string>? AssociatedFieldNames(TypeSymbol? extendedType)
	{
		var names = new HashSet<string>(StringComparer.Ordinal);

		switch (extendedType)
		{
			case StructTypeSymbol structure:
				foreach (var field in structure.Fields)
				{
					names.Add(field.Name);
				}

				break;

			case UnionTypeSymbol union:
				foreach (var field in union.Fields)
				{
					if (!field.IsVoidVariant)
					{
						names.Add(field.Name);
					}
				}

				break;
		}

		if (names.Count == 0)
			return null;

		return names;
	}

	/// <summary>
	/// Returns whether an extension body assigns to a field of the extended struct.
	/// </summary>
	private bool DetectFieldMutation(SyntaxNode node, StructTypeSymbol structType)
	{
		if (node is BinaryExpressionSyntax assignment && assignment.Operator == "=")
		{
			var baseName = getBaseIdentifierName(assignment.Left);
			if (baseName is not null && structType.FindField(baseName) is not null)
			{
				return true;
			}
		}

		foreach (var child in node.GetChildren())
		{
			if (DetectFieldMutation(child, structType))
				return true;
		}

		return false;
	}
}
