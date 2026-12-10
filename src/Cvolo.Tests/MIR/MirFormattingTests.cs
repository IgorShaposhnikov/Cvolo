using Cvolo.Analysis;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.MIR;
using Cvolo.Tests.Core;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Tests.MIR;

public sealed class MirFormattingTests : CompilerTestBase
{
	/// <summary>
	/// Composite formatting uses one captured sink and branches before
	/// extracting each active payload. Only leaf plans reach FormatPart.
	/// </summary>
	[Fact]
	public void NestedFormattingUsesActiveAlternatives()
	{
		var (hir, graph) = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintBoundFormatting");
		var instructions = graph.Blocks.SelectMany(block => block.Instructions).ToArray();
		Assert.Equal(hir.Operations.OfType<HirConsoleFormat>().Count(), instructions.OfType<MirFormatSink>().Count());
		Assert.Equal(4, graph.Blocks.Count(block => block.Terminator is MirOptionBranch));
		Assert.Equal(3, instructions.OfType<MirFormatPart>().Count());
		var primitive = Assert.Single(hir.Operations.OfType<HirCall>());
		Assert.Same(primitive.Selection, Assert.Single(instructions.OfType<MirInvoke>()).Selection);
		Assert.All(instructions.OfType<MirFormatPart>(), part => Assert.IsType<HirPrimitiveFormatting>(part.Selection));
		Assert.Equal(3, instructions.OfType<MirFormatText>().Count(text => text.Text == "\n"));
		foreach (var block in graph.Blocks.Where(candidate => candidate.Terminator is MirOptionBranch))
		{
			var guard = Assert.IsType<MirOptionBranch>(block.Terminator);
			var payload = Assert.Single(graph.Blocks[guard.Some.Target.Ordinal].Instructions.OfType<MirOptionPayload>());
			Assert.Equal(guard.Option, payload.Option);
			var absent = graph.Blocks[guard.None.Target.Ordinal];
			Assert.Empty(absent.Instructions.OfType<MirOptionPayload>());
			Assert.Empty(absent.Instructions.OfType<MirFormatPart>());
			Assert.Contains(absent.Instructions.OfType<MirFormatText>(), text => text.Text == "None");
		}
	}

	/// <summary>
	/// Formatting members preserve the exact selected callable and its
	/// implicit sink contract. The formatter body streams directly.
	/// </summary>
	[Fact]
	public void MemberFormattingRetainsSelectionAndSink()
	{
		var (ast, context) = AnalyzeProject("FormattingContracts/BoundMemberFormatting.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == "main");
		var (hir, graph) = Lower(context, main);
		var selected = hir.Operations.OfType<HirConsoleFormat>().Select(format => format.Selection).ToArray();
		var parts = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirFormatPart>()).ToArray();
		Assert.Equal(selected, parts.Select(part => part.Selection).ToArray());
		Assert.All(parts, part => Assert.IsType<HirMemberFormatting>(part.Selection));
		var member = Assert.Single(parts.Select(part => part.Selection).OfType<HirMemberFormatting>(), candidate => candidate.Kind == FormattingOperationKind.IFormattable);
		var declaration = Assert.Single(ast!.SelectMany(unit => unit.Members.OfType<ExtensionDeclarationSyntax>())
			.SelectMany(extension => extension.Methods), candidate => context.FindDeclaredExtensionSymbol(candidate) is { } symbol
				&& context.GetSelectedCallableIdentity(symbol).Equals(member.Target.Callable));
		var (_, formatter) = Lower(context, declaration);
		Assert.Equal(member.Target.Callable, formatter.Signature.Callable);
		var sinks = formatter.Blocks.SelectMany(block => block.Instructions.OfType<MirFormatSink>()).ToArray();
		Assert.Equal(2, sinks.Length);
		Assert.All(sinks, sink =>
		{
			Assert.Equal(FormattingContextKind.FormatterWrite, sink.Context);
			Assert.NotNull(sink.Receiver);
		});
	}

	/// <summary>
	/// A selected intrinsic is not an ordinary call with a matching name.
	/// Mutating its closed operation identity makes the graph invalid.
	/// </summary>
	[Fact]
	public void IntrinsicUsesSelectedCompilerContract()
	{
		var (hir, graph) = Lower("CompileTimeOps/BoundIntrinsicCalls.cvl", "Calculate");
		var selected = hir.Operations.OfType<HirCall>().Where(call => call.Selection.Intrinsic is not null).ToArray();
		var intrinsics = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirIntrinsic>()).ToArray();
		Assert.Equal(3, intrinsics.Length);
		Assert.Equal(selected.Select(call => call.Selection).ToArray(), intrinsics.Select(call => call.Selection).ToArray());
		Assert.Single(graph.Blocks.SelectMany(block => block.Instructions.OfType<MirInvoke>()));
		var intrinsic = intrinsics[0];
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.Contains(intrinsic));
		var invalid = intrinsic with { Selection = intrinsic.Selection with { Intrinsic = intrinsic.Selection.Intrinsic! with { Operation = "unsupported" } } };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(intrinsic), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	/// <summary>
	/// A sink reference cannot name an arbitrary ordinary instruction.
	/// </summary>
	[Fact]
	public void RejectsInvalidSinkIdentity()
	{
		var (_, graph) = Lower("FormattingContracts/BoundFormattingBody.cvl", "PrintWithoutNewline");
		var block = Assert.Single(graph.Blocks, candidate => candidate.Instructions.OfType<MirFormatPart>().Any());
		var part = Assert.Single(block.Instructions.OfType<MirFormatPart>());
		var invalid = part with { Sink = new MirFormatSinkId(part.Value.Block, part.Value.Ordinal) };
		block = block with { Instructions = block.Instructions.SetItem(block.Instructions.IndexOf(part), invalid) };
		Assert.False(MirStructuralVerifier.IsValid(graph with { Blocks = graph.Blocks.SetItem(block.Id.Ordinal, block) }));
	}

	[Fact]
	public void TypeDescriptorRetainsSelectedConstant()
	{
		var (hir, graph) = Lower("Typeof/BoundTypeof.cvl", "ReadBoundTypeDescriptor");
		var selected = hir.Operations.OfType<HirTypeDescriptor>().ToArray();
		var descriptors = graph.Blocks.SelectMany(block => block.Instructions.OfType<MirTypeDescriptor>()).ToArray();
		Assert.Equal(selected.Select(value => (value.Subject, value.Name, value.NameId)), descriptors.Select(value => (value.Subject, value.Name, value.NameId)));
	}

	private (HirBody Hir, MirBody Mir) Lower(string file, string function)
	{
		var (_, context) = AnalyzeProject(file);
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys, candidate => candidate.Name == function);
		return Lower(context, declaration);
	}

	private static (HirBody Hir, MirBody Mir) Lower(BindingContext context, FunctionDeclarationSyntax declaration)
	{
		var input = Assert.IsType<HirConcreteBody>(context.GetHirBodyResult(declaration));
		var result = MirLowerer.Lower(input);
		Assert.True(result is MirLoweredBody, result is MirUnavailableBody unavailable ? unavailable.Reason : "Unexpected lowering result.");
		var graph = Assert.IsType<MirLoweredBody>(result).Body;
		Assert.True(MirStructuralVerifier.IsValid(graph));
		return (input.Body, graph);
	}
}
