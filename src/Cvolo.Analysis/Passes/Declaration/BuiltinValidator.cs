using Cvolo.Analysis.Builtins;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Validates builtin declaration manifests and binds recognized builtin declarations in the Base SDK.
/// </summary>
internal sealed class BuiltinValidator(BindingContext context)
{
	private const string BuiltinOutsideBaseMessage =
		"'builtin' declarations are restricted to the Base SDK; project, System, and package source cannot declare builtins.";

	private const string BuiltinCallableHasBodyMessage =
		"A 'builtin' callable must be declaration-only and cannot declare a body.";

	private static readonly BuiltinId[] RequiredBuiltins =
	[
		BuiltinId.SizeOf,
		BuiltinId.AlignOf,
		BuiltinId.OffsetOf,
		BuiltinId.Type,
		BuiltinId.UnsafeBodyAttribute,
		BuiltinId.NoAliasAttribute,
		BuiltinId.SuppressWarningAttribute,
		BuiltinId.FlagsAttribute,
		BuiltinId.NonExhaustiveAttribute,
		BuiltinId.StrictMutabilityAttribute,
		BuiltinId.IntrinsicAttribute,
		BuiltinId.MustUseAttribute,
		BuiltinId.ErrorAttribute,
		BuiltinId.ResultAttribute,
		BuiltinId.InlineAttribute,
		BuiltinId.NeverInlineAttribute,
		BuiltinId.LibraryImportAttribute,
		BuiltinId.ImportNameAttribute,
		BuiltinId.ExposeNameAttribute,
		BuiltinId.SequentialLayoutAttribute
	];

	/// <summary>
	/// Validates builtin declarations across all compilation units and reports missing required Base SDK builtins.
	/// </summary>
	public void Validate(IEnumerable<CompilationUnitSyntax> units)
	{
		var declared = new Dictionary<BuiltinId, SyntaxNode>();
		var builtinDomainSeen = false;
		CompilationUnitSyntax? firstBaseUnit = null;

		foreach (var unit in units)
		{
			var origin = ResolveOrigin(unit);
			if (origin == SourceOrigin.BaseSdk)
			{
				firstBaseUnit ??= unit;
			}

			var members = unit.NamespaceDeclaration != null ? unit.NamespaceDeclaration.Members : unit.Members;
			// A partial Base declaration subset (for example, Option/Result
			// transport) is not the builtin manifest. Once a Base unit
			// declares any builtin, its manifest must be complete.
			if (origin == SourceOrigin.BaseSdk && members.Any(IsBuiltinDeclaration))
			{
				builtinDomainSeen = true;
			}

			foreach (var member in members)
			{
				switch (member)
				{
					case FunctionDeclarationSyntax function:
						ValidateFunction(unit, origin, function, declared);

						break;

					case ConstructorDeclarationSyntax constructor:
						ValidateConstructor(unit, origin, constructor, declared);

						break;

					case DestructorDeclarationSyntax destructor:
						ValidateDestructor(unit, origin, destructor, declared);

						break;

					case StructDeclarationSyntax structDeclaration:
						ValidateType(
							unit,
							origin,
							structDeclaration,
							structDeclaration.IsBuiltin,
							structDeclaration.Name,
							BuiltinDeclarationKind.Struct,
							declared);

						break;

					case UnionDeclarationSyntax unionDeclaration:
						ValidateType(
							unit,
							origin,
							unionDeclaration,
							unionDeclaration.IsBuiltin,
							unionDeclaration.Name,
							BuiltinDeclarationKind.Union,
							declared);

						break;

					case EnumDeclarationSyntax enumDeclaration:
						ValidateType(
							unit,
							origin,
							enumDeclaration,
							enumDeclaration.IsBuiltin,
							enumDeclaration.Name,
							BuiltinDeclarationKind.Enum,
							declared);

						break;

					case ExtensionDeclarationSyntax extension:
						ValidateExtension(unit, origin, extension, declared);

						break;
				}
			}
		}

		if (builtinDomainSeen && firstBaseUnit is not null)
		{
			var fileContext = context.FileContexts[firstBaseUnit];

			foreach (var required in RequiredBuiltins)
			{
				if (declared.ContainsKey(required))
					continue;

				var entry = BuiltinCatalog.All.First(candidate => candidate.Id == required);
				var message = $"The Base SDK is missing the required builtin declaration '{entry.Name}'.";
				context.Diagnostics.Report(
					fileContext,
					new TextSpan(0, 0),
					message,
					DiagnosticIds.RequiredBuiltinMissing);
			}
		}
	}

	/// <summary>
	/// A Base fragment that only declares ordinary templates must not
	/// assert an incomplete builtin domain. Actual builtin declarations
	/// still activate the entire required-manifest check.
	/// </summary>
	private static bool IsBuiltinDeclaration(SyntaxNode declaration)
	{
		switch (declaration)
		{
			case FunctionDeclarationSyntax function:
				return function.IsBuiltin;

			case ConstructorDeclarationSyntax constructor:
				return constructor.IsBuiltin;

			case DestructorDeclarationSyntax destructor:
				return destructor.IsBuiltin;

			case StructDeclarationSyntax structure:
				return structure.IsBuiltin;

			case UnionDeclarationSyntax union:
				return union.IsBuiltin;

			case EnumDeclarationSyntax enumeration:
				return enumeration.IsBuiltin;

			case ExtensionDeclarationSyntax extension:
				if (extension.Methods.Any(method => method.IsBuiltin))
					return true;

				if (extension.Constructors.Any(constructor => constructor.IsBuiltin))
					return true;

				return extension.Destructors.Any(destructor => destructor.IsBuiltin);

			default:
				return false;
		}
	}

	/// <summary>
	/// Resolves the trusted source origin of a compilation unit, including configured Base SDK source paths.
	/// </summary>
	private SourceOrigin ResolveOrigin(CompilationUnitSyntax unit)
	{
		if (!context.FileContexts.TryGetValue(unit, out var fileContext))
			return SourceOrigin.Project;

		if (fileContext.Origin == SourceOrigin.BaseSdk)
			return SourceOrigin.BaseSdk;

		if (context.BaseSourcePaths.Count == 0)
			return fileContext.Origin;

		if (context.BaseSourcePaths.Contains(Path.GetFullPath(fileContext.FilePath)))
			return SourceOrigin.BaseSdk;

		return fileContext.Origin;
	}

	/// <summary>
	/// Validates every builtin-candidate method, constructor, and destructor declared by an extension block.
	/// </summary>
	private void ValidateExtension(
		CompilationUnitSyntax unit,
		SourceOrigin origin,
		ExtensionDeclarationSyntax extension,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		foreach (var method in extension.Methods)
		{
			ValidateExtensionMethod(unit, origin, extension, method, declared);
		}

		foreach (var constructor in extension.Constructors)
		{
			ValidateConstructor(unit, origin, constructor, declared);
		}

		foreach (var destructor in extension.Destructors)
		{
			ValidateDestructor(unit, origin, destructor, declared);
		}
	}

	/// <summary>
	/// Validates and binds one builtin extension method declaration against the builtin catalog.
	/// </summary>
	private void ValidateExtensionMethod(
		CompilationUnitSyntax unit,
		SourceOrigin origin,
		ExtensionDeclarationSyntax extension,
		FunctionDeclarationSyntax method,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		if (!method.IsBuiltin)
			return;

		var fileContext = context.FileContexts[unit];

		if (origin != SourceOrigin.BaseSdk)
		{
			context.Diagnostics.Report(
				fileContext,
				method.Span,
				BuiltinOutsideBaseMessage,
				DiagnosticIds.BuiltinOutsideBase);

			return;
		}

		if (method.HasBody)
		{
			context.Diagnostics.Report(
				fileContext,
				method.NameSpan,
				BuiltinCallableHasBodyMessage,
				DiagnosticIds.BuiltinCallableHasBody);
		}

		if (method.IsAssociated)
		{
			var message = "A 'builtin' extension method must be an instance method reachable through its receiver.";
			context.Diagnostics.Report(
				fileContext,
				method.Span,
				message,
				DiagnosticIds.BuiltinShapeMismatch);

			return;
		}

		var signature = new BuiltinExtensionSignature(
			extension.ExtendedTypeName,
			method.Name,
			method.ReturnType,
			method.Parameters
				.Select(parameter => parameter.Type)
				.ToArray(),
			method.GenericParameters.Count);
		BindExtension(fileContext, signature, method, declared);
	}

	/// <summary>
	/// Binds a validated builtin extension signature to its catalog entry and reports unknown or duplicate entries.
	/// </summary>
	private void BindExtension(
		CompilationContext fileContext,
		BuiltinExtensionSignature signature,
		FunctionDeclarationSyntax declaration,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		if (!BuiltinCatalog.TryGetExtension(signature, out var entry))
		{
			var message = $"Unknown builtin extension signature '{signature.DisplayText}'.";
			context.Diagnostics.Report(
				fileContext,
				declaration.Span,
				message,
				DiagnosticIds.UnknownBuiltinDeclaration);

			return;
		}

		if (declared.TryGetValue(entry.Id, out _))
		{
			var message = $"Builtin extension method '{signature.DisplayText}' is declared more than once in the Base SDK.";
			context.Diagnostics.Report(
				fileContext,
				declaration.Span,
				message,
				DiagnosticIds.DuplicateBuiltinDeclaration);

			return;
		}

		declared[entry.Id] = declaration;
		context.BuiltinBindings[declaration] = entry.Id;
	}

	/// <summary>
	/// Validates and binds one builtin top-level function declaration.
	/// </summary>
	private void ValidateFunction(
		CompilationUnitSyntax unit,
		SourceOrigin origin,
		FunctionDeclarationSyntax function,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		if (!function.IsBuiltin)
			return;

		var fileContext = context.FileContexts[unit];

		if (origin != SourceOrigin.BaseSdk)
		{
			context.Diagnostics.Report(
				fileContext,
				function.Span,
				BuiltinOutsideBaseMessage,
				DiagnosticIds.BuiltinOutsideBase);

			return;
		}

		if (function.HasBody)
		{
			context.Diagnostics.Report(
				fileContext,
				function.NameSpan,
				BuiltinCallableHasBodyMessage,
				DiagnosticIds.BuiltinCallableHasBody);
		}

		Bind(fileContext, function, function.Name, BuiltinDeclarationKind.Function, declared);
	}

	/// <summary>
	/// Allows bodyless constructors only when marked builtin and binds builtin constructors in the Base SDK.
	/// </summary>
	private void ValidateConstructor(
		CompilationUnitSyntax unit,
		SourceOrigin origin,
		ConstructorDeclarationSyntax constructor,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		var fileContext = context.FileContexts[unit];

		if (!constructor.IsBuiltin)
		{
			if (constructor.IsDeclarationOnly)
			{
				var message = $"Constructor '{constructor.StructName}' must declare a body unless it is marked 'builtin'.";
				context.Diagnostics.Report(
					fileContext,
					constructor.Span,
					message,
					DiagnosticIds.OrdinaryCallableBodyless);
			}

			return;
		}

		if (origin != SourceOrigin.BaseSdk)
		{
			context.Diagnostics.Report(
				fileContext,
				constructor.Span,
				BuiltinOutsideBaseMessage,
				DiagnosticIds.BuiltinOutsideBase);

			return;
		}

		Bind(fileContext, constructor, constructor.StructName, BuiltinDeclarationKind.Function, declared);
	}

	/// <summary>
	/// Allows bodyless destructors only when marked builtin and binds builtin destructors in the Base SDK.
	/// </summary>
	private void ValidateDestructor(
		CompilationUnitSyntax unit,
		SourceOrigin origin,
		DestructorDeclarationSyntax destructor,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		var fileContext = context.FileContexts[unit];

		if (!destructor.IsBuiltin)
		{
			if (destructor.IsDeclarationOnly)
			{
				var message = $"Destructor '~{destructor.StructName}' must declare a body unless it is marked 'builtin'.";
				context.Diagnostics.Report(
					fileContext,
					destructor.Span,
					message,
					DiagnosticIds.OrdinaryCallableBodyless);
			}

			return;
		}

		if (origin != SourceOrigin.BaseSdk)
		{
			context.Diagnostics.Report(
				fileContext,
				destructor.Span,
				BuiltinOutsideBaseMessage,
				DiagnosticIds.BuiltinOutsideBase);

			return;
		}

		Bind(fileContext, destructor, destructor.StructName, BuiltinDeclarationKind.Function, declared);
	}

	/// <summary>
	/// Binds one builtin type declaration and tracks compile-time-only builtin types.
	/// </summary>
	private void ValidateType(
		CompilationUnitSyntax unit,
		SourceOrigin origin,
		SyntaxNode declaration,
		bool isBuiltin,
		string name,
		BuiltinDeclarationKind kind,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		if (!isBuiltin)
			return;

		var fileContext = context.FileContexts[unit];

		if (origin != SourceOrigin.BaseSdk)
		{
			context.Diagnostics.Report(
				fileContext,
				declaration.Span,
				BuiltinOutsideBaseMessage,
				DiagnosticIds.BuiltinOutsideBase);

			return;
		}

		var entry = Bind(fileContext, declaration, name, kind, declared);
		if (entry is { Policy: BuiltinImplementationPolicy.CompileTimeOnly })
		{
			context.CompileTimeOnlyBuiltinTypes.Add(name);
		}
	}

	/// <summary>
	/// Resolves and registers one builtin catalog entry for a declaration, reporting unknown shapes and duplicates.
	/// </summary>
	private BuiltinEntry? Bind(
		CompilationContext fileContext,
		SyntaxNode declaration,
		string name,
		BuiltinDeclarationKind kind,
		Dictionary<BuiltinId, SyntaxNode> declared)
	{
		if (!BuiltinCatalog.TryGet(name, out var entry))
		{
			var message = $"Unknown builtin declaration '{name}'.";
			context.Diagnostics.Report(
				fileContext,
				declaration.Span,
				message,
				DiagnosticIds.UnknownBuiltinDeclaration);

			return null;
		}

		if (entry.Kind != kind)
		{
			var message = $"Builtin '{name}' is declared with the wrong shape; expected a {entry.Kind.ToString().ToLowerInvariant()} declaration.";
			context.Diagnostics.Report(
				fileContext,
				declaration.Span,
				message,
				DiagnosticIds.BuiltinShapeMismatch);

			return null;
		}

		if (declared.TryGetValue(entry.Id, out _))
		{
			var message = $"Builtin '{name}' is declared more than once in the Base SDK.";
			context.Diagnostics.Report(
				fileContext,
				declaration.Span,
				message,
				DiagnosticIds.DuplicateBuiltinDeclaration);

			return null;
		}

		declared[entry.Id] = declaration;
		context.BuiltinBindings[declaration] = entry.Id;

		return entry;
	}
}
