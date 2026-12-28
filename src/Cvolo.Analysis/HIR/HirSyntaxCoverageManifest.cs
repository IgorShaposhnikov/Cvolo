using System.Collections.Immutable;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Directives;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Role of one source syntax kind in executable HIR production.
/// </summary>
internal enum HirSourceKindRole
{
	/// <summary>
	/// Marks a syntax kind that contributes declarations rather than executable operations.
	/// </summary>
	Declaration,

	/// <summary>
	/// Marks a syntax kind that produces executable HIR operations.
	/// </summary>
	Executable,

	/// <summary>
	/// Marks a syntax kind that supplies supporting structure for another executable operation.
	/// </summary>
	Auxiliary,

	/// <summary>
	/// Marks a legacy syntax kind whose concrete syntax class emits a different canonical kind.
	/// </summary>
	Alias
}

/// <summary>
/// Machine-checkable coverage row for one syntax kind, including the concrete
/// syntax classes that report that kind and the evidence for every binding,
/// verifier and lowering boundary.
/// </summary>
internal sealed record HirSyntaxKindCoverage(
	SyntaxKind Kind,
	ImmutableArray<Type> SyntaxTypes,
	HirSourceKindRole Role,
	string Producer,
	string Operation,
	string Consumer,
	string MirLowering,
	string VerifierRule,
	string PositiveFixture,
	string NegativeTest);

/// <summary>
/// Closed operation coverage manifest keyed by every syntax kind and concrete
/// syntax class. Unknown kinds fail executable dispatch explicitly instead of
/// falling through a permissive default branch.
/// </summary>
internal static class HirSyntaxCoverageManifest
{
	/// <summary>
	/// Owns the typed MIR lowering, structural and semantic verification, and cleanup
	/// elaboration boundary while legacy syntax lowering and source emission consumers
	/// remain gated until their cutover.
	/// </summary>
	private static readonly ImmutableArray<HirSyntaxKindCoverage> Rows = Build();

	/// <summary>
	/// Indexes the coverage rows by syntax kind for constant-time lookup.
	/// </summary>
	private static readonly ImmutableDictionary<SyntaxKind, HirSyntaxKindCoverage> ByKind =
		Rows.ToImmutableDictionary(row => row.Kind);

	/// <summary>
	/// Returns the closed syntax kind coverage rows in manifest order.
	/// </summary>
	internal static ImmutableArray<HirSyntaxKindCoverage> SyntaxKinds
	{
		get => Rows;
	}

	/// <summary>
	/// Resolves the coverage row for a syntax kind reported by a concrete syntax node.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the manifest contains the kind; otherwise <see langword="false"/>.
	/// </returns>
	internal static bool TryGet(SyntaxKind kind, out HirSyntaxKindCoverage coverage)
	{
		return ByKind.TryGetValue(kind, out coverage!);
	}

	/// <summary>
	/// Returns the coverage row for a syntax node or rejects an unknown kind as a broken
	/// dispatch invariant.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The node reports a syntax kind that the closed manifest does not define.
	/// </exception>
	internal static HirSyntaxKindCoverage Require(SyntaxNode syntax, string producer)
	{
		ArgumentNullException.ThrowIfNull(syntax);

		if (!TryGet(syntax.Kind, out var coverage) || !Enum.IsDefined(syntax.Kind))
		{
			var message = $"HIR dispatch invariant: unknown SyntaxKind '{(int)syntax.Kind}' ({syntax.Kind}) from '{syntax.GetType().Name}' reached {producer} at [{syntax.Span.Start}..{syntax.Span.End}].";

			throw new InvalidOperationException(message);
		}

		return coverage;
	}

	/// <summary>
	/// Builds the immutable coverage rows that document every syntax kind boundary.
	/// </summary>
	private static ImmutableArray<HirSyntaxKindCoverage> Build()
	{
		const string Verifier = "HirVerifier.IsValid";
		const string Unknown = "BoundBodyTests.VerifierRejectsUnknownExecutableOperation";
		const string Origin = "BoundBodyTests.VerifierRejectsForeignOperandAndIncorrectDefaultOrigin";
		const string Recovery = "BoundRecoveryTests.SourceBodiesDistinguishRecoveryDependentAndConcrete";
		const string Cycles = "BoundBodyTests.CyclicConstructorDelegationDoesNotPublishBodies";
		const string TryInvalid = "BoundTryTests.InvalidTryDoesNotPublishPlan";
		const string TryNested = "BoundTryTests.NestedTryRegionsKeepCatchBindingsAndFinallySeparate";
		const string ForeachGap = "BoundForeachTests.SliceForeachDoesNotInventFixedExtent";
		const string FormattingGap = "BoundFormattingTests.FormatterInterpolationRetainsSelectedReferenceReceiver";
		const string Scope = "HirBodyPublicationIdentityTests.VerifierRejectsDuplicateMissingForeignAndInconsistentIdentities";

		return
		[
			Row(SyntaxKind.CompilationUnit, HirSourceKindRole.Declaration, [typeof(CompilationUnitSyntax)],
				"Binder.Bind / ExecutableSourceProjection.Prepare", "unit document and declaration environment",
				"BindingContext declarations and queries", "no runtime lowering", "HirVerifier metadata and unit extent",
				"DefaultFunctionParameters/ScalarBoundBody.cvl", Recovery),
			Row(SyntaxKind.Attribute, HirSourceKindRole.Declaration, [typeof(AttributeSyntax)],
				"Declaration validation attribute pass", "resolved attribute policy descriptor",
				"BindingContext attributes and ABI safety", "no standalone runtime lowering", "HirVerifier metadata and unit extent",
				"Attributes/NoAliasParameterUnsafeBody.cvl", Recovery),
			Row(SyntaxKind.FunctionDeclaration, HirSourceKindRole.Declaration, [typeof(FunctionDeclarationSyntax)],
				"ScalarHirBuilder.Build", "HirBody signature and region tree",
				"BindingContext.PublishHirBody / MirLowerer", "MirLowerer.Lower bound callable body", Verifier + " lexical scope and extent",
				"DefaultFunctionParameters/ScalarBoundBody.cvl", Unknown),
			Row(SyntaxKind.ExternDeclaration, HirSourceKindRole.Declaration, [typeof(ExternDeclarationSyntax)],
				"Declaration import validation", "native signature and ABI contract",
				"BindingContext imports and ABI plans", "no standalone runtime lowering", Verifier + " metadata",
				"UnsafeCAbi/BoundNativeCalls.cvl", Recovery),
			Row(SyntaxKind.Parameter, HirSourceKindRole.Declaration,
				[typeof(ParameterSyntax), typeof(StructFieldSyntax), typeof(MemberInitializerSyntax)],
				"Function signature binding / declaration field binding / BindStructFields", "HirParameter, HirLocal and logical field slot",
				"ScalarHirBuilder and MirLowerer", "parameter and logical field lowering", Verifier + " parameter table and field ordinals",
				"Objects/BoundExtensionBodies.cvl", Origin),
			Row(SyntaxKind.BlockStatement, HirSourceKindRole.Executable, [typeof(BlockStatementSyntax), typeof(ElseClauseSyntax)],
				"ScalarHirBuilder.BindRegion", "HirBlock and HirRegion lexical scope",
				"MirLowerer region lowering", "MirLowerer.LowerRegion", Verifier + " lexical scope and control targets",
				"DefiniteAssignment/StructuredBoundBody.cvl", Scope),
			Row(SyntaxKind.ReturnStatement, HirSourceKindRole.Executable, [typeof(ReturnStatementSyntax)],
				"ScalarHirBuilder.BindStatement", "HirReturn with selected conversion and cleanup",
				"MirLowerer return lowering", "MirLowerer.LowerReturn", Verifier + " return storage and origin",
				"DefaultFunctionParameters/ScalarBoundBody.cvl", Origin),
			Row(SyntaxKind.ExpressionStatement, HirSourceKindRole.Executable, [typeof(ExpressionStatementSyntax)],
				"ScalarHirBuilder.BindStatement", "HirExpressionStatement, HirDiscard or HirFormatterWrite",
				"MirLowerer statement lowering", "MirLowerer.LowerExpressionStatement", Verifier + " operand and result category",
				"DefaultFunctionParameters/DiscardedBoundCall.cvl", Unknown),
			Row(SyntaxKind.CallExpression, HirSourceKindRole.Executable, [typeof(CallExpressionSyntax)],
				"ScalarHirBuilder.BindCall / BindDelegateCall", "HirCall and HirCallSelection",
				"MirLowerer call lowering", "MirLowerer.LowerCall", Verifier + " selected signature, arguments and origins",
				"DefaultFunctionParameters/ScalarBoundBody.cvl", Origin),
			Row(SyntaxKind.StringLiteralExpression, HirSourceKindRole.Executable, [typeof(StringLiteralExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirString constant", "MirLowerer constant lowering",
				"MirLowerer.LowerValue", Verifier + " typed constant", "Strings/BoundStringBody.cvl", Unknown),
			Row(SyntaxKind.CharLiteralExpression, HirSourceKindRole.Executable, [typeof(CharacterLiteralExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirCharacter constant", "MirLowerer constant lowering",
				"MirLowerer.LowerValue", Verifier + " typed constant", "Literals/CharEscapes.cvl", Unknown),
			Row(SyntaxKind.IntegerLiteralExpression, HirSourceKindRole.Executable, [typeof(IntegerLiteralExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirInteger constant", "MirLowerer constant lowering",
				"MirLowerer.LowerValue", Verifier + " typed constant", "Literals/DigitSeparators.cvl", Unknown),
			Row(SyntaxKind.IdentifierExpression, HirSourceKindRole.Executable, [typeof(IdentifierExpressionSyntax)],
				"ScalarHirBuilder.BindValue / BindPlace", "HirLocalReference, HirLocalPlace or global/projected place",
				"MirLowerer place lowering", "MirLowerer.LowerPlace", Verifier + " local scope and place validation",
				"DefiniteAssignment/BoundReferenceAssignments.cvl", Scope),
			Row(SyntaxKind.VariableDeclaration, HirSourceKindRole.Executable, [typeof(VariableDeclarationSyntax)],
				"ScalarHirBuilder.BindStatement", "HirDeclaration, HirHeapDeclaration or HirDefer action",
				"MirLowerer declaration lowering", "MirLowerer.LowerDeclaration", Verifier + " local ownership and initializer",
				"DefiniteAssignment/StructuredBoundBody.cvl", Recovery),
			Row(SyntaxKind.VariableAssignment, HirSourceKindRole.Alias, [],
				"Parser produces BinaryExpression assignment; no concrete class emits this legacy kind",
				"BinaryExpression assignment mapped to HirAssignment or HirOwnedReplace",
				"ScalarHirBuilder and MirLowerer", "MirLowerer assignment lowering",
				Verifier + " assignment and replacement place", "DefiniteAssignment/BoundReferenceAssignments.cvl", Unknown),
			Row(SyntaxKind.BinaryExpression, HirSourceKindRole.Executable, [typeof(BinaryExpressionSyntax)],
				"ScalarHirBuilder.BindBinary / BindAssignment / BindCompoundAssignment", "HirBinary, HirUserBinary, HirAssignment, HirOwnedReplace, HirOwnedExternalStore or HirCompoundAssignment",
				"MirLowerer binary and assignment lowering", "MirLowerer.LowerBinary", Verifier + " operand conversions and selected operator",
				"BinaryBinding/Builtins/BoundNumericBody.cvl", Unknown),
			Row(SyntaxKind.UnaryExpression, HirSourceKindRole.Executable, [typeof(UnaryExpressionSyntax)],
				"ScalarHirBuilder.BindUnary / BindMutationStatement", "HirUnary, HirMutation, HirUserUnary, HirEnumUnary or raw pointer operation",
				"MirLowerer unary lowering", "MirLowerer.LowerUnary", Verifier + " operand place and selected operator",
				"DefiniteAssignment/ScalarUnaryBoundBody.cvl", Unknown),
			Row(SyntaxKind.IfStatement, HirSourceKindRole.Executable, [typeof(IfStatementSyntax)],
				"ScalarHirBuilder.BindStatement / BindPatternBranch", "HirIf with typed condition and branch regions",
				"MirLowerer branch lowering", "MirLowerer.LowerBranch", Verifier + " condition type and region targets",
				"Flow/BoundConditionalValues.cvl", Unknown),
			Row(SyntaxKind.WhileStatement, HirSourceKindRole.Executable, [typeof(WhileStatementSyntax)],
				"ScalarHirBuilder.BindStatement", "HirWhile with bool condition and loop region",
				"MirLowerer loop lowering", "MirLowerer.LowerLoop", Verifier + " loop scope and condition",
				"Flow/BoundConditionalValues.cvl", Unknown),
			Row(SyntaxKind.ForStatement, HirSourceKindRole.Executable, [typeof(ForStatementSyntax)],
				"ScalarHirBuilder.BindFor", "HirFor scope, condition, body and increment",
				"MirLowerer loop lowering", "MirLowerer.LowerFor", Verifier + " initializer scope and control targets",
				"DefiniteAssignment/ForBoundBody.cvl", Scope),
			Row(SyntaxKind.ForEachStatement, HirSourceKindRole.Executable, [typeof(ForEachStatementSyntax)],
				"ScalarHirBuilder.BindForeach / BindForeachPlan", "HirForeach with selected array, slice or structural iterator plan",
				"MirLowerer foreach lowering", "MirLowerer.LowerForeach", Verifier + " foreach plan and item binding",
				"ForEach/BoundStructuralForeach.cvl", ForeachGap),
			Row(SyntaxKind.StructDeclaration, HirSourceKindRole.Declaration, [typeof(StructDeclarationSyntax)],
				"Declaration symbol and layout registration", "nominal struct identity and logical fields",
				"BindingContext types and storage shapes", "storage shape lowering", Verifier + " storage shapes",
				"Objects/BoundExtensionBodies.cvl", Recovery),
			Row(SyntaxKind.ExtensionDeclaration, HirSourceKindRole.Declaration, [typeof(ExtensionDeclarationSyntax)],
				"Generation and extension symbol binding", "generated method, operator, constructor and destructor bodies",
				"BindingContext generated declarations and HirBody", "MirLowerer generated body lowering", Verifier + " generated origin and owner",
				"Objects/BoundExtensionBodies.cvl", Cycles),
			Row(SyntaxKind.DestructorDeclaration, HirSourceKindRole.Declaration, [typeof(DestructorDeclarationSyntax)],
				"BindingContext.PublishValidatedDestructorHir", "HirBody with DestructorOwner and cleanup region",
				"BindingContext and MirLowerer", "MirLowerer destructor lowering", Verifier + " destructor owner and generated role",
				"Lifecycle/BoundDestructorBody.cvl", Unknown),
			Row(SyntaxKind.OperatorDeclaration, HirSourceKindRole.Declaration, [typeof(OperatorDeclarationSyntax)],
				"BindingContext.PublishOperatorHir", "generated HirBody with selected operator signature",
				"BindingContext and MirLowerer", "MirLowerer operator body lowering", Verifier + " generated operator origin",
				"BinaryBinding/Operators/BoundOperatorBody.cvl", Unknown),
			Row(SyntaxKind.GlobalVariableDeclaration, HirSourceKindRole.Declaration, [typeof(GlobalVariableDeclarationSyntax)],
				"ScalarHirBuilder.BindGlobalPlace / BindingContext.PublishGlobalInitializer", "HirGlobalStorage, HirGlobalPlace and HirGlobalInitializer",
				"BindingContext global storage and MirLowerer", "MirLowerer global initializer lowering", Verifier + " global storage and generated initializer origin",
				"Objects/BoundGlobalPlaces.cvl", Unknown),
			Row(SyntaxKind.ConstructorDeclaration, HirSourceKindRole.Declaration, [typeof(ConstructorDeclarationSyntax)],
				"ScalarHirBuilder.Build constructor / BindingContext.PublishValidatedConstructorHir", "HirBody with ConstructorOwner, destination and delegation",
				"BindingContext and MirLowerer", "MirLowerer constructor lowering", Verifier + " constructor owner and delegation",
				"Objects/BoundConstructorCalls.cvl", Cycles),
			Row(SyntaxKind.DoubleLiteralExpression, HirSourceKindRole.Executable, [typeof(DoubleLiteralExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirFloating constant with normalized bits", "MirLowerer constant lowering",
				"MirLowerer.LowerValue", Verifier + " typed constant", "Literals/FloatSuffixes.cvl", Unknown),
			Row(SyntaxKind.BooleanLiteralExpression, HirSourceKindRole.Executable, [typeof(BooleanLiteralExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirBoolean constant", "MirLowerer constant lowering",
				"MirLowerer.LowerValue", Verifier + " typed constant", "DefaultFunctionParameters/ScalarBoundBody.cvl", Unknown),
			Row(SyntaxKind.NullLiteralExpression, HirSourceKindRole.Executable, [typeof(NullLiteralExpressionSyntax)],
				"ScalarHirBuilder.BindValue / BindStatement", "HirRawNull or approved contextual null formation",
				"MirLowerer value lowering", "MirLowerer.LowerValue", Verifier + " null target type and origin",
				"BinaryBinding/Builtins/BoundRawPointerBody.cvl", Unknown),
			Row(SyntaxKind.MemberAccessExpression, HirSourceKindRole.Executable, [typeof(MemberAccessExpressionSyntax)],
				"ScalarHirBuilder.BindValue / BindPlace / BindReceiverField", "HirLoad, HirFieldPlace, HirUnionPayloadPlace or enum/slice member operation",
				"MirLowerer projection lowering", "MirLowerer.LowerMember", Verifier + " field ordinals, receiver and capability",
				"DefiniteAssignment/AggregateBoundBody.cvl", Scope),
			Row(SyntaxKind.StructInitializationExpression, HirSourceKindRole.Executable, [typeof(StructInitializationExpressionSyntax)],
				"ScalarHirBuilder.BindAggregate / BindOwnedInitializer / BindTaggedInitializer / BindRawUnionInitializer",
				"HirStructValue, HirUnionValue, HirResultValue, HirOptionValue or HirRawUnionValue",
				"MirLowerer aggregate lowering", "MirLowerer.LowerAggregate", Verifier + " logical field and variant ordinals",
				"NamedFieldSeparators/BoundContextualInitializers.cvl", Unknown),
			Row(SyntaxKind.BorrowExpression, HirSourceKindRole.Executable, [typeof(BorrowExpressionSyntax)],
				"ScalarHirBuilder.BindBorrow", "HirBorrow with place and access capability",
				"MirLowerer borrow lowering", "MirLowerer.LowerBorrow", Verifier + " borrow place, mutability and origin",
				"DefiniteAssignment/BorrowBoundBody.cvl", Unknown),
			Row(SyntaxKind.HeapAllocationExpression, HirSourceKindRole.Executable, [typeof(HeapAllocationExpressionSyntax)],
				"ScalarHirBuilder.BindHeapDeclaration", "HirHeapDeclaration and selected init operand",
				"MirLowerer heap lowering", "MirLowerer.LowerHeapAllocation", Verifier + " heap owner and allocation shape",
				"Memory/BoundHeapBody.cvl", Unknown),
			Row(SyntaxKind.HeapArrayAllocationExpression, HirSourceKindRole.Executable, [typeof(HeapArrayAllocationExpressionSyntax)],
				"ScalarHirBuilder.BindHeapDeclaration", "HirHeapDeclaration array slice allocation",
				"MirLowerer heap array lowering", "MirLowerer.LowerHeapArray", Verifier + " count conversion and backing owner",
				"Memory/BoundHeapLoops.cvl", Unknown),
			Row(SyntaxKind.IndexExpression, HirSourceKindRole.Executable, [typeof(IndexExpressionSyntax)],
				"ScalarHirBuilder.BindValue / BindPlace", "HirIndexPlace, HirSliceIndexPlace or HirRawIndexPlace",
				"MirLowerer index lowering", "MirLowerer.LowerIndex", Verifier + " index conversion and bounds extent",
				"Collections/BoundSlicePlaces.cvl", Scope),
			Row(SyntaxKind.ArrayInitializationExpression, HirSourceKindRole.Executable, [typeof(ArrayInitializationExpressionSyntax)],
				"ScalarHirBuilder.BindArrayInitializer", "HirArrayValue with ordered element operands",
				"MirLowerer array lowering", "MirLowerer.LowerArray", Verifier + " element count and logical slots",
				"Collections/ArrayInit.cvl", Unknown),
			Row(SyntaxKind.ArrayReplicationExpression, HirSourceKindRole.Executable, [typeof(ArrayReplicationExpressionSyntax)],
				"ScalarHirBuilder.BindArrayReplication", "HirArrayReplication seed and count",
				"MirLowerer replication lowering", "MirLowerer.LowerArrayReplication", Verifier + " element type, count and origin",
				"Collections/ArrayReplication.cvl", Unknown),
			Row(SyntaxKind.ParenthesizedStructInitializerExpression, HirSourceKindRole.Executable, [typeof(ParenthesizedStructInitializerExpressionSyntax)],
				"ScalarHirBuilder.BindAggregate / BindTaggedInitializer / BindRawUnionInitializer", "shared aggregate or tagged formation operation",
				"MirLowerer aggregate lowering", "MirLowerer.LowerAggregate", Verifier + " logical field and variant ordinals",
				"NamedFieldSeparators/BoundContextualInitializers.cvl", Unknown),
			Row(SyntaxKind.InterpolatedStringExpression, HirSourceKindRole.Executable, [typeof(InterpolatedStringExpressionSyntax)],
				"ExecutableSourceProjection syntax-only interpolation normalization, then ScalarHirBuilder formatting binding",
				"HirConsoleFormat, HirFormatterWrite or ordered selected formatting calls",
				"MirLowerer formatting lowering", "MirLowerer.LowerFormatting", Verifier + " formatting plan and segment origin",
				"FormattingContracts/BoundConsoleInterpolation.cvl", FormattingGap),
			Row(SyntaxKind.TernaryExpression, HirSourceKindRole.Executable, [typeof(TernaryExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirConditional with typed arms", "MirLowerer conditional lowering",
				"MirLowerer.LowerConditional", Verifier + " arm types and result category", "Flow/TernaryString.cvl", Unknown),
			Row(SyntaxKind.CoalesceExpression, HirSourceKindRole.Executable, [typeof(CoalesceExpressionSyntax)],
				"ScalarHirBuilder.BindCoalesce", "HirCoalesce with selected absence source and lazy fallback",
				"MirLowerer coalesce lowering", "MirLowerer.LowerCoalesce", Verifier + " option type and fallback mode",
				"Coalesce/BoundFallback/BoundFallback.cvl", Unknown),
			Row(SyntaxKind.OptionalChainExpression, HirSourceKindRole.Executable, [typeof(OptionalChainExpressionSyntax)],
				"ScalarHirBuilder.BindOptionalChain", "HirOptionalChain with selected member, arguments and lift",
				"MirLowerer optional chain lowering", "MirLowerer.LowerOptionalChain", Verifier + " option payload and member plan",
				"OptionalChaining/BoundChain/BoundChain.cvl", Unknown),
			Row(SyntaxKind.UsingDirective, HirSourceKindRole.Declaration, [typeof(UsingDirectiveSyntax)],
				"Declaration import resolution", "resolved namespace import, alias and visibility environment",
				"BindingContext imports and lookup", "no runtime lowering", "HirVerifier metadata and declaration environment",
				"Namespaces/CanonicalNamespaceBody.cvl", Recovery),
			Row(SyntaxKind.ExposeUsingDirective, HirSourceKindRole.Alias, [],
				"UsingDirectiveSyntax.IsExposed represents exposed using; no concrete class emits this legacy kind",
				"resolved namespace export environment", "BindingContext declaration lookup", "no runtime lowering",
				"HirVerifier metadata and declaration environment", "Namespaces/CanonicalNamespaceBody.cvl", Recovery),
			Row(SyntaxKind.NamespaceDeclaration, HirSourceKindRole.Declaration, [typeof(NamespaceDeclarationSyntax)],
				"Declaration namespace binding", "namespace identity and declaration environment",
				"BindingContext declaration lookup", "no runtime lowering", "HirVerifier metadata and declaration environment",
				"Namespaces/CanonicalNamespaceBody.cvl", Recovery),
			Row(SyntaxKind.UnsafeBlockStatement, HirSourceKindRole.Executable, [typeof(UnsafeBlockStatementSyntax)],
				"ScalarHirBuilder.BindStatement", "HirBlock with IsUnsafe and checked unsafe safety context",
				"MirLowerer block lowering", "MirLowerer.LowerBlock", Verifier + " safety context and block target",
				"Delegates/BoundNativeDelegate.cvl", Unknown),
			Row(SyntaxKind.UnionDeclaration, HirSourceKindRole.Declaration, [typeof(UnionDeclarationSyntax)],
				"Declaration union identity binding", "nominal union variants and storage shape",
				"BindingContext types and HirStorageShape", "storage shape lowering", Verifier + " union shape references",
				"Unions/BoundUnionDispatch.cvl", Recovery),
			Row(SyntaxKind.UnionField, HirSourceKindRole.Declaration, [typeof(UnionFieldSyntax)],
				"Declaration union field binding", "logical variant ordinal and payload type",
				"BindingContext types and HirStorageShape", "storage shape lowering", Verifier + " union payload ordinals",
				"Unions/BoundUnionDispatch.cvl", Recovery),
			Row(SyntaxKind.EnumDeclaration, HirSourceKindRole.Declaration, [typeof(EnumDeclarationSyntax)],
				"Declaration enum identity binding", "nominal enum storage and flags shape",
				"BindingContext types and HirStorageShape", "storage shape lowering", Verifier + " enum shape references",
				"Enums/BoundUnaryAndCompound.cvl", Recovery),
			Row(SyntaxKind.EnumVariant, HirSourceKindRole.Declaration, [typeof(EnumVariantDeclarationSyntax)],
				"Declaration enum variant binding", "ordered variant ordinal and value",
				"BindingContext types and HirStorageShape", "constant enum lowering", Verifier + " enum value ordinal",
				"Enums/BoundUnaryAndCompound.cvl", Recovery),
			Row(SyntaxKind.VoidLiteralExpression, HirSourceKindRole.Auxiliary, [typeof(VoidLiteralExpressionSyntax)],
				"ScalarHirBuilder void return and no-value context", "explicit no-value result without storage",
				"MirLowerer return and discard lowering", "MirLowerer no-value lowering", Verifier + " result category and void targets",
				"Typeof/BoundTypeof.cvl", Unknown),
			Row(SyntaxKind.SwitchStatement, HirSourceKindRole.Executable, [typeof(SwitchStatementSyntax)],
				"ScalarHirBuilder.BindSwitch", "HirSwitch with ordered variant arms and exit target",
				"MirLowerer switch lowering", "MirLowerer.LowerSwitch", Verifier + " switch arms, bindings and lexical scope",
				"Unions/BoundUnionDispatch.cvl", Unknown),
			Row(SyntaxKind.SwitchCase, HirSourceKindRole.Auxiliary, [typeof(SwitchCaseSyntax)],
				"ScalarHirBuilder.BindSwitch", "HirSwitchArm bound variant ordinal, binding and region",
				"MirLowerer switch arm lowering", "MirLowerer.LowerSwitch", Verifier + " switch arm coverage and bindings",
				"Unions/BoundUnionDispatch.cvl", Unknown),
			Row(SyntaxKind.InterfaceDeclaration, HirSourceKindRole.Declaration, [typeof(InterfaceDeclarationSyntax)],
				"Declaration interface constraint registration", "nominal interface requirement identity",
				"BindingContext constraint metadata", "no runtime lowering", Verifier + " metadata",
				"Interfaces/ConstraintEvidence.cvl", Recovery),
			Row(SyntaxKind.InterfaceMember, HirSourceKindRole.Declaration, [typeof(InterfaceMethodDeclarationSyntax)],
				"Declaration interface member registration", "nominal requirement signature",
				"BindingContext constraint witness queries", "selected call lowering via HirCall", Verifier + " selected constraint evidence",
				"Interfaces/ConstraintEvidence.cvl", Recovery),
			Row(SyntaxKind.ProtocolDeclaration, HirSourceKindRole.Declaration, [typeof(ProtocolDeclarationSyntax)],
				"Declaration protocol registration", "nominal protocol requirement environment",
				"BindingContext constraint metadata", "no standalone runtime lowering", Verifier + " metadata",
				"Generics/BoundConstraintWitness.cvl", Recovery),
			Row(SyntaxKind.ProtocolMember, HirSourceKindRole.Declaration, [typeof(ProtocolMethodDeclarationSyntax)],
				"Declaration protocol member registration", "nominal requirement or default implementation",
				"BindingContext constraint witness and generated default queries", "selected call lowering via HirCall", Verifier + " selected constraint evidence",
				"Generics/BoundConstraintWitness.cvl", Recovery),
			Row(SyntaxKind.DefaultExpression, HirSourceKindRole.Executable, [typeof(DefaultExpressionSyntax)],
				"ScalarHirBuilder.BindDefault", "HirFormDefault or HirDefault with selected formation plan",
				"MirLowerer default lowering", "MirLowerer.LowerDefault", Verifier + " defaultability and target type",
				"ContextualDefault/BoundDefaultFormation.cvl", Unknown),
			Row(SyntaxKind.IsPatternExpression, HirSourceKindRole.Executable, [typeof(IsPatternExpressionSyntax)],
				"ScalarHirBuilder.BindVariantTest / BindPatternBranch", "HirVariantTest with selected variant ordinal and binding",
				"MirLowerer pattern lowering", "MirLowerer.LowerPatternTest", Verifier + " variant ordinal and pattern binding",
				"NPO/NpoIsPattern.cvl", Unknown),
			Row(SyntaxKind.TypeAliasDeclaration, HirSourceKindRole.Declaration, [typeof(TypeAliasDeclarationSyntax)],
				"Declaration alias resolution", "resolved alias target type identity",
				"BindingContext type lookup", "no runtime lowering", Verifier + " metadata and aliases",
				"TypeAliases/TypeAliasBasic.cvl", Recovery),
			Row(SyntaxKind.DeferStatement, HirSourceKindRole.Executable, [typeof(DeferStatementSyntax)],
				"ScalarHirBuilder.PrepareDeferActions / BindDefer", "HirDefer registration with bound action region and scope",
				"MirLowerer defer cleanup lowering", "MirLowerer.LowerDefer", Verifier + " defer scope, action and captures",
				"Defer/BoundDeferRegistration.cvl", Unknown),
			Row(SyntaxKind.BreakStatement, HirSourceKindRole.Executable, [typeof(BreakStatementSyntax)],
				"ScalarHirBuilder.BindJump", "HirJump to bound loop, switch or label region",
				"MirLowerer jump lowering", "MirLowerer.LowerJump", Verifier + " jump target scope and cleanup",
				"LabeledLoops/LabeledBreak.cvl", Scope),
			Row(SyntaxKind.ContinueStatement, HirSourceKindRole.Executable, [typeof(ContinueStatementSyntax)],
				"ScalarHirBuilder.BindJump", "HirJump to bound loop continuation region",
				"MirLowerer jump lowering", "MirLowerer.LowerJump", Verifier + " jump target scope and cleanup",
				"LabeledLoops/LabeledContinue.cvl", Scope),
			Row(SyntaxKind.LabeledBlockStatement, HirSourceKindRole.Executable, [typeof(LabeledBlockStatementSyntax)],
				"ScalarHirBuilder.BindStatement / BindTarget", "HirBlock control target region for a bound label",
				"MirLowerer labeled block lowering", "MirLowerer.LowerBlock", Verifier + " label target and lexical scope",
				"LabeledLoops/LabeledBreak.cvl", Scope),
			Row(SyntaxKind.TryStatement, HirSourceKindRole.Executable, [typeof(TryStatementSyntax)],
				"ScalarHirBuilder.BindTry / BindTryStep", "HirTry and HirTryStep with selected Result shape and catch regions",
				"MirLowerer try lowering", "MirLowerer.LowerTry", Verifier + " try steps, error alternatives and scopes",
				"TryCatch/BoundTryRegions.cvl", TryNested),
			Row(SyntaxKind.CatchClause, HirSourceKindRole.Auxiliary, [typeof(CatchClauseSyntax)],
				"ScalarHirBuilder.BindTry", "HirCatchRegion pattern, optional binding and body region",
				"MirLowerer catch lowering", "MirLowerer.LowerTry", Verifier + " catch pattern and binding scope",
				"TryCatch/BoundTryRegions.cvl", TryInvalid),
			Row(SyntaxKind.CatchExpression, HirSourceKindRole.Executable, [typeof(CatchExpressionSyntax)],
				"ScalarHirBuilder.BindCatchValue / BindCatchDiscard / BindCatchAssignment", "HirCatchValue, HirCatchDiscard or staged owning catch operation",
				"MirLowerer catch expression lowering", "MirLowerer.LowerCatch", Verifier + " selected Result shape and seam",
				"TryCatch/BoundCatchExpression.cvl", TryInvalid),
			Row(SyntaxKind.CatchLambdaExpression, HirSourceKindRole.Auxiliary, [typeof(CatchLambdaExpressionSyntax)],
				"ScalarHirBuilder.BindCatchValue / BindCatchHandlerLocal", "error binding local and Err-only catch region",
				"MirLowerer catch region lowering", "MirLowerer.LowerCatch", Verifier + " catch binding and region scope",
				"TryCatch/BoundCatchExpression.cvl", TryInvalid),
			Row(SyntaxKind.ExternBlock, HirSourceKindRole.Declaration, [typeof(ExternBlockSyntax)],
				"Declaration extern block binding", "native function and foreign storage declarations",
				"BindingContext imports and ABI plans", "no native body lowering", Verifier + " metadata and ABI references",
				"UnsafeCAbi/BoundNativeCalls.cvl", Recovery),
			Row(SyntaxKind.ExternBlockFunction, HirSourceKindRole.Declaration, [typeof(ExternBlockFunctionSyntax)],
				"Declaration extern function binding", "native callable signature and ABI identity",
				"BindingContext imports and HirCallSelection", "MirLowerer native call lowering", Verifier + " selected native signature",
				"UnsafeCAbi/BoundNativeCalls.cvl", Recovery),
			Row(SyntaxKind.ExposeExternBlock, HirSourceKindRole.Declaration, [typeof(ExposeExternBlockSyntax)],
				"ScalarHirBuilder.Build exported function / BindingContext.FinalizeSourceHir", "HirBody with HirNativeExport boundary and selected body",
				"BindingContext published exports and MirLowerer", "MirLowerer native export lowering", Verifier + " native export ABI and extent",
				"ExposeExtern/ExposeLinkage.cvl", Unknown),
			Row(SyntaxKind.AsmExpression, HirSourceKindRole.Executable, [typeof(AsmExpressionSyntax)],
				"ScalarHirBuilder.BindInlineAsm", "HirInlineAsm with ordered operands, constraints and unsafe authority",
				"MirLowerer inline asm lowering", "MirLowerer.LowerInlineAsm", Verifier + " asm operands, constraints and safety context",
				"Asm/BoundInlineAsm.cvl", Unknown),
			Row(SyntaxKind.AsmOperand, HirSourceKindRole.Auxiliary, [typeof(AsmOperandSyntax)],
				"ScalarHirBuilder.BindInlineAsm", "HirAsmOperand input, output local and constraint",
				"MirLowerer inline asm lowering", "MirLowerer.LowerInlineAsm", Verifier + " asm operand types and roles",
				"Asm/BoundInlineAsm.cvl", Unknown),
			Row(SyntaxKind.NameOfExpression, HirSourceKindRole.Executable, [typeof(NameofExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirString folded name constant",
				"MirLowerer constant lowering", "MirLowerer.LowerValue", Verifier + " typed constant",
				"CompileTimeOps/NameofLocal.cvl", Unknown),
			Row(SyntaxKind.TypeOfExpression, HirSourceKindRole.Executable, [typeof(TypeofExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirTypeDescriptor with selected subject and descriptor",
				"MirLowerer descriptor lowering", "MirLowerer.LowerValue", Verifier + " descriptor subject and type",
				"Typeof/BoundTypeof.cvl", Unknown),
			Row(SyntaxKind.SizeOfExpression, HirSourceKindRole.Executable, [typeof(SizeofExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirLayoutConstant from resolved layout query",
				"MirLowerer constant lowering", "MirLowerer.LowerValue", Verifier + " typed constant",
				"Memory/LayoutOperators.cvl", Unknown),
			Row(SyntaxKind.AlignOfExpression, HirSourceKindRole.Executable, [typeof(AlignofExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirLayoutConstant from resolved alignment query",
				"MirLowerer constant lowering", "MirLowerer.LowerValue", Verifier + " typed constant",
				"Memory/LayoutOperators.cvl", Unknown),
			Row(SyntaxKind.OffsetOfExpression, HirSourceKindRole.Executable, [typeof(OffsetofExpressionSyntax)],
				"ScalarHirBuilder.BindValue", "HirLayoutConstant from resolved field offset query",
				"MirLowerer constant lowering", "MirLowerer.LowerValue", Verifier + " typed constant",
				"Memory/LayoutOperators.cvl", Unknown),
			Row(SyntaxKind.DelegateDeclaration, HirSourceKindRole.Declaration, [typeof(DelegateDeclarationSyntax)],
				"Declaration delegate type binding", "nominal delegate type, signature and safety kind",
				"BindingContext delegate types and shapes", "selected call lowering via HirCall", Verifier + " delegate shape references",
				"Delegates/BoundDelegateCalls.cvl", Recovery),
			Row(SyntaxKind.DelegateBlockDeclaration, HirSourceKindRole.Declaration, [typeof(DelegateBlockDeclarationSyntax)],
				"Declaration native delegate block binding", "native delegate nominal signature and calling convention",
				"BindingContext delegate types and ABI plans", "MirLowerer indirect native call lowering", Verifier + " delegate shape and ABI",
				"Delegates/BoundNativeDelegate.cvl", Recovery),
			Row(SyntaxKind.LambdaExpression, HirSourceKindRole.Executable, [typeof(LambdaExpressionSyntax)],
				"ScalarHirBuilder.BindLambda / BuildLambdaBody", "HirLambda with selected nominal delegate, captures and nested HirBody",
				"MirLowerer closure lowering", "MirLowerer.LowerLambda", Verifier + " capture slots, captures and nested origin",
				"Delegates/BoundLambdaBodies.cvl", Unknown),
			Row(SyntaxKind.LambdaParameter, HirSourceKindRole.Auxiliary, [typeof(LambdaParameterSyntax)],
				"ScalarHirBuilder.BuildLambdaBody", "HirParameter and local binding in lambda scope",
				"MirLowerer lambda body lowering", "MirLowerer.LowerLambda", Verifier + " parameter table and lambda signature",
				"Delegates/BoundLambdaBodies.cvl", Unknown)
		];

		// <summary>
		// Creates one manifest row while expanding the concise syntax type list.
		// </summary>
		static HirSyntaxKindCoverage Row(SyntaxKind kind, HirSourceKindRole role, Type[] syntaxTypes,
			string producer, string operation, string consumer, string mirLowering, string verifierRule,
			string positiveFixture, string negativeTest)
		{
			return new HirSyntaxKindCoverage(kind, [.. syntaxTypes], role, producer, operation, consumer,
				mirLowering, verifierRule, positiveFixture, negativeTest);
		}
	}
}

/// <summary>
/// Identity of a compiler-generated body producer recorded in the ledger.
/// </summary>
internal enum HirGeneratedBodyKind
{
	/// <summary>
	/// Identifies a generated constructor body bound to a constructor owner.
	/// </summary>
	Constructor,

	/// <summary>
	/// Identifies a generated destructor body bound to a destructor owner.
	/// </summary>
	Destructor,

	/// <summary>
	/// Identifies a generated operator body selected by an operator declaration.
	/// </summary>
	Operator,

	/// <summary>
	/// Identifies a generated closure implementation body for a lambda expression.
	/// </summary>
	Lambda,

	/// <summary>
	/// Identifies a generated adapter forwarding to a bound method or free function.
	/// </summary>
	ForwardingThunk,

	/// <summary>
	/// Identifies a generated static initializer forwarding body.
	/// </summary>
	StaticForwardingThunk,

	/// <summary>
	/// Identifies a generated global storage initializer body.
	/// </summary>
	GlobalInitializer,

	/// <summary>
	/// Identifies a generated body exported through the native callable boundary.
	/// </summary>
	NativeExport,

	/// <summary>
	/// Identifies a generated specialized body for a generic declaration instance.
	/// </summary>
	GeneratedSpecialization,

	/// <summary>
	/// Identifies cleanup regions composed for deferred or discarded resources.
	/// </summary>
	Cleanup
}

/// <summary>
/// Coverage row for one compiler-generated body family. Fixture and negative
/// evidence must stay explicit even when no one-to-one source syntax node
/// owns the generated operation.
/// </summary>
internal sealed record HirGeneratedBodyCoverage(
	HirGeneratedBodyKind Kind,
	string Producer,
	string Operation,
	string Consumer,
	string MirLowering,
	string VerifierRule,
	string PositiveFixture,
	string NegativeTest,
	HirGeneratedPurpose? Purpose,
	HirGeneratedRole? Role);

/// <summary>
/// Ledger of compiler-generated executable bodies verified by the same HIR
/// boundary as source bodies.
/// </summary>
internal static class HirGeneratedBodyLedger
{
	/// <summary>
	/// Lists every compiler-generated body family with its producer, verifier and test evidence.
	/// </summary>
	internal static readonly ImmutableArray<HirGeneratedBodyCoverage> Entries =
	[
		new(HirGeneratedBodyKind.Constructor, "ScalarHirBuilder.Build constructor / BindingContext.PublishValidatedConstructorHir",
			"generated HirBody with ConstructorOwner", "BindingContext and MirLowerer", "MirLowerer constructor lowering",
			"HirVerifier constructor owner and delegation", "Objects/BoundConstructorCalls.cvl",
			"BoundBodyTests.CyclicConstructorDelegationDoesNotPublishBodies", HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody),
		new(HirGeneratedBodyKind.Destructor, "BindingContext.PublishValidatedDestructorHir",
			"generated HirBody with DestructorOwner", "BindingContext and MirLowerer", "MirLowerer destructor lowering",
			"HirVerifier destructor owner and lifecycle shape", "Generics/BoundGeneratedDestructor.cvl",
			"BoundBodyTests.VerifierRejectsUnknownExecutableOperation", HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody),
		new(HirGeneratedBodyKind.Operator, "BindingContext.PublishOperatorHir",
			"generated operator body selected through associated declaration", "BindingContext and MirLowerer", "MirLowerer operator lowering",
			"HirVerifier generated operator origin and operator signature", "BinaryBinding/Operators/BoundOperatorBody.cvl",
			"BoundBodyTests.VerifierRejectsUnknownExecutableOperation", HirGeneratedPurpose.OperatorBody, HirGeneratedRole.OperatorBody),
		new(HirGeneratedBodyKind.Lambda, "ScalarHirBuilder.BuildLambdaBody",
			"HirLambda implementation with CaptureSlots and LambdaOrigin", "MirLowerer lambda lowering", "MirLowerer.LowerLambda",
			"HirVerifier capture slots, captures and generated lambda origin", "Delegates/BoundLambdaBodies.cvl",
			"BoundBodyTests.VerifierRejectsUnknownExecutableOperation", HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody),
		new(HirGeneratedBodyKind.ForwardingThunk, "ScalarHirBuilder.BuildForwardingThunk",
			"HirForwardingThunk body for a selected free function or bound method", "MirLowerer call lowering",
			"MirLowerer.LowerForwardingThunk", "HirVerifier forwarding thunk signature and generated origin",
			"Delegates/BoundDelegateCalls.cvl", "BoundBodyTests.VerifierRejectsForeignOperandAndIncorrectDefaultOrigin",
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter),
		new(HirGeneratedBodyKind.StaticForwardingThunk, "ScalarHirBuilder.BuildStaticForwardingThunk / BindingContext.PublishGlobalInitializer",
			"static function initializer forwarding body", "BindingContext global storage and MirLowerer",
			"MirLowerer global initializer lowering", "HirVerifier generated global initializer and forwarding body",
			"Objects/BoundGlobalPlaces.cvl", "BoundBodyTests.VerifierRejectsForeignOperandAndIncorrectDefaultOrigin",
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter),
		new(HirGeneratedBodyKind.GlobalInitializer, "BindingContext.PublishGlobalInitializer",
			"HirGlobalInitializer formation or relocation", "BindingContext global storage and MirLowerer",
			"MirLowerer global initializer lowering", "HirVerifier global initializer origin and storage",
			"Objects/BoundGlobalPlaces.cvl", "BoundBodyTests.VerifierRejectsUnknownExecutableOperation",
			HirGeneratedPurpose.GlobalInitializer, HirGeneratedRole.StaticInitializer),
		new(HirGeneratedBodyKind.NativeExport, "ScalarHirBuilder.Build exported function / BindingContext.FinalizeSourceHir",
			"HirBody with HirNativeExport boundary", "BindingContext exports and MirLowerer",
			"MirLowerer native export lowering", "HirVerifier native export ABI and body extent",
			"ExposeExtern/ExposeLinkage.cvl", "BoundBodyTests.VerifierRejectsUnknownExecutableOperation",
			null, null),
		new(HirGeneratedBodyKind.GeneratedSpecialization, "BindingContext.PublishHirBody generated declaration path",
			"HirBody with specialization identity and instantiated origin", "PreparedFunctionBody and MirLowerer",
			"MirLowerer generated specialization lowering", "HirVerifier specialization identity and generated origin",
			"Generics/GenericConstructor.cvl", "BoundBodyTests.VerifierRejectsUnknownExecutableOperation",
			HirGeneratedPurpose.GeneratedBody, HirGeneratedRole.GeneratedBody),
		new(HirGeneratedBodyKind.Cleanup, "ScalarHirBuilder.BindDiscard / BindDefer / BindTryStep",
			"HirDiscard, HirDefer and cleanup regions", "MirLowerer cleanup lowering", "MirLowerer cleanup lowering",
			"HirVerifier cleanup region and scope obligations", "DefaultFunctionParameters/DiscardedBoundCall.cvl",
			"BoundTryTests.NestedTryRegionsKeepCatchBindingsAndFinallySeparate", null, null)
	];
}

/// <summary>
/// Ownership classification of one legacy resolved semantic map.
/// </summary>
internal enum HirResolvedMapDisposition
{
	/// <summary>
	/// Marks a resolved map represented as a derived HIR view rather than mutable authority.
	/// </summary>
	HirDerivedView,

	/// <summary>
	/// Marks a resolved map retired behind explicit verified-mirror facts.
	/// </summary>
	RetirementGate
}

/// <summary>
/// Ledger row for one former BindingContext resolved map. Each former mutable
/// map is retired as syntax-keyed authority and represented by frozen
/// BoundFactStore facts plus a typed HIR/MIR replacement.
/// </summary>
internal sealed record HirResolvedMapLedgerEntry(
	string Name,
	HirResolvedMapDisposition Disposition,
	string HirReplacement,
	string Owner);

/// <summary>
/// Explicit retirement classification for every former mutable resolved map
/// that was exposed by the binding context. Binding publishes read-only facts
/// through BoundFactStore and freezes that snapshot before lowering; these rows
/// record their typed HIR replacement and verified MIR decision boundary. This
/// is a retirement ledger, not a parallel authority.
/// </summary>
internal static class HirResolvedMapLedger
{
	/// <summary>
	/// Names the successor boundary recorded for every retired resolved map.
	/// </summary>
	private const string Gate = "BoundFactStore frozen snapshot and verified MIR facts";

	/// <summary>
	/// Former resolved maps whose values carry ownership, transfer, liveness or
	/// cleanup decisions. Every one is retired from mutable BindingContext
	/// exposure and recorded behind an explicit retirement gate; the frozen
	/// BoundFactStore snapshot is never authoritative for verified MIR emission.
	/// </summary>
	internal static readonly ImmutableHashSet<string> OwnershipMapNames =
	[
		"ResolvedIsLiveQueries",
		"ResolvedCapturedIndexLoans",
		"ResolvedDynamicMoves",
		"ResolvedOwnedInitializers",
		"ResolvedAssignments",
		"ResolvedReferenceRebinds",
		"ResolvedDeclarationMoves",
		"ResolvedWholeOwnerMoves",
		"ResolvedConditionalArrayResults",
		"ResolvedOwnedProjectionMoves"
	];

	/// <summary>
	/// Lists every former resolved map together with its typed replacement and gate owner.
	/// </summary>
	internal static readonly ImmutableArray<HirResolvedMapLedgerEntry> Entries =
	[
		Entry("ResolvedCalls", "HirCall and HirCallSelection", Gate),
		Entry("ResolvedIsLiveQueries", "HirIsLive", Gate),
		Entry("ResolvedCapturedIndexLoans", "HirBorrow", Gate),
		Entry("ResolvedDynamicMoves", "HirOwnedMove", Gate),
		Entry("ResolvedFormattingOperations", "HirConsoleFormat and HirFormatterWrite", Gate),
		Entry("ResolvedFormatterInterpolations", "HirFormatterWrite and HirFormatterValue", Gate),
		Entry("ResolvedStringInterpolations", "HirStringInterpolation", Gate),
		Entry("ResolvedFormatterReceivers", "HirFormatterWrite", Gate),
		Entry("ResolvedBinaryExpressions", "HirBinary and HirUserBinary", Gate),
		Entry("ResolvedValueConversions", "HirValue conversion operations", Gate),
		Entry("ResolvedScalarUnaryExpressions", "HirUnary", Gate),
		Entry("ResolvedUserUnaryExpressions", "HirUserUnary", Gate),
		Entry("ResolvedEnumUnaryExpressions", "HirEnumUnary", Gate),
		Entry("ResolvedRawUnaryExpressions", "HirRawAddress, HirRawCast and raw pointer operations", Gate),
		Entry("ResolvedInlineAsm", "HirInlineAsm", Gate),
		Entry("ResolvedReceiverFields", "HirFieldPlace and HirUnionPayloadPlace", Gate),
		Entry("ResolvedGlobalPlaces", "HirGlobalPlace", Gate),
		Entry("ResolvedFieldPlaces", "HirFieldPlace", Gate),
		Entry("ResolvedUnionPlaces", "HirUnionPayloadPlace", Gate),
		Entry("ResolvedRawUnionPlaces", "HirRawUnionFieldPlace", Gate),
		Entry("ResolvedArrayPlaces", "HirIndexPlace", Gate),
		Entry("ResolvedSlicePlaces", "HirSliceIndexPlace", Gate),
		Entry("ResolvedRawPointerPlaces", "HirRawIndexPlace", Gate),
		Entry("ResolvedSliceLengths", "HirStringLength and HirSliceLength", Gate),
		Entry("ResolvedStringCalls", "HirStringClone, HirStringAsCString, HirStringAsUtf8Pointer and HirStringTryAsCString", Gate),
		Entry("ResolvedStringViews", "HirStringByteView", Gate),
		Entry("ResolvedStringCharIndexes", "HirStringScalarAt", Gate),
		Entry("ResolvedTaggedInitializers", "HirUnionValue, HirOptionValue and HirResultValue", Gate),
		Entry("ResolvedRawUnionInitializers", "HirRawUnionValue", Gate),
		Entry("ResolvedStructInitializers", "HirStructValue", Gate),
		Entry("ResolvedOwnedInitializers", "HirStructValue and HirOwnedReplace", Gate),
		Entry("ResolvedEnumVariants", "HirEnumValue", Gate),
		Entry("ResolvedEnumVariantIdentifiers", "HirEnumValue", Gate),
		Entry("ResolvedEnumMetadata", "HirInteger, HirSliceFromArray and HirSliceLength", Gate),
		Entry("ResolvedSwitchSubjects", "HirSwitch subject", Gate),
		Entry("ResolvedSwitchCases", "HirSwitchArm", Gate),
		Entry("ResolvedVariantTests", "HirVariantTest", Gate),
		Entry("ResolvedAssignments", "HirAssignment, HirOwnedReplace, HirOwnedExternalStore and HirUnionStore", Gate),
		Entry("ResolvedReferenceRebinds", "HirAssignment reference rebind", Gate),
		Entry("ResolvedDeclarationMoves", "HirDeclaration and HirOwnedMove", Gate),
		Entry("ResolvedWholeOwnerMoves", "HirOwnedMove", Gate),
		Entry("ResolvedConditionalArrayResults", "HirConditional", Gate),
		Entry("ResolvedOwnedProjectionMoves", "HirOwnedMove", Gate),
		Entry("ResolvedCoalesceExpressions", "HirCoalesce", Gate),
		Entry("ResolvedTargetTypedOptionNone", "HirOptionValue", Gate),
		Entry("ResolvedOptionalChains", "HirOptionalChain", Gate),
		Entry("ResolvedLayoutConstants", "HirLayoutConstant", Gate),
		Entry("ResolvedNameofValues", "HirString", Gate),
		Entry("ResolvedTypeofConstants", "HirTypeDescriptor", Gate),
		Entry("ResolvedLambdas", "HirLambda and BuildLambdaBody", Gate),
		Entry("ResolvedDelegateCalls", "HirCallSelection delegate call", Gate),
		Entry("ResolvedDelegateTargets", "HirCallSelection indirect target", Gate),
		Entry("ResolvedFunctionConversions", "HirFunctionDelegate and HirBoundMethodDelegate", Gate),
		Entry("ResolvedNativeFunctionAddresses", "HirNativeFunctionAddress", Gate),
		Entry("ResolvedDefaultPlans", "HirFormDefault", Gate),
		Entry("ResolvedForeachPlans", "HirForeach", Gate)
	];

	/// <summary>
	/// Creates a retirement-gate ledger row for one former resolved map.
	/// </summary>
	private static HirResolvedMapLedgerEntry Entry(string name, string replacement, string owner)
	{
		return new HirResolvedMapLedgerEntry(name, HirResolvedMapDisposition.RetirementGate, replacement, owner);
	}

	/// <summary>
	/// Reports whether an ownership-classified map has an explicit retirement
	/// gate, replacement and owner instead of remaining a silent authority.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the row names an ownership map behind the retirement gate
	/// with both replacement and owner; otherwise <see langword="false"/>.
	/// </returns>
	internal static bool IsOwnershipMapRetirementGated(HirResolvedMapLedgerEntry entry)
	{
		if (!OwnershipMapNames.Contains(entry.Name))
		{
			return false;
		}

		if (entry.Disposition != HirResolvedMapDisposition.RetirementGate)
		{
			return false;
		}

		if (string.IsNullOrWhiteSpace(entry.HirReplacement))
		{
			return false;
		}

		return !string.IsNullOrWhiteSpace(entry.Owner);
	}
}
