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
		IReadOnlyDictionary<TypeIdentity, TypeSymbol> Substitution,
		BindingContext.GenericSubstitution BoundSubstitution,
		IReadOnlyList<BindingContext.GenericConstraintEvaluation> Constraints,
		BindingContext.GenericConstraintEvaluation? Failure,
		IReadOnlyList<Diagnostic> Diagnostics,
		bool Cached,
		IReadOnlyList<GenericArgumentOrigin>? GenericArgumentOrigins = null,
		int WrittenArgumentCount = 0,
		EffectiveCallable? Effective = null);

	/// <summary>
	/// Prepares a generic function candidate for concrete type arguments without registering or validating its body.
	/// </summary>
	/// <param name="declaration">
	/// The generic function template declaration being specialized.
	/// </param>
	/// <param name="typeArgs">
	/// The ordered concrete generic arguments applied to the template.
	/// </param>
	/// <param name="templateName">
	/// The callable template name used to build the specialization name.
	/// </param>
	/// <param name="call">
	/// The optional call syntax that supplies forwarded protocol evidence.
	/// </param>
	/// <param name="scope">
	/// The optional lexical scope used when forwarding protocol evidence.
	/// </param>
	/// <param name="genericArgumentOrigins">
	/// The optional origins of each concrete generic argument.
	/// </param>
	/// <param name="writtenArgumentCount">
	/// The number of source-written arguments at the call site.
	/// </param>
	/// <param name="policyRevision">
	/// The active policy revision recorded on the effective callable.
	/// </param>
	/// <returns>
	/// The prepared candidate carrying its signature, obligations, and diagnostics.
	/// </returns>
	internal GenericCandidate PrepareGenericFunction(FunctionDeclarationSyntax declaration, IReadOnlyList<TypeSymbol> typeArgs, string templateName,
		CallExpressionSyntax? call, SymbolTable? scope,
		IReadOnlyList<GenericArgumentOrigin>? genericArgumentOrigins = null, int writtenArgumentCount = 0, string policyRevision = "")
	{
		var unit = context.RequireFunctionTemplateUnit(declaration);
		var substitution = context.CreateGenericSubstitution(declaration, declaration.GenericParameters, typeArgs);
		var arguments = substitution.GetParameterArguments();
		var initialKey = context.GetFunctionSpecializationKey(declaration, typeArgs);
		var baseName = context.NormalizeGenericName(MonomorphizationIdentity.For(templateName, typeArgs.Select(type => type.Name)).CanonicalKey);
		var diagnosticStart = context.Diagnostics.Diagnostics.Count;
		var forwarded = call is null || scope is null
			? new Dictionary<string, IReadOnlyList<ProtocolConformanceEvidence>>(StringComparer.Ordinal)
			: CollectForwardedGenericEvidence(declaration, call, scope);
		var constraints = context.ProbeGenericConstraints(declaration.GenericParameters, declaration.GenericParameterConstraints, typeArgs, substitution, unit, forwarded);
		var failure = constraints
			.Where(result => !result.Passed)
			.Select(result => (BindingContext.GenericConstraintEvaluation?)result)
			.FirstOrDefault();
		var evidence = constraints
			.Select(result => result.ConstraintEvidence)
			.OfType<ConstraintEvidence>()
			.ToArray();
		var key = failure is null
			? context.GetFunctionSpecializationKey(declaration, typeArgs, evidence)
			: initialKey;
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

					var bound = SubstituteParameter(parameter, type, substitution, unit);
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
		{
			symbol = null;
		}

		if (symbol is not null)
		{
			context.RecordSpecializationDemand(symbol, call);
		}

		var origins = genericArgumentOrigins ?? CreateExplicitOrigins(typeArgs.Count);
		var effective = BuildEffectiveCallable(declaration, unit, typeArgs, origins, substitution, symbol, constraints, policyRevision);

		return new GenericCandidate(declaration, unit, key, symbol, parameters.AsReadOnly(), arguments, substitution, constraints, failure, diagnostics, cached,
			origins, writtenArgumentCount, effective);
	}

	/// <summary>
	/// Produces the pure effective-callable view for the requested concrete generic arguments.
	/// Preparing the view never registers a specialization or demands a body.
	/// </summary>
	internal EffectiveCallable? QueryEffectiveCallable(FunctionDeclarationSyntax definition, IReadOnlyList<TypeSymbol> orderedEffectiveGenericArguments,
		ResolutionEnvironment selectionEnvironment, string policyRevision)
	{
		ArgumentNullException.ThrowIfNull(selectionEnvironment);

		var unit = context.RequireFunctionTemplateUnit(definition);
		var candidate = PrepareGenericFunction(
			definition,
			orderedEffectiveGenericArguments,
			definition.Name,
			null,
			null,
			CreateExplicitOrigins(orderedEffectiveGenericArguments.Count),
			0,
			policyRevision ?? string.Empty);

		return candidate.Effective;
	}

	/// <summary>
	/// Captures declaration identity, definition environment, substituted signature, arity,
	/// defaults and obligations without publishing executable state.
	/// </summary>
	private EffectiveCallable BuildEffectiveCallable(FunctionDeclarationSyntax declaration, CompilationUnitSyntax unit,
		IReadOnlyList<TypeSymbol> typeArgs, IReadOnlyList<GenericArgumentOrigin> origins, BindingContext.GenericSubstitution substitution,
		FunctionSymbol? symbol, IReadOnlyList<BindingContext.GenericConstraintEvaluation> constraints, string policyRevision)
	{
		ResolutionEnvironment definitionEnvironment;
		using (context.EnterResolutionEnvironment(unit))
		{
			definitionEnvironment = context.CurrentResolution;
		}

		var parameters = symbol?.DeclaredParameters.ToArray() ?? [];
		var defaults = new List<EffectiveParameterDefault>();

		if (symbol is not null)
		{
			for (var ordinal = 0; ordinal < parameters.Length; ordinal++)
			{
				var parameter = parameters[ordinal];
				if (parameter.DefaultArgument is { } defaultArgument)
				{
					defaults.Add(new EffectiveParameterDefault(ordinal, parameter.Name, defaultArgument, parameter.Type,
						$"{declaration.Name}#{ordinal}", false, unit));
				}
			}
		}
		else
		{
			for (var ordinal = 0; ordinal < declaration.Parameters.Count; ordinal++)
			{
				var parameter = declaration.Parameters[ordinal];
				if (parameter.DefaultValue is null)
					continue;

				var hasSubstituted = substitution.TryGetArgument(parameter.Type, out var substituted);
				var parameterType = hasSubstituted && substituted is not null
					? substituted
					: context.ResolveType(parameter.Type);
				defaults.Add(new EffectiveParameterDefault(ordinal, parameter.Name, null, parameterType,
					$"{declaration.Name}#{ordinal}", true, unit));
			}
		}

		var requiredArity = symbol?.RequiredParameterCount ?? 0;

		if (symbol is null)
		{
			foreach (var parameter in declaration.Parameters)
			{
				if (parameter.DefaultValue is not null)
					break;

				requiredArity++;
			}
		}

		var totalArity = symbol?.TotalDeclaredParameterCount ?? declaration.Parameters.Count;
		var declarationIdentity = symbol is not null
			? context.GetSelectedCallableIdentity(symbol).ToDebugString()
			: context.CreateStableDeclarationToken(declaration) ?? declaration.Name;
		var selectedBody = symbol is not null && declaration.HasBody ? symbol : null;

		return new EffectiveCallable(declaration, unit, declarationIdentity, definitionEnvironment, typeArgs.ToArray(),
			origins.ToArray(), substitution, parameters, symbol?.ReturnType, requiredArity, totalArity,
			defaults, constraints, selectedBody, policyRevision);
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
			var evidence = GetArgumentProofs(call.Arguments[i], scope);
			if (evidence.Count == 0)
				continue;

			foreach (var parameter in GetReferencedParameters(declaration.Parameters[i].Type, declaration.GenericParameters))
			{
				if (result.TryGetValue(parameter, out var previous))
				{
					result[parameter] = [.. previous, .. evidence];
				}
				else
				{
					result[parameter] = evidence;
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Finds every generic parameter mentioned by a constructed, wrapped or direct
	/// parameter type so nested slots forward evidence without relying on direct names.
	/// </summary>
	private static IReadOnlyList<string> GetReferencedParameters(string parameterType, IEnumerable<string> candidates)
	{
		var result = new List<string>();

		foreach (var candidate in candidates)
		{
			if (result.Contains(candidate, StringComparer.Ordinal))
				continue;

			var candidatePattern = $@"(?<![A-Za-z0-9_]){System.Text.RegularExpressions.Regex.Escape(candidate)}(?![A-Za-z0-9_])";
			if (System.Text.RegularExpressions.Regex.IsMatch(parameterType, candidatePattern))
			{
				result.Add(candidate);
			}
		}

		return result;
	}

	/// <summary>
	/// An identifier or its explicit borrow denotes the same evidence-carrying parameter.
	/// Other expression forms must establish their own proof; equal concrete type alone
	/// does not authorize forwarding another parameter's witnesses.
	/// </summary>
	private static IReadOnlyList<ProtocolConformanceEvidence> GetArgumentProofs(ExpressionSyntax expression, SymbolTable scope)
	{
		if (expression is BorrowExpressionSyntax borrow)
		{
			expression = borrow.Expression;
		}

		if (expression is not IdentifierExpressionSyntax identifier)
			return [];

		if (scope.Lookup(identifier.Name) is not VariableSymbol variable)
			return [];

		return variable.ProtocolProofs;
	}

	/// <summary>
	/// Reports that an imported generic template cannot be instantiated because its source body is unavailable.
	/// </summary>
	/// <param name="span">
	/// The declaration span reported as the diagnostic location.
	/// </param>
	/// <param name="templateUnit">
	/// The template unit used when no current unit exists.
	/// </param>
	/// <param name="kind">
	/// The generic construct kind named in the message.
	/// </param>
	/// <param name="name">
	/// The callable display name named in the message.
	/// </param>
	private void ReportImportedTemplateBodyUnavailable(
		Cvolo.Core.Diagnostics.TextSpan span,
		CompilationUnitSyntax templateUnit,
		string kind,
		string name)
	{
		var reportUnit = context.CurrentUnit ?? templateUnit;
		var message = $"Imported generic {kind} '{name}' has no source template body. Rebuild the package with its generic template source.";
		context.Diagnostics.Report(
			context.FileContexts[reportUnit],
			span,
			message,
			DiagnosticIds.ImportedGenericTemplateBodyUnavailable);
	}

	/// <summary>
	/// Returns the source callable name when present, falling back to the mangled template name.
	/// </summary>
	/// <param name="templateDecl">
	/// The template declaration whose source name is preferred.
	/// </param>
	/// <param name="templateMangledName">
	/// The fallback mangled template name.
	/// </param>
	/// <returns>
	/// The display name used in diagnostics.
	/// </returns>
	private static string CallableDisplayName(FunctionDeclarationSyntax templateDecl, string templateMangledName)
	{
		return string.IsNullOrWhiteSpace(templateDecl.Name) ? templateMangledName : templateDecl.Name;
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
			var message = $"Imported generic function '{candidate.Declaration.Name}' has no source template body. Rebuild the package with its generic template source.";
			context.Diagnostics.Report(
				context.FileContexts[reportUnit],
				candidate.Declaration.NameSpan,
				message,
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
		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

		if (!TryBindParameterEvidence(templateDecl, instSymbol, candidate.BoundSubstitution, candidate.Constraints, templateUnit))
			return null;

		context.SetMonomorphizationState(instSymbol, MonomorphizationState.DefinitionRegistered);
		context.RegisterFunctionSpecialization(key, instSymbol);
		// The signature is complete and committed, but no body fact is claimed yet.
		context.SetMonomorphizationState(instSymbol, MonomorphizationState.SignatureReady);

		var instBody = templateDecl.Body is { } templateBody
			? new GenericSyntaxCloner().RewriteBlock(templateBody)
			: null;
		var instDecl = new FunctionDeclarationSyntax(
			templateDecl.Span,
			returnType.Name,
			instName,
			[],
			instParameters,
			instBody,
			modifier: templateDecl.Modifier,
			visibility: templateDecl.Visibility,
			bindingKind: templateDecl.BindingKind);

		context.RegisterGeneratedFunction(instDecl, instSymbol);
		context.RegisterGeneratedGenericSubstitution(instDecl, candidate.BoundSubstitution);

		// Map the monomorphized instance to the template's original file unit
		context.SymbolUnits[instName] = templateUnit;

		// Bind the newly generated function body under the template's original unit so its
		// namespace imports are visible even when instantiation is triggered from another file.
		var instResolutionUnit = context.SymbolUnits.TryGetValue(instName, out var instUnit) ? instUnit : context.CurrentUnit;
		using var resolution = context.EnterResolutionEnvironment(instResolutionUnit);

		try
		{
			// The body may demand further specializations. Bound that demand (§4.5) so an
			// expanding identity chain stops with a diagnostic instead of a stack overflow.
			if (!context.TryEnterGenericBodyInstantiation(instName, templateDecl.Span))
			{
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Failed);

				return instSymbol;
			}

			try
			{
				using var substitutionScope = context.EnterGenericSubstitution(candidate.BoundSubstitution);
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.BodyComputing);
				context.SpecializationBodyValidationObserver?.Invoke(instSymbol);
				var localScope = new SymbolTable(context.Globals);

				foreach (var parameter in parameters)
				{
					localScope.Declare(new VariableSymbol(parameter.Name, parameter.Type, parameter.Type is PointerTypeSymbol { IsMutable: true })
					{
						IsInitialized = true,
						Origin = OriginKind.Parameter,
						ProtocolWitnesses = parameter.ProtocolWitnesses,
						ProtocolProofs = parameter.ProtocolProofs
					});
				}

				validateBlock(instBody, localScope, instDecl);

				// Complete the transaction. A body whose substituted default sites (or
				// any other rule) produced new errors is rejected; otherwise the body is bound
				// and dependency closure later promotes it to Verified.
				var state = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore
					? MonomorphizationState.Failed
					: MonomorphizationState.BodyBound;
				context.SetMonomorphizationState(instSymbol, state);
			}
			finally
			{
				context.ExitGenericBodyInstantiation();
			}
		}
		catch (OperationCanceledException)
		{
			context.SetMonomorphizationState(instSymbol, MonomorphizationState.Cancelled);
			context.DiscardFunctionSpecialization(key, instName, instSymbol);

			throw;
		}
		catch (Exception exception) when (exception is not InvalidOperationException)
		{
			context.SetMonomorphizationState(instSymbol, MonomorphizationState.Failed);
			context.DiscardFunctionSpecialization(key, instName, instSymbol);

			throw;
		}
		finally
		{
			var lifecycle = context.GetSpecializationLifecycle(instSymbol);
			if (lifecycle is MonomorphizationState.DefinitionRegistered or MonomorphizationState.SignatureComputing
				or MonomorphizationState.SignatureReady or MonomorphizationState.BodyComputing)
			{
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Failed);
			}
		}

		return instSymbol;
	}

	/// <summary>
	/// Attaches the committed evidence to the exact concrete parameter slots.
	/// Defaults are materialized only for the selected callable, never during ranking.
	/// </summary>
	private bool TryBindParameterEvidence(FunctionDeclarationSyntax declaration, FunctionSymbol symbol,
		BindingContext.GenericSubstitution substitution, IReadOnlyList<BindingContext.GenericConstraintEvaluation> constraints, CompilationUnitSyntax unit)
	{
		foreach (var parameter in declaration.Parameters)
		{
			var bound = symbol.Parameters.FirstOrDefault(candidate => candidate.Name == parameter.Name);
			if (bound is null)
				continue;

			var proofs = new List<ProtocolConformanceEvidence>();
			var members = new List<(string Member, FunctionSymbol Implementation)>();
			var constraintParameters = constraints
				.Select(result => result.ParamName)
				.Distinct(StringComparer.Ordinal);

			foreach (var parameterType in GetReferencedParameters(parameter.Type, constraintParameters))
			{
				if (!substitution.TryGetArgument(parameterType, out var subject))
					continue;

				if (subject is null)
					continue;

				foreach (var constraint in constraints.Where(result => result.ParamName == parameterType))
				{
					if (constraint.ProtocolEvidence is not { } proof || proofs.Contains(proof))
						continue;

					proofs.Add(proof);

					foreach (var witness in proof.Members)
					{
						var implementation = protocolDefaults.MaterializeWitness(subject, witness);
						if (implementation is null)
						{
							var message = $"Cannot resolve the selected implementation of '{witness.Requirement.Name}'.";
							context.Diagnostics.Report(
								context.FileContexts[unit],
								parameter.Span,
								message,
								DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);

							return false;
						}

						members.Add((witness.Requirement.Name, implementation));
					}
				}
			}

			if (proofs.Count == 0)
				continue;

			bound.ProtocolProofs = proofs.AsReadOnly();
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
		IReadOnlyDictionary<TypeIdentity, TypeSymbol> Substitution,
		BindingContext.GenericSubstitution BoundSubstitution,
		IReadOnlyList<BindingContext.GenericConstraintEvaluation> Constraints,
		BindingContext.GenericConstraintEvaluation? Failure,
		IReadOnlyList<Diagnostic> Diagnostics,
		bool Cached,
		IReadOnlyList<GenericArgumentOrigin>? GenericArgumentOrigins = null,
		int WrittenArgumentCount = 0,
		EffectiveCallable? Effective = null);

	/// <summary>
	/// Prepares a generic extension method candidate for concrete type arguments without registering its body.
	/// </summary>
	/// <param name="template">
	/// The generic extension method template being specialized.
	/// </param>
	/// <param name="typeArgs">
	/// The ordered concrete generic arguments applied to the method.
	/// </param>
	/// <param name="call">
	/// The optional call syntax that supplies forwarded protocol evidence.
	/// </param>
	/// <param name="scope">
	/// The optional lexical scope used when forwarding protocol evidence.
	/// </param>
	/// <param name="genericArgumentOrigins">
	/// The optional origins of each concrete generic argument.
	/// </param>
	/// <param name="writtenArgumentCount">
	/// The number of source-written arguments at the call site.
	/// </param>
	/// <param name="policyRevision">
	/// The active policy revision recorded on the effective callable.
	/// </param>
	/// <returns>
	/// The prepared extension candidate carrying its signature, obligations, and diagnostics.
	/// </returns>
	internal ExtensionCandidate PrepareGenericExtensionMethod(GenericExtensionMethodTemplate template, IReadOnlyList<TypeSymbol> typeArgs, CallExpressionSyntax? call, SymbolTable? scope,
		IReadOnlyList<GenericArgumentOrigin>? genericArgumentOrigins = null, int writtenArgumentCount = 0, string policyRevision = "")
	{
		var method = template.Method;
		var unit = template.DeclaringUnit ?? context.RequireFunctionTemplateUnit(method);
		var methodSubstitution = context.CreateGenericSubstitution(method, method.GenericParameters, typeArgs);
		var substitution = template.OwnerSubstitution?.WithInner(methodSubstitution) ?? methodSubstitution;
		var arguments = substitution.GetParameterArguments();
		var diagnosticStart = context.Diagnostics.Diagnostics.Count;
		var forwarded = call is null || scope is null
			? new Dictionary<string, IReadOnlyList<ProtocolConformanceEvidence>>(StringComparer.Ordinal)
			: CollectForwardedGenericEvidence(method, call, scope);
		var constraints = context.ProbeGenericConstraints(method.GenericParameters, method.GenericParameterConstraints, typeArgs, substitution, unit, forwarded);
		var failure = constraints
			.Where(result => !result.Passed)
			.Select(result => (BindingContext.GenericConstraintEvaluation?)result)
			.FirstOrDefault();
		var evidence = constraints
			.Where(result => result.Passed)
			.Select(result => result.ConstraintEvidence)
			.OfType<ConstraintEvidence>()
			.ToArray();
		var key = context.GetFunctionSpecializationKey(method, [template.OwnerType, .. typeArgs], evidence);
		var name = context.NormalizeGenericName(
			MonomorphizationIdentity.For(template.BaseMangledName, typeArgs.Select(type => type.Name)).CanonicalKey);

		// A declaration overload is a separate instance even when its generic arguments
		// coincide. Keep stable source signature discrimination only for overloaded slots.
		if (context.GenericExtensionMethodTemplates.TryGetValue(
			(template.OwnerType.Identity, template.BaseMangledName),
			out var siblings))
		{
			if (siblings.Count > 1)
			{
				var genericParameterList = string.Join(",", method.GenericParameters);
				var parameterList = string.Join(",", method.Parameters.Select(parameter => parameter.Type));
				var signature = $"{method.IsAssociated}:{method.Receiver}:{genericParameterList}:({parameterList})";
				name += "$overload$" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signature)));
			}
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
				{
					parameters.Add(new ParameterSymbol("this", context.GetReferenceType(template.OwnerType, method.Receiver == ReceiverContract.Refvar)));
				}

				foreach (var parameter in method.Parameters)
				{
					var type = ResolveRequiredSignatureType(parameter.Type, substitution, unit, parameter.Span);
					if (type is null)
						break;

					var bound = SubstituteParameter(parameter, type, substitution, unit);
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
					{
						symbol.IsMustUse = true;
					}
				}
			}
		}

		var diagnostics = context.Diagnostics.TakeSince(diagnosticStart);
		if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
		{
			symbol = null;
		}

		if (symbol is not null)
		{
			context.RecordSpecializationDemand(symbol, call);
		}

		var origins = genericArgumentOrigins ?? CreateExplicitOrigins(typeArgs.Count);
		var effective = BuildEffectiveCallable(method, unit, typeArgs, origins, substitution, symbol, constraints, policyRevision);

		return new ExtensionCandidate(template, key, unit, symbol, syntax.AsReadOnly(), arguments, substitution, constraints, failure, diagnostics, cached,
			origins, writtenArgumentCount, effective);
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
		if (!method.HasBody && context.ExternalPackageUnits.Contains(candidate.Unit))
		{
			ReportImportedTemplateBodyUnavailable(method.NameSpan, candidate.Unit, "extension method", method.Name);

			return null;
		}

		if (!TryBindParameterEvidence(method, symbol, candidate.BoundSubstitution, candidate.Constraints, candidate.Unit))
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
		var body = method.Body is { } methodBody
			? new GenericSyntaxCloner().RewriteBlock(methodBody)
			: null;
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
		context.RegisterGeneratedGenericSubstitution(declaration, candidate.BoundSubstitution);

		return symbol;
	}

	/// <summary>
	/// Counts the leading ordinary parameters that do not have declaration defaults.
	/// </summary>
	private static int CountRequiredParameters(IReadOnlyList<ParameterSyntax> parameters)
	{
		var required = 0;

		foreach (var parameter in parameters)
		{
			if (parameter.DefaultValue is not null)
				break;

			required++;
		}

		return required;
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

		var requiredCount = CountRequiredParameters(templateDecl.Parameters);
		if (argTypes.Count < requiredCount || argTypes.Count > templateDecl.Parameters.Count)
		{
			var message = $"Function '{call.FunctionName}' expects {templateDecl.Parameters.Count} argument(s) but received {argTypes.Count}";
			context.Diagnostics.Report(
				currentFileContext,
				call.Span,
				message,
				DiagnosticIds.FunctionExpectsArgumentSButReceived);

			return null;
		}

		// Canonical closed-contract identities bind each interface owner to its single
		// concrete representation; no written annotation spelling is used as a key.
		var ownerBindings = new List<(TypeIdentity Owner, TypeSymbol Concrete)>();
		var ownerValues = new Dictionary<TypeIdentity, TypeSymbol>();

		for (var i = 0; i < argTypes.Count; i++)
		{
			var param = templateDecl.Parameters[i];

			// Unwrap an optional ref/refvar prefix to discover the underlying interface name.
			var interfaceTypeName = UnwrapReferenceTypeName(param.Type);
			if (ResolveDefinitionType(interfaceTypeName, context.RequireFunctionTemplateUnit(templateDecl)) is not InterfaceTypeSymbol iface)
				continue;

			// For a ref/refvar interface parameter, the concrete argument arrives as a pointer;
			// substitute the referent type name so the ref/refvar wrapper is supplied by the
			// template's own parameter string (e.g. "refvar IShape" -> "refvar Rect").
			var concreteArg = argTypes[i];
			var concrete = concreteArg is PointerTypeSymbol pointer ? pointer.ReferencedType : concreteArg;

			// An argument that is itself interface-typed has no concrete representation to
			// monomorphize against (the interface is an abstract marker, not a value type).
			// Report a dedicated unresolved-concrete-type diagnostic instead of the misleading
			// "does not conform" message.
			if (concrete is InterfaceTypeSymbol)
			{
				var message = $"Interface parameter '{param.Name}' of function '{call.FunctionName}' cannot be resolved to a concrete conforming type; argument is abstract interface type '{concrete.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.InterfaceParameterOfFunctionCannotBeResolvedToAConcreteConfo);

				return null;
			}

			if (!interfaces.Conforms(concrete, iface))
			{
				var message = $"Type '{concrete.Name}' does not conform to interface '{iface.Name}' for parameter '{param.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.TypeDoesNotConformToInterfaceForParameter);

				return null;
			}

			// Same-owner enforcement uses canonical closed-contract identity so qualified and
			// aliased references agree; rewriting still uses the written spelling because generic
			// annotation keys are substituted by exact text match.
			var canonicalKey = iface.Identity;
			if (ownerValues.TryGetValue(canonicalKey, out var existing) && !existing.Equals(concrete))
			{
				var message = $"Interface parameter '{param.Name}' requires a single concrete type, but both '{existing.Name}' and '{concrete.Name}' were passed";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.InterfaceParameterRequiresASingleConcreteTypeButBothAndWereP);

				return null;
			}

			if (!ownerValues.ContainsKey(canonicalKey))
			{
				ownerValues.Add(canonicalKey, concrete);
				ownerBindings.Add((canonicalKey, concrete));
			}
		}

		if (ownerBindings.Count == 0)
			return null;

		return InstantiateDispatchFunction(templateDecl, templateName, ownerBindings);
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
		CallExpressionSyntax call,
		SymbolTable scope)
	{
		var callSpan = call.Span;
		var ownerBindings = new List<(TypeIdentity Owner, TypeSymbol Concrete)>();
		var ownerValues = new Dictionary<TypeIdentity, TypeSymbol>();
		var scalarSubstitution = context.CreateGenericSubstitution(templateDecl, templateDecl.GenericParameters, scalarTypeArguments);
		var definingUnit = context.RequireFunctionTemplateUnit(templateDecl);
		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		for (var i = 0; i < templateDecl.Parameters.Count && i < argTypes.Count; i++)
		{
			var param = templateDecl.Parameters[i];
			var annotation = param.Type;
			var interfaceTypeName = UnwrapReferenceTypeName(annotation);
			if (ResolveDefinitionType(interfaceTypeName, definingUnit, scalarSubstitution) is not InterfaceTypeSymbol iface)
				continue;

			var concreteArg = argTypes[i];
			var concrete = concreteArg is PointerTypeSymbol pointer ? pointer.ReferencedType : concreteArg;
			if (concrete is InterfaceTypeSymbol)
			{
				var message = $"Interface parameter '{param.Name}' cannot be resolved to a concrete conforming type; argument is abstract interface type '{concrete.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					callSpan,
					message,
					DiagnosticIds.InterfaceParameterOfFunctionCannotBeResolvedToAConcreteConfo);

				return null;
			}

			if (!interfaces.Conforms(concrete, iface))
			{
				var message = $"Type '{concrete.Name}' does not conform to interface '{iface.Name}' for parameter '{param.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					callSpan,
					message,
					DiagnosticIds.TypeDoesNotConformToInterfaceForParameter);

				return null;
			}

			var canonicalKey = iface.Identity;
			if (ownerValues.TryGetValue(canonicalKey, out var existing) && !existing.Equals(concrete))
			{
				var message = $"Interface parameter '{param.Name}' requires a single concrete type, but both '{existing.Name}' and '{concrete.Name}' were passed";
				context.Diagnostics.Report(
					currentFileContext,
					callSpan,
					message,
					DiagnosticIds.InterfaceParameterRequiresASingleConcreteTypeButBothAndWereP);

				return null;
			}

			if (!ownerValues.ContainsKey(canonicalKey))
			{
				ownerValues.Add(canonicalKey, concrete);
				ownerBindings.Add((canonicalKey, concrete));
			}
		}

		// Resolve obligations before publishing the selected signature or demanding a body.
		// Only the scalar substitution is valid for these declaration-bound requirements.
		var forwarded = CollectForwardedGenericEvidence(templateDecl, call, scope);
		var constraints = context.ProbeGenericConstraints(
			templateDecl.GenericParameters,
			templateDecl.GenericParameterConstraints,
			scalarTypeArguments,
			scalarSubstitution,
			definingUnit,
			forwarded);
		var failures = constraints
			.Where(result => !result.Passed)
			.ToArray();
		if (failures.Length > 0)
		{
			foreach (var failure in failures)
			{
				context.ReportConstraintFailure(failure, definingUnit, templateDecl.Span);
			}

			return null;
		}

		var evidence = constraints
			.Select(result => result.ConstraintEvidence)
			.OfType<ConstraintEvidence>()
			.ToArray();

		return InstantiateDispatchFunction(
			templateDecl,
			templateMangledName,
			ownerBindings,
			scalarTypeArguments,
			evidence: evidence,
			scalarConstraints: constraints);
	}

	/// <summary>
	/// Registers, substitutes, and validates the shared monomorphized body used by interface and protocol dispatch.
	/// </summary>
	private FunctionSymbol? InstantiateDispatchFunction(
		FunctionDeclarationSyntax templateDecl,
		string templateMangledName,
		IReadOnlyList<(TypeIdentity Owner, TypeSymbol Concrete)> ownerBindings,
		IReadOnlyList<TypeSymbol>? scalarTypeArguments = null,
		IReadOnlyList<ConstraintEvidence>? evidence = null,
		IReadOnlyDictionary<string, IReadOnlyList<(string Member, FunctionSymbol Implementation)>>? parameterWitnesses = null,
		IReadOnlyDictionary<string, IReadOnlyList<ProtocolConformanceEvidence>>? parameterProofs = null,
		IReadOnlyList<BindingContext.GenericConstraintEvaluation>? scalarConstraints = null)
	{
		// Key the specialization by ordered scalar parameters followed by owner bindings
		// in declared parameter appearance order. Canonical owner identities distinguish
		// same-spelled annotations while retaining explicit/inferred/alias convergence.
		IReadOnlyList<TypeSymbol> scalarArguments = scalarTypeArguments ?? [];
		var orderedIdentityArguments = scalarArguments
			.Concat(ownerBindings.Select(entry => entry.Concrete))
			.ToArray();
		var key = context.GetFunctionSpecializationKey(templateDecl, orderedIdentityArguments, evidence);
		var baseName = context.NormalizeGenericName(
			MonomorphizationIdentity.For(templateMangledName, orderedIdentityArguments.Select(typeArgument => typeArgument.Name)).CanonicalKey);
		var instName = context.GetEvidenceSpecializationName(baseName, evidence);
		if (context.TryGetFunctionSpecialization(key, instName, templateDecl, out var existing))
			return existing;

		var templateUnit = context.RequireFunctionTemplateUnit(templateDecl);
		if (!templateDecl.HasBody && context.ExternalPackageUnits.Contains(templateUnit))
		{
			ReportImportedTemplateBodyUnavailable(templateDecl.NameSpan, templateUnit, "dispatch function", CallableDisplayName(templateDecl, templateMangledName));

			return null;
		}

		// Capture the diagnostic baseline before signature/body work so failed dispatch
		// specializations are never promoted to Ready.
		var errorsBefore = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

		var boundSubstitution = context.CreateGenericSubstitution(templateDecl, templateDecl.GenericParameters, scalarArguments);

		foreach (var (subject, replacement) in ownerBindings)
		{
			boundSubstitution = boundSubstitution.WithBoundType(subject, replacement);
		}

		var returnType = ResolveDispatchSignatureType(templateDecl.ReturnType, boundSubstitution, templateUnit, templateDecl.NameSpan);
		if (returnType is null)
			return null;

		var parameters = new List<ParameterSymbol>();
		var instParameters = new List<ParameterSyntax>();

		for (var index = 0; index < templateDecl.Parameters.Count; index++)
		{
			var param = templateDecl.Parameters[index];
			var paramType = ResolveDispatchSignatureType(param.Type, boundSubstitution, templateUnit, param.Span);
			if (paramType is null)
				return null;

			var substituted = SubstituteParameter(param, paramType, boundSubstitution, templateUnit);
			parameters.Add(substituted.Symbol);
			instParameters.Add(substituted.Syntax);
		}

		var instSymbol = new FunctionSymbol(instName, returnType, parameters)
		{
			Visibility = templateDecl.Visibility,
			SafetyTier = templateDecl.Modifier ?? SafetyTier.Safe,
			IsContractDispatchSpecialization = ownerBindings.Count > 0
		};

		instSymbol.DeclaringUnit = templateUnit;

		if (scalarConstraints is not null)
		{
			var evidenceBound = TryBindParameterEvidence(
				templateDecl,
				instSymbol,
				boundSubstitution,
				scalarConstraints,
				templateUnit);
			if (!evidenceBound)
				return null;
		}

		context.SetMonomorphizationState(instSymbol, MonomorphizationState.DefinitionRegistered);
		context.RegisterFunctionSpecialization(key, instSymbol);
		// Signature publication is separate from body validation and verification.
		context.SetMonomorphizationState(instSymbol, MonomorphizationState.SignatureReady);

		var instBody = templateDecl.Body is { } templateBody
			? new GenericSyntaxCloner().RewriteBlock(templateBody)
			: null;
		var instDecl = new FunctionDeclarationSyntax(
			templateDecl.Span,
			returnType.Name,
			instName,
			[],
			instParameters,
			instBody,
			modifier: templateDecl.Modifier,
			visibility: templateDecl.Visibility,
			bindingKind: templateDecl.BindingKind);

		context.RegisterGeneratedFunction(instDecl, instSymbol);
		context.RegisterGeneratedGenericSubstitution(instDecl, boundSubstitution);

		context.SymbolUnits[instName] = templateUnit;

		var instResolutionUnit = context.SymbolUnits.TryGetValue(instName, out var instUnit) ? instUnit : context.CurrentUnit;
		using var resolution = context.EnterResolutionEnvironment(instResolutionUnit);

		try
		{
			// The selected signature is ready. Bound further body demands with one
			// balanced budget frame.
			if (!context.TryEnterGenericBodyInstantiation(instName, templateDecl.Span))
			{
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Failed);

				return instSymbol;
			}

			try
			{
				using var substitutionScope = context.EnterGenericSubstitution(boundSubstitution);
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.BodyComputing);
				context.SpecializationBodyValidationObserver?.Invoke(instSymbol);
				var localScope = new SymbolTable(context.Globals);

				foreach (var parameter in parameters)
				{
					localScope.Declare(new VariableSymbol(parameter.Name, parameter.Type, parameter.Type is PointerTypeSymbol { IsMutable: true })
					{
						IsInitialized = true,
						Origin = OriginKind.Parameter,
						ProtocolWitnesses = parameterWitnesses?.GetValueOrDefault(parameter.Name) ?? parameter.ProtocolWitnesses,
						ProtocolProofs = parameterProofs?.GetValueOrDefault(parameter.Name) ?? parameter.ProtocolProofs
					});
				}

				validateBlock(instBody, localScope, instDecl);

				// Complete the transaction for the dispatch specialization.
				var state = context.Diagnostics.Diagnostics.Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) > errorsBefore
					? MonomorphizationState.Failed
					: MonomorphizationState.BodyBound;
				context.SetMonomorphizationState(instSymbol, state);
			}
			finally
			{
				context.ExitGenericBodyInstantiation();
			}
		}
		catch (OperationCanceledException)
		{
			context.SetMonomorphizationState(instSymbol, MonomorphizationState.Cancelled);
			context.DiscardFunctionSpecialization(key, instName, instSymbol);

			throw;
		}
		catch (Exception)
		{
			context.SetMonomorphizationState(instSymbol, MonomorphizationState.Failed);
			context.DiscardFunctionSpecialization(key, instName, instSymbol);

			throw;
		}
		finally
		{
			var lifecycle = context.GetSpecializationLifecycle(instSymbol);
			if (lifecycle is MonomorphizationState.DefinitionRegistered or MonomorphizationState.SignatureComputing
				or MonomorphizationState.SignatureReady or MonomorphizationState.BodyComputing)
			{
				context.SetMonomorphizationState(instSymbol, MonomorphizationState.Failed);
			}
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

		var requiredCount = CountRequiredParameters(templateDecl.Parameters);
		if (argTypes.Count < requiredCount || argTypes.Count > templateDecl.Parameters.Count)
		{
			var message = $"Function '{call.FunctionName}' expects {templateDecl.Parameters.Count} argument(s) but received {argTypes.Count}";
			context.Diagnostics.Report(
				currentFileContext,
				call.Span,
				message,
				DiagnosticIds.FunctionExpectsArgumentSButReceived);

			return null;
		}

		// Conforming concrete types whose protocol defaults must be materialized
		// before the body is validated (so inherited-member calls resolve).
		var selectedEvidence = new List<(string Parameter, TypeSymbol Subject, ProtocolConformanceEvidence Proof)>();
		var definingUnit = context.RequireFunctionTemplateUnit(templateDecl);
		var ownerBindings = new List<(TypeIdentity Owner, TypeSymbol Concrete)>();
		var ownerValues = new Dictionary<TypeIdentity, TypeSymbol>();

		// Each protocol-typed parameter binds its canonical protocol owner to the selected concrete type.
		for (var i = 0; i < argTypes.Count; i++)
		{
			var param = templateDecl.Parameters[i];

			// Unwrap an optional ref/refvar prefix to discover the underlying protocol name.
			var protocolTypeName = UnwrapReferenceTypeName(param.Type);
			if (ResolveDefinitionType(protocolTypeName, definingUnit) is not ProtocolTypeSymbol proto)
				continue;

			// For a ref/refvar protocol parameter, the concrete argument arrives as a pointer;
			// substitute the referent type name so ref/refvar is supplied by the template's
			// own parameter string (e.g. "refvar IShape" -> "refvar Rect").
			var concreteArg = argTypes[i];
			var concrete = concreteArg is PointerTypeSymbol pointer ? pointer.ReferencedType : concreteArg;
			if (concrete is ProtocolTypeSymbol or InterfaceTypeSymbol)
			{
				var message = $"Protocol parameter '{param.Name}' of function '{call.FunctionName}' cannot be resolved to a concrete conforming type; argument is abstract protocol type '{concrete.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.ProtocolParameterOfFunctionCannotBeResolvedToAConcreteConfor);

				return null;
			}

			var forwarded = GetArgumentProofs(call.Arguments[i], scope);
			var hasUniqueEvidence = protocols.TryResolveDispatchEvidence(concrete, proto, forwarded, out var proof);
			if (proof is null)
			{
				var message = $"Type '{concrete.Name}' does not structurally conform to protocol '{proto.Name}' for parameter '{param.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.TypeDoesNotStructurallyConformToProtocolForParameter);

				return null;
			}

			// Protocol `for ...` requires-clause (lazy, at the dispatch call site):
			// the concrete type must itself satisfy the named contract. Missing or
			// unresolvable constraints are treated conservatively as non-conforming.
			if (proto.Constraint is not null && !protocols.SatisfiesConstraint(concrete, proto.Constraint, proto))
			{
				var message = $"Type '{concrete.Name}' does not satisfy the requires-clause '{proto.Constraint}' of protocol '{proto.Name}'.";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.TypeDoesNotSatisfyTheRequiresClauseOfProtocol);

				return null;
			}

			if (!hasUniqueEvidence)
			{
				var ambiguousMember = FindAmbiguousMemberName(proto, proof);
				var message = $"Ambiguous implementation of '{ambiguousMember}' for protocol '{proto.Name}' on type '{concrete.Name}': multiple extension methods match the required signature.";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.AmbiguousImplementationOfForProtocolOnTypeMultipleExtensionM);

				return null;
			}

			if (ownerValues.TryGetValue(proto.Identity, out var existing) && !existing.Equals(concrete))
			{
				var message = $"Protocol parameter '{param.Name}' requires a single concrete type, but both '{existing.Name}' and '{concrete.Name}' were passed";
				context.Diagnostics.Report(
					currentFileContext,
					call.Span,
					message,
					DiagnosticIds.ProtocolParameterRequiresASingleConcreteTypeButBothAndWerePa);

				return null;
			}

			if (!ownerValues.ContainsKey(proto.Identity))
			{
				ownerValues.Add(proto.Identity, concrete);
				ownerBindings.Add((proto.Identity, concrete));
			}

			selectedEvidence.Add((param.Name, concrete, proof));
		}

		if (ownerBindings.Count == 0)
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
					var message = $"Cannot resolve the selected implementation of '{witness.Requirement.Name}'.";
					context.Diagnostics.Report(
						currentFileContext,
						call.Span,
						message,
						DiagnosticIds.CannotResolveTheSignatureOfForTheGivenTypeArguments);

					return null;
				}

				members.Add((witness.Requirement.Name, implementation));
			}

			parameterWitnesses.Add(parameter, members.AsReadOnly());
		}

		var dispatchEvidence = selectedEvidence
			.Select(entry => context.CreateProtocolConstraintEvidence(entry.Subject, entry.Proof))
			.ToArray();

		return InstantiateDispatchFunction(
			templateDecl,
			templateName,
			ownerBindings,
			evidence: dispatchEvidence,
			parameterWitnesses: parameterWitnesses,
			parameterProofs: selectedEvidence.ToDictionary(
				entry => entry.Parameter,
				entry => (IReadOnlyList<ProtocolConformanceEvidence>)[entry.Proof]));
	}

	/// <summary>
	/// Finds the first protocol member that has no matching witness in the selected conformance proof.
	/// </summary>
	/// <param name="protocol">
	/// The protocol whose required members are scanned.
	/// </param>
	/// <param name="proof">
	/// The selected conformance proof whose witness list is checked.
	/// </param>
	/// <returns>
	/// The ambiguous member name, or <see langword="null"/> when every member has a witness.
	/// </returns>
	private static string? FindAmbiguousMemberName(ProtocolTypeSymbol protocol, ProtocolConformanceEvidence proof)
	{
		foreach (var member in protocol.Members)
		{
			if (!proof.Members.Any(witness => ReferenceEquals(witness.Requirement, member)))
				return member.Name;
		}

		return null;
	}

	/// <summary>
	/// Creates the ordered explicit-origin array used when callers omit generic argument origins.
	/// </summary>
	/// <param name="count">
	/// The number of concrete generic arguments.
	/// </param>
	/// <returns>
	/// An array containing that many explicit argument origins.
	/// </returns>
	private static IReadOnlyList<GenericArgumentOrigin> CreateExplicitOrigins(int count)
	{
		var origins = new GenericArgumentOrigin[count];

		for (var index = 0; index < origins.Length; index++)
		{
			origins[index] = GenericArgumentOrigin.Explicit;
		}

		return origins;
	}

	/// <summary>
	/// Removes an optional <c>ref</c> or <c>refvar</c> prefix from a written parameter type name.
	/// </summary>
	/// <param name="annotation">
	/// The written type annotation to unwrap.
	/// </param>
	/// <returns>
	/// The underlying type name without the reference prefix.
	/// </returns>
	private static string UnwrapReferenceTypeName(string annotation)
	{
		if (annotation.StartsWith("refvar ", StringComparison.Ordinal))
			return annotation[7..];

		if (annotation.StartsWith("ref ", StringComparison.Ordinal))
			return annotation[4..];

		return annotation;
	}

	/// <summary>
	/// Materializes one parameter for a concrete specialization, including its declaration-bound
	/// canonical default bound under the structured substitution of the selected declaration.
	/// </summary>
	private (ParameterSymbol Symbol, ParameterSyntax Syntax) SubstituteParameter(
		ParameterSyntax parameter,
		TypeSymbol parameterType,
		BindingContext.GenericSubstitution substitution,
		CompilationUnitSyntax? declaringUnit)
	{
		var defaultExpression = parameter.DefaultValue is null
			? null
			: new GenericSyntaxCloner().RewriteExpression(parameter.DefaultValue);
		var syntax = new ParameterSyntax(
			parameter.Span,
			parameterType.Name,
			parameter.Name,
			parameter.Attributes,
			defaultExpression)
		{
			ImportedDefault = parameter.ImportedDefault
		};

		using var resolution = declaringUnit is null ? null : context.EnterResolutionEnvironment(declaringUnit);
		using var substitutionScope = context.EnterGenericSubstitution(substitution);
		var boundDefault = DefaultArgumentBinder.Bind(syntax, parameterType, context);

		return (new ParameterSymbol(parameter.Name, parameterType, boundDefault) { DeclarationSpan = parameter.Span }, syntax);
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
			var message = $"Cannot resolve type '{typeName}'.";
			context.Diagnostics.Report(
				context.FileContexts[declaringUnit],
				span,
				message,
				DiagnosticIds.CannotResolveType);
		}

		return type;
	}

	/// <summary>
	/// Binds the written signature with the declaration's structured substitution, including
	/// selected concrete contract owners. Reference qualifiers survive the projection without
	/// resolving rendered names.
	/// </summary>
	private TypeSymbol? ResolveDispatchSignatureType(string typeName, BindingContext.GenericSubstitution substitution,
		CompilationUnitSyntax declaringUnit, TextSpan span)
	{
		var type = ResolveDefinitionType(typeName, declaringUnit, substitution);
		if (type is null)
		{
			var message = $"Cannot resolve type '{typeName}'.";
			context.Diagnostics.Report(
				context.FileContexts[declaringUnit],
				span,
				message,
				DiagnosticIds.CannotResolveType);

			return null;
		}

		return type;
	}

	/// <summary>
	/// Resolves a substituted spelling under the defining unit, restoring the
	/// caller's namespace and imports even if resolution fails.
	/// </summary>
	private TypeSymbol? ResolveDefinitionType(string typeName, CompilationUnitSyntax declaringUnit, BindingContext.GenericSubstitution? substitution = null)
	{
		using var resolution = context.EnterResolutionEnvironment(declaringUnit);

		return context.ResolveType(typeName, substitution);
	}
}
