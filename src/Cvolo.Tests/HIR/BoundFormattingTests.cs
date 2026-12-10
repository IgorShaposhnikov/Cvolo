using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class BoundFormattingTests : CompilerTestBase
{
	[Fact]
	public void ConsoleFormattingRetainsNestedPayloadSelectionAndNewline()
	{
		var (_, context) = AnalyzeProject("FormattingContracts/BoundFormattingBody.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "PrintBoundFormatting");
		var body = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));

		var primitive = Assert.Single(body.Operations.OfType<HirCall>());
		var syntax = Assert.Single(context.ResolvedCalls.Keys, candidate => ReferenceEquals(context.GetHirCall(candidate), primitive));
		Assert.Equal("Console.Write", syntax.FunctionName);
		Assert.Equal(context.GetSelectedCallableIdentity(context.ResolvedCalls[syntax]), primitive.Signature.Callable);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.Single(primitive.Signature.Parameters).Type);
		Assert.Equal(1UL, Assert.IsType<HirInteger>(body.GetOperation(Assert.Single(primitive.Arguments))).Value);

		var operations = body.Operations.OfType<HirConsoleFormat>().ToArray();
		Assert.Equal(3, operations.Length);
		Assert.All(operations, operation => Assert.Equal(FormattingContextKind.ConsoleWriteLine, operation.Context));
		var option = Assert.IsType<HirOptionFormatting>(operations[0].Selection);
		var shape = Assert.IsType<HirOptionShape>(body.StorageShapes[option.Type]);
		Assert.Equal(shape.SomeOrdinal, option.SomeOrdinal);
		Assert.Equal(shape.NoneOrdinal, option.NoneOrdinal);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.IsType<HirPrimitiveFormatting>(option.Payload).Type);
		Assert.Equal(option, operations[1].Selection);
		var nested = Assert.IsType<HirOptionFormatting>(operations[2].Selection);
		Assert.Equal(option, nested.Payload);

		var withoutNewline = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "PrintWithoutNewline");
		var withoutNewlineBody = Assert.IsType<HirBody>(context.GetHirBody(withoutNewline));
		Assert.True(HirVerifier.IsValid(withoutNewlineBody));
		var write = Assert.Single(withoutNewlineBody.Operations.OfType<HirConsoleFormat>());
		Assert.Equal(FormattingContextKind.ConsoleWrite, write.Context);
		Assert.Equal(option, write.Selection);

		var wrong = operations[0] with { Selection = option with { SomeOrdinal = option.NoneOrdinal } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(wrong.Id.Ordinal, wrong) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConsoleFormattingPreservesNativeOutput(string optimization)
	{
		const string file = "FormattingContracts/BoundFormattingBody.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundFormattingBody", "FormattingContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("1Some(42)\nNone\nSome(Some(42))", output.Replace("\r\n", "\n").Trim());
	}
}
