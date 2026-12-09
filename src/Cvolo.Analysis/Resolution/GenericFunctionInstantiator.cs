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

	internal GenericCandidate PrepareGenericFunction(FunctionDeclarationSyntax declaration, IReadOnlyList<TypeSymbol> typeArgs, string templateName,
		CallExpressionSyntax call, SymbolTable scope)
	{
		var unit = context.RequireFunctionTemplateUnit(declaration);
		var substitution = context.CreateGenericSubstitution(declaration, declaration.GenericParameters, typeArgs);
		var arguments = substitution.GetLexicalArguments();
		var initialKey = context.GetFunctionSpecializationKey(declaration, typeArgs);
		var baseName = context.NormalizeGenericName(MonomorphizationIdentity.For(templateName, typeArgs.Select(type => type.Name)).CanonicalKey);
		var diagnosticStart = context.Diagnostics.Diagnostics.Count;
		var forwarded = CollectForwardedGenericEvidence(declaration, call, scope);
		var constraints = context.ProbeGenericConstraints(declaration.GenericParameters, declaration.GenericParameterConstraints, typeArgs, arguments, substitution, unit, forwarded);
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
	/// Forwards proofs only from the written argument bound to a direct generic parameter
	/// slot. The callee filters them again by the exact required contract identity.
	/// </summary>
	private IReadOnlyDictionary<string, IReadOnlyList<ProtocolConformanceEvidence>> CollectForwardedGenericEvidence(
		FunctionDeclarationSyntax declaration, CallExpressionSyntax call, SymbolTable scope)
	{
		var result = new Dictionary<string, IReadOnlyList<ProtocolConformanceEvidence>>(StringComparer.Ordinal);
		var count = Math.Min(call.WrittenArgumentCount, declaration.Parameters.Count);
		for (var i = 0; i < count; i++)
		{
			var parameter = GetDirectParameterName(declaration.Parameters[i].Type);
			if (!declaration.GenericParameters.Contains(parameter))
				continue;

			var evidence = GetArgumentProofs(call.Arguments[i], scope);
			if (evidence.Count == 0)
				continue;

			result[parameter] = result.TryGetValue(parameter, out var previous)
				? [.. previous, .. evidence]
				: evidence;
		}

		return result;
	}

	private static string GetDirectParameterName(string type)
	{
		if (type.StartsWith("refvar ", StringComparison.Ordinal))
			return type[7..];

		if (type.StartsWith("ref ", StringComparison.Ordinal))
			return type[4..];

		return type;
	}

	/// <summary>
	/// An identifier or its explicit borrow denotes the same evidence-carrying parameter.
	/// Other expression forms must establish their own proof; equal concrete type alone
	/// does not authorize forwarding another parameter's witnesses.
	/// </summary>
	private static IReadOnlyList<ProtocolConformanceEvidence> GetArgumentProofs(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is BorrowExpressionSyntax borrow)
			expression = borrow.Expression;

		return expression is IdentifierExpressionSyntax identifier && scope.Lookup(identifier.Name) is VariableSymbol variable
			? variable.ProtocolProofs
			: [];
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

		// A compiled concrete declaration can be imported without source. A new
		// generic instance cannot: there is no checked body to demand from API metadata.
		if (!candidate.Declaration.HasBody && context.ExternalPackageUnits.Contains(candidate.Unit))
		{
			var reportUnit = context.CurrentUnit ?? candidate.Unit;
			context.Diagnostics.Report(context.FileContexts[reportUnit], candidate.Declaration.NameSpan,
				$"Imported generic function '{candidate.Declaration.Name}' has no source template body. Rebuild the package with its generic template source.",
				DiagnosticIds.ImportedGenericTemplateBodyUnavailable);
			return null;
		}

		var key = candidate.Key;
		var templateDecl = candidate.Declaration;
		var templateUnit = candidate.Unit;
		var instName = instSymbol.Name;
		var parameters = instSymbol.Parameters;
		var instParameters = candidate.Parameters;
		var returnType = instSymbol.ReturnType;
		var substitutionMap = candidate.Substitution;
		var errorsBefore = context.Diagnostics.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
		if (!TryBindParameterEvidence(templateDecl, instSymbol, substitutionMap, candidate.Constraints, templateUnit))
			return null;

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
						ProtocolWitnesses = p.ProtocolWitnesses,
						ProtocolProofs = p.ProtocolProofs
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
		catch (OperationCanceledException)
		{
			context.SetMonomorphizationState(instSymbol, MonomorphizationState.Invalidated);
			throw;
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

	/// <summary>
	/// Attaches the committed evidence to the exact concrete parameter slots.
	/// Defaults are materialized only for the selected callable, never during ranking.
	/// </summary>
	private bool TryBindParameterEvidence(FunctionDeclarationSyntax declaration, FunctionSymbol symbol,
		IReadOnlyDictionary<string, TypeSymbol> substitution, IReadOnlyList<BindingContext.GenericConstraintEvaluation> constraints, CompilationUnitSyntax unit)
	{
		foreach (var parameter in declaration.Parameters)
		{
			var parameterType = GetDirectParameterName(parameter.Type);
			if (!substitution.TryGetValue(parameterType, out var subject))
				continue;

			var proofs = constraints.Where(result => result.ParamName == parameterType)
				.Select(result => result.ProtocolEvidence).OfType<ProtocolConformanceEvidence>().ToArray();
			if (proofs.Length == 0)
				continue;

			var members = new List<(string Member, FunctionSymbol Implementation)>();
			foreach (var proof in proofs)
			{
				foreach (var witness in proof.Members)
				{
					var implementation = protocolDefaults.MaterializeWitness(subject, witness);
					if (implementation is null)
					{
						context.Diagnostics.Report(context.FileContexts[unit], parameter.Span,
							$"Cannot resolve the selected implementation of '{witness.Requirement.Name}'.", DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);
						return false;
					}

					members.Add((witness.Requirement.Name, implementation));
				}
			}

			var bound = symbol.Parameters.Single(candidate => candidate.Name == parameter.Name);
			bound.ProtocolProofs = Array.AsReadOnly(proofs);
			bound.ProtocolWitnesses = members.AsReadOnly();
		}

		return true;
	}

	/// <summary>
	/// The selected concrete method signature and its exact declaration are retained until
	/// commitment. A prepared candidate does not register an overload or enqueue a body.
	/// </summary>
	internal sealed record ExtensionCandidate(
		GenericExtensionMethodTemplate Template,
		TypeIdentity Key,
		CompilationUnitSyntax Unit,
		FunctionSymbol? Symbol,
		IReadOnlyList<ParameterSyntax> Parameters,
		Dictionary<string, TypeSymbol> Substitution,
		IReadOnlyList<BindingContext.GenericConstraintEvaluation> Constraints,
		IReadOnlyList<Diagnostic> Diagnostics,
		bool Cached);

	internal ExtensionCandidate PrepareGenericExtensionMethod(GenericExtensionMethodTemplate template, IReadOnlyList<TypeSymbol> typeArgs, CallExpressionSyntax call, SymbolTable scope)
	{
		var method = template.Method;
		var unit = template.DeclaringUnit ?? context.RequireFunctionTemplateUnit(method);
		var methodSubstitution = context.CreateGenericSubstitution(method, method.GenericParameters, typeArgs);
		var substitution = template.OwnerSubstitution?.WithInner(methodSubstitution) ?? methodSubstitution;
		var arguments = substitution.GetLexicalArguments();
		var diagnosticStart = context.Diagnostics.Diagnostics.Count;
		var forwarded = CollectForwardedGenericEvidence(method, call, scope);
		var constraints = context.ProbeGenericConstraints(method.GenericParameters, method.GenericParameterConstraints, typeArgs, arguments, substitution, unit, forwarded);
		foreach (var failure in constraints.Where(result => !result.Passed))
		{
			context.ReportConstraintFailure(failure, unit, method.Span);
		}

		var evidence = constraints.Where(result => result.Passed).Select(result => result.ProtocolEvidence).OfType<ProtocolConformanceEvidence>().ToArray();
		var key = context.GetFunctionSpecializationKey(method, [template.OwnerType, .. typeArgs], evidence);
		var name = context.NormalizeGenericName(MonomorphizationIdentity.For(template.BaseMangledName, typeArgs.Select(type => type.Name)).CanonicalKey);
		// A declaration overload is a separate instance even when its generic arguments
		// coincide. Keep stable source signature discrimination only for overloaded slots.
		if (context.GenericExtensionMethodTemplates.TryGetValue((template.OwnerType.Identity, template.BaseMangledName), out var siblings) && siblings.Count > 1)
		{
			var signature = $"{method.IsAssociated}:{method.Receiver}:{string.Join(",", method.GenericParameters)}:({string.Join(",", method.Parameters.Select(parameter => parameter.Type))})";
			name += "$overload$" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signature)));
		}

		name = context.GetEvidenceSpecializationName(name, evidence);
		var syntax = new List<ParameterSyntax>();
		FunctionSymbol? symbol = null;
		var cached = false;

		if (constraints.All(result => result.Passed))
		{
			if (context.TryGetFunctionSpecialization(key, name, method, out var existing))
			{
				symbol = existing;
				cached = true;
			}
			else if (ResolveRequiredSignatureType(method.ReturnType, substitution, unit, method.NameSpan) is { } returnType)
			{
				var parameters = new List<ParameterSymbol>();
				if (!method.IsAssociated)
					parameters.Add(new ParameterSymbol("this", new PointerTypeSymbol(template.OwnerType, isMutable: method.Receiver == ReceiverContract.Refvar)));

				foreach (var parameter in method.Parameters)
				{
					var type = ResolveRequiredSignatureType(parameter.Type, substitution, unit, parameter.Span);
					if (type is null)
						break;

					var bound = SubstituteParameter(parameter, type, arguments, unit, legacyDispatch: false);
					parameters.Add(bound.Symbol);
					syntax.Add(bound.Syntax);
				}

				if (syntax.Count == method.Parameters.Count)
				{
					symbol = new FunctionSymbol(name, returnType, parameters)
					{
						Visibility = method.Visibility,
						SafetyTier = method.Modifier ?? SafetyTier.Safe,
						DeclaringUnit = unit,
						CallableKind = method.IsAssociated ? CallableKind.Associated : CallableKind.InstanceExtension
					};

					if (method.Attributes.Any(attribute => attribute.Name.Contains("UnsafeBody", StringComparison.Ordinal)))
					{
						symbol.IsUnsafeBody = true;
						symbol.SafetyTier = SafetyTier.Unsafe;
					}

					if (method.Attributes.Any(attribute => attribute.Name.Contains("MustUse", StringComparison.Ordinal)))
						symbol.IsMustUse = true;
				}
			}
		}

		var diagnostics = context.Diagnostics.TakeSince(diagnosticStart);
		if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
			symbol = null;

		return new ExtensionCandidate(template, key, unit, symbol, syntax.AsReadOnly(), arguments, constraints, diagnostics, cached);
	}

	/// <summary>
	/// Registers only the uniquely selected extension candidate. Deferred validation consumes
	/// its exact symbol and original unit, rather than selecting another overload by name.
	/// </summary>
	internal FunctionSymbol? CommitGenericExtensionMethod(ExtensionCandidate candidate)
	{
		if (candidate.Symbol is not { } symbol)
			return null;

		if (candidate.Cached)
			return symbol;

		var template = candidate.Template;
		var method = template.Method;
		if (!TryBindParameterEvidence(method, symbol, candidate.Substitution, candidate.Constraints, candidate.Unit))
			return null;

		var overloadTable = method.IsAssociated ? context.AssociatedFunctions : context.OverloadedFunctions;
		context.RegisterFunctionSpecialization(candidate.Key, symbol);
		context.SetMonomorphizationState(symbol, MonomorphizationState.Pending);
		context.Globals.Declare(symbol);
		context.SymbolUnits[symbol.Name] = candidate.Unit;

		if (!overloadTable.TryGetValue(template.BaseMangledName, out var candidates))
		{
			candidates = [];
			overloadTable[template.BaseMangledName] = candidates;
		}

		candidates.Add(symbol);
		var body = new GenericSyntaxSpecializer(candidate.Substitution).RewriteBlock(method.Body);
		var declaration = new FunctionDeclarationSyntax(
			method.Span,
			symbol.ReturnType.Name,
			symbol.Name,
			[],
			candidate.Parameters,
			body,
			method.Attributes,
			method.Modifier,
			method.Receiver,
			method.Visibility,
			method.NameSpan,
			method.ReturnTypeSpan,
			method.CallingConvention,
			method.BindingKind);

		context.RegisterGeneratedExtension(declaration, symbol, template.OwnerType);
		return symbol;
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
		IReadOnlyList<ProtocolConformanceEvidence>? evidence = null, IReadOnlyDictionary<string, IReadOnlyList<(string Member, FunctionSymbol Implementation)>>? parameterWitnesses = null,
		IReadOnlyDictionary<string, IReadOnlyList<ProtocolConformanceEvidence>>? parameterProofs = null)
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
						ProtocolWitnesses = parameterWitnesses?.GetValueOrDefault(p.Name) ?? [],
						ProtocolProofs = parameterProofs?.GetValueOrDefault(p.Name) ?? []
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
		catch (OperationCanceledException)
		{
			context.SetMonomorphizationState(instSymbol, MonomorphizationState.Invalidated);
			throw;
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

			var forwarded = GetArgumentProofs(call.Arguments[i], scope);
			var hasUniqueEvidence = protocols.TryResolveDispatchEvidence(concrete, proto, forwarded, out var proof);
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
			evidence: selectedEvidence.Select(entry => entry.Proof).ToArray(), parameterWitnesses: parameterWitnesses,
			parameterProofs: selectedEvidence.ToDictionary(entry => entry.Parameter, entry => (IReadOnlyList<ProtocolConformanceEvidence>)[entry.Proof]));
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
