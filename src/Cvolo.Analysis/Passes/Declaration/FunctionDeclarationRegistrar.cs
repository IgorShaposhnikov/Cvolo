using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Registers free functions and FFI-facing callable declarations during declaration Pass 1.
/// </summary>
/// <remarks>
/// Extension methods, constructors, destructors, global variables, and contract conformance remain
/// separate declaration responsibilities. This service owns ordinary functions, standalone externs,
/// extern blocks, and expose-extern functions because those paths share callable signature and
/// parameter registration semantics.
/// </remarks>
internal sealed class FunctionDeclarationRegistrar(BindingContext context)
{
	private readonly AttributeValidator _attributes = new(context);

	// Template lookup and specialization storage still share a base-name slot. Keep
	// its actual declaration origin during registration, independently of SymbolUnits,
	// which ordinary overloads can also update.
	private readonly Dictionary<string, CompilationUnitSyntax> _templateOwners = new(StringComparer.Ordinal);

	/// <summary>
	/// Export symbol names already claimed by an <c>expose extern</c> function in this module.
	/// </summary>
	private readonly HashSet<string> _exportSymbolNames = [];

	/// <summary>
	/// Protects the currently shared template slot from replacement by an independent
	/// package declaration. Same-module overload and specialization policy is unchanged.
	/// </summary>
	private bool TryRegisterTemplateOwner(FunctionDeclarationSyntax declaration, string name)
	{
		if (_templateOwners.TryGetValue(name, out var existing) && ReportProducerCollision(declaration, name, existing))
			return false;

		_templateOwners[name] = context.CurrentUnit!;
		context.RegisterFunctionTemplateUnit(declaration, context.CurrentUnit!);
		return true;
	}

	/// <summary>
	/// Diagnoses a producer collision before publication into a name-keyed callable table.
	/// The existing source language has no producer-qualified selection for this slot.
	/// </summary>
	private bool ReportProducerCollision(FunctionDeclarationSyntax declaration, string name, CompilationUnitSyntax? existing)
	{
		var conflict = context.DescribeProducerConflict(existing, context.CurrentUnit);
		if (conflict is null)
			return false;

		context.Diagnostics.Report(context.FileContexts[context.CurrentUnit!], declaration.NameSpan,
			$"Callable '{name}' is ambiguous between {conflict}; current lookup cannot distinguish the declarations.",
			DiagnosticIds.DuplicateDefinitionOf);
		return true;
	}

	/// <summary>
	/// Registers an ordinary free-function declaration, including generic/interface/protocol templates,
	/// overload identity, attributes, safety metadata, and explicit generic specializations.
	/// </summary>
	public void DeclareFunction(FunctionDeclarationSyntax func)
	{
		// Receiver markers ('ref this' / 'refvar this') are only valid on extension methods.
		if (func.Receiver != ReceiverContract.None)
		{
			context.Diagnostics.Report(context.FileContexts[context.CurrentUnit!], func.NameSpan,
				"Receiver parameter ('refvar this' / 'ref this') is only allowed on extension methods.", DiagnosticIds.ReceiverParameterRefvarThisRefThisIsOnlyAllowedOnExtensionMe);
			return;
		}

		// Entry point (main / Main) is always global, lowercase, and unmangled
		var mangledName = func.Name == "main" || func.Name == "Main"
			? "main"
			: context.GetMangledName(func.Name, context.CurrentNamespace);

		DefaultArgumentBinder.ValidateTrailingRun(func.Parameters, context);

		// If this is a generic function template, register it as a template
		if (func.GenericParameters.Count > 0)
		{
			// Check if all generic parameters are concrete types (explicit specialization)
			var resolvedArguments = func.GenericParameters.Select(context.ResolveType).ToArray();
			var isSpecialization = resolvedArguments.All(type => type is not null);

			if (isSpecialization)
			{
				var typeArguments = resolvedArguments.Select(type => type!).ToArray();
				var instName = context.NormalizeGenericName(MonomorphizationIdentity.For(mangledName, typeArguments.Select(type => type.Name)).CanonicalKey);
				if (context.MonomorphizedFunctions.TryGetValue(instName, out var existingSpecialization)
					&& ReportProducerCollision(func, instName, existingSpecialization.DeclaringUnit))
				{
					return;
				}

				var returnType = context.ResolveType(func.ReturnType);
				context.SymbolUnits[mangledName] = context.CurrentUnit!;
				if (returnType is null)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					context.Diagnostics.Report(currentFileContext, func.ReturnTypeSpan, $"Unknown return type '{func.ReturnType}'", DiagnosticIds.UnknownReturnType);
					return;
				}

				var specParameters = new List<ParameterSymbol>();
				foreach (var param in func.Parameters)
				{
					var paramType = context.ResolveType(param.Type);
					if (paramType is null)
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						context.Diagnostics.Report(currentFileContext, param.Span, $"Unknown parameter type '{param.Type}'", DiagnosticIds.UnknownParameterType);
						continue;
					}

					var boundDefault = DefaultArgumentBinder.Bind(param, paramType, context);
					specParameters.Add(new ParameterSymbol(param.Name, paramType, boundDefault));
				}

				var instSymbol = new FunctionSymbol(instName, returnType!, specParameters)
				{
					Visibility = func.Visibility,
					SafetyTier = func.Modifier ?? SafetyTier.Safe,
					DeclaringUnit = context.CurrentUnit
				};
				var instDecl = new FunctionDeclarationSyntax(func.Span, func.ReturnType, instName, [], func.Parameters, func.Body, modifier: func.Modifier, visibility: func.Visibility, callingConvention: func.CallingConvention, bindingKind: func.BindingKind);
				context.RegisterExplicitFunctionSpecialization(func, instDecl, mangledName, typeArguments, instSymbol);
				return;
			}

			if (!TryRegisterTemplateOwner(func, mangledName))
				return;

			// Record the original template file unit
			context.SymbolUnits[mangledName] = context.CurrentUnit!;

			context.GenericFunctionTemplates[mangledName] = func;

			// A generic template whose annotation is a specialized interface is also an interface
			// dispatch template; it needs a concrete owner binding at each call before the scalar
			// specialization can be cached or validated.
			var hasInterfaceParameter = false;
			context.PushGenericScope("function", func.Name, func.GenericParameters, func);
			try
			{
				hasInterfaceParameter = func.Parameters.Any(p => IsInterfaceTypedParameter(p));
			}
			finally
			{
				context.PopGenericScope();
			}

			if (hasInterfaceParameter)
			{
				context.InterfaceFunctionTemplates[mangledName] = func;
			}

			return;
		}

		// A function with any nominal-interface-typed parameter is an implicit generic template:
		// the interface name has no value representation, so it is monomorphized at each call site
		// with the concrete conforming argument type (static-only dispatch, no vtable).
		if (func.Parameters.Any(p => IsInterfaceTypedParameter(p)))
		{
			if (!TryRegisterTemplateOwner(func, mangledName))
				return;

			context.SymbolUnits[mangledName] = context.CurrentUnit!;
			context.InterfaceFunctionTemplates[mangledName] = func;
			return;
		}

		// A function with any protocol-typed parameter is likewise an implicit
		// generic template: a protocol name has no value representation, so it is
		// monomorphized at each call site with the structurally conforming
		// concrete argument type (static-only dispatch, no vtable).
		if (func.Parameters.Any(p => IsProtocolTypedParameter(p)))
		{
			if (!TryRegisterTemplateOwner(func, mangledName))
				return;

			context.SymbolUnits[mangledName] = context.CurrentUnit!;
			context.ProtocolFunctionTemplates[mangledName] = func;
			return;
		}

		var type = context.ResolveType(func.ReturnType);
		if (type is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, func.ReturnTypeSpan, $"Unknown return type '{func.ReturnType}'", DiagnosticIds.UnknownReturnType);
			return;
		}

		// Attribute validation must use the callable's effective safety tier, including
		// native ABI and [UnsafeBody]. Previously CreateParameter defaulted to Safe,
		// incorrectly rejecting [NoAlias] on unbound/unsafe parameters.
		var parameterTier = func.CallingConvention is not null ||
			func.Attributes.Any(a => _attributes.NormalizeName(a.Name) == "UnsafeBody")
			? SafetyTier.Unsafe
			: func.Modifier ?? SafetyTier.Safe;
		var parameters = new List<ParameterSymbol>();
		foreach (var param in func.Parameters)
		{
			var paramSymbol = CreateParameter(param, parameterTier, allowDefault: true);
			if (paramSymbol is null)
			{
				ReportDeclarationDiagnostic(param, $"Unknown parameter type '{param.Type}'", DiagnosticIds.UnknownParameterType);
				continue;
			}

			parameters.Add(paramSymbol);
		}

		var overloadedMangledName = context.GetOverloadedMangledName(mangledName, parameters.Select(p => p.Type).ToList());

		var existing = context.Globals.Lookup(overloadedMangledName);
		if (existing is not null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var conflict = context.DescribeProducerConflict(existing.DeclaringUnit, context.CurrentUnit);
			var message = $"Duplicate definition of function '{func.Name}' with a matching parameter signature.";
			if (conflict is not null)
			{
				message += $" Declarations from {conflict} cannot be distinguished by current lookup.";
			}

			context.Diagnostics.Report(currentFileContext, func.NameSpan, message, DiagnosticIds.DuplicateDefinitionOfFunctionWithAMatchingParameterSignature);
			return;
		}

		context.SymbolUnits[mangledName] = context.CurrentUnit!;

		// Determine safety tier from function modifier
		var safetyTier = func.Modifier ?? SafetyTier.Safe;

		// Native-ABI Cvolo functions ('unsafe "C" R F(...) { body }'): the implementation is
		// ordinary Cvolo but the signature is lowered across the C ABI and the function's address is
		// usable as a callback. They are implicitly 'unsafe' (bodies may touch pointers directly).
		string? nativeConvention = null;
		if (func.CallingConvention is { } declaredConvention)
		{
			if (declaredConvention is not ("C" or "system"))
			{
				ReportDeclarationDiagnostic(func,
					$"Unknown calling convention '{declaredConvention}'. Supported calling conventions are \"C\" and \"system\".",
					DiagnosticIds.UnknownCallingConvention);
				return;
			}

			if (!func.HasBody)
			{
				ReportDeclarationDiagnostic(func,
					$"Native-ABI function '{func.Name}' requires a body; extern imports must use 'extern' declaration syntax instead.",
					DiagnosticIds.NativeAbiFunctionSignatureInvalid);
				return;
			}

			if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, type) || parameters.Any(p => NativeAbiSemanticSafety.ContainsResourceBearingValue(context, p.Type)))
			{
				ReportDeclarationDiagnostic(func, $"Signature of native-ABI function '{func.Name}' contains a resource-bearing type.", DiagnosticIds.NativeAbiResourceBearing);
				return;
			}
			if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(type) || parameters.Any(p => NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(p.Type)))
			{
				ReportDeclarationDiagnostic(func, $"Signature of native-ABI function '{func.Name}' contains an enum without explicit ABI storage.", DiagnosticIds.NativeEnumRequiresExplicitStorage);
				return;
			}
			if (!NativeAbiRepresentability.IsNativeAbiRepresentable(type, NativeAbiPosition.Return)
				|| parameters.Any(p => !NativeAbiRepresentability.IsNativeAbiRepresentable(p.Type, NativeAbiPosition.Parameter)))
			{
				var hint = NativeAbiRepresentability.SequentialLayoutHint(type, NativeAbiPosition.Return);
				if (hint.Length == 0)
				{
					hint = parameters
						.Select(p => NativeAbiRepresentability.SequentialLayoutHint(p.Type, NativeAbiPosition.Parameter))
						.FirstOrDefault(h => h.Length > 0) ?? string.Empty;
				}

				ReportDeclarationDiagnostic(func,
					$"Signature of native-ABI function '{func.Name}' is not representable across the C ABI boundary.{hint}",
					DiagnosticIds.NativeAbiFunctionSignatureInvalid);
				return;
			}

			if (!ValidateAggregateBoundaryClassification(type, parameters, func, $"native-ABI function '{func.Name}'"))
				return;

			nativeConvention = declaredConvention;
			safetyTier = SafetyTier.Unsafe;
		}

		var newSymbol = new FunctionSymbol(overloadedMangledName, type, parameters)
		{
			SafetyTier = safetyTier,
			Visibility = func.Visibility,
			DeclaringUnit = context.CurrentUnit
		};
		context.DeclaredFunctionSymbols[func] = newSymbol;
		if (nativeConvention is not null)
		{
			newSymbol.IsNativeAbi = true;
			newSymbol.CallingConvention = nativeConvention;
		}
		var suppressedWarnings = new List<string>();

		_attributes.ApplyFunctionAttributes(
			_attributes.Verify(func.Attributes, "Function", suppressedWarnings, parameterTier),
			newSymbol,
			suppressedWarnings,
			func.Attributes);

		// [UnsafeBody] promotes to Unsafe tier even without the unsafe modifier
		if (newSymbol.IsUnsafeBody)
			newSymbol.SafetyTier = SafetyTier.Unsafe;

		// CVL1001 is emitted by the validation pass after the body's unsafe usages are known.

		// [Inline] on a directly recursive function is advisory only; attribute diagnostics own the warning.
		_attributes.WarnIfInlineRecursive(func, newSymbol, suppressedWarnings);

		// Warn if 'unbound' is used but no ref/refvar parameters exist. A by-value factory that returns
		// a Move type (a struct with reference fields) still gains escape-relaxation value from 'unbound'
		// (spec §5 Rule 9 heap-relative escape), so the warning is suppressed in that case.
		if (safetyTier == SafetyTier.Unbound && !suppressedWarnings.Contains(DiagnosticIds.UnboundNoRefParams))
		{
			var hasRefParams = parameters.Any(p => p.Type is PointerTypeSymbol);
			var returnsRefStruct = type is StructTypeSymbol st && st.Fields.Any(f => f.Type is PointerTypeSymbol);
			var hasUnboundBody = func.HasBody && HasUnboundConstructs(func.Body!);
			if (!hasRefParams && !returnsRefStruct && !hasUnboundBody)
			{
				ReportDeclarationWarning(func, "'unbound' modifier has no effect because function has no ref/refvar parameters.", DiagnosticIds.UnboundNoRefParams);
			}
		}

		context.Globals.Declare(newSymbol);

		if (!context.OverloadedFunctions.TryGetValue(mangledName, out var candidates))
		{
			candidates = [];
			context.OverloadedFunctions[mangledName] = candidates;
		}

		candidates.Add(newSymbol);
	}

	/// <summary>
	/// Returns whether a parameter resolves to a nominal interface after removing a ref/refvar wrapper.
	/// </summary>
	private bool IsInterfaceTypedParameter(ParameterSyntax p)
	{
		var type = p.Type;
		if (type.StartsWith("refvar ", StringComparison.Ordinal))
			type = type[7..];
		else if (type.StartsWith("ref ", StringComparison.Ordinal))
			type = type[4..];
		return context.ResolveType(type) is InterfaceTypeSymbol;
	}

	/// <summary>
	/// Returns whether a parameter resolves to a structural protocol after removing a ref/refvar wrapper.
	/// </summary>
	private bool IsProtocolTypedParameter(ParameterSyntax p)
	{
		var type = p.Type;
		if (type.StartsWith("refvar ", StringComparison.Ordinal))
			type = type[7..];
		else if (type.StartsWith("ref ", StringComparison.Ordinal))
			type = type[4..];
		return context.ResolveType(type) is ProtocolTypeSymbol;
	}

	/// <summary>
	/// Resolves a callable parameter type, validates its declaration attributes, and constructs its symbol.
	/// </summary>
	public ParameterSymbol? CreateParameter(ParameterSyntax param, SafetyTier safetyTier = SafetyTier.Safe, bool allowDefault = false)
	{
		var paramType = context.ResolveType(param.Type);
		if (paramType is null)
			return null;

		var defaultArgument = allowDefault ? DefaultArgumentBinder.Bind(param, paramType, context) : null;
		var symbol = new ParameterSymbol(param.Name, paramType, defaultArgument);
		var paramSuppressedWarnings = new List<string>();
		if (_attributes.Verify(param.Attributes, "Parameter", paramSuppressedWarnings, safetyTier).Contains("NoAlias"))
			symbol.IsNoAlias = true;

		return symbol;
	}

	/// <summary>
	/// Registers a standalone extern function while preserving its native symbol name and FFI visibility rules.
	/// </summary>
	public void DeclareExternFunction(ExternDeclarationSyntax ext)
	{
		context.SymbolUnits[ext.Name] = context.CurrentUnit!;
		var returnType = context.ResolveType(ext.ReturnType);
		if (returnType is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, ext.Span, $"Unknown return type '{ext.ReturnType}'", DiagnosticIds.UnknownReturnType);
			return;
		}

		var parameters = new List<ParameterSymbol>();
		foreach (var param in ext.Parameters)
		{
			var paramType = context.ResolveType(param.Type);
			if (paramType is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(currentFileContext, param.Span, $"Unknown parameter type '{param.Type}'", DiagnosticIds.UnknownParameterType);
				continue;
			}

			parameters.Add(new ParameterSymbol(param.Name, paramType));
		}

		if (!ValidateExternBoundaryTypes(returnType, parameters, ext, $"extern function '{ext.Name}'"))
			return;

		var existing = context.Globals.Lookup(ext.Name);
		if (existing is not null)
		{
			// If the existing symbol is also an extern, we can safely ignore the duplicate declaration
			if (existing is FunctionSymbol existingFunc && existingFunc.IsExtern)
			{
				return;
			}

			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, ext.Span, $"Duplicate definition of '{ext.Name}'", DiagnosticIds.DuplicateDefinitionOf);
			return;
		}

		// Global externs are FFI bindings to foreign symbols: their visibility is fixed at
		// 'internal' (module-scoped). A 'public' extern would export a foreign symbol as part of
		// the package ABI without any Cvolo-level type safety — require a standard Cvolo wrapper.
		if (!context.LegacyVisibility && ext.Visibility == Visibility.Public)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			context.Diagnostics.Report(currentFileContext, ext.Span,
				"Global 'extern' declarations cannot be marked public. Wrap foreign symbols in a safe, standard public Cvolo routine to expose them across package boundaries.",
				DiagnosticIds.PublicExtern);
		}

		// Declare the extern symbol with its unmangled base name
		var newSymbol = new FunctionSymbol(ext.Name, returnType, parameters, isExtern: true, isVariadic: ext.IsVariadic)
		{
			Visibility = ext.Visibility,
			DeclaringUnit = context.CurrentUnit,
			// Legacy standalone extern declarations are ABI-equivalent to extern "C".
			CallingConvention = "C"
		};
		context.Globals.Declare(newSymbol);

		// Keep candidates registered for lookup under the unmangled name
		if (!context.OverloadedFunctions.TryGetValue(ext.Name, out var candidates))
		{
			candidates = [];
			context.OverloadedFunctions[ext.Name] = candidates;
		}

		candidates.Add(newSymbol);
	}

	/// <summary>
	/// Validates an extern block, records library metadata, and registers each contained native function.
	/// </summary>
	public void DeclareExternBlock(ExternBlockSyntax block)
	{
		var convention = block.CallingConvention ?? "C";
		if (convention is not ("C" or "system"))
		{
			ReportDeclarationDiagnostic(block,
				$"Unknown calling convention '{convention}'. Supported calling conventions are \"C\" and \"system\".",
				DiagnosticIds.UnknownCallingConvention);
			return;
		}

		string? libraryName = null;
		string? winPath = null;
		string? linuxPath = null;
		string? macPath = null;
		var sawLibraryImport = false;

		foreach (var attr in block.Attributes)
		{
			var key = _attributes.NormalizeName(attr.Name);
			switch (key)
			{
				case "LibraryImport":
					if (sawLibraryImport)
					{
						ReportDeclarationDiagnostic(attr, "Duplicate attribute '[LibraryImport]'.", DiagnosticIds.DuplicateAttributeLibraryImport);
						continue;
					}

					sawLibraryImport = true;
					(libraryName, winPath, linuxPath, macPath) = _attributes.ExtractLibraryImport(attr, libraryName, winPath, linuxPath, macPath);
					break;
				case "ImportName":
					ReportDeclarationDiagnostic(attr, "Attribute '[ImportName]' can only be applied to a function declaration inside an extern block.", DiagnosticIds.ImportNameOutsideBlock);
					break;
				case null:
					ReportDeclarationWarning(attr, $"Unknown attribute '{attr.Name}'; it will be ignored.", DiagnosticIds.UnknownAttribute);
					break;
				default:
					ReportDeclarationDiagnostic(attr, $"Attribute '[{key}]' cannot be applied to extern block declarations.", DiagnosticIds.AttributeCannotBeAppliedToExternBlockDeclarations);
					break;
			}
		}

		// Platform-specific win:/linux:/mac: paths are forwarded verbatim to the linker, which
		// resolves the path for the current compilation target OS (see LinkStrategy). There is no
		// frontend file-existence check: cross-compilation must not probe the host disk.
		if (libraryName is not null)
		{
			context.NativeLibraries[libraryName] = new NativeLibraryInfo(libraryName, winPath, linuxPath, macPath);
			context.RecordNativeLibraryUsage(libraryName);
		}

		// Legacy block-level public externs are still rejected; function declarations inside
		// the block use their own visibility, defaulting to internal.
		if (!context.LegacyVisibility && block.Visibility == Visibility.Public)
		{
			ReportDeclarationDiagnostic(block,
				"Global 'extern' declarations cannot be marked public. Wrap foreign symbols in a safe, standard public Cvolo routine to expose them across package boundaries.",
				DiagnosticIds.PublicExtern);
		}

		foreach (var fn in block.Functions)
			DeclareExternBlockFunction(block, fn, convention, libraryName, winPath, linuxPath, macPath);

		// Foreign globals inside the block share the block's [LibraryImport] library and calling
		// convention; they bind external mutable data symbols and never allocate or initialize storage.
		foreach (var globalDecl in block.Globals)
		{
			_globals ??= new GlobalVariableRegistrar(context);
			_globals.DeclareExternBlockGlobal(globalDecl, convention, libraryName, winPath, linuxPath, macPath);
		}
	}

	private GlobalVariableRegistrar? _globals;

	/// <summary>
	/// Registers one function declared inside an extern block with its import-name and library metadata.
	/// </summary>
	private void DeclareExternBlockFunction(ExternBlockSyntax block, ExternBlockFunctionSyntax fn, string convention, string? libraryName, string? winPath, string? linuxPath, string? macPath)
	{
		var mangledName = context.GetMangledName(fn.Name, context.CurrentNamespace);

		if (!context.LegacyVisibility && fn.SyntacticVisibility == Visibility.Public)
		{
			ReportDeclarationDiagnostic(fn,
				"Extern block function declarations cannot be marked public. Wrap foreign symbols in a safe, standard public Cvolo routine to expose them across package boundaries.",
				DiagnosticIds.PublicExtern);
		}

		context.SymbolUnits[mangledName] = context.CurrentUnit!;
		var returnType = context.ResolveType(fn.ReturnType);
		if (returnType is null)
		{
			ReportDeclarationDiagnostic(fn, $"Unknown return type '{fn.ReturnType}'", DiagnosticIds.UnknownReturnType);
			return;
		}

		var parameters = new List<ParameterSymbol>();
		foreach (var param in fn.Parameters)
		{
			var paramType = context.ResolveType(param.Type);
			if (paramType is null)
			{
				ReportDeclarationDiagnostic(param, $"Unknown parameter type '{param.Type}'", DiagnosticIds.UnknownParameterType);
				continue;
			}

			parameters.Add(new ParameterSymbol(param.Name, paramType));
		}

		if (!ValidateExternBoundaryTypes(returnType, parameters, fn, $"extern function '{fn.Name}'"))
			return;

		var existing = context.Globals.Lookup(mangledName);
		if (existing is not null)
		{
			// If the existing symbol is also an extern, we can safely ignore the duplicate declaration
			if (existing is FunctionSymbol existingFunc && existingFunc.IsExtern)
				return;

			ReportDeclarationDiagnostic(fn, $"Duplicate definition of '{fn.Name}'", DiagnosticIds.DuplicateDefinitionOf);
			return;
		}

		string? importName = null;
		var sawImportName = false;
		foreach (var attr in fn.Attributes)
		{
			var key = _attributes.NormalizeName(attr.Name);
			switch (key)
			{
				case "ImportName":
					if (sawImportName)
					{
						ReportDeclarationDiagnostic(attr, "Duplicate attribute '[ImportName]'.", DiagnosticIds.DuplicateAttributeImportName);
						continue;
					}

					sawImportName = true;
					importName = _attributes.ExtractImportName(attr);
					break;
				case "LibraryImport":
					ReportDeclarationDiagnostic(attr,
						"Attribute '[LibraryImport]' attaches a library to an extern block, not to an individual function inside it. Move it to the enclosing extern block.",
						DiagnosticIds.LibraryImportInsideBlock);
					break;
				case null:
					ReportDeclarationWarning(attr, $"Unknown attribute '{attr.Name}'; it will be ignored.", DiagnosticIds.UnknownAttribute);
					break;
				default:
					ReportDeclarationDiagnostic(attr, $"Attribute '[{key}]' cannot be applied to extern block function declarations.", DiagnosticIds.AttributeCannotBeAppliedToExternBlockFunctionDeclarations);
					break;
			}
		}

		// Extern block functions are never name-mangled; their symbol name IS the native name
		// unless [ImportName] overrides it (ImportName ?? Name).
		var newSymbol = new FunctionSymbol(mangledName, returnType, parameters, isExtern: true, isVariadic: fn.IsVariadic)
		{
			Visibility = fn.Visibility,
			DeclaringUnit = context.CurrentUnit,
			ImportName = importName,
			LibraryName = libraryName,
			WinPath = winPath,
			LinuxPath = linuxPath,
			MacPath = macPath,
			CallingConvention = convention
		};
		context.Globals.Declare(newSymbol);

		// Keep candidates registered for lookup under the unmangled name
		if (!context.OverloadedFunctions.TryGetValue(mangledName, out var candidates))
		{
			candidates = [];
			context.OverloadedFunctions[mangledName] = candidates;
		}

		candidates.Add(newSymbol);
	}

	/// <summary>
	/// Validates an expose-extern block and registers each exported Cvolo function through the ordinary function path.
	/// </summary>
	public void DeclareExposeExternBlock(ExposeExternBlockSyntax block)
	{
		var convention = block.CallingConvention ?? "C";
		if (convention is not ("C" or "system"))
		{
			ReportDeclarationDiagnostic(block,
				$"Unknown calling convention '{convention}'. Supported calling conventions are \"C\" and \"system\".",
				DiagnosticIds.UnknownCallingConvention);
			return;
		}

		if (!context.LegacyVisibility && block.Visibility == Visibility.Public)
		{
			ReportDeclarationDiagnostic(block,
				"An expose extern block cannot be marked public. Mark the individual functions inside it public to promote them across the binary ABI.",
				DiagnosticIds.PublicExtern);
		}

		foreach (var attr in block.Attributes)
		{
			var key = _attributes.NormalizeName(attr.Name);
			if (key is null)
			{
				ReportDeclarationWarning(attr, $"Unknown attribute '{attr.Name}'; it will be ignored.", DiagnosticIds.UnknownAttribute);
				continue;
			}

			ReportDeclarationDiagnostic(attr, $"Attribute '[{key}]' cannot be applied to expose extern block declarations.", DiagnosticIds.AttributeCannotBeAppliedToExposeExternBlockDeclarations);
		}

		foreach (var func in block.Functions)
			DeclareExposeExternFunction(block, func, convention);
	}

	/// <summary>
	/// Registers and annotates one expose-extern function, including ABI restrictions and export-name uniqueness.
	/// </summary>
	private void DeclareExposeExternFunction(ExposeExternBlockSyntax block, FunctionDeclarationSyntax func, string convention)
	{
		context.SymbolUnits[func.Name] = context.CurrentUnit!;

		// CVL1801: interface/protocol types have no value representation, so a by-value
		// parameter cannot cross a binary ABI boundary. 'ref'/pointer forms are allowed.
		foreach (var param in func.Parameters)
		{
			if (context.ResolveType(param.Type) is InterfaceTypeSymbol or ProtocolTypeSymbol)
			{
				ReportDeclarationDiagnostic(func,
					$"Exported function '{func.Name}' cannot contain value interface parameter '{param.Name}' across binary ABI boundaries. Use explicit pointers or 'ref' dynamic dispatch.",
					DiagnosticIds.ExposedInterfaceParameter);
				return;
			}

			// CVL1807: structures passed by reference across a C-ABI boundary must possess
			// a fixed sequential layout. In Cvolo all structs are inherently sequential
			// (LayoutKind.Sequential), but this defensive check guards against future layout
			// optimizations (e.g., field reordering) that would corrupt interop semantics.
			if (context.ResolveType(param.Type) is StructTypeSymbol structType)
			{
				// All Cvolo structs are sequential by default — verify no managed layout
				// optimizations have been applied that would break C-ABI compatibility.
				// (Currently always passes since Cvolo has no [StructLayout] attributes yet.)
			}
		}

		string? exposeName = null;
		var sawExposeName = false;
		var filteredAttributes = new List<AttributeSyntax>();
		foreach (var attr in func.Attributes)
		{
			var key = _attributes.NormalizeName(attr.Name);
			if (key == "ExposeName")
			{
				if (sawExposeName)
				{
					ReportDeclarationDiagnostic(attr, "Duplicate attribute '[ExposeName]'.", DiagnosticIds.DuplicateAttributeExposeName);
					continue;
				}

				sawExposeName = true;
				exposeName = _attributes.ExtractExposeName(attr);
				continue;
			}

			// Everything except [ExposeName] is forwarded to the normal function
			// declaration path for target/context verification.
			filteredAttributes.Add(attr);
		}

		var exportName = exposeName ?? func.Name;
		if (!_exportSymbolNames.Add(exportName))
		{
			ReportDeclarationDiagnostic(func, $"Duplicate export symbol name `{exportName}` detected in module scope.", DiagnosticIds.DuplicateExportSymbol);
			return;
		}

		// Declare the function through the normal path (with [ExposeName] stripped) so it is
		// registered, attribute-verified, and validatable exactly like any other function.
		var clone = new FunctionDeclarationSyntax(func.Span, func.ReturnType, func.Name, func.GenericParameters, func.Parameters, func.Body!, filteredAttributes, func.Modifier, func.Receiver, func.Visibility, callingConvention: func.CallingConvention, bindingKind: func.BindingKind, genericParameterConstraints: func.GenericParameterConstraints, genericParameterDefaults: func.GenericParameterDefaults);
		DeclareFunction(clone);

		// Locate the symbol the normal path just registered to tag it for export.
		var mangledName = func.Name is "main" or "Main" ? "main" : context.GetMangledName(func.Name, context.CurrentNamespace);
		var paramTypes = new List<TypeSymbol>();
		foreach (var p in func.Parameters)
		{
			if (context.ResolveType(p.Type) is { } paramType)
				paramTypes.Add(paramType);
		}

		var overloadedMangledName = context.GetOverloadedMangledName(mangledName, paramTypes);
		if (context.Globals.Lookup(overloadedMangledName) is not FunctionSymbol fnSym)
			return;

		fnSym.IsExported = true;
		fnSym.ExposeName = exportName;
		fnSym.CallingConvention = convention;
	}

	/// <summary>
	/// Returns whether a function body contains reference declarations or borrow expressions that make <c>unbound</c> meaningful.
	/// </summary>
	private static bool HasUnboundConstructs(SyntaxNode node)
	{
		foreach (var child in node.GetChildren())
		{
			if (child is VariableDeclarationSyntax v && (v.Type is "refvar" or "ref" || (v.Type != null && v.Type.StartsWith("ref"))))
				return true;
			if (child is BorrowExpressionSyntax)
				return true;
			if (HasUnboundConstructs(child))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Reports a declaration diagnostic with a stable diagnostic identifier in the current compilation unit.
	/// </summary>
	private bool ValidateExternBoundaryTypes(TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters, SyntaxNode node, string owner)
	{
		if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, returnType) || parameters.Any(p => NativeAbiSemanticSafety.ContainsResourceBearingValue(context, p.Type)))
		{
			ReportDeclarationDiagnostic(node, $"Signature of {owner} contains a resource-bearing type.", DiagnosticIds.NativeAbiResourceBearing);
			return false;
		}
		if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(returnType) || parameters.Any(p => NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(p.Type)))
		{
			ReportDeclarationDiagnostic(node, $"Signature of {owner} contains an enum without explicit ABI storage.", DiagnosticIds.NativeEnumRequiresExplicitStorage);
			return false;
		}
		if (!NativeAbiRepresentability.IsNativeAbiRepresentable(returnType, NativeAbiPosition.Return))
		{
			ReportDeclarationDiagnostic(node, $"Return type '{returnType.Name}' of {owner} is not representable across the C ABI boundary.{NativeAbiRepresentability.SequentialLayoutHint(returnType, NativeAbiPosition.Return)}", DiagnosticIds.NativeAbiTypeNotRepresentable);
			return false;
		}

		foreach (var parameter in parameters)
		{
			if (!NativeAbiRepresentability.IsNativeAbiRepresentable(parameter.Type, NativeAbiPosition.ImportedExternParameter))
			{
				ReportDeclarationDiagnostic(node, $"Parameter '{parameter.Name}' of type '{parameter.Type.Name}' in {owner} is not representable across the imported C ABI boundary.{NativeAbiRepresentability.SequentialLayoutHint(parameter.Type, NativeAbiPosition.ImportedExternParameter)}", DiagnosticIds.NativeAbiTypeNotRepresentable);
				return false;
			}
		}

		return ValidateAggregateBoundaryClassification(returnType, parameters, node, owner);
	}

	private bool ValidateAggregateBoundaryClassification(TypeSymbol returnType, IReadOnlyList<ParameterSymbol> parameters, SyntaxNode node, string owner)
	{
		if (!NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(returnType, context.LayoutService, context.NativeAggregateAbiSupported))
		{
			ReportDeclarationDiagnostic(node, $"Return aggregate '{returnType.Name}' of {owner} has no verified target ABI classification.", DiagnosticIds.NativeAbiAggregateUnclassified);
			return false;
		}

		foreach (var parameter in parameters)
		{
			if (!NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(parameter.Type, context.LayoutService, context.NativeAggregateAbiSupported))
			{
				ReportDeclarationDiagnostic(node, $"Parameter aggregate '{parameter.Type.Name}' in {owner} has no verified target ABI classification.", DiagnosticIds.NativeAbiAggregateUnclassified);
				return false;
			}
		}

		return true;
	}

	private void ReportDeclarationDiagnostic(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);
	}

	/// <summary>
	/// Reports a declaration warning in the current compilation unit.
	/// </summary>
	private void ReportDeclarationWarning(SyntaxNode node, string message, string id)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.ReportWarning(currentFileContext, node.Span, message, id);
	}
}
