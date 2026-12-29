using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Registers global variables and enforces declaration-time rules for constant initialization,
/// delegate nullability, and public multi-word storage.
/// </summary>
internal sealed class GlobalVariableRegistrar(BindingContext context)
{
	private const int MaxConstantExpressionDepth = 256;

	private readonly AttributeValidator _attributes = new(context);

	/// <summary>
	/// Validates and registers one global variable in the qualified and short-name symbol indexes.
	/// </summary>
	public void Declare(GlobalVariableDeclarationSyntax globalDeclaration)
	{
		// Reject 'global var ref/refvar ...': reference types use ref/refvar directly, not var.
		if (globalDeclaration.IsMutable && globalDeclaration.Type is not null && globalDeclaration.Type.StartsWith("ref"))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Cannot use 'var' with reference type in global declaration. Use 'global ref' or 'global refvar' instead.";
			context.Diagnostics.Report(
				currentFileContext,
				globalDeclaration.Span,
				message,
				DiagnosticIds.CannotUseVarWithReferenceTypeInGlobalDeclarationUseGlobalRef);

			return;
		}

		var type = context.ResolveType(globalDeclaration.Type ?? string.Empty);
		if (type is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown type '{globalDeclaration.Type}' in global variable '{globalDeclaration.Name}'.";
			context.Diagnostics.Report(
				currentFileContext,
				globalDeclaration.Span,
				message,
				DiagnosticIds.UnknownTypeInGlobalVariable);

			return;
		}

		var qualifiedName = context.GetMangledName(globalDeclaration.Name, context.CurrentNamespace);
		if (context.GlobalsByQualifiedName.TryGetValue(qualifiedName, out var existing))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var conflict = context.DescribeProducerConflict(existing.DeclaringUnit, context.CurrentUnit);
			var message = $"Duplicate definition of global variable '{globalDeclaration.Name}'.";

			if (conflict is not null)
			{
				message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
			}

			context.Diagnostics.Report(
				currentFileContext,
				globalDeclaration.Span,
				message,
				DiagnosticIds.DuplicateDefinitionOfGlobalVariable);

			return;
		}

		// Imported foreign globals: storage lives in an external native library. The declaration
		// never allocates or initializes storage — it binds an external mutable data symbol that is
		// read-only at the Cvolo source level but deliberately NOT an LLVM constant.
		if (globalDeclaration.IsForeign)
		{
			DeclareForeignGlobal(globalDeclaration, type, qualifiedName);

			return;
		}

		if (FindInvalidNumericInitializer(globalDeclaration.Initializer) is { } invalid)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var diagnosticId = invalid.DiagnosticId == DiagnosticIds.DivisionByZeroConstant
				? DiagnosticIds.ConstantIntegerDivisionByZero
				: invalid.DiagnosticId ?? DiagnosticIds.GlobalInitializerNotConstant;
			var message = diagnosticId == DiagnosticIds.ConstantIntegerDivisionByZero
				? $"Division by zero in constant initializer for global variable '{globalDeclaration.Name}'."
				: $"Invalid constant initializer for global variable '{globalDeclaration.Name}': {invalid.Reason}";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, diagnosticId);

			return;
		}

		// §16: safe delegates are non-null / non-default-initializable; a delegate-typed
		// global must carry an explicit initializer, and 'null' is never a legal value.
		// Native delegates are plain function pointers: implicit global zero-initialization is legal.
		// An explicit source-level `null` expression is still an unsafe operation and is validated
		// by SafetyPass; no native-delegate exception is granted here.
		if (type is DelegateTypeSymbol { IsNative: true })
		{
			if (globalDeclaration.Initializer is NullLiteralExpressionSyntax or DefaultExpressionSyntax)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Explicit null/default initialization of native delegate global '{globalDeclaration.Name}' requires unsafe executable initialization.";
				context.Diagnostics.Report(
					currentFileContext,
					globalDeclaration.Initializer.Span,
					message,
					DiagnosticIds.NullForNativeDelegate);

				return;
			}
		}

		if (type is DelegateTypeSymbol { IsNative: false })
		{
			if (globalDeclaration.Initializer is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Global delegate '{globalDeclaration.Name}' requires an initializer; delegates are non-null and cannot be default-initialized.";
				context.Diagnostics.Report(
					currentFileContext,
					globalDeclaration.Span,
					message,
					DiagnosticIds.GlobalDelegateRequiresAnInitializerDelegatesAreNonNullAndCan);

				return;
			}

			if (globalDeclaration.Initializer is NullLiteralExpressionSyntax)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Cannot initialize delegate '{globalDeclaration.Name}' with 'null'; delegates are non-null values.";
				context.Diagnostics.Report(
					currentFileContext,
					globalDeclaration.Initializer.Span,
					message,
					DiagnosticIds.NullLiteralForDelegate);

				return;
			}
		}

		// Globals may reference a function group when the slot is delegate-typed; the actual
		// conversion is resolved and recorded during validation for the emitter.
		var isFunctionGroupReference = type is DelegateTypeSymbol && globalDeclaration.Initializer is IdentifierExpressionSyntax;
		if (!isFunctionGroupReference)
		{
			if (!IsCompileTimeConstant(globalDeclaration.Initializer))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Global variable '{globalDeclaration.Name}' must be initialized with a compile-time constant.";
				context.Diagnostics.Report(
					currentFileContext,
					globalDeclaration.Span,
					message,
					DiagnosticIds.GlobalInitializerNotConstant);

				return;
			}

			if (globalDeclaration.Initializer is DefaultExpressionSyntax globalDefault)
			{
				if (!ValidateDefaultGlobalInitializer(globalDeclaration, globalDefault))
					return;
			}
		}

		if (globalDeclaration.Initializer is not null && type is not DelegateTypeSymbol)
		{
			if (!IsInitializerCompatible(type, globalDeclaration.Initializer))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var initializerType = GetConstantInitializerType(globalDeclaration.Initializer)?.Name ?? "<unknown>";
				var message = $"Cannot initialize variable of type '{type.Name}' with value of type '{initializerType}'";
				context.Diagnostics.Report(
					currentFileContext,
					globalDeclaration.Initializer.Span,
					message,
					DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);

				return;
			}
		}

		// CVL1036 (§TBAA): a multi-word container exposed with module-wide (ABI) visibility
		// invites unsynchronized 16-byte register tearing. Single-word public scalars and small
		// (<9 byte) aggregates are fine; anything wider must live behind a Lock/Mutex wrapper.
		// A deferred SDK declaration is not a newly published definition in this
		// module. Its producer owns the global synchronization validation.
		if (ShouldReportMultiWordPublicGlobal(globalDeclaration, type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Shared multi-word container '{globalDeclaration.Name}' cannot be exposed publicly without synchronization. Potential 16-byte register tearing and Type Confusion detected. Wrap the global in a 'Lock' or 'Mutex'.";
			context.Diagnostics.Report(
				currentFileContext,
				globalDeclaration.Span,
				message,
				DiagnosticIds.MultiWordPublicGlobal);
		}

		// Reference globals are inherently reassignable mutable references.
		var isReferenceType = globalDeclaration.Type is not null && globalDeclaration.Type.StartsWith("ref");
		var symbol = new VariableSymbol(globalDeclaration.Name, type, isMutable: globalDeclaration.IsMutable || isReferenceType)
		{
			IsInitialized = true,
			IsGlobal = true,
			Origin = OriginKind.Global,
			Visibility = globalDeclaration.Visibility,
			DeclaringUnit = context.CurrentUnit,
			DeclaringNamespace = context.CurrentNamespace
		};
		context.GlobalsByQualifiedName[qualifiedName] = symbol;

		if (!context.GlobalsByShortName.TryGetValue(globalDeclaration.Name, out var shortNameList))
		{
			shortNameList = [];
			context.GlobalsByShortName[globalDeclaration.Name] = shortNameList;
		}

		shortNameList.Add(symbol);
		context.GlobalVariables.Add((globalDeclaration, symbol));
	}

	/// <summary>
	/// Validates a typed default initializer for a global variable and reports formation failures.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the default initializer is valid; otherwise <see langword="false"/>.
	/// </returns>
	private bool ValidateDefaultGlobalInitializer(GlobalVariableDeclarationSyntax globalDeclaration, DefaultExpressionSyntax globalDefault)
	{
		// A typed global default must pass the same formation rules as a local
		// one — void/ref/raw-pointer/ineligible aggregates are rejected here so that
		// 'global void* p = default(void*)' cannot slip past the LLVM constant-null lowering.
		var defaultType = context.ResolveType(globalDefault.TypeName ?? string.Empty);
		if (defaultType is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown type '{globalDefault.TypeName}' in default expression for global '{globalDeclaration.Name}'.";
			context.Diagnostics.Report(
				currentFileContext,
				globalDefault.Span,
				message,
				DiagnosticIds.UnknownTypeInDefaultExpression);

			return false;
		}

		var fileContext = context.FileContexts[context.CurrentUnit!];

		// An imported aggregate's verdict comes from the producer certificate, never
		// from re-parsing Sector 1 fields. Eligible -> analyze as a local root; Ineligible ->
		// the producer cause; absent/stale -> Unverified.
		var hasImportedCertificate = ImportedDefaultCertificateResolver.TryResolve(
			context,
			defaultType,
			out var eligible,
			out var certificateReason,
			out var fingerprintMatches);
		if (hasImportedCertificate)
		{
			if (!fingerprintMatches)
			{
				var message = $"Type '{defaultType.Name}' has no verified defaultability proof for this build in global '{globalDeclaration.Name}'; the producer certificate does not match the imported type layout.";
				context.Diagnostics.Report(
					fileContext,
					globalDefault.Span,
					message,
					DiagnosticIds.ImportedDefaultProofUnavailable);

				return false;
			}

			if (!eligible)
			{
				var message = $"Type '{defaultType.Name}' cannot be default-initialized in global '{globalDeclaration.Name}': {certificateReason ?? "the producing package marked it ineligible"}";
				context.Diagnostics.Report(
					fileContext,
					globalDefault.Span,
					message,
					DiagnosticIds.DefaultNotAllowedForType);

				return false;
			}

			var localRoot = defaultType;
			var certifiedPlan = context.Defaultability.GetDefaultPlan(
				defaultType,
				GeneralFormationContext.Instance,
				SafetyTier.Safe,
				candidateType => !ReferenceEquals(candidateType, localRoot)
					&& ImportedDefaultCertificateResolver.IsImported(context, candidateType));
			if (!certifiedPlan.IsEligible)
			{
				ReportGlobalDefaultFailure(fileContext, globalDeclaration, globalDefault, defaultType, certifiedPlan);

				return false;
			}
		}
		else
		{
			var plan = context.Defaultability.GetDefaultPlan(
				defaultType,
				GeneralFormationContext.Instance,
				SafetyTier.Safe,
				candidateType => ImportedDefaultCertificateResolver.IsImported(context, candidateType));
			if (!plan.IsEligible)
			{
				ReportGlobalDefaultFailure(fileContext, globalDeclaration, globalDefault, defaultType, plan);

				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Reports whether a public non-legacy multi-word global requires the CVL1036 synchronization diagnostic.
	/// </summary>
	private bool ShouldReportMultiWordPublicGlobal(GlobalVariableDeclarationSyntax globalDeclaration, TypeSymbol type)
	{
		if (context.IsDeferredImplementation(context.CurrentUnit!))
			return false;

		if (context.CurrentUnit?.Context.Origin is SourceOrigin.BaseSdk or SourceOrigin.SystemSdk)
			return false;

		if (context.LegacyVisibility)
			return false;

		if (globalDeclaration.Visibility != Visibility.Public)
			return false;

		return IsMultiWordContainer(type);
	}

	/// <summary>
	/// Reports whether every field of a struct initializer is compatible with the corresponding field type.
	/// </summary>
	private bool IsInitializerCompatible(TypeSymbol targetType, ExpressionSyntax initializer)
	{
		if (targetType is StructTypeSymbol structType && initializer is StructInitializationExpressionSyntax structInitializer)
		{
			foreach (var member in structInitializer.Initializers)
			{
				// A bare 'default' field slot is target-typed to the field by contextual
				// default binding (validated later); no independent constant type to compare.
				if (member.Expression is DefaultExpressionSyntax { TypeName: null })
					continue;

				var field = structType.FindField(member.MemberName);
				// Unknown and duplicate member names are diagnosed deterministically
				// by global formation planning; keep declaration compatibility focused
				// on the known field types.
				if (field is null)
					continue;

				if (!IsInitializerCompatible(field.Type, member.Expression))
					return false;
			}

			return true;
		}

		var sourceType = GetConstantInitializerType(initializer);
		if (sourceType is null)
			return false;

		return NumericConversionSemantics.IsImplicitConversionAllowed(targetType, sourceType, initializer, context);
	}

	/// <summary>
	/// Returns the declaration-time source type of an initializer for compatibility diagnostics.
	/// </summary>
	/// <remarks>
	/// The shared typed evaluator owns source typing for admitted scalar initializers.
	/// Declaration literals outside that scalar domain retain their explicit compatibility projection.
	/// </remarks>
	private TypeSymbol? GetConstantInitializerType(ExpressionSyntax initializer)
	{
		if (initializer is NullLiteralExpressionSyntax)
			return TypeSymbol.Null;

		if (initializer is DefaultExpressionSyntax defaultExpression)
			return defaultExpression.TypeName is null ? null : context.ResolveType(defaultExpression.TypeName);

		if (ResolveCastType(initializer) is EnumTypeSymbol enumCastType)
			return enumCastType;

		var result = ConstantExpressionEvaluator.Evaluate(initializer, context, IntegerConstantPolicy.GlobalInitializer);
		if (result is IntegerConstant integer)
			return integer.Type;

		if (result is FloatingConstant floating)
			return floating.Type;

		if (result is BooleanConstant)
			return TypeSymbol.Bool;

		if (result is EnumConstant enumConstant)
			return ResolveEnumConstantType(initializer) ?? context.ResolveType(enumConstant.TypeName);

		// Non-scalar structural operands around default/null are not part of
		// the typed constant domain, but retain their established compatibility
		// type for the declaration diagnostic.
		if (initializer is UnaryExpressionSyntax { Operator: "+" or "-", Operand: var operand })
			return GetConstantInitializerType(operand);

		if (ResolveCastType(initializer) is { } castType)
			return castType;

		return null;
	}

	/// <summary>
	/// Resolves the target type of a cast-like unary initializer when its operator names a type.
	/// </summary>
	private TypeSymbol? ResolveCastType(ExpressionSyntax initializer)
	{
		if (initializer is not UnaryExpressionSyntax unaryExpression)
			return null;

		if (!NumericConversionSemantics.TryParseCastOperator(unaryExpression.Operator, out var castTypeName))
			return null;

		return context.ResolveType(castTypeName);
	}

	/// <summary>
	/// Reports a failed global default formation with the same diagnostic taxonomy as the local
	/// expression path.
	/// </summary>
	private void ReportGlobalDefaultFailure(
		CompilationContext fileContext,
		GlobalVariableDeclarationSyntax globalDeclaration,
		DefaultExpressionSyntax initializer,
		TypeSymbol defaultType,
		DefaultPlan plan)
	{
		var diagnosticId = plan.State == DefaultabilityState.Unverified
			? DiagnosticIds.ImportedDefaultProofUnavailable
			: defaultType is RawPointerTypeSymbol
				? DiagnosticIds.RawPointerDefaultRequiresUnsafeOrEmbedded
				: DiagnosticIds.DefaultNotAllowedForType;
		var message = $"Type '{defaultType.Name}' cannot be default-initialized in global '{globalDeclaration.Name}': {plan.Reason}";
		context.Diagnostics.Report(fileContext, initializer.Span, message, diagnosticId);
	}

	/// <summary>
	/// Registers a standalone imported foreign global (standalone <c>extern "C" global ...</c>).
	/// The declaration binds external storage; it never allocates or initializes anything.
	/// </summary>
	private void DeclareForeignGlobal(GlobalVariableDeclarationSyntax globalDeclaration, TypeSymbol type, string qualifiedName)
	{
		if (globalDeclaration.Initializer is not null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Imported foreign global '{globalDeclaration.Name}' cannot declare an initializer; its storage is external to the program.";
			context.Diagnostics.Report(
				currentFileContext,
				globalDeclaration.Initializer.Span,
				message,
				DiagnosticIds.ForeignGlobalInitializer);

			return;
		}

		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{type.Name}' is resource-bearing and cannot be foreign storage.";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.NativeAbiResourceBearing);

			return;
		}

		if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{type.Name}' contains an enum without explicit ABI storage.";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.NativeEnumRequiresExplicitStorage);

			return;
		}

		if (!NativeAbiRepresentability.IsNativeAbiRepresentable(type, NativeAbiPosition.ForeignGlobalStorage))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var hint = NativeAbiRepresentability.SequentialLayoutHint(type, NativeAbiPosition.ForeignGlobalStorage);
			var message = $"Type '{type.Name}' is not representable at the C ABI boundary as foreign global storage.{hint}";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.ForeignGlobalNotAbiSafe);

			return;
		}

		if (ReferenceEquals(type, TypeSymbol.String))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = "Type 'string' cannot be used as foreign global storage; use 'char*' or a fixed array of byte instead.";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.ForeignGlobalNotAbiSafe);

			return;
		}

		string? importName = null;
		string? libraryName = null;
		string? winPath = null;
		string? linuxPath = null;
		string? macPath = null;
		var sawImportName = false;
		var sawLibraryImport = false;

		foreach (var attribute in globalDeclaration.Attributes)
		{
			var key = _attributes.NormalizeName(attribute.Name);
			switch (key)
			{
				case "LibraryImport":
					if (sawLibraryImport)
					{
						var duplicateMessage = "Duplicate attribute '[LibraryImport]'.";
						ReportDiagnostic(attribute, duplicateMessage, DiagnosticIds.DuplicateAttributeLibraryImport);

						continue;
					}

					sawLibraryImport = true;
					(libraryName, winPath, linuxPath, macPath) = _attributes.ExtractLibraryImport(
						attribute,
						libraryName,
						winPath,
						linuxPath,
						macPath);

					if (libraryName is not null)
					{
						context.NativeLibraries[libraryName] = new NativeLibraryInfo(libraryName, winPath, linuxPath, macPath);
						context.RecordNativeLibraryUsage(libraryName);
					}

					break;

				case "ImportName":
					if (sawImportName)
					{
						var duplicateMessage = "Duplicate attribute '[ImportName]'.";
						ReportDiagnostic(attribute, duplicateMessage, DiagnosticIds.DuplicateAttributeImportName);

						continue;
					}

					sawImportName = true;
					importName = _attributes.ExtractImportName(attribute);

					break;

				case null:
					var unknownMessage = $"Unknown attribute '{attribute.Name}'; it will be ignored.";
					ReportWarning(attribute, unknownMessage, DiagnosticIds.UnknownAttribute);

					break;

				default:
					var attributeMessage = $"Attribute '[{key}]' cannot be applied to foreign global declarations.";
					ReportDiagnostic(attribute, attributeMessage, DiagnosticIds.AttributeCannotBeAppliedToForeignGlobalDeclarations);

					break;
			}
		}

		// A standalone foreign global must name its native library; without it the linker cannot
		// resolve the external data symbol.
		if (!sawLibraryImport)
		{
			var message = $"Imported foreign global '{globalDeclaration.Name}' requires [LibraryImport] to bind its native library.";
			ReportDiagnostic(globalDeclaration, message, DiagnosticIds.ForeignGlobalRequiresLibrary);

			return;
		}

		var symbol = new VariableSymbol(globalDeclaration.Name, type, isMutable: globalDeclaration.IsMutable || globalDeclaration.Type.StartsWith("ref"))
		{
			IsInitialized = false,
			IsGlobal = true,
			Origin = OriginKind.Global,
			Visibility = globalDeclaration.Visibility,
			DeclaringUnit = context.CurrentUnit,
			DeclaringNamespace = context.CurrentNamespace,
			IsForeign = true,
			ImportName = importName,
			LibraryName = libraryName,
			WinPath = winPath,
			LinuxPath = linuxPath,
			MacPath = macPath,
			CallingConvention = globalDeclaration.CallingConvention ?? "C"
		};
		context.GlobalsByQualifiedName[qualifiedName] = symbol;

		if (!context.GlobalsByShortName.TryGetValue(globalDeclaration.Name, out var shortNameList))
		{
			shortNameList = [];
			context.GlobalsByShortName[globalDeclaration.Name] = shortNameList;
		}

		shortNameList.Add(symbol);
		context.GlobalVariables.Add((globalDeclaration, symbol));
	}

	/// <summary>
	/// Registers a foreign global declared inside an extern block. The block already carried the
	/// [LibraryImport] and calling-convention metadata; only [ImportName] is validated per member.
	/// </summary>
	public void DeclareExternBlockGlobal(
		GlobalVariableDeclarationSyntax globalDeclaration,
		string convention,
		string? libraryName,
		string? winPath,
		string? linuxPath,
		string? macPath)
	{
		var type = context.ResolveType(globalDeclaration.Type);
		if (type is null)
		{
			var message = $"Unknown type '{globalDeclaration.Type}' in foreign global '{globalDeclaration.Name}'.";
			ReportDiagnostic(globalDeclaration.Span, message, DiagnosticIds.UnknownTypeInForeignGlobal);

			return;
		}

		var qualifiedName = context.GetMangledName(globalDeclaration.Name, context.CurrentNamespace);
		if (context.GlobalsByQualifiedName.TryGetValue(qualifiedName, out var existing))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var conflict = context.DescribeProducerConflict(existing.DeclaringUnit, context.CurrentUnit);
			var message = $"Duplicate definition of global variable '{globalDeclaration.Name}'.";

			if (conflict is not null)
			{
				message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
			}

			context.Diagnostics.Report(
				currentFileContext,
				globalDeclaration.Span,
				message,
				DiagnosticIds.DuplicateDefinitionOfGlobalVariable);

			return;
		}

		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{type.Name}' is resource-bearing and cannot be foreign storage.";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.NativeAbiResourceBearing);

			return;
		}

		if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type '{type.Name}' contains an enum without explicit ABI storage.";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.NativeEnumRequiresExplicitStorage);

			return;
		}

		if (IsUnrepresentableForeignGlobalStorage(type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var hint = NativeAbiRepresentability.SequentialLayoutHint(type, NativeAbiPosition.ForeignGlobalStorage);
			var message = $"Type '{type.Name}' is not representable at the C ABI boundary as foreign global storage.{hint}";
			context.Diagnostics.Report(currentFileContext, globalDeclaration.Span, message, DiagnosticIds.ForeignGlobalNotAbiSafe);

			return;
		}

		string? importName = null;
		var sawImportName = false;

		foreach (var attribute in globalDeclaration.Attributes)
		{
			var key = _attributes.NormalizeName(attribute.Name);
			switch (key)
			{
				case "ImportName":
					if (sawImportName)
					{
						var duplicateMessage = "Duplicate attribute '[ImportName]'.";
						ReportDiagnostic(attribute, duplicateMessage, DiagnosticIds.DuplicateAttributeImportName);

						continue;
					}

					sawImportName = true;
					importName = _attributes.ExtractImportName(attribute);

					break;

				case "LibraryImport":
					var libraryMessage = "Attribute '[LibraryImport]' attaches a library to an extern block, not to a global inside it. Move it to the enclosing extern block.";
					ReportDiagnostic(attribute, libraryMessage, DiagnosticIds.LibraryImportOnBlockGlobal);

					break;

				case null:
					var unknownMessage = $"Unknown attribute '{attribute.Name}'; it will be ignored.";
					ReportWarning(attribute, unknownMessage, DiagnosticIds.UnknownAttribute);

					break;

				default:
					var attributeMessage = $"Attribute '[{key}]' cannot be applied to extern block global declarations.";
					ReportDiagnostic(attribute, attributeMessage, DiagnosticIds.AttributeCannotBeAppliedToExternBlockGlobalDeclarations);

					break;
			}
		}

		var symbol = new VariableSymbol(globalDeclaration.Name, type, globalDeclaration.IsMutable)
		{
			IsInitialized = false,
			IsGlobal = true,
			Origin = OriginKind.Global,
			Visibility = globalDeclaration.Visibility,
			DeclaringUnit = context.CurrentUnit,
			DeclaringNamespace = context.CurrentNamespace,
			IsForeign = true,
			ImportName = importName,
			LibraryName = libraryName,
			WinPath = winPath,
			LinuxPath = linuxPath,
			MacPath = macPath,
			CallingConvention = convention
		};
		context.GlobalsByQualifiedName[qualifiedName] = symbol;

		if (!context.GlobalsByShortName.TryGetValue(globalDeclaration.Name, out var shortNameList))
		{
			shortNameList = [];
			context.GlobalsByShortName[globalDeclaration.Name] = shortNameList;
		}

		shortNameList.Add(symbol);
		context.GlobalVariables.Add((globalDeclaration, symbol));
	}

	/// <summary>
	/// Reports whether a foreign global type is not representable as C ABI storage or is the string type.
	/// </summary>
	private bool IsUnrepresentableForeignGlobalStorage(TypeSymbol type)
	{
		if (!NativeAbiRepresentability.IsNativeAbiRepresentable(type, NativeAbiPosition.ForeignGlobalStorage))
			return true;

		return ReferenceEquals(type, TypeSymbol.String);
	}

	/// <summary>
	/// Reads [LibraryImport] arguments from a foreign-global attribute and registers the library.
	/// </summary>
	private void RegisterLibraryImport(AttributeSyntax attribute)
	{
		string? libraryName = null;
		string? winPath = null;
		string? linuxPath = null;
		string? macPath = null;
		(libraryName, winPath, linuxPath, macPath) = _attributes.ExtractLibraryImport(
			attribute,
			libraryName,
			winPath,
			linuxPath,
			macPath);

		if (libraryName is not null)
		{
			context.NativeLibraries[libraryName] = new NativeLibraryInfo(libraryName, winPath, linuxPath, macPath);
			context.RecordNativeLibraryUsage(libraryName);
		}
	}

	/// <summary>
	/// Reports a diagnostic against a syntax node in the current compilation unit.
	/// </summary>
	private void ReportDiagnostic(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);
	}

	/// <summary>
	/// Reports a diagnostic at a source span in the current compilation unit.
	/// </summary>
	private void ReportDiagnostic(TextSpan span, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, span, message, diagnosticId);
	}

	/// <summary>
	/// Reports a warning against a syntax node in the current compilation unit.
	/// </summary>
	private void ReportWarning(SyntaxNode node, string message, string id)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.ReportWarning(currentFileContext, node.Span, message, id);
	}

	/// <summary>
	/// Returns whether a global's authoritative physical representation is wider than one
	/// target machine word for the public-global tearing diagnostic. Missing concrete layout
	/// facts cannot authorize the warning from guessed or recursive payload sizes.
	/// </summary>
	private bool IsMultiWordContainer(TypeSymbol type)
	{
		switch (type)
		{
			case SliceTypeSymbol or InterfaceTypeSymbol:
				return true;

			case StructTypeSymbol or UnionTypeSymbol or EnumTypeSymbol:
				if (!context.LayoutService.TryGetLayout(type, out var layout))
					return false;

				return layout.Size > context.Target.PointerBytes;

			default:
				return false;
		}
	}

	/// <summary>
	/// Resolves a scoped enum variant path such as <c>Status.Active</c> using the
	/// same enum syntax the shared constant evaluator admits.
	/// </summary>
	private EnumTypeSymbol? ResolveEnumConstantType(ExpressionSyntax expression)
	{
		if (!TryGetDottedName(expression, out var dottedName))
			return null;

		var dot = dottedName.LastIndexOf('.');
		if (dot <= 0 || dot == dottedName.Length - 1)
			return null;

		if (context.ResolveType(dottedName[..dot]) is not EnumTypeSymbol enumeration)
			return null;

		if (enumeration.FindVariant(dottedName[(dot + 1)..]) is null)
			return null;

		return enumeration;
	}

	/// <summary>
	/// Builds the dotted identifier path of a member-access expression when every segment is a plain identifier.
	/// </summary>
	private static bool TryGetDottedName(ExpressionSyntax expression, out string name)
	{
		switch (expression)
		{
			case IdentifierExpressionSyntax identifier:
				name = identifier.Name;

				return true;

			case MemberAccessExpressionSyntax memberAccess when TryGetDottedName(memberAccess.Expression, out var inner):
				name = $"{inner}.{memberAccess.MemberName}";

				return true;

			default:
				name = string.Empty;

				return false;
		}
	}

	/// <summary>
	/// Relays initializer admission to the shared typed constant evaluator so
	/// scalar arithmetic, casts, enum variants and layout terms have the same
	/// admission as declaration compatibility and static planning. Structural
	/// null, default and aggregate forms stay outside the scalar result domain.
	/// </summary>
	private bool IsCompileTimeConstant(ExpressionSyntax? expr)
	{
		// A missing initializer requires zero-initialization.
		if (expr is null)
			return true;

		if (expr is NullLiteralExpressionSyntax or DefaultExpressionSyntax)
			return true;

		if (expr is StructInitializationExpressionSyntax structInitializer)
			return structInitializer.Initializers.All(member => IsCompileTimeConstant(member.Expression));

		var result = ConstantExpressionEvaluator.Evaluate(expr, context, IntegerConstantPolicy.GlobalInitializer);

		return result is IntegerConstant or FloatingConstant or BooleanConstant or EnumConstant;
	}

	/// <summary>
	/// Rejects invalid numeric operations before global formation. The existing
	/// nonnumeric, aggregate and layout admissibility checks retain their own
	/// diagnostics; only the common evaluator interprets arithmetic.
	/// </summary>
	private ConstantInvalid? FindInvalidNumericInitializer(ExpressionSyntax? expression, int depth = 0)
	{
		if (expression is null)
			return null;

		if (depth > MaxConstantExpressionDepth)
			return new ConstantInvalid("Constant expression evaluation limit exceeded.", DiagnosticIds.GlobalInitializerNotConstant);

		if (expression is StructInitializationExpressionSyntax aggregate)
		{
			foreach (var member in aggregate.Initializers)
			{
				if (FindInvalidNumericInitializer(member.Expression, depth + 1) is { } failure)
					return failure;
			}

			return null;
		}

		if (expression is not (UnaryExpressionSyntax or BinaryExpressionSyntax))
			return null;

		var result = ConstantExpressionEvaluator.Evaluate(expression, context, IntegerConstantPolicy.GlobalInitializer);
		if (result is ConstantInvalid { DiagnosticId: not null } invalid)
			return invalid;

		if (result is ConstantResourceLimit limit)
			return new ConstantInvalid(limit.Reason, DiagnosticIds.GlobalInitializerNotConstant);

		if (result is IntegerConstant or FloatingConstant or BooleanConstant)
			return null;

		// Comparisons and other admitted nonnumeric forms can contain a numeric
		// operation. Inspect their operands without interpreting the parent here.
		switch (expression)
		{
			case UnaryExpressionSyntax unaryExpression:
				return FindInvalidNumericInitializer(unaryExpression.Operand, depth + 1);

			case BinaryExpressionSyntax binaryExpression:
				return FindInvalidNumericInitializer(binaryExpression.Left, depth + 1)
					?? FindInvalidNumericInitializer(binaryExpression.Right, depth + 1);

			default:
				return null;
		}
	}
}
