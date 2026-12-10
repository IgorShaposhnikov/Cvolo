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
	/// and is never shared across compilation universes.
	/// </summary>
	internal sealed class GenericSubstitution
	{
		private readonly Dictionary<string, TypeIdentity> _parameters = new(StringComparer.Ordinal);
		private readonly Dictionary<TypeIdentity, TypeSymbol> _arguments = [];

		private GenericSubstitution()
		{
		}

		internal GenericSubstitution(TypeIdentity owner, IReadOnlyList<string> parameters, IReadOnlyList<TypeSymbol> arguments)
		{
			if (parameters.Count != arguments.Count)
				throw new ArgumentException("Generic argument count must match the declaration's parameters.", nameof(arguments));

			for (var ordinal = 0; ordinal < parameters.Count; ordinal++)
			{
				var parameter = TypeIdentity.Parameter(owner, ordinal);
				_parameters[parameters[ordinal]] = parameter;
				_arguments.Add(parameter, arguments[ordinal]);
			}
		}

		/// <summary>
		/// Combines owner and method environments without merging their parameter identities.
		/// The innermost spelling is only the lexical lookup slot.
		/// </summary>
		internal GenericSubstitution WithInner(GenericSubstitution inner)
		{
			var result = new GenericSubstitution();
			foreach (var (name, parameter) in _parameters)
			{
				result._parameters.Add(name, parameter);
			}

			foreach (var (parameter, argument) in _arguments)
			{
				result._arguments.Add(parameter, argument);
			}

			foreach (var (name, parameter) in inner._parameters)
			{
				result._parameters[name] = parameter;
			}

			foreach (var (parameter, argument) in inner._arguments)
			{
				result._arguments.Add(parameter, argument);
			}

			return result;
		}

		/// <summary>
		/// Provides spellings for compatibility syntax clones, never for semantic equality.
		/// </summary>
		internal Dictionary<string, TypeSymbol> GetLexicalArguments()
		{
			return _parameters.ToDictionary(pair => pair.Key, pair => _arguments[pair.Value], StringComparer.Ordinal);
		}

		/// <summary>
		/// Looks up an already bound parameter by its original declaration identity.
		/// </summary>
		internal bool TryGetArgument(TypeIdentity parameter, out TypeSymbol? argument)
		{
			return _arguments.TryGetValue(parameter, out argument);
		}

		/// <summary>
		/// Resolves a written parameter without substituting into the argument's own spelling.
		/// </summary>
		internal bool TryGetArgument(string name, out TypeSymbol? argument)
		{
			argument = null;
			return _parameters.TryGetValue(name, out var parameter) && _arguments.TryGetValue(parameter, out argument);
		}
	}

	/// <summary>
	/// Resolves an extension body's value receiver, rather than the declaration named in its header.
	/// The receiver of an open extension is an application of the owner to the bound owner parameters.
	/// A method's own parameter scope must not capture the receiver's arguments.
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

			var arguments = parameters.Select(parameter => (TypeSymbol)new TypeParameterSymbol(parameter, scope.GetParameterIdentity(parameter))).ToList();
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
			result = new DelegateTypeSymbol(name, TypeSymbol.Void, [], delegateType.GenericParameters, arguments, delegateType.IsNative, delegateType.CallingConvention, identity)
			{
				OpenApplication = application,
				Visibility = delegateType.Visibility,
				ProjectOpenReturnType = () => SubstituteOpenType(delegateType.ReturnType, substitutions),
				ProjectOpenParameters = () => ProjectDelegateParameters(delegateType, substitutions)
			};
		}
		else if (definition is InterfaceTypeSymbol interfaceType)
		{
			result = new InterfaceTypeSymbol(name, InterfaceTemplates[definition.Name], arguments, definition.Name, identity)
			{
				OpenApplication = application,
				Visibility = interfaceType.Visibility
			};
		}
		else if (definition is ProtocolTypeSymbol protocol)
		{
			result = new ProtocolTypeSymbol(name, [], protocol.GenericParameters, protocol.Constraint, new HashSet<string>(), identity: identity)
			{
				OpenApplication = application,
				Visibility = protocol.Visibility,
				ProjectOpenMembers = () => protocol.Members,
				ProjectOpenCanonicalMembers = () => GetEffectiveProtocolShape(protocol.Name, arguments.Select(argument => argument.Name).ToList(), ProtocolTemplates[protocol.Name]).CanonicalMembers
			};
		}
		else
		{
			throw new InvalidOperationException("An open application requires a supported generic definition.");
		}

		_constructedTypes.Add(identity, result);
		return result;
	}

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
			var arguments = application.Arguments.Select(argument => SubstituteOpenType(argument, substitutions)).ToList();
			if (arguments.SequenceEqual(application.Arguments))
				return type;

			if (arguments.Any(argument => argument.Identity.IsDependent || argument.OpenApplication is not null))
				return GetOrCreateOpenApplication(application.Definition, arguments);

			// The nested application has become fully concrete. Use the existing concrete
			// instantiation path, rather than publishing a second descriptor for its key.
			return application.Definition switch
			{
				StructTypeSymbol => InstantiateGenericStruct(GenericStructTemplates[application.Definition.Name], application.Definition.Name, arguments),
				UnionTypeSymbol => InstantiateGenericUnion(GenericUnionTemplates[application.Definition.Name], application.Definition.Name, arguments),
				DelegateTypeSymbol => InstantiateGenericDelegate(GenericDelegateTemplates[application.Definition.Name], application.Definition.Name, arguments) ?? throw new InvalidOperationException("Dependent delegate substitution has no valid signature."),
				InterfaceTypeSymbol interfaceType => InstantiateGenericInterface(interfaceType, InterfaceTemplates[interfaceType.Name], arguments),
				ProtocolTypeSymbol => InstantiateGenericProtocol(ProtocolTemplates[application.Definition.Name], application.Definition.Name, arguments),
				_ => throw new InvalidOperationException("A generic definition is required.")
			};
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
}
