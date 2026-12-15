using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class OwnershipMovePathsTests : CompilerTestBase
{
	private const string Category = "OwnershipMovePaths";

	/// <summary>
	/// Scalar mutation through an owner loan leaves the actual cleanup
	/// responsibilities intact and changes only the selected payload.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ScalarOwnerLoanStoresKeepCleanupObligations(string optimization)
	{
		const string name = "BoundScalarOwnerLoanStores";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("drop=2\ndrop=9\ndrop=8\ndrop=4", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A checked empty user destructor cannot consume children. The
	/// P02 epilogue destroys them in declaration order on scope exit,
	/// replacement and by-value transfer.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void EmptyDestructorDischargesRemainingChildrenOnce(string optimization)
	{
		const string name = "EmptyDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n2\n10\n3\n4\n11\n5\n6\n12\n7\n8\n13", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The verified nonempty destructor runs before its remaining child
	/// owners on both explicit return and fallthrough, including replacement.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NonEmptyDestructorDischargesChildrenOnEveryNormalExit(string optimization)
	{
		const string name = "NonEmptyDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n99\n1\n2\n20\n3\n4\n30\n99\n5\n6\n40\n99\n7\n8", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Closed helper calls can mutate scalar snapshots in a destructor
	/// without taking the remaining child owners. Both normal exits and
	/// replacement must still discharge every child exactly once.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ClosedDestructorCallsDischargeRemainingChildrenOnce(string optimization)
	{
		const string name = "ClosedDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("11\n99\n1\n2\n21\n3\n4\n31\n99\n5\n6\n41\n99\n7\n8", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A closed function delegate receives only scalar snapshots. Its
	/// selected callback and direct scalar-return helper leave the pending
	/// child owners to the normal epilogue on exit and replacement.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ClosedDestructorCallbacksDischargeRemainingChildrenOnce(string optimization)
	{
		const string name = "CallbackDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("12\n99\n1\n2\n22\n3\n4\n32\n99\n5\n6\n42\n99\n7\n8", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A whole-live receiver's array and tagged children are destroyed
	/// after the user body, in logical field order and reverse array order.
	/// The inactive tagged payload is never destroyed.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorContainerChildrenAreDestroyedOnce(string optimization)
	{
		const string name = "ContainerDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n99\n2\n1\n3\n20\n5\n4", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Array literals in explicit and contextual field slots are evaluated
	/// in written order and stored inline, including a tagged payload.
	/// Check the actual elements before destroying any owning containers.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void InlineArrayInitializersPreserveValuesAndEvaluationOrder(string optimization)
	{
		const string name = "InlineArrayFieldInitialization";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n102\n1\n2\n103\n104\n3\n4\n105\n106\n5\n6", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Nested custom destructors discharge every child exactly once even
	/// when the enclosing definition precedes its dependencies.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedDestructorChildrenAreDestroyedOnce(string optimization)
	{
		const string name = "NestedDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("100\n200\n1\n2\n3", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A closed receiver method can change a live child's scalar payload
	/// without acquiring or discharging the pending parent's ownership.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorChildReceiverCallsPreserveCleanup(string optimization)
	{
		const string name = "ReceiverDestructorChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n11\n2", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Replacement discharges the old child immediately; normal exit
	/// discharges only the currently installed children, including a
	/// branch that returns before the second replacement.
	/// </summary>
	[Theory]
	[InlineData("DestructorChildReplacement", "-O0", "10\n1\n2\n99\n11\n22\n20\n3\n11\n4")]
	[InlineData("DestructorChildReplacement", "-O3", "10\n1\n2\n99\n11\n22\n20\n3\n11\n4")]
	[InlineData("DestructorFactoryChildReplacement", "-O0", "10\n1\n11\n2\n99\n12\n22\n20\n3\n11\n4")]
	[InlineData("DestructorFactoryChildReplacement", "-O3", "10\n1\n11\n2\n99\n12\n22\n20\n3\n11\n4")]
	public void DestructorChildReplacementDropsOldAndInstalledOwnersOnce(string name, string optimization, string expected)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expected, output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Fresh local owners are destroyed before the remaining receiver
	/// children on both early return and fallthrough.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void IndependentDestructorLocalsDropBeforeReceiverChildren(string optimization)
	{
		const string name = "IndependentDestructorLocals";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n210\n99\n110\n1\n2\n20\n220\n120\n3\n4", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Explicit literal discard destroys each fresh temporary before
	/// the next expression, then the receiver children at normal exit.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void IndependentDestructorTemporariesDropAtExpressionBoundary(string optimization)
	{
		const string name = "IndependentDestructorTemporaries";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("5\n6\n10\n110\n210\n99\n1\n2\n20\n120\n3\n4", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Factory temporaries drop at the expression boundary; a bound
	/// result drops at scope exit before the remaining receiver children.
	/// </summary>
	[Theory]
	[InlineData("IndependentDestructorFactories", "-O0")]
	[InlineData("IndependentDestructorFactories", "-O3")]
	[InlineData("IndependentDestructorFactoryHelpers", "-O0")]
	[InlineData("IndependentDestructorFactoryHelpers", "-O3")]
	[InlineData("IndependentDestructorFactoryChains", "-O0")]
	[InlineData("IndependentDestructorFactoryChains", "-O3")]
	public void IndependentDestructorFactoryResultsPreserveCleanupOrder(string name, string optimization)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n110\n210\n99\n310\n1\n2\n20\n120\n320\n3\n4", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Constructor replacement stages both arguments in source order,
	/// destroys the selected old owner once, then initializes its storage.
	/// Fixed and dynamic array slots retain their final cleanup obligations.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConstructorReplacementStagesArgumentsBeforeOldCleanup(string optimization)
	{
		const string name = "ConstructorReplacementEvaluationOrder";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1001\n101\n103\n2001\n1006\n2006\n110\n102\n2010\n1014\n2014\n2011\n120\n101\n2020\n1023\n130\n102\n2030\n1034\n2034\n2023", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The argument reads the old referent, not the reference slot.
	/// Construction must not corrupt the loan or duplicate the owner's drop.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BorrowedConstructorReplacementUsesReferentStorage(string optimization)
	{
		const string name = "BorrowedConstructorReplacement";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2001\n1011\n2011\n2002\n1012\n2012\n2003", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The same compiled destructor has a normal child epilogue and a
	/// fatal path. Read the divisor at runtime so neither path is a
	/// compile-time constant. MIR tests independently check trap edges.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DestructorChildEpilogueRunsOnlyOnNormalExit(string optimization)
	{
		const string name = "DestructorTrapChildCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);

		var (normalCode, normalOutput) = ExecuteBinaryWithInput(name, Category, "1");
		Assert.Equal(0, normalCode);
		Assert.Equal("100\n11\n12\n99", normalOutput.Replace("\r\n", "\n").Trim());

		var (trapCode, trapOutput) = ExecuteBinaryWithInput(name, Category, "0");
		Assert.NotEqual(0, trapCode);
		Assert.DoesNotContain("11", trapOutput);
		Assert.DoesNotContain("12", trapOutput);
		Assert.DoesNotContain("99", trapOutput);
	}

	/// <summary>
	/// Each selected arm creates one owner, and its final boundary
	/// destroys it once without evaluating the other arm.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FreshConditionalOwnersExecuteSelectedArm(string optimization)
	{
		const string name = "BoundFreshConditionalOwner";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n1\n102\n2\n103\n3\n104\n4\n105\n9\n5\n106\n9\n6\n107\n7\n108\n8", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A selected move transfers one owner; the other remains available
	/// for lexical cleanup, and replacement guards the actual old owner.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalLocalMovesDestroyOnlyActualOwners(string optimization)
	{
		const string name = "BoundConditionalLocalMoves";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1\n1\n2\n3\n4\n5\n6\n4\n5\n6\n9\n7\n8\n9\n8\n7", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Neither possible source can be read unconditionally after the join.
	/// </summary>
	[Fact]
	public void ConditionalLocalMoveRejectsUnavailableSource()
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/ConditionalLocalMoveFail.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains(Cvolo.Core.Diagnostics.DiagnosticIds.UseOfMovedVariable, stderr);
	}

	/// <summary>
	/// The chosen producer transfers its actual holes through all four
	/// direct boundaries. Skipped producers neither run nor drop resources.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalArrayResultsPreserveActualSlots(string optimization)
	{
		const string name = "BoundConditionalArrayResults";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\nstate=0,1,1\n3\n2\n20\n5\nstate=1,0,1\n6\n4\n10\n1\nstate=0,1,1\n3\n2\n20\n5\n9\n8\n7\nstate=1,0,1\n6\n4\n10\n1\nstate=0,1,1\n3\n2", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Moving a partially available local array transfers only the chosen
	/// root and its live slots, leaving the other root for lexical cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConditionalArrayMovesPreserveActualSlots(string optimization)
	{
		const string name = "BoundConditionalArrayMoves";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n5\nstate=0,1,1\n3\n2\n6\n4\n1\n5\nstate=1,0,1\n6\n4\n3\n2", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Fresh Option and Result fallback paths transfer a selected owner
	/// without destroying its payload twice or evaluating a skipped call.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void FreshTaggedFallbackDestroysSelectedOwnerOnce(string optimization)
	{
		const string name = "BoundOwnedFallback";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n10\n20\n2\n10\n1\n10\n30\n3\n10\n1\n10\n20\n2\n40\n4\n40\n20\n2", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Unbound Err owners drop before recovery, and optional methods
	/// transfer their returned resource into the lifted Option exactly once.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwningLazyResultsPreserveCleanupOrder(string optimization)
	{
		const string name = "BoundOwningLazyResults";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n10\n7\n20\n2\n30\n3\n30\n8\n40\n4\n50\n5\n60", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Discard destroys the actual optional result before the next
	/// expression. Replacement constructs the new result before dropping
	/// the old active variant, including replacement with None.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OptionalOwnerConsumersPreserveCleanupOrder(string optimization)
	{
		const string name = "BoundOptionalOwnerConsumers";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("50\n5\n60\n60\n50\n5\n70\n70\n50\n1\n80\n5\n1\n80", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Error bindings and handler-local resources exist only on Err.
	/// Each handler evaluates its result before its lexical cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BoundCatchHandlersKeepLexicalCleanup(string optimization)
	{
		const string name = "BoundCatchHandlers";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n10\n20\n7\n1\n10\n20\n7\n1\n10\n20\n7\n40\n10\n30\n40\n40\n10\n30\n40",
			output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Recovery transfers the staged whole resource before destroying
	/// unrelated handler locals and the bound Err. The returned resource
	/// survives until its caller's lexical cleanup.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CatchRecoveryOwnerSurvivesHandlerCleanup(string optimization)
	{
		const string name = "BoundCatchOwnerRecovery";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n90\n40\n2\n30\n90\n1\n90\n40\n2\n30\n90\n1\n90\n40\n2\n50\n90\n1\n90\n40\n2\n50\n90"
			+ "\n60\n1\n90\n40\n2\n60\n30\n90\n60\n1\n90\n40\n2\n60\n50\n90\n60\n1\n90\n2\n70\n60\n80\n90"
			+ "\n60\n1\n90\n70\n71\n40\n2\n60\n80\n90"
			+ "\n72\n73\n1\n90\n71\n40\n2\n72\n73\n30\n90\n72\n73\n1\n90\n70\n71\n40\n2\n72\n73\n80\n90",
			output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The resource binding lives until the handler exits, after its local
	/// owners, on each selected catch seam. The Ok edge never creates it.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void BoundResourceCatchHandlersDestroyErrorOnce(string optimization)
	{
		const string name = "BoundResourceCatchHandlers";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("1\n10\n20\n2\n7\n1\n10\n20\n2\n7\n1\n10\n20\n2\n7\n90\n10\n20\n2\n90\n90\n10\n20\n2\n90"
			+ "\n30\n50\n1\n10\n20\n2\n30\n50\n7\n10\n20\n2\n30\n40\n50\n0",
			output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A discarded owning catch consumes the actual success before the
	/// next statement, or the unbound error before recovery.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void OwningCatchDiscardPreservesCleanupOrder(string optimization)
	{
		const string name = "BoundOwningCatchDiscard";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n1\n90\n10\n2\n20\n3\n90\n10\n1\n90\n10\n2\n20\n3\n90\n30\n4\n90\n30\n40\n90\n30\n4\n90\n30\n40\n90",
			output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The checked success temporary drops before subsequent work.
	/// Raw results survive until lexical cleanup; Err skips the rest
	/// of the try and preserves the registered defer/finally order.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedDiscardAndRawResultExecuteActualCleanup(string optimization)
	{
		const string name = "BoundCheckedOwnerDiscard";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n10\n10\n7\n20\n30\n7\n50\n10\n10\n10\n30\n7\n40\n50", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Success transfers one owner before replacement destroys the old
	/// value; failure keeps the destination and skips later try work.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedSuccessTransfersAndReplacesOwner(string optimization)
	{
		const string name = "BoundCheckedOwnerTransfer";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n20\n30\n7\n50\n10\n30\n40\n50\n10\n1\n20\n30\n50\n8\n10\n30\n40\n50\n1", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// An error is transferred through registered defer actions into the
	/// named catch owner. The active error payload drops once, before finally.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedErrorOwnerExecutesHandlerCleanup(string optimization)
	{
		const string name = "BoundCheckedErrorOwner";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n20\n30\n50\n10\n30\n40\n7\n50", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// An unbound checked error has no handler binding. Its active owner
	/// drops after the success-region defer and before the handler body.
	/// A bare handler can receive distinct nominal errors without copying
	/// a resource or evaluating the skipped checked step.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void CheckedUnboundErrorDropsBeforeHandler(string optimization)
	{
		const string name = "BoundUnboundErrorOwner";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n20\n30\n50\n10\n30\n7\n40\n50\n10\n30\n7\n40\n50\n10\n11\n30\n8\n40\n50\n10\n11\n20\n30\n50", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Each executed increment replaces or discards its actual owner.
	/// Continue reaches the increment; break skips it. The temporary
	/// from an unused call is destroyed before the next condition.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ForOwnerStepsPreserveFullExpressionCleanup(string optimization)
	{
		const string name = "BoundForOwnerSteps";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("101\n10\n102\n11\n200\n12\n10\n11\n200\n12\n200\n10\n101\n20\n102\n200\n20\n200\n200\n20\n101\n31\n102\n32\n200\n31\n32\n200\n200\n101\n41\n102\n42\n200\n41\n42\n200\n200",
			output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Normal, continue, break, return and nonlocal loop exits preserve
	/// the initializer until its actual scope ends, after iteration owners.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ForOwnerLifetimeFollowsExitedScopes(string optimization)
	{
		const string name = "BoundForOwnerLifetime";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("10\n200\n20\n21\n10\n200\n20\n21\n10\n200\n20\n10\n200\n20\n10\n40\n41\n30\n300\n40\n30\n300",
			output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Direct calls and returns transport actual array state with one stable
	/// internal ABI for fully-live and partial callers.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DirectArrayOwnershipTransport(string optimization)
	{
		const string name = "DirectArrayOwnershipTransport";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("drop=2\nstate=1,0,1\nstate=1,1,1\ndrop=6\ndrop=5\ndrop=4\ndrop=3\ndrop=1", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Concrete generic array transport preserves holes and destruction
	/// order for both full and partial callers without changing ABI.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void GenericArrayOwnershipTransport(string optimization)
	{
		const string name = "GenericArrayOwnershipTransport";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.True(runCode == 0, $"Generic array transport exited with {runCode} ({optimization}). Output:{Environment.NewLine}{output}");
		Assert.Equal("2\n4\n6\n5\n3\n1", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The returned array retains its actual live slots through lexical
	/// cleanup. The removed element is destroyed before the deferred action;
	/// the remaining element belongs to the caller.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void StagedArrayReturnExecutesCleanupOnce(string optimization)
	{
		const string name = "BoundStagedArrayReturn";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2\n9\n1", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Field state must reflect the actual branch and be initialized on
	/// each loop activation; replacement drops only the still-live value.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void NestedFieldCleanupUsesActualPath(string optimization)
	{
		const string name = "BoundPathLocalFieldCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("100\n1\n2\n3\n101\n11\n12\n13\n1\n100\n2\n3\n12\n101\n11\n13\n21\n200\n23\n22\n21\n200\n23\n22\n31\n32\n33\n32\n31\n300\n43\n41\n42\n43\n300\n41\n42", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Both optimization levels compare the original captured index, not
	/// the variable after its mutation. A conflict is abort-only.
	/// </summary>
	[Theory]
	[InlineData("CapturedIndexLoans", "-O0", false)]
	[InlineData("CapturedIndexLoans", "-O3", false)]
	[InlineData("CapturedIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedIndexConflictPanic", "-O3", true)]
	public void CapturedIndexLoansExecuteWithOriginalIndices(string name, string optimization, bool conflicts)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflicts)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
			Assert.DoesNotContain("drop=", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("drop=2\ndrop=1\nsum=3\ndrop=2\ndrop=1\nknown=3\ndrop=2\ndrop=1\nreadonly=2", output.Replace("\r\n", "\n").Trim());
		}
	}

	/// <summary>
	/// P04 checks the complete finite conflict set using original
	/// indices, while compatible readonly loans need no comparison.
	/// </summary>
	[Theory]
	[InlineData("CapturedIndexThreeLoans", "-O0", false)]
	[InlineData("CapturedIndexThreeLoans", "-O3", false)]
	[InlineData("CapturedIndexFirstConflictPanic", "-O0", true)]
	[InlineData("CapturedIndexFirstConflictPanic", "-O3", true)]
	[InlineData("CapturedIndexSecondConflictPanic", "-O0", true)]
	[InlineData("CapturedIndexSecondConflictPanic", "-O3", true)]
	public void CapturedIndexThreeLoansCheckAllConflicts(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
			Assert.DoesNotContain("drop=", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("drop=3\ndrop=2\ndrop=1\nsum=6\ndrop=3\ndrop=2\ndrop=1\nshared=5", output.Replace("\r\n", "\n").Trim());
		}
	}

	[Theory]
	[InlineData("CapturedIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedCopyIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedCopyStructIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedProjectedIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedZeroSizedIndexKnownConflictFail", "CVL4013")]
	[InlineData("CapturedIndexUnknownAliasFail", "CVL4001")]
	[InlineData("CapturedReadOnlyAliasKnownConflictFail", "CVL4013")]
	[InlineData("CapturedOwningZeroSizedOpaqueCallFail", "CVL4001")]
	[InlineData("CapturedOwningZeroSizedKnownConflictFail", "CVL4013")]
	public void CapturedIndexLoansRejectUnsupportedOverlap(string name, string diagnostic)
	{
		var (exitCode, _, stderr) = RunCompiler($"{Category}/{name}.cvl");
		Assert.NotEqual(0, exitCode);
		Assert.Contains(diagnostic, stderr);
	}

	/// <summary>
	/// Copy arrays compare captured indices and trap on overlap without owner flags.
	/// </summary>
	[Theory]
	[InlineData("CapturedCopyIndexLoans", "-O0", false)]
	[InlineData("CapturedCopyIndexLoans", "-O3", false)]
	[InlineData("CapturedCopyIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedCopyIndexConflictPanic", "-O3", true)]
	[InlineData("CapturedCopyStructIndexLoans", "-O0", false)]
	[InlineData("CapturedCopyStructIndexLoans", "-O3", false)]
	[InlineData("CapturedCopyStructIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedCopyStructIndexConflictPanic", "-O3", true)]
	public void CapturedCopyIndexLoansExecute(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("30\n30\n20", output.Replace("\r\n", "\n").Trim());
		}
	}

	/// <summary>
	/// The actual captured index and selected field suffix determine
	/// overlap independently of physical layout and optimization.
	/// </summary>
	[Theory]
	[InlineData("CapturedProjectedIndexLoans", "-O0", false)]
	[InlineData("CapturedProjectedIndexLoans", "-O3", false)]
	[InlineData("CapturedProjectedIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedProjectedIndexConflictPanic", "-O3", true)]
	public void CapturedProjectedIndexLoansExecute(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("30\n30\n20\n30\n30\n30", output.Replace("\r\n", "\n").Trim());
		}
	}

	/// <summary>
	/// Distinct zero-sized logical slots and fields may share an address.
	/// Only incompatible overlapping logical projections must trap.
	/// </summary>
	[Theory]
	[InlineData("CapturedZeroSizedIndexLoans", "-O0", false)]
	[InlineData("CapturedZeroSizedIndexLoans", "-O3", false)]
	[InlineData("CapturedZeroSizedIndexConflictPanic", "-O0", true)]
	[InlineData("CapturedZeroSizedIndexConflictPanic", "-O3", true)]
	public void CapturedZeroSizedIndexLoansExecute(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("size=0\ndynamic\nstatic\nsiblings", output.Replace("\r\n", "\n").Trim());
		}
	}

	/// <summary>
	/// Owning zero-sized array slots retain independent drop obligations
	/// across a verified non-retaining call. A conflict aborts before drops.
	/// </summary>
	[Theory]
	[InlineData("CapturedOwningZeroSizedLoans", "-O0", false)]
	[InlineData("CapturedOwningZeroSizedLoans", "-O3", false)]
	[InlineData("CapturedCallbackZeroSizedLoans", "-O0", false)]
	[InlineData("CapturedCallbackZeroSizedLoans", "-O3", false)]
	[InlineData("CapturedOwningZeroSizedConflictPanic", "-O0", true)]
	[InlineData("CapturedOwningZeroSizedConflictPanic", "-O3", true)]
	public void CapturedOwningZeroSizedLoansExecute(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
			Assert.DoesNotContain("drop-token", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("size=0\ndrop-token\ndrop-token\ndynamic\ndrop-token\ndrop-token\nstatic", output.Replace("\r\n", "\n").Trim());
		}
	}

	/// <summary>
	/// A copied readonly descriptor keeps the original loan alive after
	/// its written source name has no further uses.
	/// </summary>
	[Theory]
	[InlineData("CapturedReadOnlyAliasLoans", "-O0", false)]
	[InlineData("CapturedReadOnlyAliasLoans", "-O3", false)]
	[InlineData("CapturedReadOnlyAliasConflictPanic", "-O0", true)]
	[InlineData("CapturedReadOnlyAliasConflictPanic", "-O3", true)]
	public void CapturedReadOnlyAliasLoansExecute(string name, string optimization, bool conflict)
	{
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		if (conflict)
		{
			Assert.NotEqual(0, runCode);
			Assert.Contains("Conflicting indexed borrow.", output);
			Assert.DoesNotContain("after-loan", output);
		}
		else
		{
			Assert.Equal(0, runCode);
			Assert.Equal("30\n40\n30", output.Replace("\r\n", "\n").Trim());
		}
	}

	/// <summary>
	/// Zero-byte payloads still require logical liveness transport and
	/// one destructor per actual owner, independently of physical stride.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ZeroSizedArrayOwnersRetainIndependentAvailability(string optimization)
	{
		const string name = "ZeroSizedArrayState";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("size=0\ndrop\ndrop\nknown\ndrop\nq0=0 q1=1\ndrop\ntransfer\ndrop\nend", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// Returned owners are discharged before the next statement, including
	/// partially available array results.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void DiscardedCallOwners(string optimization)
	{
		const string name = "DiscardedCallOwners";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("drop=2\ndrop=3\ndrop=1\nafter-array\ndrop=4\nafter-value\ndrop=5\nafter-discard", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// The independent native trace distinguishes early return from a
	/// path that actually activates the later resource.
	/// </summary>
	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ExitStorageCleanupPreservesNativeTrace(string optimization)
	{
		const string name = "BoundExitStorageCleanup";
		var file = $"{Category}/{name}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary(name, Category);
		Assert.Equal(0, runCode);
		Assert.Equal("2\n1\n10\n3\n1\n20", output.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("LiveLocalReassignment")]
	[InlineData("LiveFieldReassignment")]
	[InlineData("PartialMoveField")]
	[InlineData("SiblingFieldMove")]
	[InlineData("DeclMoveField")]
	[InlineData("ConditionalMoveThenReplace")]
	[InlineData("ConditionalMoveTaken")]
	[InlineData("ConditionalInitThenReplace")]
	[InlineData("ConditionalInitTaken")]
	[InlineData("UnionVariantChange")]
	[InlineData("FixedArray_PartialInit_ScopeExit_DropsOnlyLive")]
	[InlineData("FixedArray_AllFixedElementsInitialized_ScopeExit_DropsEachOnce")]
	[InlineData("FixedArray_ConditionalFixedInit_DropsOnlyTakenElement")]
	[InlineData("FixedArray_FixedMove_ScopeExit_SkipsMovedElement")]
	[InlineData("DynamicIndex_AllLive_Replacement_DropsOldSelectedOnce")]
	[InlineData("DynamicIndex_AllLive_Replacement_FinalCleanupExactlyOnce")]
	[InlineData("DynamicIndex_InitializeUnavailable_Accept")]
	[InlineData("DynamicIndex_NonUniform_Accept")]
	[InlineData("DynamicIndex_ReplaceLive_DropsOldExactlyOnce")]
	[InlineData("DynamicIndex_MoveOut_MarksElementUnavailable")]
	[InlineData("DynamicIndex_ReinitializeMovedElement")]
	[InlineData("DynamicIndex_ScopeCleanup_DropsOnlyLive")]
	[InlineData("DynamicIndex_ConditionalInitialization")]
	[InlineData("DynamicIndex_NoDestructorOnNeverInitialized")]
	[InlineData("DynamicIndex_NoDestructorAfterMove")]
	[InlineData("DynamicIndex_RuntimeTrace")]
	[InlineData("DynamicIndex_RuntimeTraceSameIndex")]
	[InlineData("DynamicIndex_LoopGuard_Accept")]
	[InlineData("DynamicIndex_LoopInitialization_Accept")]
	[InlineData("DynamicIndex_OptionNoneVsUnavailable")]
	[InlineData("DynamicIndex_MoveToLocal_Guarded")]
	[InlineData("DynamicIndex_MoveInReturn_Guarded")]
	[InlineData("DynamicIndex_MoveToAssignment_Guarded")]
	[InlineData("DynamicIndex_NestedProof_Accept")]
	[InlineData("DynamicIndex_TrustedSdkMath_Accept")]
	[InlineData("DynamicIndex_AllIntegerIndexWidths")]
	[InlineData("DynamicIndex_NegativeAndOversizedIsLive")]
	[InlineData("DynamicIndex_ConstructorAssignment_KeepsFlag")]
	[InlineData("DynamicIndex_NestedOwningAggregate")]
	[InlineData("FixedArray_StaticIndexInitialization_DropsEachOnce")]
	[InlineData("DynamicIndex_ReadUniformLiveArrayWithoutGuard_Accept")]
	[InlineData("DynamicIndex_ReinitializeAfterMove_FreshGuard_Accept")]
	[InlineData("DynamicIndex_BorrowUniformLiveArray_Accept")]
	[InlineData("IsLive_UserDefinedMethod_Accept")]
	[InlineData("FixedArray_UniformLiveWholeArrayMove_Accept")]
	[InlineData("FixedArray_UniformLiveWholeArrayAssignment_Accept")]
	[InlineData("DynamicIndex_PartialWholeArrayTransfer")]
	[InlineData("FixedArray_PartialWholeArrayReplacement")]
	[InlineData("RefvarReplacement")]
	[InlineData("RefvarFieldReplacement")]
	[InlineData("RefvarRebind")]
	public void Ownership_Replacement_Cases_Compile(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);
	}

	[Theory]
	[InlineData("LiveLocalReassignment", "drop=1\nafter-reassign\ndrop=2")]
	[InlineData("LiveFieldReassignment", "drop=1\nafter-field-reassign\ndrop=3\ndrop=2")]
	[InlineData("PartialMoveField", "drop=1\nother=2\ndrop=2")]
	[InlineData("SiblingFieldMove", "drop=1\nafter\ndrop=2")]
	// D06/P02: the moved-to local x exits before the earlier pair owner.
	[InlineData("DeclMoveField", "x=1 other=2\ndrop=1\ndrop=2")]
	[InlineData("ConditionalMoveThenReplace", "drop=1\nend\ndrop=2")]
	[InlineData("ConditionalMoveTaken", "drop=1\nend\ndrop=2")]
	[InlineData("ConditionalInitThenReplace", "end\ndrop=1")]
	[InlineData("ConditionalInitTaken", "drop=1\nend\ndrop=2")]
	[InlineData("UnionVariantChange", "drop=1\nend")]
	[InlineData("FixedArray_PartialInit_ScopeExit_DropsOnlyLive", "end\ndrop=1")]
	[InlineData("FixedArray_AllFixedElementsInitialized_ScopeExit_DropsEachOnce", "end\ndrop=2\ndrop=1")]
	[InlineData("FixedArray_ConditionalFixedInit_DropsOnlyTakenElement", "end\ndrop=1")]
	[InlineData("FixedArray_FixedMove_ScopeExit_SkipsMovedElement", "drop=2\nend\ndrop=1")]
	[InlineData("DynamicIndex_AllLive_Replacement_DropsOldSelectedOnce", "drop=2\ndrop=9\ndrop=1")]
	[InlineData("DynamicIndex_AllLive_Replacement_FinalCleanupExactlyOnce", "drop=2\nend\ndrop=9\ndrop=1")]
	[InlineData("DynamicIndex_InitializeUnavailable_Accept", "drop=1")]
	[InlineData("DynamicIndex_NonUniform_Accept", "drop=2\ndrop=1")]
	[InlineData("DynamicIndex_ReplaceLive_DropsOldExactlyOnce", "drop=1\ndrop=9")]
	[InlineData("DynamicIndex_MoveOut_MarksElementUnavailable", "consume=7\ndrop=7")]
	[InlineData("DynamicIndex_ReinitializeMovedElement", "consume=7\ndrop=7\ndrop=8")]
	[InlineData("DynamicIndex_ScopeCleanup_DropsOnlyLive", "consume=1\ndrop=1\ndrop=2")]
	[InlineData("DynamicIndex_ConditionalInitialization", "drop=2")]
	[InlineData("DynamicIndex_NoDestructorOnNeverInitialized", "drop=5")]
	[InlineData("DynamicIndex_NoDestructorAfterMove", "consume=6\ndrop=6")]
	[InlineData("DynamicIndex_RuntimeTrace", "drop=10\nconsume=20\ndrop=20\nq0=0 q1=1 q3=1\noob=0\ndrop=40\ndrop=30")]
	[InlineData("DynamicIndex_RuntimeTraceSameIndex", "drop=10\nconsume=30\ndrop=30\nq=1\ndrop=40")]
	[InlineData("DynamicIndex_LoopGuard_Accept", "consume=7\ndrop=7")]
	[InlineData("DynamicIndex_LoopInitialization_Accept", "drop=11\ndrop=10")]
	[InlineData("DynamicIndex_OptionNoneVsUnavailable", "q0=1 q1=0")]
	[InlineData("DynamicIndex_MoveToLocal_Guarded", "q=0\nconsume=7\ndrop=7")]
	[InlineData("DynamicIndex_MoveInReturn_Guarded", "got=7\ndrop=7")]
	[InlineData("DynamicIndex_MoveToAssignment_Guarded", "drop=1\nq=0\nconsume=7\ndrop=7")]
	[InlineData("DynamicIndex_NestedProof_Accept", "inner\nconsume=7\ndrop=7")]
	[InlineData("DynamicIndex_TrustedSdkMath_Accept", "consume=7\ndrop=7")]
	[InlineData("DynamicIndex_AllIntegerIndexWidths", "b=1 s=1 u=1 l=1\ndrop=7")]
	[InlineData("DynamicIndex_NegativeAndOversizedIsLive", "neg=0 big=0")]
	[InlineData("DynamicIndex_ConstructorAssignment_KeepsFlag", "drop=7\nq=1\ndrop=9")]
	[InlineData("DynamicIndex_NestedOwningAggregate", "id=7\ndrop=7")]
	[InlineData("FixedArray_StaticIndexInitialization_DropsEachOnce", "end\ndrop=2\ndrop=1")]
	[InlineData("DynamicIndex_ReadUniformLiveArrayWithoutGuard_Accept", "id=2\nend\ndrop=2\ndrop=1")]
	[InlineData("DynamicIndex_ReinitializeAfterMove_FreshGuard_Accept", "drop=1\nid=3\nend\ndrop=2\ndrop=3")]
	[InlineData("DynamicIndex_BorrowUniformLiveArray_Accept", "id=2\nend\ndrop=2\ndrop=1")]
	[InlineData("IsLive_UserDefinedMethod_Accept", "global=1 param=1")]
	[InlineData("FixedArray_UniformLiveWholeArrayMove_Accept", "end\ndrop=2\ndrop=1")]
	[InlineData("FixedArray_UniformLiveWholeArrayAssignment_Accept", "drop=4\ndrop=3\nend\ndrop=2\ndrop=1")]
	[InlineData("DynamicIndex_PartialWholeArrayTransfer", "drop=1\ndrop=2\ndrop=3")]
	[InlineData("FixedArray_PartialWholeArrayReplacement", "drop=5\ndrop=4\ndrop=3\ndrop=1\ndrop=2")]
	[InlineData("BoundNestedOwnerReplacement", "drop=1\ndrop=2\ndrop=3\nroot\ndrop=4\ndrop=5\ndrop=6\ndrop=7\ndrop=8\nfield\ndrop=10\ndrop=11\ndrop=9")]
	[InlineData("BoundPartialStructInitialization", "drop=1\ndrop=3\ndrop=2\ndrop=3\ndrop=4\ndrop=6\ndrop=5\ndrop=7\ndrop=8\ndrop=10\ndrop=9\ndrop=11\ndrop=15\ndrop=12\ndrop=13\ndrop=14")]
	[InlineData("RefvarReplacement", "drop=1\nend\ndrop=2")]
	[InlineData("RefvarFieldReplacement", "drop=1\nend\ndrop=3\ndrop=2")]
	// D06/P02: rebinding a reference does not reorder the owning locals b and a.
	[InlineData("RefvarRebind", "drop=2\nend\ndrop=3\ndrop=1")]
	public void Ownership_Replacement_E2E_Output(string caseName, string expectedStdout)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expectedStdout, runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("LiveLocalReassignment")]
	[InlineData("LiveFieldReassignment")]
	[InlineData("PartialMoveField")]
	[InlineData("ConditionalMoveThenReplace")]
	[InlineData("ConditionalInitThenReplace")]
	[InlineData("UnionVariantChange")]
	[InlineData("FixedArray_PartialInit_ScopeExit_DropsOnlyLive")]
	[InlineData("FixedArray_AllFixedElementsInitialized_ScopeExit_DropsEachOnce")]
	[InlineData("DynamicIndex_AllLive_Replacement_FinalCleanupExactlyOnce")]
	[InlineData("DynamicIndex_InitializeUnavailable_Accept")]
	[InlineData("DynamicIndex_NonUniform_Accept")]
	[InlineData("DynamicIndex_ReplaceLive_DropsOldExactlyOnce")]
	[InlineData("DynamicIndex_MoveOut_MarksElementUnavailable")]
	[InlineData("DynamicIndex_ReinitializeMovedElement")]
	[InlineData("DynamicIndex_ScopeCleanup_DropsOnlyLive")]
	[InlineData("DynamicIndex_ConditionalInitialization")]
	[InlineData("DynamicIndex_NoDestructorOnNeverInitialized")]
	[InlineData("DynamicIndex_RuntimeTrace")]
	[InlineData("DynamicIndex_RuntimeTraceSameIndex")]
	[InlineData("DynamicIndex_LoopInitialization_Accept")]
	[InlineData("DynamicIndex_OptionNoneVsUnavailable")]
	[InlineData("DynamicIndex_MoveToLocal_Guarded")]
	[InlineData("DynamicIndex_MoveInReturn_Guarded")]
	[InlineData("DynamicIndex_MoveToAssignment_Guarded")]
	[InlineData("DynamicIndex_NestedProof_Accept")]
	[InlineData("DynamicIndex_TrustedSdkMath_Accept")]
	[InlineData("DynamicIndex_AllIntegerIndexWidths")]
	[InlineData("DynamicIndex_NegativeAndOversizedIsLive")]
	[InlineData("DynamicIndex_ConstructorAssignment_KeepsFlag")]
	[InlineData("DynamicIndex_NestedOwningAggregate")]
	[InlineData("FixedArray_StaticIndexInitialization_DropsEachOnce")]
	[InlineData("DynamicIndex_ReadUniformLiveArrayWithoutGuard_Accept")]
	[InlineData("DynamicIndex_ReinitializeAfterMove_FreshGuard_Accept")]
	[InlineData("DynamicIndex_BorrowUniformLiveArray_Accept")]
	[InlineData("IsLive_UserDefinedMethod_Accept")]
	[InlineData("FixedArray_UniformLiveWholeArrayMove_Accept")]
	[InlineData("FixedArray_UniformLiveWholeArrayAssignment_Accept")]
	[InlineData("DynamicIndex_PartialWholeArrayTransfer")]
	[InlineData("BoundNestedOwnerReplacement")]
	[InlineData("BoundPartialStructInitialization")]
	[InlineData("FixedArray_PartialWholeArrayReplacement")]
	[InlineData("RefvarReplacement")]
	[InlineData("RefvarFieldReplacement")]
	[InlineData("RefvarRebind")]
	public void Ownership_Replacement_Does_Not_Change_Between_Optimization_Levels(string caseName)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var results = new Dictionary<string, (int Code, string Stdout)>();

		foreach (var optimization in new[] { "-O0", "-O3" })
		{
			var (exitCode, stdout, stderr) = RunCompiler(fileName, optimization);
			AssertCompilationSucceeded(exitCode, stdout, stderr, $"{fileName} ({optimization})");

			var (runCode, runStdout) = ExecuteBinary(caseName, Category);
			results[optimization] = (runCode, runStdout.Replace("\r\n", "\n").Trim());
		}

		Assert.Equal(results["-O0"].Code, results["-O3"].Code);
		Assert.Equal(results["-O0"].Stdout, results["-O3"].Stdout);
	}

	[Theory]
	[InlineData("SelfMoveFail", "CVL4213")]
	[InlineData("OverlapMoveFail", "CVL4214")]
	[InlineData("DestructorAncestorMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorCallMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorBorrowedCallMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorBorrowedDeclarationMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorReturnMoveFail", "CVL4215")]
	[InlineData("DestructorAncestorAssignmentMoveFail", "CVL4215")]
	[InlineData("DestructorReceiverImplicitMoveFail", "CVL4215")]
	[InlineData("DestructorReceiverExplicitMoveFail", "CVL4215")]
	[InlineData("DestructorReceiverCallMoveFail", "CVL4215")]
	[InlineData("DynamicIndexMoveFail", "CVL4217")]
	[InlineData("DynamicIndex_AfterWholeMove_Reject_CVL4217", "CVL4217")]
	[InlineData("DynamicIndex_MoveThenConstantReadFail", "CVL4221")]
	[InlineData("DynamicIndex_MoveThenConstantWriteFail", "CVL4221")]
	[InlineData("DynamicIndex_MoveThenOtherSlotReplacement_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_MoveThenChangedIndexReplacement_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_MoveThenConditionalReinitialization_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_MultipleMovesThenUnrelatedReplacements_ReadFail", "CVL4221")]
	[InlineData("DynamicIndex_UnguardedReadFail", "CVL4221")]
	[InlineData("DynamicIndex_StaleIndexFail", "CVL4221")]
	[InlineData("DynamicIndex_FalseEdgeFail", "CVL4221")]
	[InlineData("DynamicIndex_JoinUnknownLiveFail", "CVL4221")]
	[InlineData("DynamicIndex_OverlapFail", "CVL4217")]
	[InlineData("InvalidIsLiveQueryFail", "CVL4222")]
	[InlineData("IsLive_NonResourceArray_NoIntrinsicFail", "CVL4084")]
	[InlineData("DynamicIndex_DoubleMoveUnderOneGuardFail", "CVL4221")]
	[InlineData("DynamicIndex_SideEffectingIndexFail", "CVL4221")]
	[InlineData("DynamicIndex_CallInvalidatesProofFail", "CVL4221")]
	[InlineData("DynamicIndex_AliasedIndicesDoubleMoveFail", "CVL4221")]
	[InlineData("DynamicIndex_CompoundIndexMutationFail", "CVL4221")]
	[InlineData("DynamicIndex_FieldIndexMutationFail", "CVL4221")]
	[InlineData("DynamicIndex_AliasIndexMutationFail", "CVL4221")]
	[InlineData("DynamicIndex_UserPureNameCannotForgeFail", "CVL4221")]
	[InlineData("DynamicIndex_UnsupportedReceiverFail", "CVL4222")]
	[InlineData("RawPointerAssignmentFail", "CVL4218")]
	[InlineData("RawPointerExtractionFail", "CVL4218")]
	[InlineData("RawPointerCallFail", "CVL4218")]
	public void Ownership_Violations_Are_Rejected(string caseName, string expectedId)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains(expectedId, stderr);
	}

	[Fact]
	public void NonResourceArray_IsLive_Does_Not_Bind_Intrinsic()
	{
		var fileName = $"{Category}/IsLive_NonResourceArray_NoIntrinsicFail.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4084", stderr);
		Assert.DoesNotContain("CVL4222", stderr);
	}

	[Fact]
	public void Move_Diagnostic_Precedence_Suppresses_Uninitialized_Read()
	{
		var fileName = $"{Category}/MoveDiagnosticPrecedence.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		Assert.NotEqual(0, exitCode);
		Assert.Contains("CVL4138", stderr);
		Assert.DoesNotContain("CVL4139", stderr);
	}
}
