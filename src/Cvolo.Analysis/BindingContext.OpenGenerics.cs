using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis;

public sealed partial class BindingContext
{
	// Only the active constant extent evaluation may resolve its written type operands
	// against this substitution; nested declaration resolution must not inherit it.
	private GenericSubstitution? _extentTypeSubstitution;
	private readonly Stack<GenericSubstitution> _activeGenericSubstitutions = [];
	private readonly Dictionary<SyntaxNode, GenericSubstitution> _generatedGenericSubstitutions = new(ReferenceEqualityComparer.Instance);

	/// <summary>
	/// The structured substitution owned by the generated callable body currently being bound.
	/// </summary>
	internal GenericSubstitution? ActiveGenericSubstitution
	{
		get
		{
			return _activeGenericSubstitutions.Count == 0 ? null : _activeGenericSubstitutions.Peek();
		}
	}

	/// <summary>
	/// Installs a structured substitution for one generated callable body and restores the
	/// previous binding when disposed. The scope is builder-local and never rewrites syntax.
	/// </summary>
	internal IDisposable EnterGenericSubstitution(GenericSubstitution substitution)
	{
		ArgumentNullException.ThrowIfNull(substitution);
		_activeGenericSubstitutions.Push(substitution);

		return new GenericSubstitutionScope(this);
	}

	/// <summary>
	/// Restores the previous structured substitution for a generated callable body.
	/// </summary>
	private sealed class GenericSubstitutionScope(BindingContext context) : IDisposable
	{
		private readonly BindingContext _context = context;
		private bool _disposed;

		/// <summary>
		/// Restores the previous substitution scope once and ignores repeated disposal.
		/// </summary>
		public void Dispose()
		{
			if (_disposed)
				return;

			_disposed = true;
			_context._activeGenericSubstitutions.Pop();
		}
	}

	/// <summary>
	/// Records the structured substitution that owns a generated declaration's written template
	/// type names. Consumers enter it instead of reinterpreting rendered display names.
	/// </summary>
	internal void RegisterGeneratedGenericSubstitution(SyntaxNode declaration, GenericSubstitution substitution)
	{
		ArgumentNullException.ThrowIfNull(declaration);
		ArgumentNullException.ThrowIfNull(substitution);
		_generatedGenericSubstitutions.Add(declaration, substitution);
	}

	/// <summary>
	/// Enters the substitution recorded for a generated declaration, when one exists.
	/// </summary>
	internal IDisposable? EnterGeneratedGenericSubstitution(SyntaxNode declaration)
	{
		if (_generatedGenericSubstitutions.TryGetValue(declaration, out var substitution))
		{
			return EnterGenericSubstitution(substitution);
		}

		return null;
	}

	/// <summary>
	/// Creates an immutable substitution for the lexical parameter slots of one declaration.
	/// Names bind written slots, while the actual argument symbols retain their semantic identities.
	/// </summary>
	internal GenericSubstitution CreateGenericSubstitution(SyntaxNode declaration, IReadOnlyList<string> parameters, IReadOnlyList<TypeSymbol> arguments)
	{
		return new GenericSubstitution(GetGenericOwner(declaration), parameters, arguments);
	}

	/// <summary>
	/// Owner-scoped type arguments. This mapping belongs to the active binding context
	/// and is never shared across compilation universes. Written names are resolved through
	/// declaration identity slots; they never own the argument mapping directly.
	/// </summary>
	public sealed class GenericSubstitution
	{
		/// <summary>
		/// Captures one declaration's owner identity and ordered lexical parameter names.
		/// </summary>
		private sealed record LexicalScope(TypeIdentity Owner, IReadOnlyList<string> ParameterNames);

		private readonly List<LexicalScope> _scopes;
		private readonly Dictionary<TypeIdentity, TypeSymbol> _arguments;
		private readonly Dictionary<TypeIdentity, TypeSymbol> _boundTypes;

		/// <summary>
		/// Creates an empty substitution used as the mutable accumulator when composing scopes.
		/// </summary>
		private GenericSubstitution()
		{
			_scopes = [];
			_arguments = [];
			_boundTypes = [];
		}

		/// <summary>
		/// Creates a substitution binding each declared parameter identity to its concrete argument.
		/// </summary>
		internal GenericSubstitution(TypeIdentity owner, IReadOnlyList<string> parameters, IReadOnlyList<TypeSymbol> arguments)
		{
			if (parameters.Count != arguments.Count)
			{
				throw new ArgumentException("Generic argument count must match the declaration's parameters.", nameof(arguments));
			}

			_scopes = [new LexicalScope(owner, Array.AsReadOnly(parameters.ToArray()))];
			_arguments = [];
			_boundTypes = [];

			for (var ordinal = 0; ordinal < parameters.Count; ordinal++)
			{
				var parameter = TypeIdentity.Parameter(owner, ordinal);
				_arguments.Add(parameter, arguments[ordinal]);
			}
		}

		/// <summary>
		/// Combines owner and method environments without merging their parameter identities.
		/// Lexical lookup checks the innermost declaration scope first, while structured lookup
		/// still addresses every owner parameter by its own identity.
		/// </summary>
		internal GenericSubstitution WithInner(GenericSubstitution inner)
		{
			var result = new GenericSubstitution();
			result._scopes.AddRange(_scopes);
			result._scopes.AddRange(inner._scopes);
			CopyArguments(_arguments, result._arguments);
			CopyArguments(inner._arguments, result._arguments);
			CopyBoundTypes(_boundTypes, result._boundTypes);
			CopyBoundTypes(inner._boundTypes, result._boundTypes);

			return result;
		}

		/// <summary>
		/// Adds a concrete replacement for a resolved declaration or contract identity. Interface
		/// and protocol dispatch use this for concrete owner types so written contract annotations
		/// do not require textual rewriting.
		/// </summary>
		internal GenericSubstitution WithBoundType(TypeIdentity subject, TypeSymbol replacement)
		{
			var result = new GenericSubstitution();
			result._scopes.AddRange(_scopes);
			CopyArguments(_arguments, result._arguments);
			CopyBoundTypes(_boundTypes, result._boundTypes);
			result._boundTypes[subject] = replacement;

			return result;
		}

		/// <summary>
		/// Provides spellings for diagnostic and compatibility callers, never for semantic equality.
		/// The innermost declaration scope wins for duplicate written names.
		/// </summary>
		internal Dictionary<string, TypeSymbol> GetLexicalArguments()
		{
			var result = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);

			foreach (var scope in _scopes)
			{
				for (var ordinal = 0; ordinal < scope.ParameterNames.Count; ordinal++)
				{
					var parameter = TypeIdentity.Parameter(scope.Owner, ordinal);
					if (_arguments.TryGetValue(parameter, out var argument))
					{
						result[scope.ParameterNames[ordinal]] = argument;
					}
				}
			}

			return result;
		}

		/// <summary>
		/// Captures the structured parameter-identity and bound-owner environment for
		/// resolution caching. Display spellings remain labels, never identity slots.
		/// </summary>
		internal Resolution.GenericSubstitutionIdentity GetEnvironmentIdentity()
		{
			var labels = new Dictionary<TypeIdentity, string>();

			foreach (var scope in _scopes)
			{
				for (var ordinal = 0; ordinal < scope.ParameterNames.Count; ordinal++)
				{
					var parameter = TypeIdentity.Parameter(scope.Owner, ordinal);
					labels[parameter] = scope.ParameterNames[ordinal];
				}
			}

			var parameters = _arguments
				.OrderBy(entry => entry.Key.ToDebugString(), StringComparer.Ordinal)
				.Select(CreateParameterBinding)
				.ToImmutableArray();
			var boundTypes = _boundTypes
				.OrderBy(entry => entry.Key.ToDebugString(), StringComparer.Ordinal)
				.Select(CreateBoundTypeBinding)
				.ToImmutableArray();

			return new Resolution.GenericSubstitutionIdentity(parameters, boundTypes);

			// <summary>
			// Creates a parameter binding with its innermost lexical spelling when recorded.
			// </summary>
			Resolution.GenericParameterBinding CreateParameterBinding(KeyValuePair<TypeIdentity, TypeSymbol> entry)
			{
				var label = labels.TryGetValue(entry.Key, out var recordedLabel) ? recordedLabel : string.Empty;

				return new Resolution.GenericParameterBinding(
					entry.Key.ToDebugString(),
					entry.Value.Identity.ToDebugString(),
					label);
			}

			// <summary>
			// Creates a bound-type binding without a lexical spelling.
			// </summary>
			static Resolution.GenericParameterBinding CreateBoundTypeBinding(KeyValuePair<TypeIdentity, TypeSymbol> entry)
			{
				return new Resolution.GenericParameterBinding(
					entry.Key.ToDebugString(),
					entry.Value.Identity.ToDebugString(),
					string.Empty);
			}
		}

		/// <summary>
		/// Returns the authoritative parameter-identity bindings without collapsing equal
		/// spellings from nested declarations into one lexical name.
		/// </summary>
		internal IReadOnlyDictionary<TypeIdentity, TypeSymbol> GetParameterArguments()
		{
			return new Dictionary<TypeIdentity, TypeSymbol>(_arguments);
		}

		/// <summary>
		/// Returns a deterministic identity for the complete parameter and bound-type
		/// environment. Callers use this as semantic evidence and cache-key input.
		/// </summary>
		internal string GetParameterIdentityKey()
		{
			var builder = new System.Text.StringBuilder();

			foreach (var pair in _arguments.OrderBy(entry => entry.Key.ToDebugString(), StringComparer.Ordinal))
			{
				builder.Append(pair.Key.ToDebugString())
					.Append("=>")
					.Append(pair.Value.Identity.ToDebugString())
					.Append(';');
			}

			builder.Append('|');

			foreach (var pair in _boundTypes.OrderBy(entry => entry.Key.ToDebugString(), StringComparer.Ordinal))
			{
				builder.Append(pair.Key.ToDebugString())
					.Append("=>")
					.Append(pair.Value.Identity.ToDebugString())
					.Append(';');
			}

			return builder.ToString();
		}

		/// <summary>
		/// Looks up an already bound parameter by its original declaration identity.
		/// </summary>
		internal bool TryGetArgument(TypeIdentity parameter, out TypeSymbol? argument)
		{
			return _arguments.TryGetValue(parameter, out argument);
		}

		/// <summary>
		/// Resolves a written parameter through its declaring scope's parameter identity without
		/// substituting into the argument's own spelling.
		/// </summary>
		internal bool TryGetArgument(string name, out TypeSymbol? argument)
		{
			argument = null;

			for (var scopeIndex = _scopes.Count - 1; scopeIndex >= 0; scopeIndex--)
			{
				var scope = _scopes[scopeIndex];
				var ordinal = -1;

				for (var index = 0; index < scope.ParameterNames.Count; index++)
				{
					if (string.Equals(scope.ParameterNames[index], name, StringComparison.Ordinal))
					{
						ordinal = index;

						break;
					}
				}

				if (ordinal < 0)
					continue;

				var parameter = TypeIdentity.Parameter(scope.Owner, ordinal);
				if (_arguments.TryGetValue(parameter, out argument))
					return true;
			}

			return false;
		}

		/// <summary>
		/// Resolves a resolved declaration identity to its concrete owner replacement.
		/// </summary>
		internal bool TryGetBoundType(TypeIdentity subject, out TypeSymbol? replacement)
		{
			return _boundTypes.TryGetValue(subject, out replacement);
		}

		/// <summary>
		/// Copies parameter-identity argument entries into a composed immutable substitution.
		/// </summary>
		private static void CopyArguments(Dictionary<TypeIdentity, TypeSymbol> source, Dictionary<TypeIdentity, TypeSymbol> destination)
		{
			foreach (var (parameter, argument) in source)
			{
				destination[parameter] = argument;
			}
		}

		/// <summary>
		/// Copies resolved contract-owner replacements into a composed immutable substitution.
		/// </summary>
		private static void CopyBoundTypes(Dictionary<TypeIdentity, TypeSymbol> source, Dictionary<TypeIdentity, TypeSymbol> destination)
		{
			foreach (var (subject, replacement) in source)
			{
				destination[subject] = replacement;
			}
		}
	}

	/// <summary>
	/// Substitutes a bound semantic type tree by declaration parameter identity. This is the
	/// structured counterpart to textual type rewriting: every component, qualifier, array
	/// extent and nested open application keeps canonical identity.
	/// </summary>
	internal TypeSymbol SubstituteType(TypeSymbol type, GenericSubstitution substitution)
	{
		ArgumentNullException.ThrowIfNull(type);
		ArgumentNullException.ThrowIfNull(substitution);

		if (substitution.TryGetArgument(type.Identity, out var argument) && argument is not null)
			return argument;

		if (substitution.TryGetBoundType(type.Identity, out var bound) && bound is not null)
			return bound;

		if (type.OpenApplication is { } application)
		{
			var arguments = application.Arguments
				.Select(argument => SubstituteType(argument, substitution))
				.ToList();
			if (arguments.SequenceEqual(application.Arguments))
				return type;

			if (HasUnresolvedOpenArgument(arguments))
			{
				return GetOrCreateOpenApplication(application.Definition, arguments);
			}

			return InstantiateConcreteApplication(application.Definition, arguments);
		}

		if (type is PointerTypeSymbol reference)
		{
			var referent = SubstituteType(reference.ReferencedType, substitution);

			return referent.Equals(reference.ReferencedType) ? type : new PointerTypeSymbol(referent, reference.IsMutable);
		}

		if (type is RawPointerTypeSymbol pointer)
		{
			var element = SubstituteType(pointer.ElementType, substitution);

			return element.Equals(pointer.ElementType) ? type : new RawPointerTypeSymbol(element);
		}

		if (type is ArrayTypeSymbol array)
		{
			var element = SubstituteType(array.ElementType, substitution);

			return element.Equals(array.ElementType) ? type : new ArrayTypeSymbol(element, array.Size);
		}

		if (type is SliceTypeSymbol slice)
		{
			var element = SubstituteType(slice.ElementType, substitution);

			return element.Equals(slice.ElementType) ? type : new SliceTypeSymbol(element);
		}

		return type;
	}

	/// <summary>
	/// Materializes a fully concrete substituted generic application through the existing
	/// canonical struct, union, delegate, interface or protocol instantiation path.
	/// </summary>
	private TypeSymbol InstantiateConcreteApplication(TypeSymbol definition, IReadOnlyList<TypeSymbol> arguments)
	{
		var typeArguments = arguments.ToList();

		return definition switch
		{
			StructTypeSymbol => InstantiateGenericStruct(GenericStructTemplates[definition.Name], definition.Name, typeArguments),
			UnionTypeSymbol => InstantiateGenericUnion(GenericUnionTemplates[definition.Name], definition.Name, typeArguments),
			DelegateTypeSymbol => InstantiateGenericDelegate(GenericDelegateTemplates[definition.Name], definition.Name, typeArguments)
				?? throw new InvalidOperationException("Dependent delegate substitution has no valid signature."),
			InterfaceTypeSymbol interfaceType => InstantiateGenericInterface(interfaceType, InterfaceTemplates[interfaceType.Name], typeArguments),
			ProtocolTypeSymbol => InstantiateGenericProtocol(ProtocolTemplates[definition.Name], definition.Name, typeArguments),
			_ => throw new InvalidOperationException("A generic definition is required.")
		};
	}

	/// <summary>
	/// Resolves an extension body's value receiver, rather than the declaration named in its header.
	/// The receiver of an open extension is an application of the owner to the bound owner parameters.
	/// A method's own parameter scope must not capture the receiver's arguments.
	/// </summary>
	internal GenericSubstitution CreateEmptyGenericSubstitution(SyntaxNode declaration)
	{
		return new GenericSubstitution(GetGenericOwner(declaration), [], []);
	}

	/// <summary>
	/// Creates an anonymous owner-scoped substitution for parameters without a source declaration.
	/// </summary>
	internal GenericSubstitution CreateAnonymousGenericSubstitution(IReadOnlyList<string> parameters, IReadOnlyList<TypeSymbol> arguments)
	{
		return new GenericSubstitution(_typeUniverse.AllocateDeclaration(), parameters, arguments);
	}

	/// <summary>
	/// Builds an open declaration substitution whose parameter slots map to their own
	/// dependent identities. Declaration-time validation resolves bounds structurally
	/// through these identities and defers only genuinely dependent obligations.
	/// </summary>
	internal GenericSubstitution CreateDeclarationSubstitution(SyntaxNode declaration, IReadOnlyList<string> parameters)
	{
		var owner = GetGenericOwner(declaration);
		var arguments = parameters
			.Select((name, ordinal) => (TypeSymbol)new TypeParameterSymbol(name, TypeIdentity.Parameter(owner, ordinal)))
			.ToArray();

		return new GenericSubstitution(owner, parameters, arguments);
	}

	/// <summary>
	/// Resolves a declared default generic argument in the template's defining unit with
	/// earlier parameter slots bound to their structured concrete arguments. Dependent
	/// defaults keep the placeholder identities of later parameters.
	/// </summary>
	internal TypeSymbol? ResolveGenericDefaultType(
		SyntaxNode declaration,
		IReadOnlyList<string> parameters,
		IReadOnlyList<TypeSymbol> resolvedPrefix,
		string defaultTypeName,
		CompilationUnitSyntax? definingUnit)
	{
		var owner = GetGenericOwner(declaration);
		var arguments = new TypeSymbol[parameters.Count];

		for (var ordinal = 0; ordinal < parameters.Count; ordinal++)
		{
			arguments[ordinal] = ordinal < resolvedPrefix.Count
				? resolvedPrefix[ordinal]
				: new TypeParameterSymbol(parameters[ordinal], TypeIdentity.Parameter(owner, ordinal));
		}

		var substitution = new GenericSubstitution(owner, parameters, arguments);

		return ResolveDeclaredTypeInUnit(defaultTypeName, definingUnit, substitution);
	}

	/// <summary>
	/// Resolves an extension body owner by expanding open aggregate parameters through their generic scopes.
	/// </summary>
	internal TypeSymbol? ResolveExtensionBodyOwner(string name)
	{
		var definition = ResolveType(name);
		if (definition is null)
			return null;

		foreach (var scope in GenericParameterScopes)
		{
			if (!ReferenceEquals(definition, scope.ExtendedDefinition))
				continue;

			var parameters = GetAggregateParameters(definition);
			if (parameters.Any(parameter => !scope.Contains(parameter)))
				return definition;

			var arguments = parameters
				.Select(parameter => (TypeSymbol)new TypeParameterSymbol(parameter, scope.GetParameterIdentity(parameter)))
				.ToList();

			return GetOrCreateOpenApplication(definition, arguments);
		}

		return definition;
	}

	/// <summary>
	/// Interns an open application by the same canonical key used for concrete applications.
	/// Do not register it in the runtime type tables or schedule extension monomorphization.
	/// Field projection reads the published definition when demanded, including definitions
	/// completed after this identity was first requested.
	/// </summary>
	private TypeSymbol GetOrCreateOpenApplication(TypeSymbol definition, IReadOnlyList<TypeSymbol> arguments)
	{
		var identity = TypeIdentity.Constructed(definition.Identity, arguments);
		if (_constructedTypes.TryGetValue(identity, out var existing))
			return existing;

		var name = $"{definition.Name}<{string.Join(", ", arguments.Select(argument => argument.Name))}>";
		var application = new OpenGenericApplication(definition, arguments);
		var substitutions = GetOpenApplicationSubstitutions(application);
		TypeSymbol result;

		if (definition is StructTypeSymbol structure)
		{
			var open = new StructTypeSymbol(name, [], identity: identity)
			{
				OpenApplication = application,
				GenericTypeArguments = Array.AsReadOnly(arguments.ToArray()),
				Visibility = structure.Visibility,
				IsStrictMutability = structure.IsStrictMutability,
				IsDeclaredError = structure.IsDeclaredError,
				IsSequentialLayout = structure.IsSequentialLayout,
				IsMustUse = structure.IsMustUse,
				MustUseMessage = structure.MustUseMessage,
				ProjectOpenFields = () => ProjectStructFields(structure, substitutions)
			};
			open.MarkLayoutIncomplete();
			result = open;
		}
		else if (definition is UnionTypeSymbol union)
		{
			var open = new UnionTypeSymbol(name, [], identity)
			{
				OpenApplication = application,
				GenericTypeArguments = Array.AsReadOnly(arguments.ToArray()),
				Visibility = union.Visibility,
				IsUnsafe = union.IsUnsafe,
				IsErrorUnion = union.IsErrorUnion,
				IsDeclaredResult = union.IsDeclaredResult,
				IsCanonicalOption = union.IsCanonicalOption,
				IsMustUse = union.IsMustUse,
				MustUseMessage = union.MustUseMessage,
				ProjectOpenFields = () => ProjectUnionFields(union, substitutions)
			};
			open.MarkLayoutIncomplete();
			result = open;
		}
		else if (definition is DelegateTypeSymbol delegateType)
		{
			result = new DelegateTypeSymbol(
				name,
				TypeSymbol.Void,
				[],
				delegateType.GenericParameters,
				arguments,
				delegateType.IsNative,
				delegateType.CallingConvention,
				identity)
			{
				OpenApplication = application,
				Visibility = delegateType.Visibility,
				ProjectOpenReturnType = () => SubstituteOpenType(delegateType.ReturnType, substitutions),
				ProjectOpenParameters = () => ProjectDelegateParameters(delegateType, substitutions)
			};
		}
		else if (definition is InterfaceTypeSymbol interfaceType)
		{
			result = new InterfaceTypeSymbol(
				name,
				InterfaceTemplates[definition.Name],
				arguments,
				definition.Name,
				identity)
			{
				OpenApplication = application,
				Visibility = interfaceType.Visibility
			};
		}
		else if (definition is ProtocolTypeSymbol protocol)
		{
			result = new ProtocolTypeSymbol(
				name,
				[],
				protocol.GenericParameters,
				protocol.Constraint,
				new HashSet<string>(),
				identity: identity)
			{
				OpenApplication = application,
				BoundTypeArguments = Array.AsReadOnly(arguments.ToArray()),
				Visibility = protocol.Visibility,
				ProjectOpenMembers = () => protocol.Members,
				ProjectOpenCanonicalMembers = () => ProjectCanonicalMembers(protocol)
			};
		}
		else
		{
			throw new InvalidOperationException("An open application requires a supported generic definition.");
		}

		_constructedTypes.Add(identity, result);

		return result;

		// <summary>
		// Projects canonical members for an open protocol application from its bound argument names.
		// </summary>
		IReadOnlySet<string> ProjectCanonicalMembers(ProtocolTypeSymbol protocol)
		{
			var argumentNames = arguments
				.Select(argument => argument.Name)
				.ToList();

			return GetEffectiveProtocolShape(
				protocol.Name,
				argumentNames,
				ProtocolTemplates[protocol.Name]).CanonicalMembers;
		}
	}

	/// <summary>
	/// Returns the declared generic parameter names for a supported aggregate definition.
	/// </summary>
	private IReadOnlyList<string> GetAggregateParameters(TypeSymbol definition)
	{
		return definition switch
		{
			StructTypeSymbol => GenericStructTemplates[definition.Name].GenericParameters,
			UnionTypeSymbol => GenericUnionTemplates[definition.Name].GenericParameters,
			_ => throw new InvalidOperationException("An aggregate definition is required.")
		};
	}

	/// <summary>
	/// Matches the original parameter identities by owner and ordinal, never by parameter spelling.
	/// This also permits an open application with a parameter from a different declaration.
	/// </summary>
	private Dictionary<TypeIdentity, TypeSymbol> GetOpenApplicationSubstitutions(OpenGenericApplication application)
	{
		SyntaxNode declaration = application.Definition switch
		{
			StructTypeSymbol => GenericStructTemplates[application.Definition.Name],
			UnionTypeSymbol => GenericUnionTemplates[application.Definition.Name],
			DelegateTypeSymbol => GenericDelegateTemplates[application.Definition.Name],
			InterfaceTypeSymbol => InterfaceTemplates[application.Definition.Name],
			ProtocolTypeSymbol => ProtocolTemplates[application.Definition.Name],
			_ => throw new InvalidOperationException("A generic definition is required.")
		};

		var owner = GetGenericOwner(declaration);
		var result = new Dictionary<TypeIdentity, TypeSymbol>();

		for (var index = 0; index < application.Arguments.Count; index++)
		{
			result.Add(TypeIdentity.Parameter(owner, index), application.Arguments[index]);
		}

		return result;
	}

	/// <summary>
	/// Projects semantic field facts without mutating the original declaration or demanding a layout.
	/// </summary>
	private List<StructFieldSymbol> ProjectStructFields(StructTypeSymbol definition, IReadOnlyDictionary<TypeIdentity, TypeSymbol> substitutions)
	{
		var result = new List<StructFieldSymbol>(definition.Fields.Count);

		foreach (var field in definition.Fields)
		{
			result.Add(new StructFieldSymbol(field.Name, SubstituteOpenType(field.Type, substitutions))
			{
				Visibility = field.Visibility,
				Origin = field.Origin,
				IsCycleCut = field.IsCycleCut
			});
		}

		return result;
	}

	/// <summary>
	/// Projects union field facts while keeping the original declaration and layout untouched.
	/// </summary>
	private IReadOnlyList<UnionFieldSymbol> ProjectUnionFields(UnionTypeSymbol definition, IReadOnlyDictionary<TypeIdentity, TypeSymbol> substitutions)
	{
		var result = new List<UnionFieldSymbol>(definition.Fields.Count);

		foreach (var field in definition.Fields)
		{
			result.Add(new UnionFieldSymbol(field.Name, SubstituteOpenType(field.Type, substitutions), field.IsVoidVariant)
			{
				Visibility = field.Visibility
			});
		}

		return result;
	}

	/// <summary>
	/// Projects the current delegate signature without performing concrete return eligibility
	/// checks. Those obligations remain with the existing concrete specialization gate.
	/// </summary>
	private IReadOnlyList<Symbols.ParameterSymbol> ProjectDelegateParameters(DelegateTypeSymbol definition, IReadOnlyDictionary<TypeIdentity, TypeSymbol> substitutions)
	{
		var result = new List<Symbols.ParameterSymbol>(definition.Parameters.Count);

		foreach (var parameter in definition.Parameters)
		{
			result.Add(new Symbols.ParameterSymbol(parameter.Name, SubstituteOpenType(parameter.Type, substitutions), parameter.DefaultArgument)
			{
				DeclarationSpan = parameter.DeclarationSpan,
				IsNoAlias = parameter.IsNoAlias
			});
		}

		return result;
	}

	/// <summary>
	/// Substitutes only bound semantic components. Nested dependent applications keep their
	/// definition and argument order; they are interned without expanding their fields.
	/// </summary>
	private TypeSymbol SubstituteOpenType(TypeSymbol type, IReadOnlyDictionary<TypeIdentity, TypeSymbol> substitutions)
	{
		if (substitutions.TryGetValue(type.Identity, out var replacement))
			return replacement;

		if (type.OpenApplication is { } application)
		{
			var arguments = application.Arguments
				.Select(argument => SubstituteOpenType(argument, substitutions))
				.ToList();
			if (arguments.SequenceEqual(application.Arguments))
				return type;

			if (HasUnresolvedOpenArgument(arguments))
			{
				return GetOrCreateOpenApplication(application.Definition, arguments);
			}

			// The nested application has become fully concrete. Use the existing concrete
			// instantiation path, rather than publishing a second descriptor for its key.
			return InstantiateConcreteApplication(application.Definition, arguments);
		}

		return type switch
		{
			PointerTypeSymbol reference => new PointerTypeSymbol(SubstituteOpenType(reference.ReferencedType, substitutions), reference.IsMutable),
			RawPointerTypeSymbol pointer => new RawPointerTypeSymbol(SubstituteOpenType(pointer.ElementType, substitutions)),
			ArrayTypeSymbol array => new ArrayTypeSymbol(SubstituteOpenType(array.ElementType, substitutions), array.Size),
			SliceTypeSymbol slice => new SliceTypeSymbol(SubstituteOpenType(slice.ElementType, substitutions)),
			_ => type
		};
	}

	/// <summary>
	/// Determines whether any substituted type argument still depends on open generic parameters.
	/// </summary>
	private static bool HasUnresolvedOpenArgument(IReadOnlyList<TypeSymbol> arguments)
	{
		foreach (var argument in arguments)
		{
			if (argument.Identity.IsDependent)
			{
				return true;
			}

			if (argument.OpenApplication is not null)
			{
				return true;
			}
		}

		return false;
	}
}
