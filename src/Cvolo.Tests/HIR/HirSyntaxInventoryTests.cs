using Cvolo.Core.AST.Base;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Maintains the source-kind inventory required by canonical HIR. A partial
/// producer is not proof of exhaustive executable coverage or MIR lowering.
/// Keep the gaps explicit until the respective implementation and regression
/// evidence are available; declaration and auxiliary kinds are not body roots.
/// </summary>
public sealed class HirSyntaxInventoryTests
{
	private enum SyntaxCoverage
	{
		Declaration,
		Body,
		Auxiliary,
		Partial,
		Legacy,
		Deferred,
		Gap
	}

	private sealed record CoverageGroup(SyntaxCoverage Coverage, string Producer, SyntaxKind[] Kinds);

	[Fact]
	public void InventoryClassifiesEverySourceKindExactlyOnce()
	{
		CoverageGroup[] groups =
		[
			new(SyntaxCoverage.Declaration, "Declaration binding / semantic environment", [SyntaxKind.CompilationUnit, SyntaxKind.Attribute, SyntaxKind.Parameter, SyntaxKind.StructDeclaration, SyntaxKind.UnionDeclaration, SyntaxKind.UnionField, SyntaxKind.EnumDeclaration, SyntaxKind.EnumVariant, SyntaxKind.InterfaceDeclaration, SyntaxKind.InterfaceMember, SyntaxKind.ProtocolDeclaration, SyntaxKind.ProtocolMember, SyntaxKind.TypeAliasDeclaration, SyntaxKind.UsingDirective, SyntaxKind.ExposeUsingDirective, SyntaxKind.NamespaceDeclaration, SyntaxKind.ExternDeclaration, SyntaxKind.ExternBlock, SyntaxKind.ExternBlockFunction, SyntaxKind.DelegateDeclaration, SyntaxKind.DelegateBlockDeclaration]),
			new(SyntaxCoverage.Body, "ScalarHirBuilder.Build / PublishValidatedConstructorHir / generated publication", [SyntaxKind.FunctionDeclaration, SyntaxKind.ExtensionDeclaration, SyntaxKind.DestructorDeclaration, SyntaxKind.OperatorDeclaration, SyntaxKind.ConstructorDeclaration]),
			new(SyntaxCoverage.Partial, "PublishGlobalInitializer / HirGlobalStorage", [SyntaxKind.GlobalVariableDeclaration]),
			new(SyntaxCoverage.Partial, "Export source bodies retain selected declarations; native ABI wrapper has no demonstrated HIR body", [SyntaxKind.ExposeExternBlock]),
			new(SyntaxCoverage.Auxiliary, "BindLambda / BindInlineAsm / BindSwitch / BindTry", [SyntaxKind.LambdaParameter, SyntaxKind.AsmOperand, SyntaxKind.SwitchCase, SyntaxKind.CatchClause, SyntaxKind.CatchLambdaExpression]),
			new(SyntaxCoverage.Partial, "BindValue / HirInteger / HirFloating / HirBoolean / HirCharacter / HirString", [SyntaxKind.IntegerLiteralExpression, SyntaxKind.DoubleLiteralExpression, SyntaxKind.BooleanLiteralExpression, SyntaxKind.CharLiteralExpression, SyntaxKind.StringLiteralExpression]),
			new(SyntaxCoverage.Partial, "BindStatement / BindSelectedCallOperand / HirRawNull", [SyntaxKind.NullLiteralExpression]),
			new(SyntaxCoverage.Auxiliary, "BindTaggedInitializer / BindTry / void return", [SyntaxKind.VoidLiteralExpression]),
			new(SyntaxCoverage.Partial, "BindValue / BindPlace / HirLocalReference / HirGlobalPlace / HirFieldPlace / HirRawUnionFieldPlace", [SyntaxKind.IdentifierExpression, SyntaxKind.MemberAccessExpression]),
			new(SyntaxCoverage.Partial, "BindPlace / HirIndexPlace / HirSliceIndexPlace / HirRawIndexPlace", [SyntaxKind.IndexExpression]),
			new(SyntaxCoverage.Partial, "BindBorrow / HirBorrow", [SyntaxKind.BorrowExpression]),
			new(SyntaxCoverage.Partial, "BindUnary / BindBinary / BindAssignment / HirMutation / HirCompoundAssignment", [SyntaxKind.UnaryExpression, SyntaxKind.BinaryExpression]),
			new(SyntaxCoverage.Legacy, "Assignment uses BinaryExpression; no separate producer established", [SyntaxKind.VariableAssignment]),
			new(SyntaxCoverage.Partial, "BindDefault / HirFormDefault", [SyntaxKind.DefaultExpression]),
			new(SyntaxCoverage.Partial, "BindVariantTest / BindPatternBranch / HirVariantTest", [SyntaxKind.IsPatternExpression]),
			new(SyntaxCoverage.Partial, "BindValue / HirConditional", [SyntaxKind.TernaryExpression]),
			new(SyntaxCoverage.Partial, "BindCoalesce / HirCoalesce", [SyntaxKind.CoalesceExpression]),
			new(SyntaxCoverage.Partial, "BindOptionalChain / HirOptionalChain", [SyntaxKind.OptionalChainExpression]),
			new(SyntaxCoverage.Partial, "BindCatchValue / HirCatchValue", [SyntaxKind.CatchExpression]),
			new(SyntaxCoverage.Partial, "BindAggregate / BindTaggedInitializer / BindRawUnionInitializer", [SyntaxKind.StructInitializationExpression, SyntaxKind.ParenthesizedStructInitializerExpression]),
			new(SyntaxCoverage.Partial, "BindArrayInitializer / BindAggregate / HirArrayValue / HirArrayReplication", [SyntaxKind.ArrayInitializationExpression, SyntaxKind.ArrayReplicationExpression]),
			new(SyntaxCoverage.Partial, "BindHeapDeclaration / HirHeapDeclaration", [SyntaxKind.HeapAllocationExpression, SyntaxKind.HeapArrayAllocationExpression]),
			new(SyntaxCoverage.Partial, "BindCall / BindDelegateCall / HirCall", [SyntaxKind.CallExpression]),
			new(SyntaxCoverage.Partial, "BindLambda / BuildLambdaBody / HirLambda", [SyntaxKind.LambdaExpression]),
			new(SyntaxCoverage.Partial, "BindConsoleFormat / BindFormatterInterpolation / HirBlock streaming region; no general string-producing interpolation established in legacy emitter", [SyntaxKind.InterpolatedStringExpression]),
			new(SyntaxCoverage.Partial, "BindValue / HirString / HirLayoutConstant", [SyntaxKind.NameOfExpression, SyntaxKind.SizeOfExpression, SyntaxKind.AlignOfExpression, SyntaxKind.OffsetOfExpression]),
			new(SyntaxCoverage.Partial, "BindValue / HirTypeDescriptor / RequireTypeofConstant", [SyntaxKind.TypeOfExpression]),
			new(SyntaxCoverage.Partial, "BindInlineAsm / HirInlineAsm", [SyntaxKind.AsmExpression]),
			new(SyntaxCoverage.Partial, "BindStatement / HirDeclaration", [SyntaxKind.VariableDeclaration]),
			new(SyntaxCoverage.Partial, "BindRegion / HirBlock", [SyntaxKind.BlockStatement, SyntaxKind.UnsafeBlockStatement, SyntaxKind.LabeledBlockStatement]),
			new(SyntaxCoverage.Partial, "BindStatement / HirExpressionStatement / HirDiscard / HirReturn", [SyntaxKind.ExpressionStatement, SyntaxKind.ReturnStatement]),
			new(SyntaxCoverage.Partial, "BindStatement / HirIf / HirWhile / BindFor / HirFor", [SyntaxKind.IfStatement, SyntaxKind.WhileStatement, SyntaxKind.ForStatement]),
			new(SyntaxCoverage.Partial, "BindForeach / HirForeach; array, slice and structural iterator including finite resource cleanup and selected field projections; broader storage and returned-reference consumers remain gaps", [SyntaxKind.ForEachStatement]),
			new(SyntaxCoverage.Partial, "BindSwitch / HirSwitch", [SyntaxKind.SwitchStatement]),
			new(SyntaxCoverage.Partial, "BindTry / HirTry / HirTryStep", [SyntaxKind.TryStatement]),
			new(SyntaxCoverage.Partial, "BindDefer / HirDefer", [SyntaxKind.DeferStatement]),
			new(SyntaxCoverage.Partial, "BindJump / HirJump", [SyntaxKind.BreakStatement, SyntaxKind.ContinueStatement]),
		];

		Assert.All(groups, group =>
		{
			Assert.False(string.IsNullOrWhiteSpace(group.Producer));
			Assert.NotEmpty(group.Kinds);
		});

		var actual = groups.SelectMany(group => group.Kinds).OrderBy(kind => kind).ToArray();
		Assert.Equal(Enum.GetValues<SyntaxKind>().OrderBy(kind => kind).ToArray(), actual);
	}
}
