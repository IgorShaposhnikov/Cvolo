using Cvolo.Analysis.Builtins;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Registers extension declarations and their declaration-time contract semantics during Pass 1.
/// </summary>
/// <remarks>
/// This service owns extension methods, constructors, destructors, protocol defaults, generic-extension
/// templates, and explicit nominal interface conformance. Raw type registration and free-function/FFI
/// registration remain separate declaration responsibilities.
/// </remarks>
internal sealed class ExtensionRegistrar(
	BindingContext context,
	FunctionDeclarationRegistrar functions,
	DestructorValidator destructors)
{
	private readonly AttributeValidator _attributes = new(context);

	/// <summary>
	/// Maps declaration visibility to its ordering rank for extension-member narrowing checks.
	/// </summary>
	private static int VisibilityRank(Visibility visibility)
	{
		switch (visibility)
		{
			case Visibility.Public:
				return 2;

			case Visibility.Internal:
				return 1;

			default:
				return 0;
		}
	}

	/// <summary>
	/// Reports an extension-declaration diagnostic with a stable diagnostic identifier in the current unit.
	/// </summary>
	private void ReportDeclarationDiagnostic(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);
	}

	/// <summary>
	/// Reports CVL1031 when an extension member declares wider visibility than its enclosing block.
	/// </summary>
	private void ReportVisibilityExpansionIfWider(
		Visibility? memberVisibility,
		Visibility blockVisibility,
		string elementName,
		TextSpan nameSpan)
	{
		if (context.LegacyVisibility)
			return;

		if (memberVisibility is not { } declaredVisibility)
			return;

		if (VisibilityRank(declaredVisibility) <= VisibilityRank(blockVisibility))
			return;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var message = $"Element '{elementName}' cannot declare a wider visibility modifier than its enclosing extension block visibility level ({blockVisibility}).";
		context.Diagnostics.Report(
			currentFileContext,
			nameSpan,
			message,
			DiagnosticIds.VisibilityExpansionInExtension);
	}

	/// <summary>
	/// Reports whether the extended type is declared as a generic struct or union template.
	/// </summary>
	private bool IsGenericTemplateType(TypeSymbol type)
	{
		if (context.GenericStructTemplates.ContainsKey(type.Name))
			return true;

		return context.GenericUnionTemplates.ContainsKey(type.Name);
	}

	/// <summary>
	/// Registers one extension declaration, including methods, constructors, destructors,
	/// protocol defaults, generic-extension templates, and explicit nominal conformance.
	/// </summary>
	public void Declare(ExtensionDeclarationSyntax extensionDeclaration)
	{
		// Visibility: the extension block itself carries a modifier affecting all members
		// (default 'internal'). A member may only NARROW the block's visibility; any wider
		// member modifier is a CVL1031 error and the member takes the block level instead.
		var blockVisibility = extensionDeclaration.Visibility;
		var extendedType = context.ResolveType(extensionDeclaration.ExtendedTypeName);
		if (extendedType is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown type '{extensionDeclaration.ExtendedTypeName}' inside extension block.";
			context.Diagnostics.Report(
				currentFileContext,
				extensionDeclaration.NameSpan,
				message,
				DiagnosticIds.UnknownTypeInsideExtensionBlock);

			return;
		}

		// Generic struct or union templates defer their members until instantiation.
		if (IsGenericTemplateType(extendedType))
		{
			if (!context.GenericExtensionTemplates.TryGetValue(extendedType.Identity, out var templates))
			{
				templates = [];
				context.GenericExtensionTemplates[extendedType.Identity] = templates;
			}

			foreach (var method in extensionDeclaration.Methods)
			{
				DefaultArgumentBinder.ValidateTrailingRun(method.Parameters, context);
			}

			foreach (var constructor in extensionDeclaration.Constructors)
			{
				DefaultArgumentBinder.ValidateTrailingRun(constructor.Parameters, context);
			}

			// Operators are never generic, so a generic owner block cannot declare any of them
			// (spec §15/§16). Reject explicitly instead of dropping them silently with the block.
			RejectOperators(
				extensionDeclaration,
				operatorDeclaration => $"Operator '{operatorDeclaration.Operator}' cannot be declared in generic extension '{extensionDeclaration.ExtendedTypeName}': operator overloads do not support generic owners.",
				DiagnosticIds.OperatorGenericNotSupported);

			templates.Add(extensionDeclaration);
			context.RegisterGenericExtensionOwner(extensionDeclaration, extendedType);
			context.GenericExtensionTemplateUnits[extensionDeclaration] = context.CurrentUnit!;

			return;
		}

		// PROTOCOL DEFAULTS: an extension block written directly ON a protocol
		// definition provides default implementations. Conforming concrete types
		// inherit them unless they define a matching method of their own. The
		// naked "{Protocol}.{Method}" symbols registered below are never emitted
		// (CodeGenerator skips protocol-typed extension blocks); ValidationPass
		// materializes a substituted copy onto each conforming concrete type.
		if (extendedType is ProtocolTypeSymbol protoExtType)
		{
			if (!context.ProtocolDefaults.TryGetValue(protoExtType.Name, out var defaults))
			{
				defaults = [];
				context.ProtocolDefaults[protoExtType.Name] = defaults;
			}

			// Associated functions are receiverless, so they cannot be protocol defaults; the
			// conformance surface of a protocol is entirely receiver-backed.
			foreach (var method in extensionDeclaration.Methods)
			{
				if (method.IsAssociated)
				{
					var message = $"Associated function '{extensionDeclaration.ExtendedTypeName}.{method.Name}' cannot be declared in an extension block on a protocol.";
					ReportDeclarationDiagnostic(
						method,
						message,
						DiagnosticIds.AssociatedFunctionInProtocolExtension);

					continue;
				}

				defaults.Add((method.Name, method));
				context.RegisterProtocolDefaultOrigin(method, protoExtType.Name, context.CurrentUnit!);
			}
		}

		// RETROACTIVE CONFORMANCE: "extension T : IName" records that the
		// extended concrete type conforms to the named interface and validates
		// that this extension provides every required method with a matching
		// signature. (Generic conformance `extension Pair<T> : IFoo` is deferred.)
		if (extensionDeclaration.ConformsTo is not null)
		{
			RegisterConformance(extensionDeclaration, extendedType);
		}

		// OPERATORS: an operator overload is a receiverless associated callable, so it validates
		// once up front and then enters the registration loop as an ordinary associated function
		// carrying its stable operator token as the source name.
		var operatorFunctions = PrepareOperatorFunctions(extensionDeclaration, extendedType);

		// Keep the original destructor declaration paired with its validation adapter.
		var destructorMethods = extensionDeclaration.Destructors.ToDictionary(declaration => declaration.ToFunctionDeclaration());
		var candidateMethods = extensionDeclaration.Methods
			.Concat(destructorMethods.Keys)
			.Concat(operatorFunctions.Keys);

		foreach (var method in candidateMethods)
		{
			var isDestructor = method.Name.StartsWith('~');
			if (isDestructor && !destructors.ValidateDeclaration(extensionDeclaration.ExtendedTypeName, extendedType, method))
				continue;

			// An associated function has no receiver at all: no synthetic 'this', no receiver
			// contract, and a separate overload table so it never merges with receiver-backed
			// candidates that share the same source name.
			var isAssociated = method.IsAssociated;
			if (isAssociated && method.Receiver != ReceiverContract.None)
			{
				var message = $"Associated function '{extensionDeclaration.ExtendedTypeName}.{method.Name}' cannot declare an instance receiver.";
				ReportDeclarationDiagnostic(
					method,
					message,
					DiagnosticIds.AssociatedFunctionWithReceiver);

				continue;
			}

			// RESERVED: `Invoke` is the compiler-owned synthesized invocation member of every
			// delegate type (including native delegates). A user extension of that name would
			// shadow it, so it is rejected rather than registered.
			if (method.Name == "Invoke" && extendedType is DelegateTypeSymbol)
			{
				var message = $"Extension method 'Invoke' cannot be declared on delegate type '{extensionDeclaration.ExtendedTypeName}': 'Invoke' is the compiler-owned delegate invocation member.";
				ReportDeclarationDiagnostic(
					method,
					message,
					DiagnosticIds.ExtensionInvokeOnDelegateTypeIsReserved);

				continue;
			}

			// Mangled name represents the scoped path, e.g., "MyNamespace.Point.Move"
			var baseMangledName = context.GetMangledName($"{extensionDeclaration.ExtendedTypeName}.{method.Name}", context.CurrentNamespace);

			// A member that declares its own type parameters cannot be registered yet: its parameter and
			// return types may name those parameters, and no concrete mangled signature exists until a call
			// site supplies type arguments. Park it as a template on the owner; the call site instantiates it
			// into the correct overload table (associated or instance) with the arguments already substituted.
			if (method.GenericParameters.Count > 0)
			{
				var templateKey = (extendedType.Identity, baseMangledName);
				if (!context.GenericExtensionMethodTemplates.TryGetValue(templateKey, out var methodTemplates))
				{
					methodTemplates = [];
					context.GenericExtensionMethodTemplates[templateKey] = methodTemplates;
				}

				DefaultArgumentBinder.ValidateTrailingRun(method.Parameters, context);
				context.RegisterFunctionTemplateUnit(method, context.CurrentUnit!);
				methodTemplates.Add(new GenericExtensionMethodTemplate(method, extendedType, baseMangledName)
				{
					DeclaringUnit = context.CurrentUnit
				});

				continue;
			}

			// 1. Inject the implicit first parameter: "this"
			// It starts as a read-only pointer. The ValidationPass will upgrade it to mutable if needed!
			// Associated functions skip this entirely: they are receiverless by construction.
			var methodTier = method.Modifier ?? SafetyTier.Safe;

			if (method.Attributes.Any(attribute => _attributes.NormalizeName(attribute.Name) == "UnsafeBody"))
			{
				methodTier = SafetyTier.Unsafe;
			}

			var parameters = new List<ParameterSymbol>();

			if (!isAssociated)
			{
				parameters.Add(new ParameterSymbol("this", context.GetReferenceType(extendedType, method.Receiver == ReceiverContract.Refvar)));
			}

			DefaultArgumentBinder.ValidateTrailingRun(method.Parameters, context);

			foreach (var param in method.Parameters)
			{
				var paramSymbol = functions.CreateParameter(param, methodTier, allowDefault: true);
				if (paramSymbol is null)
				{
					var message = $"Unknown parameter type '{param.Type}'";
					ReportDeclarationDiagnostic(param, message, DiagnosticIds.UnknownParameterType);

					continue;
				}

				parameters.Add(paramSymbol);
			}

			var returnType = context.ResolveType(method.ReturnType);
			if (returnType is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Unknown return type '{method.ReturnType}'";
				context.Diagnostics.Report(
					currentFileContext,
					method.ReturnTypeSpan,
					message,
					DiagnosticIds.UnknownReturnType);

				return;
			}

			// 2. Register the overloaded, parameter-mangled global signature.
			var overloadedName = context.GetOverloadedMangledName(
				baseMangledName,
				parameters
					.Select(parameter => parameter.Type)
					.ToList());

			var memberVisibility = method.SyntacticVisibility ?? blockVisibility;
			ReportVisibilityExpansionIfWider(method.SyntacticVisibility, blockVisibility, method.Name, method.NameSpan);

			var newSymbol = new FunctionSymbol(overloadedName, returnType, parameters)
			{
				SafetyTier = methodTier,
				Visibility = memberVisibility,
				DeclaringUnit = context.CurrentUnit,
				CallableKind = isAssociated ? CallableKind.Associated : CallableKind.InstanceExtension,
				IsBuiltin = method.IsBuiltin,
				BuiltinId = context.BuiltinBindings.TryGetValue(method, out var builtinId) ? builtinId : BuiltinId.Unknown
			};
			var methodSuppressedWarnings = new List<string>();
			_attributes.ApplyFunctionAttributes(
				_attributes.Verify(method.Attributes, isDestructor ? "Destructor" : "Method", methodSuppressedWarnings, methodTier),
				newSymbol,
				methodSuppressedWarnings,
				method.Attributes);
			// CVL1001 is emitted by the validation pass after the body's unsafe usages are known.

			// COLLISION RULE: an extension may not re-declare a method the type already
			// has with a matching signature (another extension block, the proto-default
			// registry's naked symbols, or a conformer-declared override). First wins.
			// Instance and associated overload sets are disjoint by construction, so the
			// same source name may legitimately exist once in each form.
			if (context.Globals.Lookup(overloadedName) is { } existingMethod)
			{
				var message = $"Duplicate symbol '{method.Name}' on type '{extensionDeclaration.ExtendedTypeName}' in extension blocks.";
				var conflict = context.DescribeProducerConflict(existingMethod.DeclaringUnit, context.CurrentUnit);
				if (conflict is not null)
				{
					message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
				}

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(
					currentFileContext,
					method.NameSpan,
					message,
					DiagnosticIds.DuplicateSymbolOnTypeInExtensionBlocks);

				continue;
			}

			context.Globals.Declare(newSymbol);

			if (extensionDeclaration.Methods.Contains(method))
			{
				context.RegisterDeclaredExtensionSymbol(method, newSymbol);
			}
			else if (operatorFunctions.TryGetValue(method, out var declaredOperator))
			{
				context.RegisterDeclaredOperator(declaredOperator, newSymbol);
			}

			var overloadTable = isAssociated ? context.AssociatedFunctions : context.OverloadedFunctions;
			if (!overloadTable.TryGetValue(baseMangledName, out var candidates))
			{
				candidates = [];
				overloadTable[baseMangledName] = candidates;
			}

			candidates.Add(newSymbol);

			context.SymbolUnits[overloadedName] = context.CurrentUnit!;

			if (isDestructor)
			{
				destructors.Register(extendedType, newSymbol);

				if (destructorMethods.TryGetValue(method, out var declaration))
				{
					context.RegisterDeclaredDestructor(declaration, newSymbol);
				}
			}
		}

		foreach (var constructorDeclaration in extensionDeclaration.Constructors)
		{
			if (constructorDeclaration.StructName != extensionDeclaration.ExtendedTypeName)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Constructor name '{constructorDeclaration.StructName}' must match the extended type '{extensionDeclaration.ExtendedTypeName}'.";
				context.Diagnostics.Report(
					currentFileContext,
					constructorDeclaration.NameSpan,
					message,
					DiagnosticIds.ConstructorNameMustMatchTheExtendedType);

				continue;
			}

			if (extendedType is not StructTypeSymbol constructorStructType)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Cannot define a constructor for non-struct type '{extensionDeclaration.ExtendedTypeName}'.";
				context.Diagnostics.Report(
					currentFileContext,
					constructorDeclaration.NameSpan,
					message,
					DiagnosticIds.CannotDefineAConstructorForNonStructType);

				continue;
			}

			// Mangled base name is just the struct name: bare calls 'T(args)' resolve like free functions.
			var constructorBaseMangledName = context.GetMangledName(extensionDeclaration.ExtendedTypeName, context.CurrentNamespace);

			// 1. Inject the implicit first parameter 'this' (the destination storage).
			var thisParameterType = context.GetReferenceType(constructorStructType, true);
			var constructorParameters = new List<ParameterSymbol> { new ParameterSymbol("this", thisParameterType) };

			DefaultArgumentBinder.ValidateTrailingRun(constructorDeclaration.Parameters, context);
			var hasBadParameter = false;

			foreach (var param in constructorDeclaration.Parameters)
			{
				var paramSymbol = functions.CreateParameter(param, allowDefault: true);
				if (paramSymbol is null)
				{
					var message = $"Unknown parameter type '{param.Type}'";
					ReportDeclarationDiagnostic(param, message, DiagnosticIds.UnknownParameterType);
					hasBadParameter = true;

					continue;
				}

				constructorParameters.Add(paramSymbol);
			}

			if (hasBadParameter)
				continue;

			// 2. Register under the struct's name so 'T(...)' call sites resolve via existing overload machinery.
			var constructorOverloadedName = context.GetOverloadedMangledName(
				constructorBaseMangledName,
				constructorParameters
					.Select(parameter => parameter.Type)
					.ToList());
			var constructorVisibility = constructorDeclaration.SyntacticVisibility ?? blockVisibility;
			ReportVisibilityExpansionIfWider(
				constructorDeclaration.SyntacticVisibility,
				blockVisibility,
				constructorDeclaration.StructName,
				constructorDeclaration.NameSpan);

			var constructorSymbol = new FunctionSymbol(constructorOverloadedName, constructorStructType, constructorParameters)
			{
				Visibility = constructorVisibility,
				DeclaringUnit = context.CurrentUnit
			};
			var constructorSuppressedWarnings = new List<string>();
			_attributes.ApplyFunctionAttributes(
				_attributes.Verify(constructorDeclaration.Attributes, "Constructor", constructorSuppressedWarnings),
				constructorSymbol,
				constructorSuppressedWarnings);
			// CVL1001 is emitted by the validation pass after the body's unsafe usages are known.

			// COLLISION RULE: duplicate constructor signatures on the same type.
			if (context.Globals.Lookup(constructorOverloadedName) is { } existingConstructor)
			{
				var message = $"Duplicate constructor signature for type '{extensionDeclaration.ExtendedTypeName}'.";
				var conflict = context.DescribeProducerConflict(existingConstructor.DeclaringUnit, context.CurrentUnit);
				if (conflict is not null)
				{
					message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
				}

				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(
					currentFileContext,
					constructorDeclaration.NameSpan,
					message,
					DiagnosticIds.DuplicateConstructorSignatureForType);

				continue;
			}

			context.Globals.Declare(constructorSymbol);

			if (!context.OverloadedFunctions.TryGetValue(constructorBaseMangledName, out var constructorCandidates))
			{
				constructorCandidates = [];
				context.OverloadedFunctions[constructorBaseMangledName] = constructorCandidates;
			}

			constructorCandidates.Add(constructorSymbol);

			if (context.CurrentUnit is not null)
			{
				context.SymbolUnits[constructorOverloadedName] = context.CurrentUnit;
			}

			if (!context.Constructors.TryGetValue(extensionDeclaration.ExtendedTypeName, out var registeredConstructors))
			{
				registeredConstructors = [];
				context.Constructors[extensionDeclaration.ExtendedTypeName] = registeredConstructors;
			}

			registeredConstructors.Add(constructorSymbol);
			context.RegisterDeclaredConstructor(constructorDeclaration, constructorSymbol);
		}
	}

	/// <summary>
	/// Validates the operator overloads declared by an extension block and converts the accepted
	/// ones into the associated function declarations consumed by the registration loop.
	/// Rejected operators are reported here and dropped, so the loop itself stays unaware of the
	/// operator rule set.
	/// </summary>
	private Dictionary<FunctionDeclarationSyntax, OperatorDeclarationSyntax> PrepareOperatorFunctions(ExtensionDeclarationSyntax extensionDeclaration, TypeSymbol extendedType)
	{
		var prepared = new Dictionary<FunctionDeclarationSyntax, OperatorDeclarationSyntax>(extensionDeclaration.Operators.Count, ReferenceEqualityComparer.Instance);

		if (extensionDeclaration.Operators.Count == 0)
			return prepared;

		// A protocol member describes receiver-backed behavior, and an operator is receiverless.
		if (extendedType is ProtocolTypeSymbol)
		{
			RejectOperators(
				extensionDeclaration,
				operatorDeclaration => $"Operator '{operatorDeclaration.Operator}' cannot be declared in an extension block on protocol '{extensionDeclaration.ExtendedTypeName}'.",
				DiagnosticIds.AssociatedFunctionInProtocolExtension);

			return prepared;
		}

		// OWNERSHIP (spec §16): operators are not a globally open extension point, so only the
		// package or project that declares the owner type may define its operators.
		if (IsForeignOperatorOwner(extendedType.Name, context.CurrentUnit))
		{
			RejectOperators(
				extensionDeclaration,
				operatorDeclaration => $"Operator '{operatorDeclaration.Operator}' for '{extensionDeclaration.ExtendedTypeName}' must be declared in the same package or project that declares the type.",
				DiagnosticIds.OperatorForeignOwner);

			return prepared;
		}

		foreach (var operatorDeclaration in extensionDeclaration.Operators)
		{
			// Shapes the parser cannot represent (e.g. a receiver parameter) are already reported.
			if (operatorDeclaration.HasSyntaxError)
				continue;

			// 1. ARITY: the parameter count decides the operator's position, so a wrong count is
			//    the more fundamental error and is reported before the position-specific lookup.
			if (operatorDeclaration.Parameters.Count is 0 or > 2)
			{
				var message = $"Operator '{operatorDeclaration.Operator}' must declare one operand (unary) or two operands (binary), but declares {operatorDeclaration.Parameters.Count}.";
				ReportDeclarationDiagnostic(
					operatorDeclaration,
					message,
					DiagnosticIds.OperatorArityMismatch);

				continue;
			}

			// 2. POSITION: the spelling must be overloadable in the position its arity implies.
			//    Comparison and shift operators are binary-only, '!' and '~' are unary-only, and
			//    assignment is never overloadable. The parser derived its token with the same
			//    (spelling, position) pair, so an accepted operator already carries this token.
			if (OperatorTokens.TryGetToken(operatorDeclaration.Operator, operatorDeclaration.IsUnary) is null)
			{
				var isAssignment = operatorDeclaration.Operator == "=";
				var message = isAssignment
					? $"Assignment operator '{operatorDeclaration.Operator}' cannot be overloaded: assignment is compiler-owned and participates in initialization, copy/move semantics, lifetime, destruction, mutability, references and borrow analysis."
					: $"Operator '{operatorDeclaration.Operator}' cannot be declared with {(operatorDeclaration.IsUnary ? "one operand" : "two operands")}.";
				ReportDeclarationDiagnostic(
					operatorDeclaration,
					message,
					isAssignment ? DiagnosticIds.OperatorAssignmentNotOverloadable : DiagnosticIds.OperatorArityMismatch);

				continue;
			}

			// 3. COHERENCE (spec §16): the owner must be one of the operand types, otherwise the
			//    overload would answer for operands that have nothing to do with it. Operands that
			//    do not resolve are ignored here; the registration loop reports them as unknown.
			var operandTypes = operatorDeclaration.Parameters
				.Select(parameter => context.ResolveType(parameter.Type))
				.ToList();
			var hasResolvedOperand = operandTypes.Any(static type => type is not null);
			if (hasResolvedOperand && !operandTypes.Any(type => type?.Name == extendedType.Name))
			{
				var message = $"Operator '{operatorDeclaration.Operator}' may only be declared in an extension whose owner type is one of its operand types: '{extensionDeclaration.ExtendedTypeName}' is not an operand of operator '{operatorDeclaration.Operator}'.";
				ReportDeclarationDiagnostic(
					operatorDeclaration,
					message,
					DiagnosticIds.OperatorOwnerNotOperand);

				continue;
			}

			prepared.Add(operatorDeclaration.ToFunctionDeclaration(), operatorDeclaration);
		}

		return prepared;
	}

	/// <summary>
	/// Decides whether an operator's owner type belongs to a different ownership scope than the
	/// extension that declares it. Ownership is per package or project, not per file: the source
	/// files of one project share a scope, and a package owns both its API stub and its template
	/// source, so an operator declared in either one still belongs to the package that owns the
	/// type. A type with no recorded declaring unit (a builtin, a protocol) has no foreign owner.
	/// </summary>
	private bool IsForeignOperatorOwner(string ownerName, CompilationUnitSyntax? declaringUnit)
	{
		if (!context.SymbolUnits.TryGetValue(ownerName, out var ownerUnit))
			return false;

		if (ownerUnit == declaringUnit)
			return false;

		var declaringIsPackaged = context.TryGetUnitPackageId(declaringUnit, out var declaringPackage);
		var ownerIsPackaged = context.TryGetUnitPackageId(ownerUnit, out var ownerPackage);

		// Both units are plain project source: one project owns both, however many files they span.
		if (!declaringIsPackaged && !ownerIsPackaged)
			return false;

		// One unit is packaged and the other is not, or the two packages differ.
		if (!declaringIsPackaged)
			return true;

		if (!ownerIsPackaged)
			return true;

		return !string.Equals(declaringPackage, ownerPackage, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Reports one diagnostic per operator of an extension block and discards all of them.
	/// </summary>
	private void RejectOperators(ExtensionDeclarationSyntax extensionDeclaration, Func<OperatorDeclarationSyntax, string> message, string diagnosticId)
	{
		if (extensionDeclaration.Operators.Count == 0)
			return;

		foreach (var operatorDeclaration in extensionDeclaration.Operators)
		{
			ReportDeclarationDiagnostic(operatorDeclaration, message(operatorDeclaration), diagnosticId);
		}
	}

	/// <summary>
	/// Records and validates nominal interface conformance declared by an extension block.
	/// </summary>
	private void RegisterConformance(ExtensionDeclarationSyntax extensionDeclaration, TypeSymbol extendedType)
	{
		// The extension, not the receiver's type declaration, owns these names.
		var extensionUnit = context.CurrentUnit;
		var interfaceType = context.ResolveType(extensionDeclaration.ConformsTo!);
		if (interfaceType is not InterfaceTypeSymbol interfaceSymbol)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];

			// The conformance clause names the capability, not the whole block, so the diagnostic
			// points at ConformsToSpan. A name that is not an interface gets an explanation of what
			// the clause actually accepts instead of a bare "unknown".
			switch (interfaceType)
			{
				case ProtocolTypeSymbol:
					var protocolMessage = $"Extension block cannot implement protocol '{extensionDeclaration.ConformsTo}': protocols are satisfied structurally, so only an interface can be named in a conformance declaration.";
					context.Diagnostics.Report(
						currentFileContext,
						extensionDeclaration.ConformsToSpan,
						protocolMessage,
						DiagnosticIds.ConformanceTargetNotInterface);

					break;

				case null:
					var unknownMessage = $"Unknown interface '{extensionDeclaration.ConformsTo}' in conformance declaration. Only an interface can be named here.";
					context.Diagnostics.Report(
						currentFileContext,
						extensionDeclaration.ConformsToSpan,
						unknownMessage,
						DiagnosticIds.ConformanceUnknownInterface);

					break;

				default:
					var targetMessage = $"'{extensionDeclaration.ConformsTo}' is not an interface; only an interface can be named in a conformance declaration.";
					context.Diagnostics.Report(
						currentFileContext,
						extensionDeclaration.ConformsToSpan,
						targetMessage,
						DiagnosticIds.ConformanceTargetNotInterface);

					break;
			}

			return;
		}

		// An open specialization belongs to a generic owner; it is materialized for each
		// concrete owner by BindingContext.MonomorphizeExtensionsForType instead.
		if (interfaceSymbol.Declaration?.GenericParameters.Count > 0 && !interfaceSymbol.IsClosed)
			return;

		// Members are validated before any evidence is published; the requires-clause is
		// resolved later so forward-declared conformances are order-independent.
		context.QueueInterfaceConformance(extendedType, interfaceSymbol, extensionDeclaration, extensionUnit, null);
	}
}
