using System.Numerics;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Registers raw semantic type symbols during the declaration pass before hierarchy linking and function registration.
/// </summary>
/// <remarks>
/// This service owns declaration-time construction of struct, union, enum, interface, protocol, and delegate symbols.
/// Contract hierarchy linking, embedded-struct flattening, destructor-depth validation, and function/extension registration
/// deliberately remain separate declaration-pass responsibilities.
/// <para>
/// Registration is split so that no semantic result depends on <see cref="Cvolo.Core.AST.Declarations.CompilationUnitSyntax"/>
/// enumeration order: <see cref="PredeclareTypes"/> makes every type identity (and generic template)
/// visible across all units first, then <see cref="CompleteStorage"/> and <see cref="CompleteHeaders"/>
/// fill in each declaration's contents under the lexical context of the unit that declared it.
/// Identities are never replaced once published — they are completed in place.
/// </para>
/// </remarks>
internal sealed class TypeDeclarationRegistrar(BindingContext context)
{
	private readonly AttributeValidator _attributes = new(context);

	/// <summary>
	/// A struct identity published before its fields are resolved.
	/// </summary>
	private sealed record PendingStruct(
		CompilationUnitSyntax Unit,
		StructDeclarationSyntax Declaration,
		StructTypeSymbol Symbol,
		IReadOnlyList<string> AppliedAttributes,
		bool IsGenericTemplate);

	/// <summary>
	/// A union identity published before its variants are resolved.
	/// </summary>
	private sealed record PendingUnion(
		CompilationUnitSyntax Unit,
		UnionDeclarationSyntax Declaration,
		UnionTypeSymbol Symbol,
		bool IsGenericTemplate);

	/// <summary>
	/// A delegate identity published before its signature is resolved.
	/// </summary>
	private sealed record PendingDelegate(
		CompilationUnitSyntax Unit,
		DelegateDeclarationSyntax Declaration,
		DelegateTypeSymbol Symbol,
		bool IsGenericTemplate);

	/// <summary>
	/// A protocol identity published before its canonical member tokens are built.
	/// </summary>
	private sealed record PendingProtocol(
		CompilationUnitSyntax Unit,
		ProtocolDeclarationSyntax Declaration,
		ProtocolTypeSymbol Symbol);

	private readonly List<PendingStruct> _pendingStructs = [];
	private readonly List<PendingUnion> _pendingUnions = [];
	private readonly List<PendingDelegate> _pendingDelegates = [];
	private readonly List<PendingProtocol> _pendingProtocols = [];

	/// <summary>
	/// Enum storage types accepted by the existing declaration rules.
	/// </summary>
	private static readonly HashSet<string> AllowedEnumStorageTypes =
	[
		"int", "uint", "short", "ushort", "long", "ulong", "char", "byte", "sbyte"
	];

	/// <summary>
	/// Publishes the nominal identity of every type declared in <paramref name="unit"/> so later units
	/// can name it regardless of enumeration order.
	/// </summary>
	/// <remarks>
	/// The caller owns <see cref="BindingContext.CurrentUnit"/>/<see cref="BindingContext.CurrentNamespace"/>,
	/// which name the unit being walked. Enums and interfaces resolve no named types, so they are
	/// completed here rather than deferred; everything that names another type is published as a
	/// placeholder identity and completed by <see cref="CompleteStorage"/>/<see cref="CompleteHeaders"/>.
	/// Duplicate detection runs in this phase so both orders of a conflicting pair are rejected.
	/// </remarks>
	public void PredeclareTypes(CompilationUnitSyntax unit)
	{
		var members = context.CurrentNamespace != null ? unit.NamespaceDeclaration!.Members : unit.Members;

		foreach (var member in members)
		{
			switch (member)
			{
				case StructDeclarationSyntax structDeclaration:
					PredeclareStruct(unit, structDeclaration);

					break;

				case UnionDeclarationSyntax unionDeclaration:
					PredeclareUnion(unit, unionDeclaration);

					break;

				case InterfaceDeclarationSyntax interfaceDeclaration:
					DeclareInterface(interfaceDeclaration);

					break;

				case ProtocolDeclarationSyntax protocolDeclaration:
					PredeclareProtocol(unit, protocolDeclaration);

					break;

				case EnumDeclarationSyntax enumDeclaration:
					DeclareEnum(enumDeclaration);

					break;

				case DelegateDeclarationSyntax delegateDeclaration:
					PredeclareDelegate(unit, delegateDeclaration);

					break;

				case DelegateBlockDeclarationSyntax delegateBlock:
					foreach (var declaredDelegate in EffectiveDelegatesIn(delegateBlock))
					{
						PredeclareDelegate(unit, declaredDelegate);
					}

					break;
			}
		}
	}

	/// <summary>
	/// Resolves the storage layout (struct fields, union variants) of every predeclared type.
	/// </summary>
	/// <remarks>
	/// This runs before <see cref="CompleteHeaders"/> because delegate and protocol validation
	/// inspect aggregate contents transitively (native ABI representability and provenance rules
	/// walk struct/union fields), while field resolution itself only needs identities to exist.
	/// </remarks>
	public void CompleteStorage()
	{
		// Bind templates before concrete fields that may instantiate them. This
		// preserves the declaration-site failure as the root even across files
		// whose enumeration order changes between compilation snapshots.
		foreach (var pending in _pendingStructs.Where(pendingStruct => pendingStruct.IsGenericTemplate))
		{
			using var resolution = UseUnit(pending.Unit);
			CompleteStruct(pending);
		}

		foreach (var pending in _pendingUnions.Where(pendingUnion => pendingUnion.IsGenericTemplate))
		{
			using var resolution = UseUnit(pending.Unit);
			CompleteUnion(pending);
		}

		foreach (var pending in _pendingStructs.Where(pendingStruct => !pendingStruct.IsGenericTemplate))
		{
			using var resolution = UseUnit(pending.Unit);
			CompleteStruct(pending);
		}

		foreach (var pending in _pendingUnions.Where(pendingUnion => !pendingUnion.IsGenericTemplate))
		{
			using var resolution = UseUnit(pending.Unit);
			CompleteUnion(pending);
		}

		// Aggregate payloads are only fully connected once every field type has been resolved, so
		// the by-value size check runs here rather than inside a single phase body.
		ValidateByValueLayouts();

		_pendingStructs.Clear();
		_pendingUnions.Clear();
	}

	/// <summary>
	/// Rejects aggregate types whose storage has no finite size because the type is reachable from
	/// itself through by-value fields.
	/// </summary>
	/// <remarks>
	/// Once identity is predeclared for every unit, a struct in one unit can name a struct in another
	/// unit that in turn names the first, so a cycle that previously failed to resolve now becomes a
	/// real by-value cycle. Pointer, raw-pointer, reference, delegate, protocol, interface, enum,
	/// and type-parameter fields are indirections or opaque handles and therefore terminate the walk.
	/// </remarks>
	private void ValidateByValueLayouts()
	{
		foreach (var pending in _pendingStructs)
		{
			if (!ContainsByValueCycle(pending.Symbol, [pending.Symbol.Identity]))
				continue;

			ReportByValueCycle(pending.Unit, pending.Declaration.Span, pending.Declaration.Name);
		}

		foreach (var pending in _pendingUnions)
		{
			if (!ContainsByValueCycle(pending.Symbol, [pending.Symbol.Identity]))
				continue;

			ReportByValueCycle(pending.Unit, pending.Declaration.Span, pending.Declaration.Name);
		}
	}

	/// <summary>
	/// Reports a by-value cycle diagnostic against the declaration in its own lexical unit environment.
	/// </summary>
	private void ReportByValueCycle(CompilationUnitSyntax unit, TextSpan span, string typeName)
	{
		using var resolution = UseUnit(unit);
		var message = $"Type '{typeName}' contains itself by value and therefore has no finite size. Use a pointer or reference field instead.";
		context.Diagnostics.Report(
			context.FileContexts[context.CurrentUnit!],
			span,
			message,
			DiagnosticIds.TypeContainsItselfByValue);
	}

	/// <summary>
	/// Returns whether <paramref name="symbol"/> is reachable from itself by value. Only aggregates
	/// contribute to size, so every other type kind ends the walk.
	/// </summary>
	private static bool ContainsByValueCycle(TypeSymbol symbol, HashSet<TypeIdentity> active)
	{
		switch (symbol)
		{
			case StructTypeSymbol structType:
				return AnyByValueFieldReaches(
					structType.Fields.Select(field => field.Type),
					active);

			case UnionTypeSymbol unionType:
				return AnyByValueFieldReaches(
					unionType.Fields
						.Where(field => !field.IsVoidVariant)
						.Select(field => field.Type),
					active);

			default:
				return false;
		}
	}

	/// <summary>
	/// Checks declaration dependencies while a generic shape is still open. Follow its defining
	/// fields, not recursively expanded substitutions.
	/// <![CDATA[
	/// Holder<Holder<T>> is a finite application, not a recursive Holder declaration.
	/// ]]>
	/// The concrete layout query checks the
	/// instantiated storage graph independently when its arguments are known.
	/// </summary>
	private static bool AnyByValueFieldReaches(IEnumerable<TypeSymbol> fieldTypes, HashSet<TypeIdentity> active)
	{
		foreach (var fieldType in fieldTypes)
		{
			var declarationShape = fieldType.OpenApplication?.Definition ?? fieldType;
			switch (declarationShape)
			{
				case StructTypeSymbol structType:
					var structureKey = structType.Identity;
					if (!active.Add(structureKey))
						return true;

					if (AnyByValueFieldReaches(
						structType.Fields.Select(field => field.Type),
						active))
					{
						return true;
					}

					active.Remove(structureKey);

					break;

				case UnionTypeSymbol unionType:
					var unionKey = unionType.Identity;
					if (!active.Add(unionKey))
						return true;

					if (AnyByValueFieldReaches(
						unionType.Fields
							.Where(field => !field.IsVoidVariant)
							.Select(field => field.Type),
						active))
					{
						return true;
					}

					active.Remove(unionKey);

					break;

				case ArrayTypeSymbol arrayType:
					if (AnyByValueFieldReaches([arrayType.ElementType], active))
						return true;

					break;

				case SliceTypeSymbol sliceType:
					if (AnyByValueFieldReaches([sliceType.ElementType], active))
						return true;

					break;
			}
		}

		return false;
	}

	/// <summary>
	/// Resolves the headers (delegate signatures, protocol canonical members) of every predeclared type.
	/// </summary>
	public void CompleteHeaders()
	{
		foreach (var pending in _pendingProtocols)
		{
			using var resolution = UseUnit(pending.Unit);

			// Phase-1 structural pre-match: build the canonical member tokens once, resolved in
			// this protocol's namespace, so conformance checks are O(1) set membership
			// (topological, naming-independent) rather than symbolic.
			pending.Symbol.CompleteCanonicalMembers(
				ProtocolCanonicalizer.BuildCanonicalMembers(pending.Declaration, context));
		}

		_pendingProtocols.Clear();

		foreach (var pending in _pendingDelegates)
		{
			using var resolution = UseUnit(pending.Unit);
			CompleteDelegate(pending);
		}

		_pendingDelegates.Clear();
	}

	/// <summary>
	/// Restores the lexical context of the unit that declared a deferred type so its using
	/// directives, namespace alias expansions, and namespace scoping apply to its own names.
	/// </summary>
	private BindingContext.ResolutionEnvironmentScope UseUnit(CompilationUnitSyntax unit)
	{
		return context.EnterResolutionEnvironment(unit);
	}

	/// <summary>
	/// Yields the effective delegate declarations of an ABI block, reporting an unsupported block
	/// calling convention and yielding nothing when the block itself is malformed.
	/// </summary>
	private IEnumerable<DelegateDeclarationSyntax> EffectiveDelegatesIn(DelegateBlockDeclarationSyntax delegateBlock)
	{
		// Delegate ABI blocks ('unsafe "C" { delegate ... }') are pure declaration
		// scopes: they give the contained delegates one calling convention but are
		// NOT executable unsafe blocks. Register each delegate with the block's
		// convention spliced in when the declaration omits its own.
		var blockConvention = delegateBlock.CallingConvention;
		if (blockConvention is not ("C" or "system"))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown calling convention '{delegateBlock.CallingConvention}'. Supported calling conventions are \"C\" and \"system\".";
			context.Diagnostics.Report(
				currentFileContext,
				delegateBlock.Span,
				message,
				DiagnosticIds.UnknownCallingConvention);

			yield break;
		}

		foreach (var delegateDeclaration in delegateBlock.Delegates)
		{
			// If the inner delegate already declares a convention it wins; otherwise
			// it inherits the block's. Emit as a fresh node so PredeclareDelegate sees
			// the effective convention without mutating syntax.
			var effectiveDelegate = delegateDeclaration.IsNative || delegateDeclaration.CallingConvention is not null
				? delegateDeclaration
				: new DelegateDeclarationSyntax(
					delegateDeclaration.Span,
					delegateDeclaration.ReturnType,
					delegateDeclaration.Name,
					delegateDeclaration.GenericParameters,
					delegateDeclaration.Parameters,
					delegateDeclaration.Visibility,
					isNative: true,
					callingConvention: blockConvention,
					delegateDeclaration.NameSpan,
					delegateDeclaration.ReturnTypeSpan);
			yield return effectiveDelegate;
		}
	}

	/// <summary>
	/// Publishes a struct identity (and its generic template, when applicable) without resolving fields.
	/// </summary>
	private void PredeclareStruct(CompilationUnitSyntax unit, StructDeclarationSyntax structDeclaration)
	{
		var mangledName = context.GetMangledName(structDeclaration.Name, context.CurrentNamespace);
		if (IsTypeNameTaken(mangledName, structDeclaration.Name))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = DescribeTypeCollision(mangledName, $"Duplicate type definition '{structDeclaration.Name}'");
			context.Diagnostics.Report(
				currentFileContext,
				DeclarationNameSpan(currentFileContext, structDeclaration.Name, structDeclaration.Span),
				message,
				DiagnosticIds.DuplicateTypeDefinition);

			return;
		}

		var appliedAttributes = _attributes.Verify(structDeclaration.Attributes, "Struct", []);
		var (isMustUse, mustUseMessage) = _attributes.ExtractMustUse(structDeclaration.Attributes);

		context.SymbolUnits[mangledName] = unit;

		var isGenericTemplate = structDeclaration.GenericParameters.Count > 0;
		if (isGenericTemplate)
		{
			context.GenericStructTemplates[mangledName] = structDeclaration;
		}

		// Publish the identity before any field is resolved so self-referential and
		// cross-unit forward field types resolve to this exact instance, which
		// CompleteStruct later populates in place.
		var isCanonicalFormatter = !isGenericTemplate && mangledName == "Formatter" && IsBaseSdkDeclaration(unit);
		var symbol = new StructTypeSymbol(
			mangledName,
			[],
			identity: context.RegisterNominalIdentity(structDeclaration, NominalDeclarationKind.Struct, mangledName))
		{
			RequiresProducerLayout = !isGenericTemplate && context.RequiresProducerLayout(unit),
			IsCanonicalFormatter = isCanonicalFormatter,
			IsDeclaredError = HasErrorAttribute(structDeclaration.Attributes),
			IsStrictMutability = appliedAttributes.Contains("StrictMutability"),
			IsSequentialLayout = appliedAttributes.Contains("SequentialLayout") || isCanonicalFormatter,
			Visibility = structDeclaration.Visibility,
			IsMustUse = isMustUse,
			MustUseMessage = mustUseMessage
		};
		symbol.MarkLayoutIncomplete();

		context.StructTypes[mangledName] = symbol;
		_pendingStructs.Add(new PendingStruct(unit, structDeclaration, symbol, appliedAttributes, isGenericTemplate));
	}

	/// <summary>
	/// Locates the declared type name inside a declaration span so diagnostics can point at the written name.
	/// </summary>
	private TextSpan DeclaredTypeSpan(TextSpan declaration, string? typeName)
	{
		if (string.IsNullOrEmpty(typeName))
			return declaration;

		var source = context.FileContexts[context.CurrentUnit!].Source;
		if (declaration.Start < 0 || declaration.Start >= source.Length)
			return declaration;

		var length = Math.Min(declaration.Length, source.Length - declaration.Start);
		var offset = source.Substring(declaration.Start, length).IndexOf(typeName, StringComparison.Ordinal);
		if (offset >= 0)
			return new TextSpan(declaration.Start + offset, typeName.Length);

		return declaration;
	}

	/// <summary>
	/// Resolves a struct's field symbols into the identity published by <see cref="PredeclareStruct"/>.
	/// </summary>
	private void CompleteStruct(PendingStruct pending)
	{
		var structDeclaration = pending.Declaration;

		// If this is a generic struct template (e.g. struct Point<T>)
		if (pending.IsGenericTemplate)
		{
			// A generic template is never instantiated for the editor, but its body must still
			// be bound so that field types resolve to type parameters (e.g. `T* Ptr` where T is
			// this struct's own parameter). Bind the fields inside a generic scope so completion,
			// go-to-definition and references work on the template itself. No code is emitted for
			// this symbol; instantiation still happens per use site as before.
			var templateFields = new List<StructFieldSymbol>();
			var templateFieldNames = new HashSet<string>();
			context.PushGenericScope("struct", structDeclaration.Name, structDeclaration.GenericParameters, structDeclaration);
			try
			{
				foreach (var field in structDeclaration.Fields)
				{
					if (!templateFieldNames.Add(field.Name))
					{
						var message = $"Duplicate field '{field.Name}' in struct '{structDeclaration.Name}'";
						context.Diagnostics.Report(
							context.FileContexts[context.CurrentUnit!],
							field.Span,
							message,
							DiagnosticIds.DuplicateFieldInStruct);

						continue;
					}

					if (context.ResolveType(field.Type) is not { } fieldType)
					{
						var message = $"Unknown type '{field.Type}' of field '{field.Name}'";
						context.RegisterInvalidAggregateMember(
							pending.Symbol.Name,
							field.Name,
							field,
							DiagnosticIds.UnknownTypeOfField,
							isUnion: false);
						context.Diagnostics.Report(
							context.FileContexts[context.CurrentUnit!],
							DeclaredTypeSpan(field.Span, field.Type),
							message,
							DiagnosticIds.UnknownTypeOfField);

						continue;
					}

					templateFields.Add(new StructFieldSymbol(field.Name, fieldType)
					{
						Visibility = field.Visibility
					});
				}
			}
			finally
			{
				context.PopGenericScope();
			}

			pending.Symbol.PopulateFields(templateFields);
			context.ReplaceTypeInCache(pending.Symbol.Name, pending.Symbol);

			return;
		}

		var fields = new List<StructFieldSymbol>();
		var fieldNames = new HashSet<string>();

		foreach (var field in structDeclaration.Fields)
		{
			if (!fieldNames.Add(field.Name))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Duplicate field '{field.Name}' in struct '{structDeclaration.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					field.Span,
					message,
					DiagnosticIds.DuplicateFieldInStruct);

				continue;
			}

			var fieldType = context.ResolveType(field.Type);
			if (fieldType is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Unknown type '{field.Type}' of field '{field.Name}'";
				context.RegisterInvalidAggregateMember(
					pending.Symbol.Name,
					field.Name,
					field,
					DiagnosticIds.UnknownTypeOfField,
					isUnion: false);
				context.Diagnostics.Report(
					currentFileContext,
					DeclaredTypeSpan(field.Span, field.Type),
					message,
					DiagnosticIds.UnknownTypeOfField);

				continue;
			}

			fields.Add(new StructFieldSymbol(field.Name, fieldType)
			{
				Visibility = field.Visibility
			});
		}

		// Populate the published identity IN PLACE rather than creating a new object.
		// Reference field types resolved during field population captured a PointerTypeSymbol
		// whose ReferencedType is this symbol; mutating its Fields keeps those references valid.
		pending.Symbol.PopulateFields(fields);
		context.ReplaceTypeInCache(pending.Symbol.Name, pending.Symbol);
	}

	/// <summary>
	/// Publishes a union identity (and its generic template, when applicable) without resolving variants.
	/// </summary>
	private void PredeclareUnion(CompilationUnitSyntax unit, UnionDeclarationSyntax unionDeclaration)
	{
		var mangledName = context.GetMangledName(unionDeclaration.Name, context.CurrentNamespace);
		// A local/global declaration shadows any imported resolution of the same bare name
		// that may have been cached via a 'using' lookup (e.g. user `Result<T>` vs stdlib
		// `System.Result<T,E>`); drop the stale entry so the new declaration can win.
		context.InvalidateTypeCache(unionDeclaration.Name);

		if (IsTypeNameTaken(mangledName, unionDeclaration.Name))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = DescribeTypeCollision(mangledName, $"Duplicate type definition '{unionDeclaration.Name}'");
			context.Diagnostics.Report(
				currentFileContext,
				DeclarationNameSpan(currentFileContext, unionDeclaration.Name, unionDeclaration.Span),
				message,
				DiagnosticIds.DuplicateTypeDefinition);

			return;
		}

		var (isMustUse, mustUseMessage) = _attributes.ExtractMustUse(unionDeclaration.Attributes);
		_attributes.VerifyNoSequentialLayout(unionDeclaration.Attributes, "Union");

		ValidateResultShape(unionDeclaration);

		if (unionDeclaration.IsUnsafe && unionDeclaration.GenericParameters.Count > 0)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Raw unsafe union '{unionDeclaration.Name}' cannot be generic.";
			context.Diagnostics.Report(
				currentFileContext,
				unionDeclaration.Span,
				message,
				DiagnosticIds.UnsafeUnionGenericUnsupported);

			return;
		}

		context.SymbolUnits[mangledName] = unit;

		var isGenericTemplate = unionDeclaration.GenericParameters.Count > 0;
		if (isGenericTemplate)
		{
			context.GenericUnionTemplates[mangledName] = unionDeclaration;
		}

		var symbol = new UnionTypeSymbol(mangledName, [], context.RegisterNominalIdentity(unionDeclaration, NominalDeclarationKind.Union, mangledName))
		{
			Visibility = unionDeclaration.Visibility,
			IsMustUse = isMustUse,
			MustUseMessage = mustUseMessage,
			IsUnsafe = unionDeclaration.IsUnsafe,
			IsErrorUnion = HasErrorAttribute(unionDeclaration.Attributes),
			IsDeclaredResult = FindResultAttribute(unionDeclaration.Attributes) is not null,
			IsCanonicalOption = IsCanonicalOptionDeclaration(unit, unionDeclaration)
		};

		symbol.MarkLayoutIncomplete();
		context.UnionTypes[mangledName] = symbol;
		_pendingUnions.Add(new PendingUnion(unit, unionDeclaration, symbol, isGenericTemplate));
	}

	/// <summary>
	/// Returns whether the declaration carries <c>[Error]</c> or <c>[ErrorAttribute]</c>. Error unions are
	/// try/catch error types; the lowering synthesizes <c>default(ErrorUnion)</c> for catch slots,
	/// which the defaultability rules must allow.
	/// </summary>
	private bool HasErrorAttribute(IReadOnlyList<AttributeSyntax> attributes)
	{
		foreach (var attribute in attributes)
		{
			if (_attributes.NormalizeName(attribute.Name) == "Error")
				return true;
		}

		return false;
	}

	/// <summary>
	/// Establishes the canonical Option declaration identity: only the Base-SDK
	/// source's own <c>Option</c> union is marked, using the same origin detection as
	/// <c>BuiltinValidator.ResolveOrigin</c>. Consumers (the default recipe) then rely on the
	/// symbol flag, never on a display-name or shape test, so a user declaration with the same
	/// spelling cannot acquire the flag.
	/// </summary>
	private bool IsCanonicalOptionDeclaration(CompilationUnitSyntax unit, UnionDeclarationSyntax unionDeclaration)
	{
		if (unionDeclaration.Name != "Option" || unionDeclaration.GenericParameters.Count != 1)
			return false;

		return IsBaseSdkDeclaration(unit);
	}

	/// <summary>
	/// Recognizes SDK declarations using the existing trusted source origin rules.
	/// </summary>
	private bool IsBaseSdkDeclaration(CompilationUnitSyntax unit)
	{
		if (!context.FileContexts.TryGetValue(unit, out var fileContext))
			return false;

		if (fileContext.Origin == SourceOrigin.BaseSdk)
			return true;

		if (context.BaseSourcePaths.Count == 0)
			return false;

		return context.BaseSourcePaths.Contains(Path.GetFullPath(fileContext.FilePath));
	}

	/// <summary>
	/// Resolves a union's variant payload types into the identity published by <see cref="PredeclareUnion"/>.
	/// </summary>
	private void CompleteUnion(PendingUnion pending)
	{
		var unionDeclaration = pending.Declaration;

		if (pending.IsGenericTemplate)
		{
			// Same editor-semantics contract as generic structs: bind the variant types inside a
			// generic scope so the uninstantiated template resolves its own type parameters,
			// without instantiating or emitting anything for it.
			var templateFields = new List<UnionFieldSymbol>();
			var templateFieldNames = new HashSet<string>();
			context.PushGenericScope("union", unionDeclaration.Name, unionDeclaration.GenericParameters, unionDeclaration);
			try
			{
				foreach (var field in unionDeclaration.Fields)
				{
					if (!templateFieldNames.Add(field.Name))
					{
						var message = $"Duplicate field '{field.Name}' in union '{unionDeclaration.Name}'";
						context.Diagnostics.Report(
							context.FileContexts[context.CurrentUnit!],
							field.Span,
							message,
							DiagnosticIds.DuplicateFieldInUnion);

						continue;
					}

					if (field.Type == "void")
					{
						templateFields.Add(new UnionFieldSymbol(field.Name, TypeSymbol.Void, isVoidVariant: true)
						{
							Visibility = field.Visibility
						});

						continue;
					}

					if (context.ResolveType(field.Type) is not { } templateFieldType)
					{
						var message = $"Unknown type '{field.Type}' of field '{field.Name}' in union '{unionDeclaration.Name}'";
						context.RegisterInvalidAggregateMember(
							pending.Symbol.Name,
							field.Name,
							field,
							DiagnosticIds.UnknownTypeOfFieldInUnion,
							isUnion: true);
						context.Diagnostics.Report(
							context.FileContexts[context.CurrentUnit!],
							DeclaredTypeSpan(field.Span, field.Type),
							message,
							DiagnosticIds.UnknownTypeOfFieldInUnion);

						continue;
					}

					templateFields.Add(new UnionFieldSymbol(field.Name, templateFieldType, isVoidVariant: false)
					{
						Visibility = field.Visibility
					});
				}
			}
			finally
			{
				context.PopGenericScope();
			}

			pending.Symbol.PopulateFields(templateFields);
			context.ReplaceTypeInCache(pending.Symbol.Name, pending.Symbol);

			return;
		}

		var fields = new List<UnionFieldSymbol>();
		var fieldNames = new HashSet<string>();

		foreach (var field in unionDeclaration.Fields)
		{
			if (!fieldNames.Add(field.Name))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Duplicate field '{field.Name}' in union '{unionDeclaration.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					field.Span,
					message,
					DiagnosticIds.DuplicateFieldInUnion);

				continue;
			}

			TypeSymbol? fieldType;
			var isVoidVariant = field.Type == "void";
			if (isVoidVariant)
			{
				if (unionDeclaration.IsUnsafe)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Raw 'unsafe union' '{unionDeclaration.Name}' cannot contain a 'void' variant; raw unions have no tag and every field must be a concrete ABI-safe value type.";
					context.Diagnostics.Report(
						currentFileContext,
						field.Span,
						message,
						DiagnosticIds.UnsafeUnionFieldNotAbiSafe);

					continue;
				}

				fieldType = TypeSymbol.Void;
			}
			else
			{
				fieldType = context.ResolveType(field.Type ?? string.Empty);
				if (fieldType is null)
				{
					var message = $"Unknown type '{field.Type}' of field '{field.Name}' in union '{unionDeclaration.Name}'";
					context.RegisterInvalidAggregateMember(
						pending.Symbol.Name,
						field.Name,
						field,
						DiagnosticIds.UnknownTypeOfFieldInUnion,
						isUnion: true);
					context.Diagnostics.Report(
						context.FileContexts[context.CurrentUnit!],
						DeclaredTypeSpan(field.Span, field.Type),
						message,
						DiagnosticIds.UnknownTypeOfFieldInUnion);

					continue;
				}

				if (unionDeclaration.IsUnsafe)
				{
					if (!NativeAbiRepresentability.IsNativeAbiRepresentable(fieldType, NativeAbiPosition.RawUnionField))
					{
						var currentFileContext = context.FileContexts[context.CurrentUnit!];
						var hint = NativeAbiRepresentability.SequentialLayoutHint(fieldType, NativeAbiPosition.RawUnionField);
						var message = $"Field '{field.Name}' of type '{fieldType.Name}' is not representable in an 'unsafe union' across the C ABI boundary.{hint}";
						context.Diagnostics.Report(
							currentFileContext,
							field.Span,
							message,
							DiagnosticIds.UnsafeUnionFieldNotAbiSafe);

						continue;
					}
				}
			}

			fields.Add(new UnionFieldSymbol(field.Name, fieldType, isVoidVariant)
			{
				// An omitted field modifier inherits the union visibility for compatibility with
				// existing tagged-union semantics. An explicit modifier remains authoritative so
				// package metadata can preserve a narrower field across serialization boundaries.
				Visibility = field.SyntacticVisibility ?? unionDeclaration.Visibility
			});
		}

		if (unionDeclaration.IsUnsafe && fields.Count == 0)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Raw 'unsafe union' '{unionDeclaration.Name}' requires at least one field.";
			context.Diagnostics.Report(currentFileContext, unionDeclaration.Span, message, DiagnosticIds.UnsafeUnionEmpty);

			return;
		}

		pending.Symbol.PopulateFields(fields);
	}

	/// <summary>
	/// Publishes a protocol identity without building its canonical member tokens.
	/// </summary>
	private void PredeclareProtocol(CompilationUnitSyntax unit, ProtocolDeclarationSyntax protocolDeclaration)
	{
		var mangledName = context.GetMangledName(protocolDeclaration.Name, context.CurrentNamespace);
		if (IsTypeNameTaken(mangledName, protocolDeclaration.Name))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = DescribeTypeCollision(mangledName, $"Duplicate protocol definition '{protocolDeclaration.Name}'");
			context.Diagnostics.Report(
				currentFileContext,
				protocolDeclaration.Span,
				message,
				DiagnosticIds.DuplicateProtocolDefinition);

			return;
		}

		context.SymbolUnits[mangledName] = unit;
		context.ProtocolTemplates[mangledName] = protocolDeclaration;

		var symbol = new ProtocolTypeSymbol(
			mangledName,
			protocolDeclaration.Members,
			protocolDeclaration.GenericParameters,
			protocolDeclaration.Constraint,
			new HashSet<string>(),
			identity: context.RegisterNominalIdentity(protocolDeclaration, NominalDeclarationKind.Protocol, mangledName))
		{
			Visibility = protocolDeclaration.Visibility
		};

		context.ProtocolTypes[mangledName] = symbol;
		_pendingProtocols.Add(new PendingProtocol(unit, protocolDeclaration, symbol));
	}

	/// <summary>
	/// Registers an interface declaration and its raw template symbol before contract hierarchy linking.
	/// </summary>
	public void DeclareInterface(InterfaceDeclarationSyntax interfaceDeclaration)
	{
		var mangledName = context.GetMangledName(interfaceDeclaration.Name, context.CurrentNamespace);
		if (IsTypeNameTaken(mangledName, interfaceDeclaration.Name))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = DescribeTypeCollision(mangledName, $"Duplicate interface definition '{interfaceDeclaration.Name}'");
			context.Diagnostics.Report(
				currentFileContext,
				interfaceDeclaration.Span,
				message,
				DiagnosticIds.DuplicateInterfaceDefinition);

			return;
		}

		context.SymbolUnits[mangledName] = context.CurrentUnit!;
		context.InterfaceTemplates[mangledName] = interfaceDeclaration;
		context.InterfaceTypes[mangledName] = new InterfaceTypeSymbol(
			mangledName,
			interfaceDeclaration,
			identity: context.RegisterNominalIdentity(interfaceDeclaration, NominalDeclarationKind.Interface, mangledName))
		{
			Visibility = interfaceDeclaration.Visibility
		};
	}

	/// <summary>
	/// Publishes a delegate identity (and its generic template, when applicable) without resolving
	/// the return or parameter types.
	/// </summary>
	private void PredeclareDelegate(CompilationUnitSyntax unit, DelegateDeclarationSyntax delegateDeclaration)
	{
		var mangledName = context.GetMangledName(delegateDeclaration.Name, context.CurrentNamespace);
		if (IsTypeNameTaken(mangledName, delegateDeclaration.Name))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = DescribeTypeCollision(mangledName, $"Duplicate type definition '{delegateDeclaration.Name}'");
			context.Diagnostics.Report(
				currentFileContext,
				delegateDeclaration.NameSpan,
				message,
				DiagnosticIds.DuplicateTypeDefinition);

			return;
		}

		var isNative = delegateDeclaration.IsNative;
		var callingConvention = delegateDeclaration.CallingConvention;
		if (isNative && callingConvention is not ("C" or "system"))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown calling convention '{callingConvention}'. Supported calling conventions are \"C\" and \"system\".";
			context.Diagnostics.Report(
				currentFileContext,
				delegateDeclaration.Span,
				message,
				DiagnosticIds.UnknownCallingConvention);

			return;
		}

		if (isNative && delegateDeclaration.GenericParameters.Count > 0)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Native delegate '{delegateDeclaration.Name}' cannot be generic.";
			context.Diagnostics.Report(
				currentFileContext,
				delegateDeclaration.Span,
				message,
				DiagnosticIds.NativeDelegateGenericUnsupported);

			return;
		}

		context.SymbolUnits[mangledName] = unit;

		// Generic delegate template: register the template; parameters/return are resolved
		// per-instantiation (mirroring generic structs).
		var isGenericTemplate = delegateDeclaration.GenericParameters.Count > 0;
		if (isGenericTemplate)
		{
			context.GenericDelegateTemplates[mangledName] = delegateDeclaration;
		}

		var symbol = new DelegateTypeSymbol(
			mangledName,
			TypeSymbol.Void,
			Array.Empty<ParameterSymbol>(),
			delegateDeclaration.GenericParameters,
			Array.Empty<TypeSymbol>(),
			isNative,
			callingConvention,
			context.RegisterNominalIdentity(delegateDeclaration, isNative ? NominalDeclarationKind.NativeDelegate : NominalDeclarationKind.SafeDelegate, mangledName))
		{
			Visibility = delegateDeclaration.Visibility
		};

		context.DelegateTypes[mangledName] = symbol;
		_pendingDelegates.Add(new PendingDelegate(unit, delegateDeclaration, symbol, isGenericTemplate));
	}

	/// <summary>
	/// Resolves a delegate's return/parameter types into the identity published by
	/// <see cref="PredeclareDelegate"/>, including native calling-convention metadata,
	/// provenance-independent return validation, and ordinary delegate parameters.
	/// </summary>
	private void CompleteDelegate(PendingDelegate pending)
	{
		var delegateDeclaration = pending.Declaration;
		var isNative = pending.Symbol.IsNative;

		if (pending.IsGenericTemplate)
		{
			context.PushGenericScope("delegate", delegateDeclaration.Name, delegateDeclaration.GenericParameters, delegateDeclaration);
			try
			{
				var templateReturn = context.ResolveType(delegateDeclaration.ReturnType);
				var templateParameters = delegateDeclaration.Parameters
					.Select(parameter => new ParameterSymbol(parameter.Name, context.ResolveType(parameter.Type) ?? TypeSymbol.Void))
					.ToList();
				pending.Symbol.CompleteSignature(templateReturn ?? TypeSymbol.Void, templateParameters);
			}
			finally
			{
				context.PopGenericScope();
			}

			return;
		}

		var returnType = context.ResolveType(delegateDeclaration.ReturnType);
		if (returnType is null)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Unknown return type '{delegateDeclaration.ReturnType}' in delegate declaration '{delegateDeclaration.Name}'";
			context.Diagnostics.Report(
				currentFileContext,
				delegateDeclaration.ReturnTypeSpan,
				message,
				DiagnosticIds.UnknownReturnTypeInDelegateDeclaration);

			return;
		}

		if (isNative)
		{
			if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, returnType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Return type '{returnType.Name}' is resource-bearing.";
				context.Diagnostics.Report(
					currentFileContext,
					delegateDeclaration.ReturnTypeSpan,
					message,
					DiagnosticIds.NativeAbiResourceBearing);

				return;
			}

			if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(returnType))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Return type '{returnType.Name}' contains an enum without explicit ABI storage.";
				context.Diagnostics.Report(
					currentFileContext,
					delegateDeclaration.ReturnTypeSpan,
					message,
					DiagnosticIds.NativeEnumRequiresExplicitStorage);

				return;
			}

			if (!NativeAbiRepresentability.IsNativeAbiRepresentable(returnType, NativeAbiPosition.Return))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var hint = NativeAbiRepresentability.SequentialLayoutHint(returnType, NativeAbiPosition.Return);
				var message = $"Return type '{returnType.Name}' of native delegate '{delegateDeclaration.Name}' is not representable across the C ABI boundary.{hint}";
				context.Diagnostics.Report(
					currentFileContext,
					delegateDeclaration.ReturnTypeSpan,
					message,
					DiagnosticIds.NativeAbiTypeNotRepresentable);

				return;
			}

			if (!NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(returnType, context.LayoutService, context.NativeAggregateAbiSupported))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Return aggregate '{returnType.Name}' of native delegate '{delegateDeclaration.Name}' has no verified target ABI classification.";
				context.Diagnostics.Report(
					currentFileContext,
					delegateDeclaration.ReturnTypeSpan,
					message,
					DiagnosticIds.NativeAbiAggregateUnclassified);

				return;
			}
		}
		else if (!DelegateTypeHelpers.IsProvenanceIndependentReturn(returnType))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var provenanceId = returnType switch
			{
				PointerTypeSymbol => DiagnosticIds.DelegateReturnRefType,
				SliceTypeSymbol => DiagnosticIds.DelegateReturnSliceType,
				_ => DiagnosticIds.DelegateReturnTransitiveProvenance,
			};
			var message = $"Invalid delegate return type '{returnType.Name}': delegate '{delegateDeclaration.Name}' may not return a provenance-bearing type (§3.2).";
			context.Diagnostics.Report(
				currentFileContext,
				delegateDeclaration.ReturnTypeSpan,
				message,
				provenanceId);
		}

		var parameters = new List<ParameterSymbol>();

		foreach (var parameter in delegateDeclaration.Parameters)
		{
			// Receiver forms ('ref this'/'refvar this') are not permitted on delegate parameters.
			if (parameter.Name == "this")
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Delegate parameter may not be a receiver ('{parameter.Type} this'); delegates declare ordinary value/reference parameters only.";
				context.Diagnostics.Report(
					currentFileContext,
					parameter.Span,
					message,
					DiagnosticIds.ReceiverParamInDelegateDeclaration);

				continue;
			}

			var paramType = context.ResolveType(parameter.Type);
			if (paramType is null)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Unknown parameter type '{parameter.Type}' in delegate declaration '{delegateDeclaration.Name}'";
				context.Diagnostics.Report(
					currentFileContext,
					parameter.Span,
					message,
					DiagnosticIds.UnknownParameterTypeInDelegateDeclaration);

				continue;
			}

			if (isNative)
			{
				if (NativeAbiSemanticSafety.ContainsResourceBearingValue(context, paramType))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Parameter '{parameter.Name}' is resource-bearing.";
					context.Diagnostics.Report(currentFileContext, parameter.Span, message, DiagnosticIds.NativeAbiResourceBearing);

					continue;
				}

				if (NativeAbiRepresentability.ContainsEnumWithoutExplicitStorage(paramType))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Parameter '{parameter.Name}' contains an enum without explicit ABI storage.";
					context.Diagnostics.Report(currentFileContext, parameter.Span, message, DiagnosticIds.NativeEnumRequiresExplicitStorage);

					continue;
				}

				if (!NativeAbiRepresentability.IsNativeAbiRepresentable(paramType, NativeAbiPosition.Parameter))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var hint = NativeAbiRepresentability.SequentialLayoutHint(paramType, NativeAbiPosition.Parameter);
					var message = $"Parameter '{parameter.Name}' of type '{paramType.Name}' in native delegate '{delegateDeclaration.Name}' is not representable across the C ABI boundary.{hint}";
					context.Diagnostics.Report(
						currentFileContext,
						parameter.Span,
						message,
						DiagnosticIds.NativeAbiTypeNotRepresentable);

					continue;
				}

				if (!NativeAbiAggregateClassification.IsVerifiedForDirectBoundary(paramType, context.LayoutService, context.NativeAggregateAbiSupported))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Parameter aggregate '{paramType.Name}' in native delegate '{delegateDeclaration.Name}' has no verified target ABI classification.";
					context.Diagnostics.Report(
						currentFileContext,
						parameter.Span,
						message,
						DiagnosticIds.NativeAbiAggregateUnclassified);

					continue;
				}
			}

			parameters.Add(new ParameterSymbol(parameter.Name, paramType));
		}

		pending.Symbol.CompleteSignature(returnType, parameters);
	}

	/// <summary>
	/// Validates the shape of a union marked with <c>[Result]</c>.
	/// </summary>
	private void ValidateResultShape(UnionDeclarationSyntax unionDeclaration)
	{
		var attribute = FindResultAttribute(unionDeclaration.Attributes);
		if (attribute is null)
			return;

		var currentFileContext = context.FileContexts[context.CurrentUnit!];

		if (attribute.Arguments.Count > 0)
		{
			var message = "The '[Result]' attribute does not accept arguments.";
			context.Diagnostics.Report(currentFileContext, unionDeclaration.Span, message, DiagnosticIds.ResultShapeArguments);
		}

		var okCount = unionDeclaration.Fields.Count(field => field.Name == "Ok");
		var errCount = unionDeclaration.Fields.Count(field => field.Name == "Err");

		if (okCount == 0)
		{
			var message = $"Result union '{unionDeclaration.Name}' must declare an 'Ok' variant.";
			context.Diagnostics.Report(currentFileContext, unionDeclaration.Span, message, DiagnosticIds.ResultShapeMissingOk);
		}

		if (errCount == 0)
		{
			var message = $"Result union '{unionDeclaration.Name}' must declare an 'Err' variant.";
			context.Diagnostics.Report(currentFileContext, unionDeclaration.Span, message, DiagnosticIds.ResultShapeMissingErr);
		}

		if (okCount == 1 && errCount == 1 && unionDeclaration.Fields.Count > 2)
		{
			var message = $"Result union '{unionDeclaration.Name}' must declare exactly the 'Ok' and 'Err' variants.";
			context.Diagnostics.Report(currentFileContext, unionDeclaration.Span, message, DiagnosticIds.ResultShapeExtraVariant);
		}

		var errField = unionDeclaration.Fields.FirstOrDefault(field => field.Name == "Err");
		if (errField is not null && errField.Type == "void")
		{
			var message = $"Result union '{unionDeclaration.Name}' cannot use a 'void' error variant.";
			context.Diagnostics.Report(currentFileContext, errField.Span, message, DiagnosticIds.ResultShapeVoidErr);
		}
	}

	/// <summary>
	/// Finds the <c>[Result]</c> attribute in a declaration's attribute list, accepting optional qualification and suffix.
	/// </summary>
	private static AttributeSyntax? FindResultAttribute(IReadOnlyList<AttributeSyntax>? attributes)
	{
		if (attributes is null)
			return null;

		foreach (var attribute in attributes)
		{
			var name = attribute.Name;
			var lastDot = name.LastIndexOf('.');
			var leaf = lastDot >= 0 ? name[(lastDot + 1)..] : name;
			if (leaf.EndsWith("Attribute", StringComparison.Ordinal))
			{
				leaf = leaf[..^"Attribute".Length];
			}

			if (leaf == "Result")
				return attribute;
		}

		return null;
	}

	/// <summary>
	/// Determines whether a type name is already taken by any declared type, in any kind, or by a
	/// builtin primitive spelling.
	/// </summary>
	/// <remarks>
	/// Every declaration kind must answer this identically. Scanning only its own registry makes
	/// duplicate detection order-dependent: a <c>union Thing</c> seen before <c>struct Thing</c> was
	/// reported, while the same pair in the opposite order was accepted because the struct only
	/// consulted <c>StructTypes</c>. Because predeclaration publishes identities for all units before
	/// any storage is resolved, an undetected clash would otherwise silently leave two distinct
	/// symbols reachable under one name.
	/// </remarks>
	private bool IsTypeNameTaken(string mangledName, string declaredName)
	{
		if (context.StructTypes.ContainsKey(mangledName))
			return true;

		if (context.UnionTypes.ContainsKey(mangledName))
			return true;

		if (context.InterfaceTypes.ContainsKey(mangledName))
			return true;

		if (context.ProtocolTypes.ContainsKey(mangledName))
			return true;

		if (context.EnumTypes.ContainsKey(mangledName))
			return true;

		if (context.DelegateTypes.ContainsKey(mangledName))
			return true;

		return TypeSymbol.FromName(declaredName) is not null;
	}

	/// <summary>
	/// Keeps ordinary duplicate-type diagnostics intact while naming independent package
	/// producers whose declarations cannot coexist in the current lookup slot.
	/// </summary>
	private string DescribeTypeCollision(string name, string message)
	{
		if (!context.SymbolUnits.TryGetValue(name, out var existing))
			return message;

		var conflict = context.DescribeProducerConflict(existing, context.CurrentUnit);
		if (conflict is null)
			return message;

		return $"{message}. Declarations from {conflict} cannot be distinguished by current lookup.";
	}

	/// <summary>
	/// Locates the written declaration name inside a span, falling back to a bounded span when it cannot be found.
	/// </summary>
	private static TextSpan DeclarationNameSpan(CompilationContext fileContext, string name, TextSpan declarationSpan)
	{
		var source = fileContext.Source;
		if (declarationSpan.Start >= 0 && declarationSpan.Start < source.Length)
		{
			var length = Math.Min(declarationSpan.Length, source.Length - declarationSpan.Start);
			var index = source.IndexOf(name, declarationSpan.Start, length, StringComparison.Ordinal);
			if (index >= 0)
				return new TextSpan(index, name.Length);
		}

		return new TextSpan(declarationSpan.Start, Math.Min(name.Length, Math.Max(1, declarationSpan.Length)));
	}

	/// <summary>
	/// Publishes an enum declaration, validates its storage and flag rules, and evaluates compile-time variant values.
	/// </summary>
	public void DeclareEnum(EnumDeclarationSyntax enumDeclaration)
	{
		var mangledName = context.GetMangledName(enumDeclaration.Name, context.CurrentNamespace);
		if (IsTypeNameTaken(mangledName, enumDeclaration.Name))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = DescribeTypeCollision(mangledName, $"Duplicate type definition '{enumDeclaration.Name}'");
			context.Diagnostics.Report(
				currentFileContext,
				DeclarationNameSpan(currentFileContext, enumDeclaration.Name, enumDeclaration.Span),
				message,
				DiagnosticIds.DuplicateTypeDefinition);

			return;
		}

		var appliedAttributes = _attributes.Verify(enumDeclaration.Attributes, "Struct", []);
		// Enums reuse the "Struct" target string for legacy reasons; SequentialLayout is
		// struct-only and must still be rejected here.
		_attributes.VerifyNoSequentialLayout(enumDeclaration.Attributes, "Enum");
		var isFlags = appliedAttributes.Contains("Flags");
		var isNonExhaustive = appliedAttributes.Contains("NonExhaustive");

		var storageName = enumDeclaration.StorageType ?? "int";
		if (!AllowedEnumStorageTypes.Contains(storageName))
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Invalid underlying storage type '{storageName}' for enum '{enumDeclaration.Name}'. Allowed storage types: int, uint, short, ushort, long, ulong, char, byte, sbyte.";
			context.Diagnostics.Report(
				currentFileContext,
				enumDeclaration.Span,
				message,
				DiagnosticIds.InvalidUnderlyingStorageTypeForEnumAllowedStorageTypesIntUin);

			return;
		}

		// [Flags] (§3.A.1): a bitmask enum is only well-formed over unsigned storage,
		// otherwise the synthesized ~ operator could produce negative intermediate values.
		if (isFlags && storageName is "int" or "short" or "long" or "sbyte")
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Invalid underlying storage type '{storageName}' for [Flags] enum '{enumDeclaration.Name}': [Flags] enums require unsigned storage (uint, ushort, byte, ulong, or char).";
			context.Diagnostics.Report(
				currentFileContext,
				enumDeclaration.Span,
				message,
				DiagnosticIds.InvalidUnderlyingStorageTypeForFlagsEnumFlagsEnumsRequireUns);

			return;
		}

		// The Empty Restriction (§1.A): an enum must contain at least one variant.
		if (enumDeclaration.Variants.Count == 0)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Enum '{enumDeclaration.Name}' must contain at least one variant (empty enums are prohibited).";
			context.Diagnostics.Report(
				currentFileContext,
				enumDeclaration.Span,
				message,
				DiagnosticIds.EnumMustContainAtLeastOneVariantEmptyEnumsAreProhibited);

			return;
		}

		context.SymbolUnits[mangledName] = context.CurrentUnit!;

		var storageType = TypeSymbol.FromName(storageName)!;
		var variants = new List<EnumVariantSymbol>();
		var variantNames = new HashSet<string>();
		var nextAuto = BigInteger.Zero;
		var declaredValues = new Dictionary<string, BigInteger>(StringComparer.Ordinal);

		// [Flags] bookkeeping (§3.A): every produced/consumed value must be unique, and
		// auto-generated unvalued variants advance relative to the highest atomic bit.
		var usedFlagValues = isFlags ? new HashSet<BigInteger>() : null;
		BigInteger? highestAtomicFlag = null;

		foreach (var variant in enumDeclaration.Variants)
		{
			if (!variantNames.Add(variant.Name))
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				var message = $"Duplicate variant '{variant.Name}' in enum '{enumDeclaration.Name}'";
				context.Diagnostics.Report(currentFileContext, variant.Span, message, DiagnosticIds.DuplicateVariantInEnum);

				continue;
			}

			BigInteger value;

			if (variant.Value is null)
			{
				if (!isFlags)
				{
					value = nextAuto;
				}
				else if (highestAtomicFlag is null)
				{
					// (§3.A.3) First unvalued flag: a leading None/Zero names the empty
					// mask (0); anything else starts the sequence at the first bit (1).
					value = IsZeroFlagName(variant.Name) ? 0 : 1;
				}
				else
				{
					// (§3.A.4) Relative auto-advance: next bit above the highest atomic flag.
					value = highestAtomicFlag.Value << 1;
				}
			}
			else
			{
				var resolved = ConstantExpressionEvaluator.EvaluateEnumInitializer(
					variant.Value,
					storageType,
					name => declaredValues.TryGetValue(name, out var previous) ? previous : null);
				if (resolved is not IntegerConstant integer)
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var invalidReason = resolved is ConstantInvalid invalid ? invalid.Reason : string.Empty;
					var message = $"Variant '{variant.Name}' in enum '{enumDeclaration.Name}' must be assigned a compile-time constant integer value. {invalidReason}";
					context.Diagnostics.Report(
						currentFileContext,
						variant.Value.Span,
						message,
						DiagnosticIds.VariantInEnumMustBeAssignedACompileTimeConstantIntegerValue);

					continue;
				}

				value = integer.Value;
			}

			if (IntegerConstantOperations.FormEnumInteger(value, storageType) is ConstantInvalid rangeFailure)
			{
				var currentFileContext = context.FileContexts[context.CurrentUnit!];
				context.Diagnostics.Report(
					currentFileContext,
					variant.Span,
					rangeFailure.Reason,
					DiagnosticIds.VariantInEnumMustBeAssignedACompileTimeConstantIntegerValue);

				continue;
			}

			if (isFlags)
			{
				// (§3.A.2) The zero mask must be explicitly named None/Empty/Unset/Zero.
				if (value == 0 && !IsZeroFlagName(variant.Name))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Variant '{variant.Name}' in [Flags] enum '{enumDeclaration.Name}' has value 0 and must be named None, Empty, Unset, or Zero.";
					context.Diagnostics.Report(
						currentFileContext,
						variant.Span,
						message,
						DiagnosticIds.VariantInFlagsEnumHasValue0AndMustBeNamedNoneEmptyUnsetOrZer);

					continue;
				}

				// (§3.A.4) Collision detection: composite masks and atomic bits are all
				// reserved; a duplicate (incl. two identical auto/explicit values) is an error.
				if (!usedFlagValues!.Add(value))
				{
					var currentFileContext = context.FileContexts[context.CurrentUnit!];
					var message = $"Variant '{variant.Name}' in [Flags] enum '{enumDeclaration.Name}' collides with an existing value '{value}'.";
					context.Diagnostics.Report(
						currentFileContext,
						variant.Span,
						message,
						DiagnosticIds.VariantInFlagsEnumCollidesWithAnExistingValue);

					continue;
				}
			}

			if (isFlags && IsPowerOfTwo(value))
			{
				if (highestAtomicFlag is null || value > highestAtomicFlag.Value)
				{
					highestAtomicFlag = value;
				}
			}

			declaredValues.Add(variant.Name, value);
			// EnumVariantSymbol retains its existing 64-bit storage carrier.
			// Only the ulong high half needs a bit-preserving signed projection.
			var stored = value > long.MaxValue ? unchecked((long)(ulong)value) : (long)value;
			variants.Add(new EnumVariantSymbol(variant.Name, stored));
			nextAuto = value + 1;
		}

		var (isMustUse, mustUseMessage) = _attributes.ExtractMustUse(enumDeclaration.Attributes);

		var enumSymbol = new EnumTypeSymbol(
			mangledName,
			variants,
			storageType,
			context.RegisterNominalIdentity(enumDeclaration, NominalDeclarationKind.Enum, mangledName))
		{
			HasExplicitStorageType = enumDeclaration.StorageType is not null,
			IsDeclaredError = HasErrorAttribute(enumDeclaration.Attributes),
			IsFlags = isFlags,
			IsNonExhaustive = isNonExhaustive,
			Visibility = enumDeclaration.Visibility,
			IsMustUse = isMustUse,
			MustUseMessage = mustUseMessage
		};

		context.EnumTypes[mangledName] = enumSymbol;
		context.ReplaceTypeInCache(mangledName, enumSymbol);
	}

	/// <summary>
	/// Returns whether a flag variant name is one of the canonical names permitted for the zero-valued empty mask.
	/// </summary>
	private static bool IsZeroFlagName(string name)
	{
		return name is "None" or "Empty" or "Unset" or "Zero";
	}

	/// <summary>
	/// Returns whether a positive integral flag value contains exactly one set bit.
	/// </summary>
	private static bool IsPowerOfTwo(BigInteger value)
	{
		if (value <= 0)
			return false;

		return (value & (value - 1)) == 0;
	}
}
