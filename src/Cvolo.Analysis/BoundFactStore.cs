using System.Collections;
using System.Collections.Immutable;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Constants;
using Cvolo.Analysis.Contracts;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Ownership;
using Cvolo.Analysis.Passes;
using Cvolo.Analysis.Passes.Validation;
using Cvolo.Analysis.Queries;
using Cvolo.Analysis.Resolution;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.FFI;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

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

	internal bool IsFrozen => _frozen;

	internal IReadOnlyDictionary<CallExpressionSyntax, FunctionSymbol> Calls => _calls;
	internal IReadOnlyDictionary<CallExpressionSyntax, IsLiveQuery> IsLiveQueries => _isLiveQueries;
	internal IReadOnlyDictionary<BorrowExpressionSyntax, CapturedIndexLoan> CapturedIndexLoans => _capturedIndexLoans;
	internal IReadOnlyDictionary<IndexExpressionSyntax, DynamicOwnershipMove> DynamicMoves => _dynamicMoves;
	internal IReadOnlyDictionary<CallExpressionSyntax, Formatting.ResolvedFormattingOperation> FormattingOperations => _formattingOperations;
	internal IReadOnlyDictionary<CallExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> FormatterInterpolations => _formatterInterpolations;
	internal IReadOnlyDictionary<InterpolatedStringExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> StringInterpolations => _stringInterpolations;
	internal IReadOnlyDictionary<CallExpressionSyntax, VariableSymbol> FormatterReceivers => _formatterReceivers;
	internal IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> BinaryExpressions
		=> _binaryExpressionsView ??= new SynthesizedBinaryView(_binaryExpressions, _synthesizedBinaries);
	internal IReadOnlyDictionary<SyntaxNode, BinaryOperandConversion> ValueConversions => _valueConversions;
	internal IReadOnlyDictionary<UnaryExpressionSyntax, ResolvedScalarUnary> ScalarUnaryExpressions => _scalarUnaryExpressions;
	internal IReadOnlyDictionary<UnaryExpressionSyntax, (FunctionSymbol Target, BinaryOperandConversion Conversion)> UserUnaryExpressions => _userUnaryExpressions;
	internal IReadOnlyDictionary<UnaryExpressionSyntax, (EnumUnaryKind Kind, TypeSymbol Source, TypeSymbol Result, EnumTypeSymbol Enum)> EnumUnaryExpressions => _enumUnaryExpressions;
	internal IReadOnlyDictionary<UnaryExpressionSyntax, (TypeSymbol Operand, TypeSymbol Result)> RawUnaryExpressions => _rawUnaryExpressions;
	internal IReadOnlyDictionary<AsmExpressionSyntax, (TypeSymbol Result, ImmutableArray<TypeSymbol> Operands)> InlineAsm => _inlineAsm;
	internal IReadOnlyDictionary<ExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> ReceiverFields => _receiverFields;
	internal IReadOnlyDictionary<ExpressionSyntax, VariableSymbol> GlobalPlaces => _globalPlaces;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> FieldPlaces => _fieldPlaces;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> UnionPlaces => _unionPlaces;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> RawUnionPlaces => _rawUnionPlaces;
	internal IReadOnlyDictionary<IndexExpressionSyntax, (TypeIdentity Array, TypeIdentity Element, int Extent)> ArrayPlaces => _arrayPlaces;
	internal IReadOnlyDictionary<IndexExpressionSyntax, (TypeIdentity Slice, TypeIdentity Element, TypeIdentity Index)> SlicePlaces => _slicePlaces;
	internal IReadOnlyDictionary<IndexExpressionSyntax, (TypeIdentity Pointer, TypeIdentity Element, TypeIdentity Index)> RawPointerPlaces => _rawPointerPlaces;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, TypeIdentity> SliceLengths => _sliceLengths;
	internal IReadOnlyDictionary<CallExpressionSyntax, Semantics.StringCallBinding> StringCalls => _stringCalls;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, Semantics.StringViewBinding> StringViews => _stringViews;
	internal IReadOnlyDictionary<IndexExpressionSyntax, TypeIdentity> StringCharIndexes => _stringCharIndexes;
	internal IReadOnlyDictionary<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> TaggedInitializers => _taggedInitializers;
	internal IReadOnlyDictionary<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> RawUnionInitializers => _rawUnionInitializers;
	internal IReadOnlyDictionary<ExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> StructInitializers => _structInitializers;
	internal IReadOnlyDictionary<StructInitializationExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> OwnedInitializers => _ownedInitializers;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariants => _enumVariants;
	internal IReadOnlyDictionary<IdentifierExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariantIdentifiers => _enumVariantIdentifiers;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, string Member)> EnumMetadata => _enumMetadata;
	internal IReadOnlyDictionary<SwitchStatementSyntax, (TypeSymbol Owner, TypeSymbol Source)> SwitchSubjects => _switchSubjects;
	internal IReadOnlyDictionary<SwitchCaseSyntax, (TypeIdentity Owner, int? Ordinal, TypeSymbol? Binding)> SwitchCases => _switchCases;
	internal IReadOnlyDictionary<IsPatternExpressionSyntax, (UnionTypeSymbol Type, TypeSymbol Source, int Ordinal, TypeSymbol? Binding)> VariantTests => _variantTests;
	internal IReadOnlyDictionary<BinaryExpressionSyntax, Ownership.ResolvedAssignmentOperation> Assignments => _assignments;
	internal IReadOnlySet<BinaryExpressionSyntax> ReferenceRebinds => _referenceRebinds;
	internal IReadOnlyDictionary<VariableDeclarationSyntax, Ownership.MovePath> DeclarationMoves => _declarationMoves;
	internal IReadOnlyDictionary<ExpressionSyntax, MovePath> WholeOwnerMoves => _wholeOwnerMoves;
	internal IReadOnlyDictionary<ExpressionSyntax, ArrayTypeSymbol> ConditionalArrayResults => _conditionalArrayResults;
	internal IReadOnlyDictionary<ExpressionSyntax, MovePath> OwnedProjectionMoves => _ownedProjectionMoves;
	internal IReadOnlyDictionary<CoalesceExpressionSyntax, ResolvedCoalesceExpression> CoalesceExpressions => _coalesceExpressions;
	internal IReadOnlyDictionary<MemberAccessExpressionSyntax, TypeSymbol?> TargetTypedOptionNone => _targetTypedOptionNone;
	internal IReadOnlyDictionary<OptionalChainExpressionSyntax, ResolvedOptionalChainExpression> OptionalChains => _optionalChains;
	internal IReadOnlyDictionary<ExpressionSyntax, long> LayoutConstants => _layoutConstants;
	internal IReadOnlyDictionary<NameofExpressionSyntax, string> NameofValues => _nameofValues;
	internal IReadOnlyDictionary<TypeofExpressionSyntax, TypeofConstant> TypeofConstants => _typeofConstants;
	internal IReadOnlyDictionary<LambdaExpressionSyntax, LambdaBindingInfo> Lambdas => _lambdas;
	internal IReadOnlyDictionary<CallExpressionSyntax, DelegateTypeSymbol> DelegateCalls => _delegateCalls;
	internal IReadOnlyDictionary<CallExpressionSyntax, string> DelegateTargets => _delegateTargets;
	internal IReadOnlyDictionary<ExpressionSyntax, FunctionSymbol> FunctionConversions => _functionConversions;
	internal IReadOnlyDictionary<UnaryExpressionSyntax, (FunctionSymbol Function, DelegateTypeSymbol Delegate)> NativeFunctionAddresses => _nativeFunctionAddresses;
	internal IReadOnlyDictionary<DefaultExpressionSyntax, DefaultPlan> DefaultPlans => _defaultPlans;
	internal IReadOnlyDictionary<ForEachStatementSyntax, HirForeachPlan> ForeachPlans => _foreachPlans;

	/// <summary>
	/// Seals every published fact collection into an immutable snapshot. Mutation through a
	/// previously obtained writer is rejected once this returns.
	/// </summary>
	internal void Freeze()
	{
		if (_frozen)
		{
			return;
		}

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
		if (!_synthesizedBinaries.TryAdd(syntax, resolved))
		{
			throw new InvalidOperationException("Synthesized binary operation was registered twice.");
		}
	}

	/// <summary>
	/// Binding-only write surface for this store. The owner obtains it only before the store is
	/// frozen, and its collections reject mutation as soon as the snapshot is sealed.
	/// </summary>
	internal sealed class SynthesizedBinaryView(
		IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> bound,
		IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression> synthesized)
		: IReadOnlyDictionary<BinaryExpressionSyntax, ResolvedBinaryExpression>
	{
		public ResolvedBinaryExpression this[BinaryExpressionSyntax key]
			=> synthesized.TryGetValue(key, out var value) ? value : bound[key];

		public IEnumerable<BinaryExpressionSyntax> Keys
			=> bound.Keys.Concat(synthesized.Keys.Where(key => !bound.ContainsKey(key)));

		public IEnumerable<ResolvedBinaryExpression> Values
			=> this.Select(pair => pair.Value);

		public int Count
			=> bound.Count + synthesized.Keys.Count(key => !bound.ContainsKey(key));

		public bool ContainsKey(BinaryExpressionSyntax key)
			=> synthesized.ContainsKey(key) || bound.ContainsKey(key);

		public bool TryGetValue(BinaryExpressionSyntax key, out ResolvedBinaryExpression value)
			=> synthesized.TryGetValue(key, out value!) || bound.TryGetValue(key, out value!);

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

		IEnumerator IEnumerable.GetEnumerator()
			=> GetEnumerator();
	}

	internal sealed class Writer
	{
		private readonly BoundFactStore _store;

		internal Writer(BoundFactStore store)
		{
			_store = store;
		}

		internal BoundFactMap<CallExpressionSyntax, FunctionSymbol> Calls => _store._calls;
		internal BoundFactMap<CallExpressionSyntax, IsLiveQuery> IsLiveQueries => _store._isLiveQueries;
		internal BoundFactMap<BorrowExpressionSyntax, CapturedIndexLoan> CapturedIndexLoans => _store._capturedIndexLoans;
		internal BoundFactMap<IndexExpressionSyntax, DynamicOwnershipMove> DynamicMoves => _store._dynamicMoves;
		internal BoundFactMap<CallExpressionSyntax, Formatting.ResolvedFormattingOperation> FormattingOperations => _store._formattingOperations;
		internal BoundFactMap<CallExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> FormatterInterpolations => _store._formatterInterpolations;
		internal BoundFactMap<InterpolatedStringExpressionSyntax, Formatting.ResolvedFormatterInterpolationOperation> StringInterpolations => _store._stringInterpolations;
		internal BoundFactMap<CallExpressionSyntax, VariableSymbol> FormatterReceivers => _store._formatterReceivers;
		internal BoundFactMap<BinaryExpressionSyntax, ResolvedBinaryExpression> BinaryExpressions => _store._binaryExpressions;
		internal BoundFactMap<SyntaxNode, BinaryOperandConversion> ValueConversions => _store._valueConversions;
		internal BoundFactMap<UnaryExpressionSyntax, ResolvedScalarUnary> ScalarUnaryExpressions => _store._scalarUnaryExpressions;
		internal BoundFactMap<UnaryExpressionSyntax, (FunctionSymbol Target, BinaryOperandConversion Conversion)> UserUnaryExpressions => _store._userUnaryExpressions;
		internal BoundFactMap<UnaryExpressionSyntax, (EnumUnaryKind Kind, TypeSymbol Source, TypeSymbol Result, EnumTypeSymbol Enum)> EnumUnaryExpressions => _store._enumUnaryExpressions;
		internal BoundFactMap<UnaryExpressionSyntax, (TypeSymbol Operand, TypeSymbol Result)> RawUnaryExpressions => _store._rawUnaryExpressions;
		internal BoundFactMap<AsmExpressionSyntax, (TypeSymbol Result, ImmutableArray<TypeSymbol> Operands)> InlineAsm => _store._inlineAsm;
		internal BoundFactMap<ExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> ReceiverFields => _store._receiverFields;
		internal BoundFactMap<ExpressionSyntax, VariableSymbol> GlobalPlaces => _store._globalPlaces;
		internal BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> FieldPlaces => _store._fieldPlaces;
		internal BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> UnionPlaces => _store._unionPlaces;
		internal BoundFactMap<MemberAccessExpressionSyntax, (TypeIdentity Owner, TypeIdentity Type, int Ordinal)> RawUnionPlaces => _store._rawUnionPlaces;
		internal BoundFactMap<IndexExpressionSyntax, (TypeIdentity Array, TypeIdentity Element, int Extent)> ArrayPlaces => _store._arrayPlaces;
		internal BoundFactMap<IndexExpressionSyntax, (TypeIdentity Slice, TypeIdentity Element, TypeIdentity Index)> SlicePlaces => _store._slicePlaces;
		internal BoundFactMap<IndexExpressionSyntax, (TypeIdentity Pointer, TypeIdentity Element, TypeIdentity Index)> RawPointerPlaces => _store._rawPointerPlaces;
		internal BoundFactMap<MemberAccessExpressionSyntax, TypeIdentity> SliceLengths => _store._sliceLengths;
		internal BoundFactMap<CallExpressionSyntax, Semantics.StringCallBinding> StringCalls => _store._stringCalls;
		internal BoundFactMap<MemberAccessExpressionSyntax, Semantics.StringViewBinding> StringViews => _store._stringViews;
		internal BoundFactMap<IndexExpressionSyntax, TypeIdentity> StringCharIndexes => _store._stringCharIndexes;
		internal BoundFactMap<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> TaggedInitializers => _store._taggedInitializers;
		internal BoundFactMap<MemberInitializerSyntax, (UnionTypeSymbol Type, int Ordinal)> RawUnionInitializers => _store._rawUnionInitializers;
		internal BoundFactMap<ExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> StructInitializers => _store._structInitializers;
		internal BoundFactMap<StructInitializationExpressionSyntax, (StructTypeSymbol Type, ImmutableArray<int> Ordinals)> OwnedInitializers => _store._ownedInitializers;
		internal BoundFactMap<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariants => _store._enumVariants;
		internal BoundFactMap<IdentifierExpressionSyntax, (EnumTypeSymbol Type, int Ordinal)> EnumVariantIdentifiers => _store._enumVariantIdentifiers;
		internal BoundFactMap<MemberAccessExpressionSyntax, (EnumTypeSymbol Type, string Member)> EnumMetadata => _store._enumMetadata;
		internal BoundFactMap<SwitchStatementSyntax, (TypeSymbol Owner, TypeSymbol Source)> SwitchSubjects => _store._switchSubjects;
		internal BoundFactMap<SwitchCaseSyntax, (TypeIdentity Owner, int? Ordinal, TypeSymbol? Binding)> SwitchCases => _store._switchCases;
		internal BoundFactMap<IsPatternExpressionSyntax, (UnionTypeSymbol Type, TypeSymbol Source, int Ordinal, TypeSymbol? Binding)> VariantTests => _store._variantTests;
		internal BoundFactMap<BinaryExpressionSyntax, Ownership.ResolvedAssignmentOperation> Assignments => _store._assignments;
		internal BoundFactSet<BinaryExpressionSyntax> ReferenceRebinds => _store._referenceRebinds;
		internal BoundFactMap<VariableDeclarationSyntax, Ownership.MovePath> DeclarationMoves => _store._declarationMoves;
		internal BoundFactMap<ExpressionSyntax, MovePath> WholeOwnerMoves => _store._wholeOwnerMoves;
		internal BoundFactMap<ExpressionSyntax, ArrayTypeSymbol> ConditionalArrayResults => _store._conditionalArrayResults;
		internal BoundFactMap<ExpressionSyntax, MovePath> OwnedProjectionMoves => _store._ownedProjectionMoves;
		internal BoundFactMap<CoalesceExpressionSyntax, ResolvedCoalesceExpression> CoalesceExpressions => _store._coalesceExpressions;
		internal BoundFactMap<MemberAccessExpressionSyntax, TypeSymbol?> TargetTypedOptionNone => _store._targetTypedOptionNone;
		internal BoundFactMap<OptionalChainExpressionSyntax, ResolvedOptionalChainExpression> OptionalChains => _store._optionalChains;
		internal BoundFactMap<ExpressionSyntax, long> LayoutConstants => _store._layoutConstants;
		internal BoundFactMap<NameofExpressionSyntax, string> NameofValues => _store._nameofValues;
		internal BoundFactMap<TypeofExpressionSyntax, TypeofConstant> TypeofConstants => _store._typeofConstants;
		internal BoundFactMap<LambdaExpressionSyntax, LambdaBindingInfo> Lambdas => _store._lambdas;
		internal BoundFactMap<CallExpressionSyntax, DelegateTypeSymbol> DelegateCalls => _store._delegateCalls;
		internal BoundFactMap<CallExpressionSyntax, string> DelegateTargets => _store._delegateTargets;
		internal BoundFactMap<ExpressionSyntax, FunctionSymbol> FunctionConversions => _store._functionConversions;
		internal BoundFactMap<UnaryExpressionSyntax, (FunctionSymbol Function, DelegateTypeSymbol Delegate)> NativeFunctionAddresses => _store._nativeFunctionAddresses;
		internal BoundFactMap<DefaultExpressionSyntax, DefaultPlan> DefaultPlans => _store._defaultPlans;
		internal BoundFactMap<ForEachStatementSyntax, HirForeachPlan> ForeachPlans => _store._foreachPlans;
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

	internal BoundFactMap()
		: this(null)
	{
	}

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

	public IEnumerable<TKey> Keys => Current.Keys;

	public IEnumerable<TValue> Values => Current.Values;

	public int Count => Current.Count;

	public bool ContainsKey(TKey key)
	{
		return Current.ContainsKey(key);
	}

	public bool TryGetValue(TKey key, out TValue value)
	{
		return Current.TryGetValue(key, out value!);
	}

	public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
	{
		return Current.GetEnumerator();
	}

	IEnumerator IEnumerable.GetEnumerator()
	{
		return GetEnumerator();
	}

	internal void Add(TKey key, TValue value)
	{
		EnsureWritable();
		_mutable.Add(key, value);
	}

	internal bool TryAdd(TKey key, TValue value)
	{
		EnsureWritable();
		return _mutable.TryAdd(key, value);
	}

	internal bool Remove(TKey key)
	{
		EnsureWritable();
		return _mutable.Remove(key);
	}

	internal void Clear()
	{
		EnsureWritable();
		_mutable.Clear();
	}

	internal void Freeze()
	{
		if (_immutable is not null)
		{
			throw new InvalidOperationException("Bound fact dictionary is already frozen.");
		}

		_immutable = ImmutableDictionary.CreateRange(_mutable.Comparer, _mutable);
	}

	private void EnsureWritable()
	{
		if (_immutable is not null)
		{
			throw new InvalidOperationException("Bound facts are frozen after binding.");
		}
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

	internal BoundFactSet()
	{
		_mutable = [];
	}

	private IReadOnlySet<T> Current => _immutable is not null ? _immutable : _mutable;

	public int Count => Current.Count;

	public bool Contains(T item)
	{
		return Current.Contains(item);
	}

	public IEnumerator<T> GetEnumerator()
	{
		return Current.GetEnumerator();
	}

	IEnumerator IEnumerable.GetEnumerator()
	{
		return GetEnumerator();
	}

	public bool IsProperSubsetOf(IEnumerable<T> other)
	{
		return Current.IsProperSubsetOf(other);
	}

	public bool IsProperSupersetOf(IEnumerable<T> other)
	{
		return Current.IsProperSupersetOf(other);
	}

	public bool IsSubsetOf(IEnumerable<T> other)
	{
		return Current.IsSubsetOf(other);
	}

	public bool IsSupersetOf(IEnumerable<T> other)
	{
		return Current.IsSupersetOf(other);
	}

	public bool Overlaps(IEnumerable<T> other)
	{
		return Current.Overlaps(other);
	}

	public bool SetEquals(IEnumerable<T> other)
	{
		return Current.SetEquals(other);
	}

	internal bool Add(T item)
	{
		EnsureWritable();
		return _mutable.Add(item);
	}

	internal bool Remove(T item)
	{
		EnsureWritable();
		return _mutable.Remove(item);
	}

	internal void Clear()
	{
		EnsureWritable();
		_mutable.Clear();
	}

	internal void Freeze()
	{
		if (_immutable is not null)
		{
			throw new InvalidOperationException("Bound fact set is already frozen.");
		}

		_immutable = ImmutableHashSet.CreateRange(_mutable.Comparer, _mutable);
	}

	private void EnsureWritable()
	{
		if (_immutable is not null)
		{
			throw new InvalidOperationException("Bound facts are frozen after binding.");
		}
	}
}
