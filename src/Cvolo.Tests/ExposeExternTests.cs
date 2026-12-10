using System.Runtime.InteropServices;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Tests.Core;

namespace Cvolo.Tests;

public sealed class ExposeExternTests : CompilerTestBase
{
	private const string Category = "ExposeExtern";

	/// <summary>
	/// Exported callables retain their written declarations and canonical
	/// symbols instead of publishing bodies under an attribute-filtered copy.
	/// </summary>
	[Fact]
	public void ExposeExternRetainsBoundDeclarationAndBody()
	{
		var (_, context) = AnalyzeProject($"{Category}/ExposeLinkage.cvl");
		Assert.False(context.Diagnostics.HasErrors, string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));

		var render = Assert.Single(context.DeclaredFunctionSymbols, entry => entry.Key.Name == "RenderFrame");
		Assert.True(render.Value.IsExported);
		Assert.Equal("native_render_frame", render.Value.ExposeName);
		Assert.Contains(render.Key.Attributes, attribute => attribute.Name == "ExposeName");

		var tick = Assert.Single(context.DeclaredFunctionSymbols, entry => entry.Key.Name == "RenderTick");
		Assert.True(tick.Value.IsExported);
		Assert.Equal("RenderTick", tick.Value.ExposeName);
		var body = Assert.IsType<HirBody>(context.GetHirBody(tick.Key));
		Assert.True(HirVerifier.IsValid(body));
		Assert.Equal(context.GetSelectedCallableIdentity(tick.Value), body.Signature.Callable);
		Assert.Equal(TypeSymbol.Int.Identity, body.Signature.ReturnType);
		Assert.Equal(TypeSymbol.Int.Identity, Assert.Single(body.Signature.Parameters).Type);
		var export = Assert.IsType<HirNativeExport>(body.NativeExport);
		Assert.Equal(tick.Value.ExposeName, export.LinkageName);
		Assert.False(HirVerifier.IsValid(body with { NativeExport = export with { LinkageName = "" } }));

		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "main");
		var caller = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(caller));
		Assert.False(caller.AllowsUnsafe);
		Assert.Null(caller.NativeExport);
		var calls = caller.Operations.OfType<HirCall>().Where(call => call.Selection.IsSafeExportCall).ToArray();
		Assert.Equal(2, calls.Length);
		Assert.Equal(new[] { context.GetSelectedCallableIdentity(render.Value), context.GetSelectedCallableIdentity(tick.Value) },
			calls.Select(call => call.Signature.Callable));
		Assert.Equal(export.Abi, calls[1].NativeAbi);
		Assert.All(calls, call =>
		{
			Assert.True(call.Selection.IsNative);
			Assert.NotNull(call.NativeAbi);
			var invalid = call with { Selection = call.Selection with { IsSafeExportCall = false } };
			Assert.False(HirVerifier.IsValid(caller with { Operations = caller.Operations.SetItem(call.Id.Ordinal, invalid) }));
		});
	}

	[Theory]
	[InlineData("ExposeRender", "127\n")]
	[InlineData("ExposeLinkage", "127\n16\n")]
	public void ExposeExtern_CompileAndRun(string caseName, string expected)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var (runCode, runStdout) = ExecuteBinary(caseName, Category);
		Assert.Equal(0, runCode);
		Assert.Equal(expected.Replace("\r\n", "\n").Trim(), runStdout.Replace("\r\n", "\n").Trim());
	}

	[Theory]
	[InlineData("ExposeMonomorphicFail", "CVL1801")]
	[InlineData("ExposeNameMisplacedFail", "CVL1803")]
	[InlineData("ExposeDuplicateFail", "CVL1802")]
	public void ExposeExtern_BadInputRejected(string caseName, string expectedId)
	{
		var fileName = $"{Category}/{caseName}.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);

		Assert.Equal(1, exitCode);
		Assert.Contains(expectedId, stderr);
	}

	[Fact]
	public void ExposeExtern_LinkageGeneration_ProducesExportAlias()
	{
		var fileName = $"{Category}/ExposeLinkage.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName);
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var llPath = GetCompilationArtifactPath(fileName, "obj", "Debug", "ExposeLinkage.ll");

		Assert.True(File.Exists(llPath), $"Expected generated LLVM IR file at '{llPath}' but it was missing.");
		var irContent = File.ReadAllText(llPath);

		Assert.Contains("@native_render_frame =", irContent);
		Assert.Contains("alias i32 (float), ptr @", irContent);
		Assert.Contains("RenderFrame_float", irContent);
		Assert.Contains("@RenderTick =", irContent);
		Assert.Contains("alias i32 (i32), ptr @", irContent);

		if (OperatingSystem.IsWindows())
			Assert.Contains("dllexport alias", irContent);
		else
			Assert.Contains("protected alias", irContent);
	}

	[DllImport("GraphicsCore.dll", EntryPoint = "native_render_frame", CallingConvention = CallingConvention.Cdecl)]
	private static extern int NativeRenderFrame(IntPtr windowHandle, float clearColor);

	[Fact]
	public void ExposeExtern_DllImportInvokesCvoloExport()
	{
		var fileName = $"InteropCSharp/GraphicsCore.cvl";
		var (exitCode, stdout, stderr) = RunCompiler(fileName, "--shared");
		AssertCompilationSucceeded(exitCode, stdout, stderr, fileName);

		var assemblyDir = Path.GetDirectoryName(typeof(ExposeExternTests).Assembly.Location)!;
		var dllPath = GetCompilationArtifactPath(fileName, "bin", "Debug", "GraphicsCore.dll");
		Assert.True(File.Exists(dllPath), $"Expected shared library at '{dllPath}' but it was missing.");

		if (!OperatingSystem.IsWindows())
			return;

		// Copy the freshly built library to the AppBase so DllImport resolves it.
		var copiedPath = Path.Combine(assemblyDir, "GraphicsCore.dll");
		File.Copy(dllPath, copiedPath, overwrite: true);
		try
		{
			Assert.Equal(127, NativeRenderFrame(IntPtr.Zero, 0.5f));
		}
		finally
		{
			try { File.Delete(copiedPath); } catch { }
		}
	}
}
