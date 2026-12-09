using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Resolution;

/// <summary>
/// Resolves and materializes explicit generic functions and static interface/protocol dispatch specializations.
/// </summary>
/// <remarks>
/// This service owns monomorphization mechanics and AST type-token substitution. It deliberately does not
/// perform an independent AST pass: newly materialized bodies are handed back to the active validation traversal
/// through the supplied block-validation callback. Nominal and structural conformance remain delegated to the
/// dedicated contract services.
/// </remarks>
/// <remarks>
/// Creates a monomorphization service over the active binding context and shared contract services.
/// </remarks>
internal sealed class GenericFunctionInstantiator(
	BindingContext context,
	InterfaceConformance interfaces,
	ProtocolConformance protocols,
	ProtocolDefaultMaterializer protocolDefaults,
	Action<BlockStatementSyntax?, SymbolTable, FunctionDeclarationSyntax> validateBlock)
{

	/// <summary>
	/// Resolves an explicit generic function template name through the current namespace, active
	/// using directives, and finally the already-qualified template registry.
	/// </summary>
	public string? ResolveFunctionTemplateName(string name, SymbolTable scope)
	{
		return context.ResolveCallableTemplate(name, BindingContext.CallableTemplateKind.Generic);
	}

	/// <summary>
	/// Materializes and validates one explicit generic function specialization for concrete type arguments.
	/// </summary>
	public FunctionSymbol? InstantiateGenericFunction(FunctionDeclarationSyntax templateDecl, List<TypeSymbol> typeArgs, string templateMangledName)
	{
		var candidate = PrepareGenericFunction(templateDecl, typeArgs, templateMangledName);
		if (candidate.Failure is { } failure)
		{
			context.ReportConstraintFailure(failure, candidate.Unit, templateDecl.Span);
			return null;
		}

		context.Diagnostics.AddDiagnostics(candidate.Diagnostics);
		return CommitGenericFunction(candidate);
	}

	/// <summary>
	/// An effective callable retains the concrete signature, bound defaults, selected evidence
	/// and the defining declaration. Preparing it never registers its function or validates its body.
	/// </summary>
	internal sealed record GenericCandidate(
		FunctionDeclarationSyntax Declaration,
		CompilationUnitSyntax Unit,
		TypeIdentity Key,
		FunctionSymbol? Symbol,
		IReadOnlyList<ParameterSyntax> Parameters,
		Dictionary<string, TypeSymbol> Substitution,
		IReadOnlyList<BindingContext.GenericConstraintEvaluation> Constraints,
		BindingContext.GenericConstraintEvaluation? Failure,
		IReadOnlyList<Diagnostic> Diagnostics,
		bool Cached);

	internal GenericCandidate PrepareGenericFunction(FunctionDeclarationSyntax declaration, IReadOnlyList<TypeSymbol> typeArgs, string templateName)
	{
		var unit = context.RequireFunctionTemplateUnit(declaration);
		var substitution = context.CreateGenericSubstitution(declaration, declaration.GenericParameters, typeArgs);
		var arguments = substitution.GetLexicalArguments();
		var initialKey = context.GetFunctionSpecializationKey(declaration, typeArgs);
		var baseName = context.NormalizeGenericName(MonomorphizationIdentity.For(templateName, typeArgs.Select(type => type.Name)).CanonicalKey);
		var diagnosticStart = context.Diagnostics.Diagnostics.Count;
		var constraints = context.ProbeGenericConstraints(declaration.GenericParameters, declaration.GenericParameterConstraints, typeArgs, arguments, substitution, unit);
		var failure = constraints.Where(result => !result.Passed).Select(result => (BindingContext.GenericConstraintEvaluation?)result).FirstOrDefault();
		var evidence = constraints.Select(result => result.ProtocolEvidence).OfType<ProtocolConformanceEvidence>().ToArray();
		var key = failure is null ? context.GetFunctionSpecializationKey(declaration, typeArgs, evidence) : initialKey;
		var name = context.GetEvidenceSpecializationName(baseName, failure is null ? evidence : []);
		var parameters = new List<ParameterSyntax>();
		FunctionSymbol? symbol = null;
		var cached = false;

		if (failure is null)
		{
			if (context.TryGetFunctionSpecialization(key, name, declaration, out var existing))
			{
				symbol = existing;
				cached = true;
			}
			else if (ResolveRequiredSignatureType(declaration.ReturnType, substitution, unit, declaration.NameSpan) is { } returnType)
			{
				var symbols = new List<ParameterSymbol>();
				foreach (var parameter in declaration.Parameters)
				{
					var type = ResolveRequiredSignatureType(parameter.Type, substitution, unit, parameter.Span);
					if (type is null)
						break;

					var bound = SubstituteParameter(parameter, type, arguments, unit, legacyDispatch: false);
					symbols.Add(bound.Symbol);
					parameters.Add(bound.Syntax);
				}

				if (symbols.Count == declaration.Parameters.Count)
				{
					symbol = new FunctionSymbol(name, returnType, symbols)
					{
						Visibility = declaration.Visibility,
						SafetyTier = declaration.Modifier ?? SafetyTier.Safe,
						DeclaringUnit = unit
					};
				}
			}
		}

		var diagnostics = context.Diagnostics.TakeSince(diagnosticStart);
		if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
			symbol = null;

		return new GenericCandidate(declaration, unit, key, symbol, parameters.AsReadOnly(), arguments, constraints, failure, diagnostics, cached);
	}

	/// <summary>
	/// Commits precisely the signature that participated in ranking, then demands its body.
	/// </summary>
	internal FunctionSymbol? CommitGenericFunction(GenericCandidate candidate)
	{
		if (candidate.Symbol is not { } instSymbol)
			return null;

		if (candidate.Cached)
			return instSymbol;

		var key = candidate.Key;
		var templateDecl = candidate.Declaration;
		var templateUnit = candidate.Unit;
		var instName = instSymbol.Name;
		var parameters = instSymbol.Parameters;
		var instParameters = candidate.Parameters;
		var returnType = instSymbol.ReturnType;
		var substitutionMap = candidate.Substitution;
		var errorsBefore = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
		// A default's selected concrete implementation is materialized only at commitment.
		var parameterWitnesses = new Dictionary<string, IReadOnlyList<(string Member, FunctionSymbol Implementation)>>();
		foreach (var parameter in templateDecl.Parameters)
		{
			var parameterType = parameter.Type;
			if (parameterType.StartsWith("refvar ", StringComparison.Ordinal))
				parameterType = parameterType[7..];
			else if (parameterType.StartsWith("ref ", StringComparison.Ordinal))
				parameterType = parameterType[4..];

			if (!substitutionMap.TryGetValue(parameterType, out var subject))
				continue;

			var members = new List<(string Member, FunctionSymbol Implementation)>();
			foreach (var constraint in candidate.Constraints.Where(result => result.ParamName == parameterType))
			{
				if (constraint.ProtocolEvidence is not { } proof)
					continue;

				foreach (var witness in proof.Members)
				{
					var implementation = protocolDefaults.MaterializeWitness(subject, witness);
					if (implementation is null)
					{
						context.Diagnostics.Report(context.FileContexts[templateUnit], parameter.Span,
							$"Cannot resolve the selected implementation of '{witness.Requirement.Name}'.", DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);
						return null;
					}

					members.Add((witness.Requirement.Name, implementation));
				}
			}

			parameterWitnesses.Add(parameter.Name, members.AsReadOnly());
		}

		context.RegisterFunctionSpecialization(key, instSymbol);
		// Provisional registration. Promoted to Ready/Rejected after body validation.
		context.SetMonomorphizationState(instSymbol, MonomorphizationState.Pending);

		var instBody = new GenericSyntaxSpecializer(substitutionMap).RewriteBlock(templateDecl.Body);
		var instDecl = new FunctionDeclarationSyntax(templateDecl.Span, returnType.Name, instName, [], instParameters, instBody, modifier: templateDecl.Modifier, visibility: templateDecl.Visibility, bindingKind: templateDecl.BindingKind);

		context.RegisterGeneratedFunction(instDecl, instSymbol);

		// Map the monomorphized instance to the template's original file unit
		context.SymbolUnits[instName] = templateUnit;

		// Bind the newly generated function body under the template's original unit so its
		// namespace imports are visible even when instantiation is triggered from another file.
		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		if (context.SymbolUnits.TryGetValue(instName, out var instUnit))
		{
			context.CurrentUnit = instUnit;
			context.CurrentNamespace = instUnit.NamespaceDeclaration?.Name;
		}

		try
		{
			// The body may demand further specializations. Bound that demand (§4.5) so an
			// expanding identity chain stops with a diagnostic instead of a stack overflow.
			if (!context.TryEnterGenericBodyInstantiation(instName, templateDecl.Span))
			{
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Rejected);
				return instSymbol;
			}

			try
			{
				var localScope = new SymbolTable(context.Globals);
				foreach (var p in parameters)
				{
					localScope.Declare(new VariableSymbol(p.Name, p.Type, p.Type is PointerTypeSymbol { IsMutable: true })
					{
						IsInitialized = true,
						Origin = OriginKind.Parameter,
						ProtocolWitnesses = parameterWitnesses.GetValueOrDefault(p.Name) ?? []
					});
				}

				validateBlock(instBody, localScope, instDecl);
				// Complete the transaction. A body whose substituted default sites (or
				// any other rule) produced new errors is rejected; otherwise the specialization is Ready
				// and may be emitted.
				var state = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error) > errorsBefore
					? MonomorphizationState.Rejected
					: MonomorphizationState.Ready;
				context.SetMonomorphizationState(instSymbol, state);
			}
			finally
			{
				context.ExitGenericBodyInstantiation();
			}
		}
		finally
		{
			if (context.GetMonomorphizationState(instSymbol) == MonomorphizationState.Pending)
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Rejected);
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}

		return instSymbol;
	}

	// ---------------------------------------------------------------------------
	// Generic extension members.
	// A member that declares its own type parameters is parked as a template at declaration time
	// because its signature may not resolve yet. A call site resolves the owner type, substitutes
	// the supplied type arguments, and registers one concrete candidate in the owner's associated
	// or instance overload table. Overload validation and code generation then see an ordinary
	// symbol, so generic associated functions use exactly the same machinery as generic free
	// functions: nothing here knows about receivers, except that an instance form keeps its
	// synthetic 'this' at parameter index 0 and an associated form has none.
	// ---------------------------------------------------------------------------

	/// <summary>
	/// Materializes one concrete candidate for a generic extension member template and registers it in
	/// the owner's associated or instance overload table so the call being validated resolves against
	/// a real signature. Returns null when the substituted signature does not resolve, in which case
	/// the caller keeps its own "no matching candidate" reporting.
	/// </summary>
	public FunctionSymbol? InstantiateGenericExtensionMethod(GenericExtensionMethodTemplate template, IReadOnlyList<TypeSymbol> typeArgs)
	{
		var method = template.Method;
		if (typeArgs.Count != method.GenericParameters.Count)
			return null;

		// The declaration identifies the member and its receiver form. The concrete owner
		// is part of the semantic key even for receiverless members; linkage spelling is
		// retained separately for the existing overload and emission consumers.
		var key = context.GetFunctionSpecializationKey(method, [template.OwnerType, .. typeArgs]);
		var instName = context.NormalizeGenericName(MonomorphizationIdentity.For(template.BaseMangledName, typeArgs.Select(t => t.Name)).CanonicalKey);
		if (context.TryGetFunctionSpecialization(key, instName, method, out var existing))
			return existing;

		var declaringUnit = template.DeclaringUnit ?? context.RequireFunctionTemplateUnit(method);
		var isAssociated = method.IsAssociated;
		var overloadTable = isAssociated ? context.AssociatedFunctions : context.OverloadedFunctions;

		var methodSubstitution = context.CreateGenericSubstitution(method, method.GenericParameters, typeArgs);
		var substitution = template.OwnerSubstitution?.WithInner(methodSubstitution) ?? methodSubstitution;
		var substitutionMap = substitution.GetLexicalArguments();
		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		var errorsBefore = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
		try
		{
			context.CurrentUnit = declaringUnit;
			context.CurrentNamespace = declaringUnit.NamespaceDeclaration?.Name;
			context.ValidateGenericConstraints(method.GenericParameters, method.GenericParameterConstraints, typeArgs, substitutionMap, method.Span, substitution);
		}
		finally
		{
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}

		if (context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error) > errorsBefore)
			return null;

		var returnType = ResolveRequiredSignatureType(method.ReturnType, substitution, declaringUnit, method.NameSpan);
		if (returnType is null)
			return null;

		// The receiver is part of the signature shape, not of the substitution map: the owner is
		// already concrete, and an associated function must not acquire one.
		var parameters = new List<ParameterSymbol>();
		var instParameters = new List<ParameterSyntax>();

		if (!isAssociated)
			parameters.Add(new ParameterSymbol("this", new PointerTypeSymbol(template.OwnerType, isMutable: false)));

		for (var index = 0; index < method.Parameters.Count; index++)
		{
			var param = method.Parameters[index];
			var paramType = ResolveRequiredSignatureType(param.Type, substitution, declaringUnit, param.Span);
			if (paramType is null)
				return null;

			var substituted = SubstituteParameter(param, paramType, substitutionMap, declaringUnit, legacyDispatch: false);
			parameters.Add(substituted.Symbol);
			instParameters.Add(substituted.Syntax);
		}

		var instSymbol = new FunctionSymbol(instName, returnType, parameters)
		{
			Visibility = method.Visibility,
			SafetyTier = method.Modifier ?? SafetyTier.Safe,
			DeclaringUnit = declaringUnit,
			CallableKind = isAssociated ? CallableKind.Associated : CallableKind.InstanceExtension
		};

		if (method.Attributes.Any(a => a.Name.Contains("UnsafeBody", StringComparison.Ordinal)))
		{
			instSymbol.IsUnsafeBody = true;
			instSymbol.SafetyTier = SafetyTier.Unsafe;
		}

		if (method.Attributes.Any(a => a.Name.Contains("MustUse", StringComparison.Ordinal)))
			instSymbol.IsMustUse = true;

		context.RegisterFunctionSpecialization(key, instSymbol);
		// Extension bodies are validated later (ValidationPass drains
		// MonomorphizedExtensionDecls); mark the specialization Pending until that completes.
		context.SetMonomorphizationState(instSymbol, MonomorphizationState.Pending);
		context.Globals.Declare(instSymbol);
		context.SymbolUnits[instName] = declaringUnit;

		if (!overloadTable.TryGetValue(template.BaseMangledName, out var candidates))
		{
			candidates = [];
			overloadTable[template.BaseMangledName] = candidates;
		}

		candidates.Add(instSymbol);

		// The body and node are registered as a monomorphized extension member so that validation,
		// prototype declaration, and body emission all pick the candidate up through the existing
		// generic-owner path (which already distinguishes associated from receiver-backed members).
		var instBody = new GenericSyntaxSpecializer(substitutionMap).RewriteBlock(method.Body);
		var instDecl = new FunctionDeclarationSyntax(
			method.Span,
			returnType.Name,
			instName,
			[],
			instParameters,
			instBody,
			method.Attributes,
			method.Modifier,
			method.Receiver,
			method.Visibility,
			method.NameSpan,
			method.ReturnTypeSpan,
			method.CallingConvention,
			method.BindingKind);

		context.RegisterGeneratedExtension(instDecl, instSymbol, template.OwnerType);

		return instSymbol;
	}

	// ---------------------------------------------------------------------------
	// Interface-parameterized (implicit generic) function dispatch.
	// A function with a nominal-interface-typed parameter is lowered to a template
	// and monomorphized at each call site with the concrete conforming argument
	// type (static-only dispatch; no vtable / fat pointers).
	// ---------------------------------------------------------------------------

	/// <summary>
	/// Resolves the registered template name for a function whose implicit generic parameters are nominal interfaces.
	/// </summary>
	public string? ResolveInterfaceFunctionTemplateName(string name, SymbolTable scope)
	{
		return context.ResolveCallableTemplate(name, BindingContext.CallableTemplateKind.Interface);
	}


	/// <summary>
	/// Resolves a call to an interface-parameterized function by monomorphizing the
	/// template with the concrete conforming argument types. When the callee is an
	/// interface template but the call cannot be instantiated, reports the specific
	/// id-less diagnostic (conformance / argument-count / conflicting-concrete) and
	/// returns null so the caller suppresses the generic "no overload" message.
	/// </summary>
	public FunctionSymbol? TryResolveInterfaceCall(CallExpressionSyntax call, IReadOnlyList<TypeSymbol> argTypes, SymbolTable scope)
	{
		var templateName = ResolveInterfaceFunctionTemplateName(call.FunctionName, scope);
		if (templateName is null)
			return null;

		var templateDecl = context.InterfaceFunctionTemplates[templateName];
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (argTypes.Count != templateDecl.Parameters.Count)
		{
			context.Diagnostics.Report(currentFileContext, call.Span,
				$"Function '{call.FunctionName}' expects {templateDecl.Parameters.Count} argument(s) but received {argTypes.Count}", DiagnosticIds.FunctionExpectsArgumentSButReceived);
			return null;
		}

		// Build the substitution map: each interface-typed parameter maps to its concrete arg type.
		// Substitution keys are the written annotation spellings; canonical closed-contract identities
		// are tracked separately so qualified/aliased references still enforce the same-owner policy.
		var substitutionMap = new Dictionary<string, TypeSymbol>();
		var ownerBindings = new Dictionary<TypeIdentity, TypeSymbol>();
		for (var i = 0; i < templateDecl.Parameters.Count; i++)
		{
			var param = templateDecl.Parameters[i];

			// Unwrap an optional ref/refvar prefix to discover the underlying interface name.
			var isRefParam = param.Type.StartsWith("refvar ", StringComparison.Ordinal)
				|| param.Type.StartsWith("ref ", StringComparison.Ordinal);
			var interfaceTypeName = isRefParam
				? (param.Type.StartsWith("refvar ", StringComparison.Ordinal) ? param.Type[7..] : param.Type[4..])
				: param.Type;

			if (ResolveDefinitionType(interfaceTypeName, context.RequireFunctionTemplateUnit(templateDecl)) is not InterfaceTypeSymbol iface)
				continue;

			// For a ref/refvar interface parameter, the concrete argument arrives as a pointer;
			// substitute the referent type name so the ref/refvar wrapper is supplied by the
			// template's own parameter string (e.g. "refvar IShape" -> "refvar Rect").
			var concreteArg = argTypes[i];
			var concrete = concreteArg is PointerTypeSymbol cPtr ? cPtr.ReferencedType : concreteArg;

			// An argument that is itself interface-typed has no concrete representation to
			// monomorphize against (the interface is an abstract marker, not a value type).
			// Report a dedicated unresolved-concrete-type diagnostic instead of the misleading
			// "does not conform" message.
			if (concrete is InterfaceTypeSymbol)
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Interface parameter '{param.Name}' of function '{call.FunctionName}' cannot be resolved to a concrete conforming type; argument is abstract interface type '{concrete.Name}'", DiagnosticIds.InterfaceParameterOfFunctionCannotBeResolvedToAConcreteConfo);
				return null;
			}

			if (!interfaces.Conforms(concrete, iface))
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Type '{concrete.Name}' does not conform to interface '{iface.Name}' for parameter '{param.Name}'", DiagnosticIds.TypeDoesNotConformToInterfaceForParameter);
				return null;
			}

			// Same-owner enforcement uses canonical closed-contract identity so qualified and
			// aliased references agree; rewriting still uses the written spelling because generic
			// annotation keys are substituted by exact text match.
			var canonicalKey = iface.Identity;
			if (ownerBindings.TryGetValue(canonicalKey, out var existing) && !existing.Equals(concrete))
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Interface parameter '{param.Name}' requires a single concrete type, but both '{existing.Name}' and '{concrete.Name}' were passed", DiagnosticIds.InterfaceParameterRequiresASingleConcreteTypeButBothAndWereP);
				return null;
			}

			ownerBindings[canonicalKey] = concrete;
			substitutionMap[interfaceTypeName] = concrete;
		}

		if (substitutionMap.Count == 0)
			return null;

		return InstantiateDispatchFunction(templateDecl, substitutionMap, templateName);
	}

	/// <summary>
	/// Instantiates a generic function that has both explicit scalar type arguments and
	/// interface-typed parameters. The cache identity includes both sets so two owners satisfying
	/// the same scalar specialization cannot share one monomorphized body.
	/// </summary>
	public FunctionSymbol? InstantiateGenericInterfaceFunction(
		FunctionDeclarationSyntax templateDecl,
		IReadOnlyList<TypeSymbol> scalarTypeArguments,
		IReadOnlyList<TypeSymbol> argTypes,
		string templateMangledName,
		TextSpan callSpan)
	{
		var substitutionMap = new Dictionary<string, TypeSymbol>();
		var ownerBindings = new Dictionary<TypeIdentity, TypeSymbol>();
		for (var i = 0; i < templateDecl.GenericParameters.Count && i < scalarTypeArguments.Count; i++)
			substitutionMap[templateDecl.GenericParameters[i]] = scalarTypeArguments[i];

		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		for (var i = 0; i < templateDecl.Parameters.Count && i < argTypes.Count; i++)
		{
			var param = templateDecl.Parameters[i];
			var annotation = SubstituteTypeName(param.Type, substitutionMap);
			var isRefParam = annotation.StartsWith("refvar ", StringComparison.Ordinal)
				|| annotation.StartsWith("ref ", StringComparison.Ordinal);
			var interfaceTypeName = isRefParam
				? (annotation.StartsWith("refvar ", StringComparison.Ordinal) ? annotation[7..] : annotation[4..])
				: annotation;

			if (ResolveDefinitionType(interfaceTypeName, context.RequireFunctionTemplateUnit(templateDecl)) is not InterfaceTypeSymbol iface)
				continue;

			var concreteArg = argTypes[i];
			var concrete = concreteArg is PointerTypeSymbol pointer ? pointer.ReferencedType : concreteArg;
			if (concrete is InterfaceTypeSymbol)
			{
				context.Diagnostics.Report(currentFileContext, callSpan,
					$"Interface parameter '{param.Name}' cannot be resolved to a concrete conforming type; argument is abstract interface type '{concrete.Name}'", DiagnosticIds.InterfaceParameterOfFunctionCannotBeResolvedToAConcreteConfo);
				return null;
			}

			if (!interfaces.Conforms(concrete, iface))
			{
				context.Diagnostics.Report(currentFileContext, callSpan,
					$"Type '{concrete.Name}' does not conform to interface '{iface.Name}' for parameter '{param.Name}'", DiagnosticIds.TypeDoesNotConformToInterfaceForParameter);
				return null;
			}

			var canonicalKey = iface.Identity;
			if (ownerBindings.TryGetValue(canonicalKey, out var existing) && !existing.Equals(concrete))
			{
				context.Diagnostics.Report(currentFileContext, callSpan,
					$"Interface parameter '{param.Name}' requires a single concrete type, but both '{existing.Name}' and '{concrete.Name}' were passed", DiagnosticIds.InterfaceParameterRequiresASingleConcreteTypeButBothAndWereP);
				return null;
			}

			ownerBindings[canonicalKey] = concrete;
			substitutionMap[interfaceTypeName] = concrete;
		}

		// Scalar bounds are validated by the shared dispatch instantiation path. They must be
		// checked against the declared scalar arguments, never against the interface-to-owner
		// rewrite in the substitution map.
		return InstantiateDispatchFunction(templateDecl, substitutionMap, templateMangledName, scalarTypeArguments);
	}

	/// <summary>
	/// Shared monomorphization core for interface/protocol-parameterized templates:
	/// substitutes the concrete conforming type names into the signature and body,
	/// registers the instance, and validates the body once with the concrete types.
	/// </summary>
	private static string SubstituteTypeToken(string text, string key, string value)
	{
		// A generic-instantiated key (e.g. "IContainer<int>") can never be matched by a
		// \b...\b regex pattern (a word boundary cannot be asserted after a non-word '>'),
		// so generic keys are substituted as exact type tokens instead.
		if (key.Contains('<'))
			return text.Replace(key, value);

		return System.Text.RegularExpressions.Regex.Replace(text, $@"\b{System.Text.RegularExpressions.Regex.Escape(key)}\b", value);
	}

	private static string SubstituteTypeName(string typeName, Dictionary<string, TypeSymbol> substitutionMap)
	{
		foreach (var kv in substitutionMap)
		{
			typeName = SubstituteTypeToken(typeName, kv.Key, kv.Value.Name);
		}

		return typeName;
	}

	/// <summary>
	/// Registers, substitutes, and validates the shared monomorphized body used by interface and protocol dispatch.
	/// </summary>
	private FunctionSymbol? InstantiateDispatchFunction(FunctionDeclarationSyntax templateDecl, Dictionary<string, TypeSymbol> substitutionMap, string templateMangledName, IReadOnlyList<TypeSymbol>? scalarTypeArguments = null,
		IReadOnlyList<ProtocolConformanceEvidence>? evidence = null, IReadOnlyDictionary<string, IReadOnlyList<(string Member, FunctionSymbol Implementation)>>? parameterWitnesses = null)
	{
		// Substitution maps are built in different orders by the pure-interface and
		// combined scalar/interface paths. Key the specialization by ordered scalar
		// parameters followed by sorted owner annotations so the same logical binding
		// always has one canonical identity.
		var orderedIdentityArguments = templateDecl.GenericParameters
			.Where(substitutionMap.ContainsKey)
			.Select(p => substitutionMap[p])
			.Concat(substitutionMap
				.Where(kv => !templateDecl.GenericParameters.Contains(kv.Key))
				.OrderBy(kv => kv.Key, StringComparer.Ordinal)
				.Select(kv => kv.Value))
			.ToArray();
		var key = context.GetFunctionSpecializationKey(templateDecl, orderedIdentityArguments, evidence);
		var baseName = context.NormalizeGenericName(MonomorphizationIdentity.For(templateMangledName, orderedIdentityArguments.Select(t => t.Name)).CanonicalKey);
		var instName = context.GetEvidenceSpecializationName(baseName, evidence);
		if (context.TryGetFunctionSpecialization(key, instName, templateDecl, out var existing))
			return existing;

		var templateUnit = context.RequireFunctionTemplateUnit(templateDecl);

		// Capture the diagnostic baseline before signature/body work so failed dispatch
		// specializations are never promoted to Ready.
		var errorsBefore = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);

		var signature = context.QueryCallableSignature(templateDecl.ReturnType, templateDecl.Parameters.Select(parameter => parameter.Type), substitutionMap);
		var returnType = ResolveRequiredSignatureType(signature.Return, substitutionMap, templateUnit, templateDecl.NameSpan);
		if (returnType is null)
			return null;

		var parameters = new List<ParameterSymbol>();
		var instParameters = new List<ParameterSyntax>();

		for (var index = 0; index < templateDecl.Parameters.Count; index++)
		{
			var param = templateDecl.Parameters[index];
			var paramType = ResolveRequiredSignatureType(signature.Parameters[index], substitutionMap, templateUnit, param.Span);
			if (paramType is null)
				return null;

			var substituted = SubstituteParameter(param, paramType, substitutionMap, templateUnit);
			parameters.Add(substituted.Symbol);
			instParameters.Add(substituted.Syntax);
		}

		var instSymbol = new FunctionSymbol(instName, returnType, parameters)
		{
			Visibility = templateDecl.Visibility,
			SafetyTier = templateDecl.Modifier ?? SafetyTier.Safe
		};

		instSymbol.DeclaringUnit = templateUnit;
		context.RegisterFunctionSpecialization(key, instSymbol);
		// Provisional registration. Promoted to Ready/Rejected after body validation.
		context.SetMonomorphizationState(instSymbol, MonomorphizationState.Pending);

		var instBody = SubstituteBlockGenerics(templateDecl.Body, substitutionMap);
		var instDecl = new FunctionDeclarationSyntax(templateDecl.Span, returnType.Name, instName, [], instParameters, instBody, modifier: templateDecl.Modifier, visibility: templateDecl.Visibility, bindingKind: templateDecl.BindingKind);

		context.RegisterGeneratedFunction(instDecl, instSymbol);

		context.SymbolUnits[instName] = templateUnit;

		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		if (context.SymbolUnits.TryGetValue(instName, out var instUnit))
		{
			context.CurrentUnit = instUnit;
			context.CurrentNamespace = instUnit.NamespaceDeclaration?.Name;
		}

		try
		{
			// Constraint validation and the dispatch body can both demand further
			// specializations. Use one balanced budget frame for the whole transaction.
			if (!context.TryEnterGenericBodyInstantiation(instName, templateDecl.Span))
			{
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Rejected);
				return instSymbol;
			}

			try
			{
				var localScope = new SymbolTable(context.Globals);
				foreach (var p in parameters)
				{
					localScope.Declare(new VariableSymbol(p.Name, p.Type, p.Type is PointerTypeSymbol { IsMutable: true })
					{
						IsInitialized = true,
						Origin = OriginKind.Parameter,
						ProtocolWitnesses = parameterWitnesses?.GetValueOrDefault(p.Name) ?? []
					});
				}

				// Bounds use only declared scalar bindings, never the interface-to-owner rewrite.
				// Otherwise a bound such as IValue<T> could be rewritten to the concrete owner.
				if (scalarTypeArguments is not null)
				{
					var scalarBindings = new Dictionary<string, TypeSymbol>();
					for (var i = 0; i < templateDecl.GenericParameters.Count && i < scalarTypeArguments.Count; i++)
						scalarBindings[templateDecl.GenericParameters[i]] = scalarTypeArguments[i];
					var scalarSubstitution = context.CreateGenericSubstitution(templateDecl, templateDecl.GenericParameters, scalarTypeArguments);
					context.ValidateGenericConstraints(templateDecl.GenericParameters, templateDecl.GenericParameterConstraints,
						scalarTypeArguments, scalarBindings, templateDecl.Span, scalarSubstitution);
				}

				validateBlock(instBody, localScope, instDecl);
				// Complete the transaction for the dispatch specialization.
				var state = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error) > errorsBefore
					? MonomorphizationState.Rejected
					: MonomorphizationState.Ready;
				context.SetMonomorphizationState(instSymbol, state);
			}
			finally
			{
				context.ExitGenericBodyInstantiation();
			}
		}
		finally
		{
			if (context.GetMonomorphizationState(instSymbol) == MonomorphizationState.Pending)
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Rejected);
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}

		return instSymbol;
	}

	// ---------------------------------------------------------------------------
	// Protocol-parameterized (structural / duck-typed implicit generic) dispatch.
	// A function with a protocol-typed parameter is lowered to a template and
	// monomorphized at each call site with the concrete argument type that
	// structurally conforms to the protocol's canonical member tokens. Conformance
	// is implicit — no `extension T : IProtocol` declaration exists for protocols.
	// ---------------------------------------------------------------------------

	/// <summary>
	/// Resolves the registered template name for a function whose implicit generic parameters are structural protocols.
	/// </summary>
	public string? ResolveProtocolFunctionTemplateName(string name, SymbolTable scope)
	{
		return context.ResolveCallableTemplate(name, BindingContext.CallableTemplateKind.Protocol);
	}

	/// <summary>
	/// Resolves a call to a protocol-parameterized function by monomorphizing the
	/// template with the concrete structurally conforming argument types. Reports
	/// the specific id-less diagnostic (conformance / argument-count / conflicting
	/// concrete) and returns null so the caller suppresses the generic "no
	/// overload" message.
	/// </summary>
	public FunctionSymbol? TryResolveProtocolCall(CallExpressionSyntax call, IReadOnlyList<TypeSymbol> argTypes, SymbolTable scope)
	{
		var templateName = ResolveProtocolFunctionTemplateName(call.FunctionName, scope);
		if (templateName is null)
			return null;

		var templateDecl = context.ProtocolFunctionTemplates[templateName];
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (argTypes.Count != templateDecl.Parameters.Count)
		{
			context.Diagnostics.Report(currentFileContext, call.Span,
				$"Function '{call.FunctionName}' expects {templateDecl.Parameters.Count} argument(s) but received {argTypes.Count}", DiagnosticIds.FunctionExpectsArgumentSButReceived);
			return null;
		}

		// Conforming concrete types whose protocol defaults must be materialized
		// before the body is validated (so inherited-member calls resolve).
		var selectedEvidence = new List<(string Parameter, TypeSymbol Subject, ProtocolConformanceEvidence Proof)>();
		var definingUnit = context.RequireFunctionTemplateUnit(templateDecl);
		var ownerBindings = new Dictionary<TypeIdentity, TypeSymbol>();

		// Build the substitution map: each protocol-typed parameter maps to its concrete arg type.
		var substitutionMap = new Dictionary<string, TypeSymbol>();
		for (var i = 0; i < templateDecl.Parameters.Count; i++)
		{
			var param = templateDecl.Parameters[i];

			// Unwrap an optional ref/refvar prefix to discover the underlying protocol name.
			var isRefParam = param.Type.StartsWith("refvar ", StringComparison.Ordinal)
				|| param.Type.StartsWith("ref ", StringComparison.Ordinal);
			var protocolTypeName = isRefParam
				? (param.Type.StartsWith("refvar ", StringComparison.Ordinal) ? param.Type[7..] : param.Type[4..])
				: param.Type;

			if (ResolveDefinitionType(protocolTypeName, definingUnit) is not ProtocolTypeSymbol proto)
				continue;

			// For a ref/refvar protocol parameter, the concrete argument arrives as a pointer;
			// substitute the referent type name so ref/refvar is supplied by the template's
			// own parameter string (e.g. "refvar IShape" -> "refvar Rect").
			var concreteArg = argTypes[i];
			var concrete = concreteArg is PointerTypeSymbol cPtr ? cPtr.ReferencedType : concreteArg;

			if (concrete is ProtocolTypeSymbol or InterfaceTypeSymbol)
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Protocol parameter '{param.Name}' of function '{call.FunctionName}' cannot be resolved to a concrete conforming type; argument is abstract protocol type '{concrete.Name}'", DiagnosticIds.ProtocolParameterOfFunctionCannotBeResolvedToAConcreteConfor);
				return null;
			}

			var hasUniqueEvidence = protocols.TryResolveEvidence(concrete, proto, enforceWidthLock: true, out var proof);
			if (proof is null)
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Type '{concrete.Name}' does not structurally conform to protocol '{proto.Name}' for parameter '{param.Name}'", DiagnosticIds.TypeDoesNotStructurallyConformToProtocolForParameter);
				return null;
			}

			// Protocol `for ...` requires-clause (lazy, at the dispatch call site):
			// the concrete type must itself satisfy the named contract. Missing or
			// unresolvable constraints are treated conservatively as non-conforming.
			if (proto.Constraint is not null && !protocols.SatisfiesConstraint(concrete, proto.Constraint, proto))
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Type '{concrete.Name}' does not satisfy the requires-clause '{proto.Constraint}' of protocol '{proto.Name}'.", DiagnosticIds.TypeDoesNotSatisfyTheRequiresClauseOfProtocol);
				return null;
			}

			if (!hasUniqueEvidence)
			{
				var ambiguousMember = proto.Members.FirstOrDefault(member => !proof.Members.Any(witness => ReferenceEquals(witness.Requirement, member)))?.Name;
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Ambiguous implementation of '{ambiguousMember}' for protocol '{proto.Name}' on type '{concrete.Name}': multiple extension methods match the required signature.", DiagnosticIds.AmbiguousImplementationOfForProtocolOnTypeMultipleExtensionM);
				return null;
			}

			if (ownerBindings.TryGetValue(proto.Identity, out var existing) && !existing.Equals(concrete))
			{
				context.Diagnostics.Report(currentFileContext, call.Span,
					$"Protocol parameter '{param.Name}' requires a single concrete type, but both '{existing.Name}' and '{concrete.Name}' were passed", DiagnosticIds.ProtocolParameterRequiresASingleConcreteTypeButBothAndWerePa);
				return null;
			}

			ownerBindings[proto.Identity] = concrete;
			selectedEvidence.Add((param.Name, concrete, proof));
			substitutionMap[protocolTypeName] = concrete;
		}

		if (substitutionMap.Count == 0)
			return null;

		// Materialize only selected defaults. The proof continues to identify the original
		// default declaration even after the generated callable becomes available.
		var parameterWitnesses = new Dictionary<string, IReadOnlyList<(string Member, FunctionSymbol Implementation)>>();
		foreach (var (parameter, subject, proof) in selectedEvidence)
		{
			var members = new List<(string Member, FunctionSymbol Implementation)>();
			foreach (var witness in proof.Members)
			{
				var implementation = protocolDefaults.MaterializeWitness(subject, witness);
				if (implementation is null)
				{
					context.Diagnostics.Report(currentFileContext, call.Span,
						$"Cannot resolve the selected implementation of '{witness.Requirement.Name}'.", DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);
					return null;
				}

				members.Add((witness.Requirement.Name, implementation));
			}

			parameterWitnesses.Add(parameter, members.AsReadOnly());
		}

		return InstantiateDispatchFunction(templateDecl, substitutionMap, templateName,
			evidence: selectedEvidence.Select(entry => entry.Proof).ToArray(), parameterWitnesses: parameterWitnesses);
	}

	/// <summary>
	/// Clones a block while substituting generic or contract type tokens throughout contained statements.
	/// </summary>
	private BlockStatementSyntax SubstituteBlockGenerics(BlockStatementSyntax block, Dictionary<string, TypeSymbol> substitutionMap)
	{
		return new GenericSyntaxSpecializer(substitutionMap, legacyDispatch: true).RewriteBlock(block);
	}

	/// <summary>
	/// Materializes one parameter for a concrete specialization, including its declaration-bound
	/// canonical default after generic type-token substitution.
	/// </summary>
	private (ParameterSymbol Symbol, ParameterSyntax Syntax) SubstituteParameter(
		ParameterSyntax parameter,
		TypeSymbol parameterType,
		Dictionary<string, TypeSymbol> substitutionMap,
		CompilationUnitSyntax? declaringUnit,
		bool legacyDispatch = true)
	{
		var defaultExpression = parameter.DefaultValue is null
			? null
			: new GenericSyntaxSpecializer(substitutionMap, legacyDispatch).RewriteExpression(parameter.DefaultValue);
		var syntax = new ParameterSyntax(
			parameter.Span,
			parameterType.Name,
			parameter.Name,
			parameter.Attributes,
			defaultExpression)
		{
			ImportedDefault = parameter.ImportedDefault
		};
		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		try
		{
			if (declaringUnit is not null)
			{
				context.CurrentUnit = declaringUnit;
				context.CurrentNamespace = declaringUnit.NamespaceDeclaration?.Name;
			}

			var boundDefault = DefaultArgumentBinder.Bind(syntax, parameterType, context);
			return (new ParameterSymbol(parameter.Name, parameterType, boundDefault), syntax);
		}
		finally
		{
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}
	}

	/// <summary>
	/// Reports an unresolved specialization signature at the defining source.
	/// Do not register a generated callable with a missing semantic type.
	/// </summary>
	private TypeSymbol? ResolveRequiredSignatureType(string typeName, BindingContext.GenericSubstitution substitution, CompilationUnitSyntax declaringUnit, TextSpan span)
	{
		var type = ResolveDefinitionType(typeName, declaringUnit, substitution);
		if (type is null)
		{
			context.Diagnostics.Report(context.FileContexts[declaringUnit], span,
				$"Cannot resolve type '{typeName}'.", DiagnosticIds.CannotResolveType);
		}

		return type;
	}

	/// <summary>
	/// Resolves the legacy interface/protocol dispatch signature plan. Ordinary generic
	/// declarations bind their owner-scoped arguments directly instead.
	/// </summary>
	private TypeSymbol? ResolveRequiredSignatureType(BindingContext.SignatureTypePlan plan, IReadOnlyDictionary<string, TypeSymbol> substitutions, CompilationUnitSyntax declaringUnit, TextSpan span)
	{
		var type = ResolveSignatureType(plan, substitutions, declaringUnit);
		if (type is null)
		{
			context.Diagnostics.Report(context.FileContexts[declaringUnit], span,
				$"Cannot resolve type '{plan.Text}'.", DiagnosticIds.CannotResolveType);
		}

		return type;
	}

	/// <summary>
	/// Signature type names belong to the declaring unit, just like canonical
	/// defaults and body binding. Restore the caller even on a failed resolution.
	/// </summary>
	private TypeSymbol? ResolveSignatureType(BindingContext.SignatureTypePlan plan, IReadOnlyDictionary<string, TypeSymbol> substitutions, CompilationUnitSyntax declaringUnit)
	{
		if (plan.Argument is { } argument)
			return substitutions[argument];

		if (plan.IsReference)
		{
			var referent = ResolveSignatureType(plan.Referent!, substitutions, declaringUnit);
			return referent is null ? null : new PointerTypeSymbol(referent, plan.IsMutable);
		}

		return ResolveDefinitionType(plan.Text, declaringUnit);
	}

	/// <summary>
	/// Resolves a substituted spelling under the defining unit, restoring the
	/// caller's namespace and imports even if resolution fails.
	/// </summary>
	private TypeSymbol? ResolveDefinitionType(string typeName, CompilationUnitSyntax declaringUnit, BindingContext.GenericSubstitution? substitution = null)
	{
		var previousUnit = context.CurrentUnit;
		var previousNamespace = context.CurrentNamespace;
		try
		{
			context.CurrentUnit = declaringUnit;
			context.CurrentNamespace = declaringUnit.NamespaceDeclaration?.Name;
			return context.ResolveType(typeName, substitution);
		}
		finally
		{
			context.CurrentUnit = previousUnit;
			context.CurrentNamespace = previousNamespace;
		}
	}

}
