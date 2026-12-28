using System.Collections;
using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis;

/// <summary>
/// Revision-local bound facts published during semantic validation and consumed by later passes.
/// The binding phase writes through an explicit writer; once binding finishes the store is sealed
/// into read-only immutable snapshots so HIR, MIR, verification, completion and tooling cannot
/// mutate the published facts.
/// </summary>
internal sealed class BoundFactStore
{
	private readonly BoundFactMap<CallExpressionSyntax, FunctionSymbol> _calls = new();
	private readonly BoundFactMap<CallExpressionSyntax, IsLiveQuery> _isLiveQueries = new();
	private readonly BoundFactMap<BorrowExpressionSyntax, CapturedIndexLoan> _capturedIndexLoans = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IndexExpressionSyntax, DynamicOwnershipMove> _dynamicMoves = new();
	private readonly BoundFactMap<CallExpressionSyntax, Formatting.ResolvedFormattingOperation> _formattingOperations = new();
	private readonly BoundFactMap<CallExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> _formatterInterpolations = new();
	private readonly BoundFactMap<InterpolatedStringExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> _stringInterpolations = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<CallExpressionSyntax, VariableSymbol> _formatterReceivers = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<BinaryExpressionSyntax, ResolvedBinaryExpression> _binaryExpressions = new();
	private readonly BoundFactMap<SyntaxNode, BinaryOperandConversion> _valueConversions = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<UnaryExpressionSyntax, ResolvedScalarUnary> _scalarUnaryExpressions = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<UnaryExpressionSyntax, (FunctionSymbol Target, BinaryOperandConversion Conversion)> _userUnaryExpressions = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<UnaryExpressionSyntax, (EnumUnaryKind Kind, TypeSymbol Source, TypeSymbol Result, EnumTypeSymbol Enum)> _enumUnaryExpressions = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<UnaryExpressionSyntax, (TypeSymbol Operand, TypeSymbol Result)> _rawUnaryExpressions = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<AsmExpressionSyntax, (TypeSymbol Result, ImmutableArray<TypeSymbol> Operands)> _inlineAsm = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<ExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> _receiverFields = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<ExpressionSyntax, VariableSymbol> _globalPlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> _fieldPlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> _unionPlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> _rawUnionPlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IndexExpressionSyntax, (TypeIdentity Array, TypeIdentity Element, int Extent)> _arrayPlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IndexExpressionSyntax, (TypeIdentity Slice, TypeIdentity Element, TypeIdentity Index)> _slicePlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IndexExpressionSyntax, (TypeIdentity Pointer, TypeIdentity Element, TypeIdentity Index)> _rawPointerPlaces = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, TypeIdentity> _sliceLengths = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<CallExpressionSyntax, Semantics.StringCallBinding> _stringCalls = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, Semantics.StringViewBinding> _stringViews = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IndexExpressionSyntax, TypeIdentity> _stringCharIndexes = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> _taggedInitializers = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> _rawUnionInitializers = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<ExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> _structInitializers = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<StructInitializationExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> _ownedInitializers = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> _enumVariants = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IdentifierExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> _enumVariantIdentifiers = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, string Member)> _enumMetadata = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<SwitchStatementSyntax, (TypeSymbol Owner, TypeSymbol Source)> _switchSubjects = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<SwitchCaseSyntax, (TypeIdentity Owner, int? Ordinal, TypeSymbol? Binding)> _switchCases = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<IsPatternExpressionSyntax, (UnionTypeSymbol Type, TypeSymbol Source, int Ordinal, TypeSymbol? Binding)> _variantTests = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<BinaryExpressionSyntax, Ownership.ResolvedAssignmentOperation> _assignments = new();
	private readonly BoundFactSet<BinaryExpressionSyntax> _referenceRebinds = new();
	private readonly BoundFactMap<VariableDeclarationSyntax, Ownership.MovePath> _declarationMoves = new();
	private readonly BoundFactMap<ExpressionSyntax, MovePath> _wholeOwnerMoves = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<ExpressionSyntax, ArrayTypeSymbol> _conditionalArrayResults = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<ExpressionSyntax, MovePath> _ownedProjectionMoves = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<CoalesceExpressionSyntax, ResolvedCoalesceExpression> _coalesceExpressions = new();
	private readonly BoundFactMap<MemberAccessExpressionSyntax, TypeSymbol?> _targetTypedOptionNone = new();
	private readonly BoundFactMap<OptionalChainExpressionSyntax, ResolvedOptionalChainExpression> _optionalChains = new();
	private readonly BoundFactMap<ExpressionSyntax, long> _layoutConstants = new();
	private readonly BoundFactMap<NameofExpressionSyntax, string> _nameofValues = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<TypeofExpressionSyntax, TypeofConstant> _typeofConstants = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<LambdaExpressionSyntax, LambdaBindingInfo> _lambdas = new();
	private readonly BoundFactMap<CallExpressionSyntax, DelegateTypeSymbol> _delegateCalls = new();
	private readonly BoundFactMap<CallExpressionSyntax, string> _delegateTargets = new();
	private readonly BoundFactMap<ExpressionSyntax, FunctionSymbol> _functionConversions = new();
	private readonly BoundFactMap<UnaryExpressionSyntax, (FunctionSymbol Function, DelegateTypeSymbol Delegate)> _nativeFunctionAddresses = new();
	private readonly BoundFactMap<DefaultExpressionSyntax, DefaultPlan> _defaultPlans = new(ReferenceEqualityComparer.Instance);
	private readonly BoundFactMap<ForEachStatementSyntax, HirForeachPlan> _foreachPlans = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> _synthesizedBinaries = new(ReferenceEqualityComparer.Instance);
	private IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression>? _binaryExpressionsView;

	private bool _frozen;

	internal bool IsFrozen
	{
		get => _frozen;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, FunctionSymbol> Calls
	{
		get => _calls;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, IsLiveQuery> IsLiveQueries
	{
		get => _isLiveQueries;
	}

	internal IReadOnlyDictionary<BorrowExpressionSyntax, CapturedIndexLoan> CapturedIndexLoans
	{
		get => _capturedIndexLoans;
	}

	internal IReadOnlyDictionary<IndexExpressionSyntax, DynamicOwnershipMove> DynamicMoves
	{
		get => _dynamicMoves;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, Formatting.ResolvedFormattingOperation> FormattingOperations
	{
		get => _formattingOperations;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> FormatterInterpolations
	{
		get => _formatterInterpolations;
	}

	internal IReadOnlyDictionary<InterpolatedStringExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> StringInterpolations
	{
		get => _stringInterpolations;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, VariableSymbol> FormatterReceivers
	{
		get => _formatterReceivers;
	}

	internal IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> BinaryExpressions
	{
		get => _binaryExpressionsView ??= new SynthesizedBinaryView(_binaryExpressions, _synthesizedBinaries);
	}

	internal IReadOnlyDictionary<SyntaxNode, BinaryOperandConversion> ValueConversions
	{
		get => _valueConversions;
	}

	internal IReadOnlyDictionary<UnaryExpressionSyntax, ResolvedScalarUnary> ScalarUnaryExpressions
	{
		get => _scalarUnaryExpressions;
	}

	internal IReadOnlyDictionary<UnaryExpressionSyntax, (FunctionSymbol Target, BinaryOperandConversion Conversion)> UserUnaryExpressions
	{
		get => _userUnaryExpressions;
	}

	internal IReadOnlyDictionary<UnaryExpressionSyntax, (EnumUnaryKind Kind, TypeSymbol Source, TypeSymbol Result, EnumTypeSymbol Enum)> EnumUnaryExpressions
	{
		get => _enumUnaryExpressions;
	}

	internal IReadOnlyDictionary<UnaryExpressionSyntax, (TypeSymbol Operand, TypeSymbol Result)> RawUnaryExpressions
	{
		get => _rawUnaryExpressions;
	}

	internal IReadOnlyDictionary<AsmExpressionSyntax, (TypeSymbol Result, ImmutableArray<TypeSymbol> Operands)> InlineAsm
	{
		get => _inlineAsm;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> ReceiverFields
	{
		get => _receiverFields;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, VariableSymbol> GlobalPlaces
	{
		get => _globalPlaces;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> FieldPlaces
	{
		get => _fieldPlaces;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> UnionPlaces
	{
		get => _unionPlaces;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> RawUnionPlaces
	{
		get => _rawUnionPlaces;
	}

	internal IReadOnlyDictionary<IndexExpressionSyntax, (TypeIdentity Array, TypeIdentity Element, int Extent)> ArrayPlaces
	{
		get => _arrayPlaces;
	}

	internal IReadOnlyDictionary<IndexExpressionSyntax, (TypeIdentity Slice, TypeIdentity Element, TypeIdentity Index)> SlicePlaces
	{
		get => _slicePlaces;
	}

	internal IReadOnlyDictionary<IndexExpressionSyntax, (TypeIdentity Pointer, TypeIdentity Element, TypeIdentity Index)> RawPointerPlaces
	{
		get => _rawPointerPlaces;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, TypeIdentity> SliceLengths
	{
		get => _sliceLengths;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, Semantics.StringCallBinding> StringCalls
	{
		get => _stringCalls;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, Semantics.StringViewBinding> StringViews
	{
		get => _stringViews;
	}

	internal IReadOnlyDictionary<IndexExpressionSyntax, TypeIdentity> StringCharIndexes
	{
		get => _stringCharIndexes;
	}

	internal IReadOnlyDictionary<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> TaggedInitializers
	{
		get => _taggedInitializers;
	}

	internal IReadOnlyDictionary<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> RawUnionInitializers
	{
		get => _rawUnionInitializers;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> StructInitializers
	{
		get => _structInitializers;
	}

	internal IReadOnlyDictionary<StructInitializationExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> OwnedInitializers
	{
		get => _ownedInitializers;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariants
	{
		get => _enumVariants;
	}

	internal IReadOnlyDictionary<IdentifierExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariantIdentifiers
	{
		get => _enumVariantIdentifiers;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, string Member)> EnumMetadata
	{
		get => _enumMetadata;
	}

	internal IReadOnlyDictionary<SwitchStatementSyntax, (TypeSymbol Owner, TypeSymbol Source)> SwitchSubjects
	{
		get => _switchSubjects;
	}

	internal IReadOnlyDictionary<SwitchCaseSyntax, (TypeIdentity Owner, int? Ordinal, TypeSymbol? Binding)> SwitchCases
	{
		get => _switchCases;
	}

	internal IReadOnlyDictionary<IsPatternExpressionSyntax, (UnionTypeSymbol Type, TypeSymbol Source, int Ordinal, TypeSymbol? Binding)> VariantTests
	{
		get => _variantTests;
	}

	internal IReadOnlyDictionary<BinaryExpressionSyntax, Ownership.ResolvedAssignmentOperation> Assignments
	{
		get => _assignments;
	}

	internal IReadOnlySet<BinaryExpressionSyntax> ReferenceRebinds
	{
		get => _referenceRebinds;
	}

	internal IReadOnlyDictionary<VariableDeclarationSyntax, Ownership.MovePath> DeclarationMoves
	{
		get => _declarationMoves;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, MovePath> WholeOwnerMoves
	{
		get => _wholeOwnerMoves;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, ArrayTypeSymbol> ConditionalArrayResults
	{
		get => _conditionalArrayResults;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, MovePath> OwnedProjectionMoves
	{
		get => _ownedProjectionMoves;
	}

	internal IReadOnlyDictionary<CoalesceExpressionSyntax, ResolvedCoalesceExpression> CoalesceExpressions
	{
		get => _coalesceExpressions;
	}

	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, TypeSymbol?> TargetTypedOptionNone
	{
		get => _targetTypedOptionNone;
	}

	internal IReadOnlyDictionary<OptionalChainExpressionSyntax, ResolvedOptionalChainExpression> OptionalChains
	{
		get => _optionalChains;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, long> LayoutConstants
	{
		get => _layoutConstants;
	}

	internal IReadOnlyDictionary<NameofExpressionSyntax, string> NameofValues
	{
		get => _nameofValues;
	}

	internal IReadOnlyDictionary<TypeofExpressionSyntax, TypeofConstant> TypeofConstants
	{
		get => _typeofConstants;
	}

	internal IReadOnlyDictionary<LambdaExpressionSyntax, LambdaBindingInfo> Lambdas
	{
		get => _lambdas;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, DelegateTypeSymbol> DelegateCalls
	{
		get => _delegateCalls;
	}

	internal IReadOnlyDictionary<CallExpressionSyntax, string> DelegateTargets
	{
		get => _delegateTargets;
	}

	internal IReadOnlyDictionary<ExpressionSyntax, FunctionSymbol> FunctionConversions
	{
		get => _functionConversions;
	}

	internal IReadOnlyDictionary<UnaryExpressionSyntax, (FunctionSymbol Function, DelegateTypeSymbol Delegate)> NativeFunctionAddresses
	{
		get => _nativeFunctionAddresses;
	}

	internal IReadOnlyDictionary<DefaultExpressionSyntax, DefaultPlan> DefaultPlans
	{
		get => _defaultPlans;
	}

	internal IReadOnlyDictionary<ForEachStatementSyntax, HirForeachPlan> ForeachPlans
	{
		get => _foreachPlans;
	}

	/// <summary>
	/// Seals every published fact collection into an immutable snapshot. Mutation through a
	/// previously obtained writer is rejected once this returns.
	/// </summary>
	internal void Freeze()
	{
		if (_frozen)
			return;

		_calls.Freeze();
		_isLiveQueries.Freeze();
		_capturedIndexLoans.Freeze();
		_dynamicMoves.Freeze();
		_formattingOperations.Freeze();
		_formatterInterpolations.Freeze();
		_stringInterpolations.Freeze();
		_formatterReceivers.Freeze();
		_binaryExpressions.Freeze();
		_valueConversions.Freeze();
		_scalarUnaryExpressions.Freeze();
		_userUnaryExpressions.Freeze();
		_enumUnaryExpressions.Freeze();
		_rawUnaryExpressions.Freeze();
		_inlineAsm.Freeze();
		_receiverFields.Freeze();
		_globalPlaces.Freeze();
		_fieldPlaces.Freeze();
		_unionPlaces.Freeze();
		_rawUnionPlaces.Freeze();
		_arrayPlaces.Freeze();
		_slicePlaces.Freeze();
		_rawPointerPlaces.Freeze();
		_sliceLengths.Freeze();
		_stringCalls.Freeze();
		_stringViews.Freeze();
		_stringCharIndexes.Freeze();
		_taggedInitializers.Freeze();
		_rawUnionInitializers.Freeze();
		_structInitializers.Freeze();
		_ownedInitializers.Freeze();
		_enumVariants.Freeze();
		_enumVariantIdentifiers.Freeze();
		_enumMetadata.Freeze();
		_switchSubjects.Freeze();
		_switchCases.Freeze();
		_variantTests.Freeze();
		_assignments.Freeze();
		_referenceRebinds.Freeze();
		_declarationMoves.Freeze();
		_wholeOwnerMoves.Freeze();
		_conditionalArrayResults.Freeze();
		_ownedProjectionMoves.Freeze();
		_coalesceExpressions.Freeze();
		_targetTypedOptionNone.Freeze();
		_optionalChains.Freeze();
		_layoutConstants.Freeze();
		_nameofValues.Freeze();
		_typeofConstants.Freeze();
		_lambdas.Freeze();
		_delegateCalls.Freeze();
		_delegateTargets.Freeze();
		_functionConversions.Freeze();
		_nativeFunctionAddresses.Freeze();
		_defaultPlans.Freeze();
		_foreachPlans.Freeze();
		_frozen = true;
	}

	/// <summary>
	/// Records a compiler-owned operation synthesized after the binding
	/// snapshot was sealed. These nodes did not exist during binding and
	/// live in a separate read overlay; the sealed binding facts remain
	/// immutable and no writer is reopened.
	/// </summary>
	internal void RegisterSynthesizedBinary(BinaryExpressionSyntax syntax, ResolvedBinaryExpression resolved)
	{
		var isAdded = _synthesizedBinaries.TryAdd(syntax, resolved);
		if (!isAdded)
			throw new InvalidOperationException("Synthesized binary operation was registered twice.");
	}

	/// <summary>
	/// Read-only view over bound and synthesized binary expressions, preferring a
	/// synthesized entry and falling back to the bound map.
	/// </summary>
	internal sealed class SynthesizedBinaryView(
		IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> bound,
		IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> synthesized)
		: IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression>
	{
		public ResolvedBinaryExpression this[BinaryExpressionSyntax key]
		{
			get => synthesized.TryGetValue(key, out var value) ? value : bound[key];
		}

		public IEnumerable<BinaryExpressionSyntax> Keys
		{
			get => bound.Keys
				.Concat(synthesized.Keys
					.Where(key => !bound.ContainsKey(key)));
		}

		public IEnumerable<ResolvedBinaryExpression> Values
		{
			get => this.Select(pair => pair.Value);
		}

		public int Count
		{
			get => bound.Count + synthesized.Keys.Count(key => !bound.ContainsKey(key));
		}

		/// <summary>
		/// Checks whether either the synthesized or bound map contains the key.
		/// </summary>
		public bool ContainsKey(BinaryExpressionSyntax key)
		{
			if (synthesized.ContainsKey(key))
				return true;

			return bound.ContainsKey(key);
		}

		/// <summary>
		/// Tries to read a synthesized binary first and otherwise falls back to the bound map.
		/// </summary>
		public bool TryGetValue(BinaryExpressionSyntax key, out ResolvedBinaryExpression value)
		{
			if (synthesized.TryGetValue(key, out value!))
				return true;

			return bound.TryGetValue(key, out value!);
		}

		/// <summary>
		/// Enumerates bound entries followed by synthesized entries not present in the bound map.
		/// </summary>
		public IEnumerator<KeyValuePair<BinaryExpressionSyntax, ResolvedBinaryExpression>> GetEnumerator()
		{
			foreach (var pair in bound)
			{
				yield return pair;
			}

			foreach (var pair in synthesized)
			{
				if (!bound.ContainsKey(pair.Key))
				{
					yield return pair;
				}
			}
		}

		/// <summary>
		/// Returns the typed dictionary enumerator.
		/// </summary>
		IEnumerator IEnumerable.GetEnumerator()
		{
			return GetEnumerator();
		}
	}

	/// <summary>
	/// Binding-only write surface for the fact store. Its collections reject mutation
	/// as soon as the owning snapshot is sealed.
	/// </summary>
	internal sealed class Writer
	{
		private readonly BoundFactStore _store;

		/// <summary>
		/// Creates a writer over the supplied fact store.
		/// </summary>
		internal Writer(BoundFactStore store)
		{
			_store = store;
		}

		internal BoundFactMap<CallExpressionSyntax, FunctionSymbol> Calls
		{
			get => _store._calls;
		}

		internal BoundFactMap<CallExpressionSyntax, IsLiveQuery> IsLiveQueries
		{
			get => _store._isLiveQueries;
		}

		internal BoundFactMap<BorrowExpressionSyntax, CapturedIndexLoan> CapturedIndexLoans
		{
			get => _store._capturedIndexLoans;
		}

		internal BoundFactMap<IndexExpressionSyntax, DynamicOwnershipMove> DynamicMoves
		{
			get => _store._dynamicMoves;
		}

		internal BoundFactMap<CallExpressionSyntax, Formatting.ResolvedFormattingOperation> FormattingOperations
		{
			get => _store._formattingOperations;
		}

		internal BoundFactMap<CallExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> FormatterInterpolations
		{
			get => _store._formatterInterpolations;
		}

		internal BoundFactMap<InterpolatedStringExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> StringInterpolations
		{
			get => _store._stringInterpolations;
		}

		internal BoundFactMap<CallExpressionSyntax, VariableSymbol> FormatterReceivers
		{
			get => _store._formatterReceivers;
		}

		internal BoundFactMap<BinaryExpressionSyntax, ResolvedBinaryExpression> BinaryExpressions
		{
			get => _store._binaryExpressions;
		}

		internal BoundFactMap<SyntaxNode, BinaryOperandConversion> ValueConversions
		{
			get => _store._valueConversions;
		}

		internal BoundFactMap<UnaryExpressionSyntax, ResolvedScalarUnary> ScalarUnaryExpressions
		{
			get => _store._scalarUnaryExpressions;
		}

		internal BoundFactMap<UnaryExpressionSyntax, (FunctionSymbol Target, BinaryOperandConversion Conversion)> UserUnaryExpressions
		{
			get => _store._userUnaryExpressions;
		}

		internal BoundFactMap<UnaryExpressionSyntax, (EnumUnaryKind Kind, TypeSymbol Source, TypeSymbol Result, EnumTypeSymbol Enum)> EnumUnaryExpressions
		{
			get => _store._enumUnaryExpressions;
		}

		internal BoundFactMap<UnaryExpressionSyntax, (TypeSymbol Operand, TypeSymbol Result)> RawUnaryExpressions
		{
			get => _store._rawUnaryExpressions;
		}

		internal BoundFactMap<AsmExpressionSyntax, (TypeSymbol Result, ImmutableArray<TypeSymbol> Operands)> InlineAsm
		{
			get => _store._inlineAsm;
		}

		internal BoundFactMap<ExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> ReceiverFields
		{
			get => _store._receiverFields;
		}

		internal BoundFactMap<ExpressionSyntax, VariableSymbol> GlobalPlaces
		{
			get => _store._globalPlaces;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> FieldPlaces
		{
			get => _store._fieldPlaces;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> UnionPlaces
		{
			get => _store._unionPlaces;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> RawUnionPlaces
		{
			get => _store._rawUnionPlaces;
		}

		internal BoundFactMap<IndexExpressionSyntax, (TypeIdentity Array, TypeIdentity Element, int Extent)> ArrayPlaces
		{
			get => _store._arrayPlaces;
		}

		internal BoundFactMap<IndexExpressionSyntax, (TypeIdentity Slice, TypeIdentity Element, TypeIdentity Index)> SlicePlaces
		{
			get => _store._slicePlaces;
		}

		internal BoundFactMap<IndexExpressionSyntax, (TypeIdentity Pointer, TypeIdentity Element, TypeIdentity Index)> RawPointerPlaces
		{
			get => _store._rawPointerPlaces;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, TypeIdentity> SliceLengths
		{
			get => _store._sliceLengths;
		}

		internal BoundFactMap<CallExpressionSyntax, Semantics.StringCallBinding> StringCalls
		{
			get => _store._stringCalls;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, Semantics.StringViewBinding> StringViews
		{
			get => _store._stringViews;
		}

		internal BoundFactMap<IndexExpressionSyntax, TypeIdentity> StringCharIndexes
		{
			get => _store._stringCharIndexes;
		}

		internal BoundFactMap<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> TaggedInitializers
		{
			get => _store._taggedInitializers;
		}

		internal BoundFactMap<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> RawUnionInitializers
		{
			get => _store._rawUnionInitializers;
		}

		internal BoundFactMap<ExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> StructInitializers
		{
			get => _store._structInitializers;
		}

		internal BoundFactMap<StructInitializationExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> OwnedInitializers
		{
			get => _store._ownedInitializers;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariants
		{
			get => _store._enumVariants;
		}

		internal BoundFactMap<IdentifierExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariantIdentifiers
		{
			get => _store._enumVariantIdentifiers;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, string Member)> EnumMetadata
		{
			get => _store._enumMetadata;
		}

		internal BoundFactMap<SwitchStatementSyntax, (TypeSymbol Owner, TypeSymbol Source)> SwitchSubjects
		{
			get => _store._switchSubjects;
		}

		internal BoundFactMap<SwitchCaseSyntax, (TypeIdentity Owner, int? Ordinal, TypeSymbol? Binding)> SwitchCases
		{
			get => _store._switchCases;
		}

		internal BoundFactMap<IsPatternExpressionSyntax, (UnionTypeSymbol Type, TypeSymbol Source, int Ordinal, TypeSymbol? Binding)> VariantTests
		{
			get => _store._variantTests;
		}

		internal BoundFactMap<BinaryExpressionSyntax, Ownership.ResolvedAssignmentOperation> Assignments
		{
			get => _store._assignments;
		}

		internal BoundFactSet<BinaryExpressionSyntax> ReferenceRebinds
		{
			get => _store._referenceRebinds;
		}

		internal BoundFactMap<VariableDeclarationSyntax, Ownership.MovePath> DeclarationMoves
		{
			get => _store._declarationMoves;
		}

		internal BoundFactMap<ExpressionSyntax, MovePath> WholeOwnerMoves
		{
			get => _store._wholeOwnerMoves;
		}

		internal BoundFactMap<ExpressionSyntax, ArrayTypeSymbol> ConditionalArrayResults
		{
			get => _store._conditionalArrayResults;
		}

		internal BoundFactMap<ExpressionSyntax, MovePath> OwnedProjectionMoves
		{
			get => _store._ownedProjectionMoves;
		}

		internal BoundFactMap<CoalesceExpressionSyntax, ResolvedCoalesceExpression> CoalesceExpressions
		{
			get => _store._coalesceExpressions;
		}

		internal BoundFactMap<MemberAccessExpressionSyntax, TypeSymbol?> TargetTypedOptionNone
		{
			get => _store._targetTypedOptionNone;
		}

		internal BoundFactMap<OptionalChainExpressionSyntax, ResolvedOptionalChainExpression> OptionalChains
		{
			get => _store._optionalChains;
		}

		internal BoundFactMap<ExpressionSyntax, long> LayoutConstants
		{
			get => _store._layoutConstants;
		}

		internal BoundFactMap<NameofExpressionSyntax, string> NameofValues
		{
			get => _store._nameofValues;
		}

		internal BoundFactMap<TypeofExpressionSyntax, TypeofConstant> TypeofConstants
		{
			get => _store._typeofConstants;
		}

		internal BoundFactMap<LambdaExpressionSyntax, LambdaBindingInfo> Lambdas
		{
			get => _store._lambdas;
		}

		internal BoundFactMap<CallExpressionSyntax, DelegateTypeSymbol> DelegateCalls
		{
			get => _store._delegateCalls;
		}

		internal BoundFactMap<CallExpressionSyntax, string> DelegateTargets
		{
			get => _store._delegateTargets;
		}

		internal BoundFactMap<ExpressionSyntax, FunctionSymbol> FunctionConversions
		{
			get => _store._functionConversions;
		}

		internal BoundFactMap<UnaryExpressionSyntax, (FunctionSymbol Function, DelegateTypeSymbol Delegate)> NativeFunctionAddresses
		{
			get => _store._nativeFunctionAddresses;
		}

		internal BoundFactMap<DefaultExpressionSyntax, DefaultPlan> DefaultPlans
		{
			get => _store._defaultPlans;
		}

		internal BoundFactMap<ForEachStatementSyntax, HirForeachPlan> ForeachPlans
		{
			get => _store._foreachPlans;
		}
	}
}

/// <summary>
/// Binding-phase dictionary storage that exposes read-only enumeration and rejects writes after
/// the owning snapshot is frozen.
/// </summary>
internal sealed class BoundFactMap<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
	where TKey : notnull
{
	private readonly Dictionary<TKey, TValue> _mutable;
	private ImmutableDictionary<TKey, TValue>? _immutable;

	/// <summary>
	/// Creates an empty map using the default key comparer.
	/// </summary>
	internal BoundFactMap()
		: this(null)
	{
	}

	/// <summary>
	/// Creates an empty map using the supplied key comparer when provided.
	/// </summary>
	internal BoundFactMap(IEqualityComparer<TKey>? comparer)
	{
		_mutable = new Dictionary<TKey, TValue>(comparer);
	}

	private IReadOnlyDictionary<TKey, TValue> Current => _immutable is not null ? _immutable : _mutable;

	public TValue this[TKey key]
	{
		get => Current[key];
		internal set
		{
			EnsureWritable();
			_mutable[key] = value;
		}
	}

	public IEnumerable<TKey> Keys
	{
		get => Current.Keys;
	}

	public IEnumerable<TValue> Values
	{
		get => Current.Values;
	}

	public int Count
	{
		get => Current.Count;
	}

	/// <summary>
	/// Checks whether the current read snapshot contains the key.
	/// </summary>
	public bool ContainsKey(TKey key)
	{
		return Current.ContainsKey(key);
	}

	/// <summary>
	/// Tries to read a value from the current read snapshot.
	/// </summary>
	public bool TryGetValue(TKey key, out TValue value)
	{
		return Current.TryGetValue(key, out value!);
	}

	/// <summary>
	/// Returns an enumerator over the current read snapshot.
	/// </summary>
	public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
	{
		return Current.GetEnumerator();
	}

	/// <summary>
	/// Returns the non-generic enumerator over the current read snapshot.
	/// </summary>
	IEnumerator IEnumerable.GetEnumerator()
	{
		return GetEnumerator();
	}

	/// <summary>
	/// Adds a key and value while the owning snapshot is still writable.
	/// </summary>
	internal void Add(TKey key, TValue value)
	{
		EnsureWritable();
		_mutable.Add(key, value);
	}

	/// <summary>
	/// Tries to add a key and value while the owning snapshot is still writable.
	/// </summary>
	internal bool TryAdd(TKey key, TValue value)
	{
		EnsureWritable();

		return _mutable.TryAdd(key, value);
	}

	/// <summary>
	/// Removes a key while the owning snapshot is still writable.
	/// </summary>
	internal bool Remove(TKey key)
	{
		EnsureWritable();

		return _mutable.Remove(key);
	}

	/// <summary>
	/// Removes all entries while the owning snapshot is still writable.
	/// </summary>
	internal void Clear()
	{
		EnsureWritable();
		_mutable.Clear();
	}

	/// <summary>
	/// Freezes the mutable dictionary into an immutable snapshot for later reads.
	/// </summary>
	internal void Freeze()
	{
		if (_immutable is not null)
			throw new InvalidOperationException("Bound fact dictionary is already frozen.");

		_immutable = ImmutableDictionary.CreateRange(_mutable.Comparer, _mutable);
	}

	/// <summary>
	/// Rejects mutation once the dictionary has been frozen.
	/// </summary>
	private void EnsureWritable()
	{
		if (_immutable is not null)
			throw new InvalidOperationException("Bound facts are frozen after binding.");
	}
}

/// <summary>
/// Binding-phase set storage that exposes read-only membership and rejects writes after the
/// owning snapshot is frozen.
/// </summary>
internal sealed class BoundFactSet<T> : IReadOnlySet<T>
{
	private readonly HashSet<T> _mutable;
	private ImmutableHashSet<T>? _immutable;

	/// <summary>
	/// Creates an empty set using the default item comparer.
	/// </summary>
	internal BoundFactSet()
	{
		_mutable = [];
	}

	private IReadOnlySet<T> Current => _immutable is not null ? _immutable : _mutable;

	public int Count
	{
		get => Current.Count;
	}

	/// <summary>
	/// Checks whether the current read snapshot contains the item.
	/// </summary>
	public bool Contains(T item)
	{
		return Current.Contains(item);
	}

	/// <summary>
	/// Returns an enumerator over the current read snapshot.
	/// </summary>
	public IEnumerator<T> GetEnumerator()
	{
		return Current.GetEnumerator();
	}

	/// <summary>
	/// Returns the non-generic enumerator over the current read snapshot.
	/// </summary>
	IEnumerator IEnumerable.GetEnumerator()
	{
		return GetEnumerator();
	}

	/// <summary>
	/// Checks whether the current snapshot is a proper subset of the other items.
	/// </summary>
	public bool IsProperSubsetOf(IEnumerable<T> other)
	{
		return Current.IsProperSubsetOf(other);
	}

	/// <summary>
	/// Checks whether the current snapshot is a proper superset of the other items.
	/// </summary>
	public bool IsProperSupersetOf(IEnumerable<T> other)
	{
		return Current.IsProperSupersetOf(other);
	}

	/// <summary>
	/// Checks whether the current snapshot is a subset of the other items.
	/// </summary>
	public bool IsSubsetOf(IEnumerable<T> other)
	{
		return Current.IsSubsetOf(other);
	}

	/// <summary>
	/// Checks whether the current snapshot is a superset of the other items.
	/// </summary>
	public bool IsSupersetOf(IEnumerable<T> other)
	{
		return Current.IsSupersetOf(other);
	}

	/// <summary>
	/// Checks whether the current snapshot overlaps the other items.
	/// </summary>
	public bool Overlaps(IEnumerable<T> other)
	{
		return Current.Overlaps(other);
	}

	/// <summary>
	/// Checks whether the current snapshot contains the same items as the other items.
	/// </summary>
	public bool SetEquals(IEnumerable<T> other)
	{
		return Current.SetEquals(other);
	}

	/// <summary>
	/// Adds an item while the owning snapshot is still writable.
	/// </summary>
	internal bool Add(T item)
	{
		EnsureWritable();

		return _mutable.Add(item);
	}

	/// <summary>
	/// Removes an item while the owning snapshot is still writable.
	/// </summary>
	internal bool Remove(T item)
	{
		EnsureWritable();

		return _mutable.Remove(item);
	}

	/// <summary>
	/// Removes all items while the owning snapshot is still writable.
	/// </summary>
	internal void Clear()
	{
		EnsureWritable();
		_mutable.Clear();
	}

	/// <summary>
	/// Freezes the mutable set into an immutable snapshot for later reads.
	/// </summary>
	internal void Freeze()
	{
		if (_immutable is not null)
			throw new InvalidOperationException("Bound fact set is already frozen.");

		_immutable = ImmutableHashSet.CreateRange(_mutable.Comparer, _mutable);
	}

	/// <summary>
	/// Rejects mutation once the set has been frozen.
	/// </summary>
	private void EnsureWritable()
	{
		if (_immutable is not null)
			throw new InvalidOperationException("Bound facts are frozen after binding.");
	}
}
