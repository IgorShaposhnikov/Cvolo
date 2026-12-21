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
	private readonly AttributeValidator _attributes = new(context);

	/// <summary>
	/// Validates and registers one global variable in the qualified and short-name symbol indexes.
	/// </summary>
	public void Declare(GlobalVariableDeclarationSyntax globalDecl)
	{
		// Reject 'global var ref/refvar ...' — reference types use ref/refvar directly, not var
		if (globalDecl.IsMutable && globalDecl.Type is not null && globalDecl.Type.StartsWith("ref"))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span,
				$"Cannot use 'var' with reference type in global declaration. Use 'global ref' or 'global refvar' instead.", DiagnosticIds.CannotUseVarWithReferenceTypeInGlobalDeclarationUseGlobalRef);
			return;
		}

		var type = context.ResolveType(globalDecl.Type);
		if (type is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, $"Unknown type '{globalDecl.Type}' in global variable '{globalDecl.Name}'.", DiagnosticIds.UnknownTypeInGlobalVariable);
			return;
		}

		var qualifiedName = context.GetMangledName(globalDecl.Name, context.CurrentNamespace);
		if (context.GlobalsByQualifiedName.TryGetValue(qualifiedName, out var existing))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var conflict = context.DescribeProducerConflict(existing.DeclaringUnit, context.CurrentUnit);
			var message = $"Duplicate definition of global variable '{globalDecl.Name}'.";
			if (conflict is not null)
			{
				message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
			}

			context.Diagnostics.Report(currentFileContext, globalDecl.Span, message, DiagnosticIds.DuplicateDefinitionOfGlobalVariable);
			return;
		}

		// Imported foreign globals: storage lives in an external native library. The declaration
		// never allocates or initializes storage — it binds an external mutable data symbol that is
		// read-only at the Cvolo source level but deliberately NOT an LLVM constant.
		if (globalDecl.IsForeign)
		{
			DeclareForeignGlobal(globalDecl, type, qualifiedName);
			return;
		}

		if (FindInvalidNumericInitializer(globalDecl.Initializer) is { } invalid)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var diagnosticId = invalid.DiagnosticId == DiagnosticIds.DivisionByZeroConstant
				? DiagnosticIds.ConstantIntegerDivisionByZero
				: invalid.DiagnosticId ?? DiagnosticIds.GlobalInitializerNotConstant;
			var message = diagnosticId == DiagnosticIds.ConstantIntegerDivisionByZero
				? $"Division by zero in constant initializer for global variable '{globalDecl.Name}'."
				: $"Invalid constant initializer for global variable '{globalDecl.Name}': {invalid.Reason}";
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, message, diagnosticId);
			return;
		}

		// §16: safe delegates are non-null / non-default-initializable; a delegate-typed
		// global must carry an explicit initializer, and 'null' is never a legal value.
		// Native delegates are plain function pointers: implicit global zero-initialization is legal.
		// An explicit source-level `null` expression is still an unsafe operation and is validated
		// by SafetyPass; no native-delegate exception is granted here.
		if (type is DelegateTypeSymbol { IsNative: true } && globalDecl.Initializer is NullLiteralExpressionSyntax or DefaultExpressionSyntax)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Initializer.Span, $"Explicit null/default initialization of native delegate global '{globalDecl.Name}' requires unsafe executable initialization.", DiagnosticIds.NullForNativeDelegate);
			return;
		}

		if (type is DelegateTypeSymbol { IsNative: false })
		{
			if (globalDecl.Initializer is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, globalDecl.Span,
					$"Global delegate '{globalDecl.Name}' requires an initializer; delegates are non-null and cannot be default-initialized.", DiagnosticIds.GlobalDelegateRequiresAnInitializerDelegatesAreNonNullAndCan);
				return;
			}

			if (globalDecl.Initializer is NullLiteralExpressionSyntax)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, globalDecl.Initializer.Span,
					$"Cannot initialize delegate '{globalDecl.Name}' with 'null'; delegates are non-null values.",
					DiagnosticIds.NullLiteralForDelegate);
				return;
			}
		}

		// Globals may reference a function group when the slot is delegate-typed; the actual
		// conversion is resolved and recorded during validation for the emitter.
		if (type is DelegateTypeSymbol && globalDecl.Initializer is IdentifierExpressionSyntax)
		{
			// Fall through: function references are treated as usable global initializers.
		}
		else if (!IsCompileTimeConstant(globalDecl.Initializer))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, $"Global variable '{globalDecl.Name}' must be initialized with a compile-time constant.", DiagnosticIds.GlobalInitializerNotConstant);
			return;
		}
		else if (globalDecl.Initializer is DefaultExpressionSyntax globalDefault)
		{
			// A typed global default must pass the same formation rules as a local
			// one — void/ref/raw-pointer/ineligible aggregates are rejected here so that
			// 'global void* p = default(void*)' cannot slip past the LLVM constant-null lowering.
			var defaultTy = context.ResolveType(globalDefault.TypeName);
			if (defaultTy is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, globalDefault.Span,
					$"Unknown type '{globalDefault.TypeName}' in default expression for global '{globalDecl.Name}'.", DiagnosticIds.UnknownTypeInDefaultExpression);
				return;
			}

			var fileContext = context.FileContexts[context.CurrentUnit!];

			// An imported aggregate's verdict comes from the producer certificate, never
			// from re-parsing Sector 1 fields. Eligible -> analyze as a local root; Ineligible ->
			// the producer cause; absent/stale -> Unverified.
			if (ImportedDefaultCertificateResolver.TryResolve(context, defaultTy, out var eligible, out var certificateReason, out var fingerprintMatches))
			{
				if (!fingerprintMatches)
				{
					context.Diagnostics.Report(fileContext, globalDefault.Span,
						$"Type '{defaultTy.Name}' has no verified defaultability proof for this build in global '{globalDecl.Name}'; the producer certificate does not match the imported type layout.",
						DiagnosticIds.ImportedDefaultProofUnavailable);
					return;
				}

				if (!eligible)
				{
					context.Diagnostics.Report(fileContext, globalDefault.Span,
						$"Type '{defaultTy.Name}' cannot be default-initialized in global '{globalDecl.Name}': {certificateReason ?? "the producing package marked it ineligible"}",
						DiagnosticIds.DefaultNotAllowedForType);
					return;
				}

				var localRoot = defaultTy;
				var certifiedPlan = context.Defaultability.GetDefaultPlan(defaultTy, GeneralFormationContext.Instance, SafetyTier.Safe,
					type => !ReferenceEquals(type, localRoot) && ImportedDefaultCertificateResolver.IsImported(context, type));
				if (!certifiedPlan.IsEligible)
				{
					ReportGlobalDefaultFailure(fileContext, globalDecl, globalDefault, defaultTy, certifiedPlan);
					return;
				}
			}
			else
			{
				var plan = context.Defaultability.GetDefaultPlan(
					defaultTy, GeneralFormationContext.Instance, SafetyTier.Safe,
					type => ImportedDefaultCertificateResolver.IsImported(context, type));
				if (!plan.IsEligible)
				{
					ReportGlobalDefaultFailure(fileContext, globalDecl, globalDefault, defaultTy, plan);
					return;
				}
			}
		}

		if (globalDecl.Initializer is not null && type is not DelegateTypeSymbol && !IsInitializerCompatible(type, globalDecl.Initializer))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var initializerType = GetConstantInitializerType(globalDecl.Initializer)?.Name ?? "<unknown>";
			context.Diagnostics.Report(currentFileContext, globalDecl.Initializer.Span,
				$"Cannot initialize variable of type '{type.Name}' with value of type '{initializerType}'",
				DiagnosticIds.CannotInitializeVariableOfTypeWithValueOfType);
			return;
		}

		// CVL1036 (§TBAA): a multi-word container exposed with module-wide (ABI) visibility
		// invites unsynchronized 16-byte register tearing. Single-word public scalars and small
		// (<9 byte) aggregates are fine; anything wider must live behind a Lock/Mutex wrapper.
		// A deferred SDK declaration is not a newly published definition in this
		// module. Its producer owns the global synchronization validation.
		if (!context.IsDeferredImplementation(context.CurrentUnit!)
			&& context.CurrentUnit?.Context.Origin is not (SourceOrigin.BaseSdk or SourceOrigin.SystemSdk)
			&& !context.LegacyVisibility && globalDecl.Visibility == Visibility.Public && IsMultiWordContainer(type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span,
				$"Shared multi-word container '{globalDecl.Name}' cannot be exposed publicly without synchronization. Potential 16-byte register tearing and Type Confusion detected. Wrap the global in a 'Lock' or 'Mutex'.",
				DiagnosticIds.MultiWordPublicGlobal);
		}

		// ref/refvar globals are inherently re-assignable (mutable references)
		var isRefType = globalDecl.Type is not null && globalDecl.Type.StartsWith("ref");
		var symbol = new VariableSymbol(globalDecl.Name, type, isMutable: globalDecl.IsMutable || isRefType)
		{
			IsInitialized = true,
			IsGlobal = true,
			Origin = OriginKind.Global,
			Visibility = globalDecl.Visibility,
			DeclaringUnit = context.CurrentUnit,
			DeclaringNamespace = context.CurrentNamespace
		};
		context.GlobalsByQualifiedName[qualifiedName] = symbol;
		if (!context.GlobalsByShortName.TryGetValue(globalDecl.Name, out var shortNameList))
		{
			shortNameList = [];
			context.GlobalsByShortName[globalDecl.Name] = shortNameList;
		}
		shortNameList.Add(symbol);
		context.GlobalVariables.Add((globalDecl, symbol));
	}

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
		return sourceType is not null && NumericConversionSemantics.IsImplicitConversionAllowed(targetType, sourceType, initializer, context);
	}

	// The shared typed evaluator owns source typing for admitted scalar
	// initializers. Declaration literals outside that scalar domain retain
	// their explicit compatibility projection.
	private TypeSymbol? GetConstantInitializerType(ExpressionSyntax initializer)
	{
		if (initializer is NullLiteralExpressionSyntax)
		{
			return TypeSymbol.Null;
		}

		if (initializer is DefaultExpressionSyntax defaultExpression)
		{
			return defaultExpression.TypeName is null ? null : context.ResolveType(defaultExpression.TypeName);
		}

		if (initializer is UnaryExpressionSyntax enumCast
			&& NumericConversionSemantics.TryParseCastOperator(enumCast.Operator, out var enumCastName)
			&& context.ResolveType(enumCastName) is EnumTypeSymbol enumCastType)
		{
			return enumCastType;
		}

		var result = ConstantExpressionEvaluator.Evaluate(initializer, context, IntegerConstantPolicy.GlobalInitializer);
		if (result is IntegerConstant integer)
		{
			return integer.Type;
		}

		if (result is FloatingConstant floating)
		{
			return floating.Type;
		}

		if (result is BooleanConstant)
		{
			return TypeSymbol.Bool;
		}

		if (result is EnumConstant enumConstant)
		{
			return ResolveEnumConstantType(initializer) ?? context.ResolveType(enumConstant.TypeName);
		}

		// Non-scalar structural operands around default/null are not part of
		// the typed constant domain, but retain their established compatibility
		// type for the declaration diagnostic.
		if (initializer is UnaryExpressionSyntax { Operator: "+" or "-", Operand: var operand })
		{
			return GetConstantInitializerType(operand);
		}

		if (initializer is UnaryExpressionSyntax cast
			&& NumericConversionSemantics.TryParseCastOperator(cast.Operator, out var castTypeName))
		{
			return context.ResolveType(castTypeName);
		}

		return null;
	}

	/// <summary>
	/// Reports a failed global default formation with the same diagnostic taxonomy as the local
	/// expression path.
	/// </summary>
	private void ReportGlobalDefaultFailure(CompilationContext fileContext, GlobalVariableDeclarationSyntax globalDecl, DefaultExpressionSyntax initializer, TypeSymbol defaultTy, DefaultPlan plan)
	{
		var diagnosticId = plan.State == DefaultabilityState.Unverified
			? DiagnosticIds.ImportedDefaultProofUnavailable
			: defaultTy is RawPointerTypeSymbol
				? DiagnosticIds.RawPointerDefaultRequiresUnsafeOrEmbedded
				: DiagnosticIds.DefaultNotAllowedForType;
		context.Diagnostics.Report(fileContext, initializer.Span,
			$"Type '{defaultTy.Name}' cannot be default-initialized in global '{globalDecl.Name}': {plan.Reason}", diagnosticId);
	}

	/// <summary>
	/// Registers a standalone imported foreign global (standalone <c>extern "C" global ...</c>).
	/// The declaration binds external storage; it never allocates or initializes anything.
	/// </summary>
	private void DeclareForeignGlobal(GlobalVariableDeclarationSyntax globalDecl, TypeSymbol type, string qualifiedName)
	{
		if (globalDecl.Initializer is not null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Initializer.Span,
				$"Imported foreign global '{globalDecl.Name}' cannot declare an initializer; its storage is external to the program.",
				DiagnosticIds.ForeignGlobalInitializer);
			return;
		}

		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, $"Type '{type.Name}' is resource-bearing and cannot be foreign storage.", DiagnosticIds.NativeAbiResourceBearing);
			return;
		}
		if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, $"Type '{type.Name}' contains an enum without explicit ABI storage.", DiagnosticIds.NativeEnumRequiresExplicitStorage);
			return;
		}
		if (!NativeAbiRepresentability.IsNativeAbiRepresentable(type, NativeAbiPosition.ForeignGlobalStorage))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span,
				$"Type '{type.Name}' is not representable at the C ABI boundary as foreign global storage.{NativeAbiRepresentability.SequentialLayoutHint(type, NativeAbiPosition.ForeignGlobalStorage)}",
				DiagnosticIds.ForeignGlobalNotAbiSafe);
			return;
		}

		if (type is TypeSymbol t && ReferenceEquals(t, TypeSymbol.String))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span,
				$"Type 'string' cannot be used as foreign global storage; use 'char*' or a fixed array of byte instead.",
				DiagnosticIds.ForeignGlobalNotAbiSafe);
			return;
		}

		string? importName = null;
		string? libraryName = null;
		string? winPath = null;
		string? linuxPath = null;
		string? macPath = null;
		var sawImportName = false;
		var sawLibraryImport = false;
		foreach (var attr in globalDecl.Attributes)
		{
			var key = _attributes.NormalizeName(attr.Name);
			switch (key)
			{
				case "LibraryImport":
					if (sawLibraryImport)
					{
						ReportDiagnostic(attr, "Duplicate attribute '[LibraryImport]'.", DiagnosticIds.DuplicateAttributeLibraryImport);
						continue;
					}

					sawLibraryImport = true;
					(libraryName, winPath, linuxPath, macPath) = _attributes.ExtractLibraryImport(attr, libraryName, winPath, linuxPath, macPath);
					if (libraryName is not null)
					{
						context.NativeLibraries[libraryName] = new NativeLibraryInfo(libraryName, winPath, linuxPath, macPath);
						context.RecordNativeLibraryUsage(libraryName);
					}
					break;
				case "ImportName":
					if (sawImportName)
					{
						ReportDiagnostic(attr, "Duplicate attribute '[ImportName]'.", DiagnosticIds.DuplicateAttributeImportName);
						continue;
					}

					sawImportName = true;
					importName = _attributes.ExtractImportName(attr);
					break;
				case null:
					ReportWarning(attr, $"Unknown attribute '{attr.Name}'; it will be ignored.", DiagnosticIds.UnknownAttribute);
					break;
				default:
					ReportDiagnostic(attr, $"Attribute '[{key}]' cannot be applied to foreign global declarations.", DiagnosticIds.AttributeCannotBeAppliedToForeignGlobalDeclarations);
					break;
			}
		}

		// A standalone foreign global must name its native library; without it the linker cannot
		// resolve the external data symbol.
		if (!sawLibraryImport)
		{
			ReportDiagnostic(globalDecl,
				$"Imported foreign global '{globalDecl.Name}' requires [LibraryImport] to bind its native library.",
				DiagnosticIds.ForeignGlobalRequiresLibrary);
			return;
		}

		var symbol = new VariableSymbol(globalDecl.Name, type, isMutable: globalDecl.IsMutable || globalDecl.Type.StartsWith("ref"))
		{
			IsInitialized = false,
			IsGlobal = true,
			Origin = OriginKind.Global,
			Visibility = globalDecl.Visibility,
			DeclaringUnit = context.CurrentUnit,
			DeclaringNamespace = context.CurrentNamespace,
			IsForeign = true,
			ImportName = importName,
			LibraryName = libraryName,
			WinPath = winPath,
			LinuxPath = linuxPath,
			MacPath = macPath,
			CallingConvention = globalDecl.CallingConvention ?? "C"
		};
		context.GlobalsByQualifiedName[qualifiedName] = symbol;
		if (!context.GlobalsByShortName.TryGetValue(globalDecl.Name, out var shortNameList))
		{
			shortNameList = [];
			context.GlobalsByShortName[globalDecl.Name] = shortNameList;
		}
		shortNameList.Add(symbol);
		context.GlobalVariables.Add((globalDecl, symbol));
	}

	/// <summary>
	/// Registers a foreign global declared inside an extern block. The block already carried the
	/// [LibraryImport] and calling-convention metadata; only [ImportName] is validated per member.
	/// </summary>
	public void DeclareExternBlockGlobal(GlobalVariableDeclarationSyntax globalDecl, string convention, string? libraryName, string? winPath, string? linuxPath, string? macPath)
	{
		var type = context.ResolveType(globalDecl.Type);
		if (type is null)
		{
			ReportDiagnostic(globalDecl.Span, $"Unknown type '{globalDecl.Type}' in foreign global '{globalDecl.Name}'.", DiagnosticIds.UnknownTypeInForeignGlobal);
			return;
		}

		var qualifiedName = context.GetMangledName(globalDecl.Name, context.CurrentNamespace);
		if (context.GlobalsByQualifiedName.TryGetValue(qualifiedName, out var existing))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var conflict = context.DescribeProducerConflict(existing.DeclaringUnit, context.CurrentUnit);
			var message = $"Duplicate definition of global variable '{globalDecl.Name}'.";
			if (conflict is not null)
			{
				message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
			}

			context.Diagnostics.Report(currentFileContext, globalDecl.Span, message, DiagnosticIds.DuplicateDefinitionOfGlobalVariable);
			return;
		}

		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, $"Type '{type.Name}' is resource-bearing and cannot be foreign storage.", DiagnosticIds.NativeAbiResourceBearing);
			return;
		}
		if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(type))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span, $"Type '{type.Name}' contains an enum without explicit ABI storage.", DiagnosticIds.NativeEnumRequiresExplicitStorage);
			return;
		}
		if (!NativeAbiRepresentability.IsNativeAbiRepresentable(type, NativeAbiPosition.ForeignGlobalStorage)
			|| ReferenceEquals(type, TypeSymbol.String))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, globalDecl.Span,
				$"Type '{type.Name}' is not representable at the C ABI boundary as foreign global storage.{NativeAbiRepresentability.SequentialLayoutHint(type, NativeAbiPosition.ForeignGlobalStorage)}",
				DiagnosticIds.ForeignGlobalNotAbiSafe);
			return;
		}

		string? importName = null;
		var sawImportName = false;
		foreach (var attr in globalDecl.Attributes)
		{
			var key = _attributes.NormalizeName(attr.Name);
			switch (key)
			{
				case "ImportName":
					if (sawImportName)
					{
						ReportDiagnostic(attr, "Duplicate attribute '[ImportName]'.", DiagnosticIds.DuplicateAttributeImportName);
						continue;
					}
					sawImportName = true;
					importName = _attributes.ExtractImportName(attr);
					break;
				case "LibraryImport":
					ReportDiagnostic(attr,
						"Attribute '[LibraryImport]' attaches a library to an extern block, not to a global inside it. Move it to the enclosing extern block.",
						DiagnosticIds.LibraryImportOnBlockGlobal);
					break;
				case null:
					ReportWarning(attr, $"Unknown attribute '{attr.Name}'; it will be ignored.", DiagnosticIds.UnknownAttribute);
					break;
				default:
					ReportDiagnostic(attr, $"Attribute '[{key}]' cannot be applied to extern block global declarations.", DiagnosticIds.AttributeCannotBeAppliedToExternBlockGlobalDeclarations);
					break;
			}
		}

		var symbol = new VariableSymbol(globalDecl.Name, type, globalDecl.IsMutable)
		{
			IsInitialized = false,
			IsGlobal = true,
			Origin = OriginKind.Global,
			Visibility = globalDecl.Visibility,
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
		if (!context.GlobalsByShortName.TryGetValue(globalDecl.Name, out var shortNameList))
		{
			shortNameList = [];
			context.GlobalsByShortName[globalDecl.Name] = shortNameList;
		}
		shortNameList.Add(symbol);
		context.GlobalVariables.Add((globalDecl, symbol));
	}

	/// <summary>Reads [LibraryImport] arguments from a foreign-global attribute and registers the library.</summary>
	private void RegisterLibraryImport(AttributeSyntax attr)
	{
		string? libraryName = null;
		string? winPath = null;
		string? linuxPath = null;
		string? macPath = null;
		(libraryName, winPath, linuxPath, macPath) = _attributes.ExtractLibraryImport(attr, libraryName, winPath, linuxPath, macPath);
		if (libraryName is not null)
		{
			context.NativeLibraries[libraryName] = new NativeLibraryInfo(libraryName, winPath, linuxPath, macPath);
			context.RecordNativeLibraryUsage(libraryName);
		}
	}

	private void ReportDiagnostic(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);
	}

	private void ReportDiagnostic(TextSpan span, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, span, message, diagnosticId);
	}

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
				return context.LayoutService.TryGetLayout(type, out var layout)
					&& layout.Size > context.Target.PointerBytes;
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

		return enumeration.FindVariant(dottedName[(dot + 1)..]) is not null ? enumeration : null;
	}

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
	/// Returns whether an expression is a pure constant-string spine (a literal or `+` concatenation
	/// of literals). String comparisons are not foldable, so they are kept out of the compile-time
	/// constant gate to avoid silently lowering to the zero constant.
	/// </summary>
	private static bool IsConstantStringExpression(ExpressionSyntax expr)
		=> expr switch
		{
			StringLiteralExpressionSyntax => true,
			BinaryExpressionSyntax { Operator: "+" } bin => IsConstantStringExpression(bin.Left) && IsConstantStringExpression(bin.Right),
			_ => false
		};

	/// <summary>
	/// Returns whether an initializer is one of the compile-time constant forms accepted for
	/// global storage by the existing declaration rules.
	/// </summary>
	private bool IsCompileTimeConstant(ExpressionSyntax? expr)
	{
		if (expr is null)
			return true; // zero-initialized

		return expr switch
		{
			IntegerLiteralExpressionSyntax or DoubleLiteralExpressionSyntax or BooleanLiteralExpressionSyntax or CharacterLiteralExpressionSyntax or NullLiteralExpressionSyntax => true,
			MemberAccessExpressionSyntax => ResolveEnumConstantType(expr) is not null,
			UnaryExpressionSyntax { Operator: "+" or "-" } unary => IsCompileTimeConstant(unary.Operand),
			// An explicit cast of a constant expression is itself a compile-time constant; the
			// cast target's type compatibility is checked separately by IsInitializerCompatible.
			UnaryExpressionSyntax cast when NumericConversionSemantics.TryParseCastOperator(cast.Operator, out _) => IsCompileTimeConstant(cast.Operand),
			BinaryExpressionSyntax { Operator: "+" or "-" or "*" or "/" or "%" } bin
				=> IsCompileTimeConstant(bin.Left) && IsCompileTimeConstant(bin.Right),
			// Relational and equality comparisons become legal compile-time constants so that
			// integer/float global constants can participate in constant conditions. String spines
			// are excluded: their comparisons cannot be folded and must keep failing the gate
			// instead of silently lowering to the zero constant.
			BinaryExpressionSyntax { Operator: "==" or "!=" or "<" or "<=" or ">" or ">=" } bin
				=> !IsConstantStringExpression(bin.Left) && !IsConstantStringExpression(bin.Right)
					&& IsCompileTimeConstant(bin.Left) && IsCompileTimeConstant(bin.Right),
			StructInitializationExpressionSyntax structInit => structInit.Initializers.All(member => IsCompileTimeConstant(member.Expression)),
			SizeofExpressionSyntax or AlignofExpressionSyntax or OffsetofExpressionSyntax => true,
			// default(T) is a compile-time constant (zero/None materialization). Bare defaults
			// survive only inside global struct-literal field slots, where validation binds
			// them target-typed to the field; misuse elsewhere is rejected (CVL4018).
			DefaultExpressionSyntax => true,
			_ => false
		};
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

		if (depth > 256)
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
		return expression switch
		{
			UnaryExpressionSyntax unary => FindInvalidNumericInitializer(unary.Operand, depth + 1),
			BinaryExpressionSyntax binary => FindInvalidNumericInitializer(binary.Left, depth + 1)
				?? FindInvalidNumericInitializer(binary.Right, depth + 1),
			_ => null
		};
	}
}
