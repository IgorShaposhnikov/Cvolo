using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

public sealed class BoundFormattingTests : CompilerTestBase
{
	/// <summary>
	/// Streaming console interpolation retains ordinary overload selection and
	/// evaluates each segment only when its ordered output step is reached.
	/// </summary>
	[Fact]
	public void ConsoleInterpolationRetainsOrderedSelectedCalls()
	{
		var (_, context) = AnalyzeProject("FormattingContracts/BoundConsoleInterpolation.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var stream = Assert.Single(body.Operations.OfType<HirBlock>(), block => block.StreamInterpolationSegmentCount is not null);
		Assert.Equal(4, stream.StreamInterpolationSegmentCount);
		var calls = stream.Body.Statements.Select(body.GetOperation).Select(statement =>
			Assert.IsType<HirCall>(body.GetOperation(Assert.IsType<HirExpressionStatement>(statement).Value))).ToArray();
		Assert.Equal(4, calls.Length);
		Assert.Equal("a=", Assert.IsType<HirString>(body.GetOperation(Assert.Single(calls[0].Arguments))).Value);
		Assert.Equal(",b=", Assert.IsType<HirString>(body.GetOperation(Assert.Single(calls[2].Arguments))).Value);
		var first = Assert.IsType<HirCall>(body.GetOperation(Assert.Single(calls[1].Arguments)));
		var second = Assert.IsType<HirCall>(body.GetOperation(Assert.Single(calls[3].Arguments)));
		Assert.Equal(first.Signature.Callable, second.Signature.Callable);
		Assert.True(calls[0].Id.Ordinal < first.Id.Ordinal && calls[2].Id.Ordinal < second.Id.Ordinal);
		Assert.Equal(2, body.Operations.OfType<HirCall>().Count(call => call.Signature.Callable.Equals(first.Signature.Callable)));
		foreach (var call in calls)
		{
			var syntax = Assert.Single(context.ResolvedCalls.Keys, candidate => ReferenceEquals(context.GetHirCall(candidate), call));
			Assert.Equal(context.GetSelectedCallableIdentity(context.ResolvedCalls[syntax]), call.Signature.Callable);
			Assert.Equal(call == calls[^1] ? "Console.WriteLine" : "Console.Write", syntax.FunctionName);
		}

		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(stream.Id.Ordinal, stream with { StreamInterpolationSegmentCount = 3 }) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void ConsoleInterpolationPreservesObservableOrder(string optimization)
	{
		const string file = "FormattingContracts/BoundConsoleInterpolation.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundConsoleInterpolation", "FormattingContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("a=[1]1,b=[2]2", output.Replace("\r\n", "\n").Trim());
	}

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

	/// <summary>
	/// User formatting retains exact callable identity and distinguishes
	/// string conversion from the compiler-owned sink contract.
	/// </summary>
	[Fact]
	public void ConsoleFormattingRetainsSelectedConformanceMembers()
	{
		var (_, context) = AnalyzeProject("FormattingContracts/BoundMemberFormatting.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var operations = body.Operations.OfType<HirConsoleFormat>().ToArray();
		Assert.Equal(2, operations.Length);
		var conversion = Assert.IsType<HirMemberFormatting>(operations[0].Selection);
		var formatting = Assert.IsType<HirMemberFormatting>(operations[1].Selection);
		Assert.Equal(FormattingOperationKind.IStringable, conversion.Kind);
		Assert.Null(conversion.Formatter);
		Assert.Equal(FormattingOperationKind.IFormattable, formatting.Kind);
		Assert.NotNull(formatting.Formatter);
		foreach (var member in new[] { conversion, formatting })
		{
			var selected = Assert.Single(context.ResolvedFormattingOperations.Values.Where(operation => operation.ValueType.Identity.Equals(member.Type)
				&& operation.TargetMethod is not null).Select(operation => operation.TargetMethod!).Distinct());
			Assert.Equal(context.GetSelectedCallableIdentity(selected), member.Target.Callable);
		}

		var wrong = operations[1] with { Selection = formatting with { Formatter = null } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(wrong.Id.Ordinal, wrong) }));
		var wrongReceiver = operations[0] with { Selection = conversion with { Target = formatting.Target } };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(wrongReceiver.Id.Ordinal, wrongReceiver) }));
	}

	[Theory]
	[InlineData("-O0")]
	[InlineData("-O3")]
	public void MemberFormattingPreservesNativeOutput(string optimization)
	{
		const string file = "FormattingContracts/BoundMemberFormatting.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(file, optimization);
		AssertCompilationSucceeded(exitCode, stdout, stderr, file);
		var (runCode, output) = ExecuteBinary("BoundMemberFormatting", "FormattingContracts");
		Assert.Equal(0, runCode);
		Assert.Equal("number\n23", output.Replace("\r\n", "\n").Trim());
	}

	/// <summary>
	/// A default formatter local is opaque. Its interpolated write retains
	/// literal and expression segments without synthesizing a string value.
	/// </summary>
	[Fact]
	public void FormatterWriteRetainsReceiverAndSegments()
	{
		var (_, context) = AnalyzeProject("FormattingContracts/FormatterNoPrintf.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var writes = body.Operations.OfType<HirFormatterWrite>().ToArray();
		Assert.Equal(3, writes.Length);
		var receiver = body.Locals[writes[0].Receiver.Ordinal];
		Assert.IsType<HirFormatterShape>(body.StorageShapes[receiver.Type]);
		Assert.All(writes, write => Assert.Equal(receiver.Id, write.Receiver));
		var borrow = Assert.Single(body.Operations.OfType<HirBorrow>());
		Assert.Equal(receiver.Id, Assert.IsType<HirLocalPlace>(body.GetOperation(borrow.Place)).Local);
		Assert.True(borrow.IsMutable);
		var call = Assert.Single(body.Operations.OfType<HirCall>(), invocation => invocation.Arguments.Contains(borrow.Id));
		Assert.Equal(borrow.Type, call.Signature.Parameters[0].Type);
		Assert.IsType<HirMemberFormatting>(Assert.IsType<HirFormatterValue>(Assert.Single(writes[0].Segments)).Selection);
		var interpolation = writes[2];
		Assert.Equal(2, interpolation.Segments.Length);
		Assert.Equal("x=", Assert.IsType<HirFormatterText>(interpolation.Segments[0]).Text);
		var segment = Assert.IsType<HirFormatterValue>(interpolation.Segments[1]);
		Assert.Equal(3UL, Assert.IsType<HirInteger>(body.GetOperation(segment.Value)).Value);
		var point = Assert.Single(body.Locals, local => local.Id != receiver.Id);
		var invalidReceiver = interpolation with { Receiver = point.Id };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(interpolation.Id.Ordinal, invalidReceiver) }));
		var repeated = interpolation with { Segments = [segment, segment] };
		Assert.False(HirVerifier.IsValid(body with { Operations = body.Operations.SetItem(interpolation.Id.Ordinal, repeated) }));
	}
	/// <summary>
	/// Formatter writes through a reference retain the selected parameter storage
	/// and ordered expression segments, not a newly inferred sink.
	/// </summary>
	[Fact]
	public void FormatterInterpolationRetainsSelectedReferenceReceiver()
	{
		var (_, context) = AnalyzeProject("FormattingContracts/FormatterNoPrintf.cvl", prepareExecution: true);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, function => function.Name == "WriteThroughReference");
		var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
		Assert.True(HirVerifier.IsValid(body));

		var writes = body.Operations.OfType<HirFormatterWrite>().ToArray();
		Assert.Equal(2, writes.Length);
		var receiver = body.Locals[0];
		Assert.True(receiver.IsParameter);
		var reference = Assert.IsType<HirReferenceShape>(body.StorageShapes[receiver.Type]);
		Assert.IsType<HirFormatterShape>(body.StorageShapes[reference.Referent]);
		Assert.All(writes, write => Assert.Equal(receiver.Id, write.Receiver));
		var syntax = Assert.Single(context.ResolvedFormatterInterpolations.Keys, call => call.FunctionName == "sink.Write");
		var selected = context.RequireFormatterReceiver(syntax);
		Assert.Equal("sink", selected.Name);
		Assert.Equal(receiver.Type, selected.Type.Identity);
		Assert.False(selected.IsGlobal);
		Assert.False(selected.IsReceiverField);
		var interpolation = writes[1];
		Assert.Equal("value=", Assert.IsType<HirFormatterText>(interpolation.Segments[0]).Text);
		var segment = Assert.IsType<HirFormatterValue>(interpolation.Segments[1]);
		Assert.Equal(body.Locals[1].Id, Assert.IsType<HirLocalReference>(body.GetOperation(segment.Value)).Local);
	}

}
