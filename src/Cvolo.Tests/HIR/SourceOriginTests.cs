using System.Reflection;
using System.Runtime.CompilerServices;
using Cvolo.Analysis.HIR;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;
using Cvolo.Tests.Core;

namespace Cvolo.Tests.HIR;

/// <summary>
/// Verifies the typed source-origin chain through written, generated,
/// instantiated and defaulted cases, including snapshot ownership and
/// verifier rejection of malformed or cross-body chains.
/// </summary>
public sealed class SourceOriginTests : CompilerTestBase
{
	[Fact]
	public void GeneratedConstructorAndDestructorRolesRetainWrittenTriggers()
	{
		var (_, constructorContext) = AnalyzeProject("Generics/GenericConstructor.cvl");
		Assert.False(constructorContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, constructorContext.Diagnostics.Diagnostics));
		var constructor = Assert.Single(constructorContext.MonomorphizedExtensionDecls.OfType<ConstructorDeclarationSyntax>());
		var constructorBody = Assert.IsType<HirBody>(constructorContext.GetHirBody(constructor));
		Assert.True(HirVerifier.IsValid(constructorBody));
		Assert.True(ContainsGenerated(constructorBody.Root.Origin,
			HirGeneratedPurpose.ConstructorBody, HirGeneratedRole.ConstructorBody));
		Assert.Equal(constructor.Span, constructorBody.SourceExtent!.Span);

		var (_, destructorContext) = AnalyzeProject("Generics/BoundGeneratedDestructor.cvl");
		Assert.False(destructorContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, destructorContext.Diagnostics.Diagnostics));
		var destructor = Assert.Single(destructorContext.MonomorphizedExtensionDecls.OfType<FunctionDeclarationSyntax>(),
			declaration => destructorContext.Destructors.Values.Any(symbol =>
				ReferenceEquals(symbol, destructorContext.GetGeneratedFunctionSymbol(declaration))));
		var destructorBody = Assert.IsType<HirBody>(destructorContext.GetHirBody(destructor));
		Assert.True(HirVerifier.IsValid(destructorBody));
		Assert.True(ContainsGenerated(destructorBody.Root.Origin,
			HirGeneratedPurpose.DestructorBody, HirGeneratedRole.DestructorBody));
		Assert.Equal(destructor.Span, destructorBody.SourceExtent!.Span);
	}

	[Fact]
	public void GeneratedOperatorBodyRetainsOperatorRole()
	{
		var (units, context) = AnalyzeProject("BinaryBinding/Operators/BoundOperatorBody.cvl");
		Assert.False(context.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var unit = Assert.Single(units!, candidate =>
			Path.GetFileName(candidate.Context.FilePath) == "BoundOperatorBody.cvl");
		var declarations = Assert.Single(unit.Members.OfType<ExtensionDeclarationSyntax>()
			.Where(extension => extension.Operators.Count != 0)).Operators;
		Assert.NotEmpty(declarations);
		foreach (var declaration in declarations.Where(candidate => candidate.HasBody))
		{
			var body = Assert.IsType<HirBody>(context.GetHirBody(declaration));
			Assert.True(HirVerifier.IsValid(body));
			Assert.True(ContainsGenerated(body.Root.Origin,
				HirGeneratedPurpose.OperatorBody, HirGeneratedRole.OperatorBody));
			Assert.Equal(declaration.Span, body.SourceExtent!.Span);
		}
	}

	[Fact]
	public void LambdaAndForwardingThunkOriginsPreserveGeneratedRoles()
	{
		var (_, lambdaContext) = AnalyzeProject("Delegates/BoundLambdaBodies.cvl");
		Assert.False(lambdaContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, lambdaContext.Diagnostics.Diagnostics));
		var lambdaFunction = Assert.Single(lambdaContext.DeclaredFunctionSymbols.Keys,
			declaration => declaration.Name == "NoCapture");
		var lambdaBody = Assert.IsType<HirBody>(lambdaContext.GetHirBody(lambdaFunction));
		Assert.True(HirVerifier.IsValid(lambdaBody));
		var lambda = Assert.Single(lambdaBody.Operations.OfType<HirLambda>());
		var implementation = lambda.Implementation;
		Assert.True(HirVerifier.IsValid(implementation));
		Assert.True(HirOrigin.IsGeneratedFrom(implementation.LambdaOrigin, lambda.Origin,
			HirGeneratedPurpose.LambdaBody, HirGeneratedRole.ClosureBody));
		Assert.Equal(implementation.SourceExtent!.Span, lambda.Origin.Span);

		var (_, delegateContext) = AnalyzeProject("Delegates/BoundDelegateCalls.cvl");
		Assert.False(delegateContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, delegateContext.Diagnostics.Diagnostics));
		var delegateFunction = Assert.Single(delegateContext.DeclaredFunctionSymbols.Keys,
			declaration => declaration.Name == "Calculate");
		var delegateBody = Assert.IsType<HirBody>(delegateContext.GetHirBody(delegateFunction));
		Assert.True(HirVerifier.IsValid(delegateBody));
		var creation = Assert.Single(delegateBody.Operations.OfType<HirFunctionDelegate>());
		Assert.True(HirVerifier.IsValid(creation.Thunk));
		Assert.True(HirOrigin.IsGeneratedFrom(creation.Thunk.Root.Origin, creation.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));
		Assert.All(creation.Thunk.Operations, operation =>
			Assert.True(HirOrigin.IsGeneratedFrom(operation.Origin, creation.Origin,
				HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter)));

		var (_, methodContext) = AnalyzeProject("Delegates/BoundMethodHir.cvl");
		Assert.False(methodContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, methodContext.Diagnostics.Diagnostics));
		var methodFunction = Assert.Single(methodContext.DeclaredFunctionSymbols.Keys,
			declaration => declaration.Name == "FromLocal");
		var methodBody = Assert.IsType<HirBody>(methodContext.GetHirBody(methodFunction));
		Assert.True(HirVerifier.IsValid(methodBody));
		var formation = Assert.Single(methodBody.Operations.OfType<HirBoundMethodDelegate>());
		Assert.True(HirVerifier.IsValid(formation.Thunk));
		Assert.True(HirOrigin.IsGeneratedFrom(formation.Thunk.Root.Origin, formation.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));
	}

	[Fact]
	public void DefaultInsertionCarriesParameterAndCallOrigins()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var read = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Read");
		var calculate = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(calculate));
		Assert.True(HirVerifier.IsValid(body));
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var callSyntax = Assert.Single(context.ResolvedCalls.Keys,
			candidate => ReferenceEquals(context.GetHirCall(candidate), call));
		var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
		var defaulted = Assert.IsType<HirDefaultedOrigin>(omitted.Origin);
		Assert.Equal(1, defaulted.ParameterOrdinal);
		Assert.Equal(1, defaulted.DefaultParameter);

		var parameter = Assert.IsType<HirWrittenOrigin>(defaulted.ParameterOrigin);
		var callOrigin = Assert.IsType<HirWrittenOrigin>(defaulted.CallOrigin);
		Assert.True(read.Parameters[1].Span.Equals(parameter.Span),
			$"expected {read.Parameters[1].Span.Start}+{read.Parameters[1].Span.Length} actual {parameter.Span.Start}+{parameter.Span.Length}");
		Assert.Equal(callSyntax.ArgumentListSpan, callOrigin.Span);
		Assert.Equal(body.SourceExtent!.DocumentId, callOrigin.DocumentId);
		Assert.Equal(body.SourceExtent.DocumentId, parameter.DocumentId);
		Assert.True(parameter.Revision.IsSame(body.SourceExtent.Revision));
		Assert.True(callOrigin.Revision.IsSame(body.SourceExtent.Revision));
		Assert.NotEqual(parameter.Span, callOrigin.Span);
		Assert.Same(defaulted, call.Selection.Arguments[1].Origin);
	}

	[Fact]
	public void GlobalInitializerForeachFormattingAndSpecializedOriginsRetainRoles()
	{
		var (units, globalContext) = AnalyzeProject("Delegates/StaticDelegateRelocation.cvl");
		Assert.False(globalContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, globalContext.Diagnostics.Diagnostics));
		var unit = Assert.Single(units!, candidate =>
			Path.GetFileName(candidate.Context.FilePath) == "StaticDelegateRelocation.cvl");
		var global = Assert.Single(unit.Members.OfType<GlobalVariableDeclarationSyntax>(),
			declaration => declaration.Name == "First");
		var initializer = Assert.IsType<HirGlobalInitializer>(globalContext.GetHirGlobalInitializer(global));
		var globalOrigin = Assert.IsType<HirGeneratedOrigin>(initializer.Origin);
		Assert.Equal(HirGeneratedPurpose.GlobalInitializer, globalOrigin.Purpose);
		Assert.Equal(HirGeneratedRole.StaticInitializer, globalOrigin.Role);
		Assert.IsType<HirWrittenOrigin>(globalOrigin.TriggerOrigin);
		var forwarder = Assert.IsType<HirBody>(initializer.ForwardingBody);
		Assert.True(HirVerifier.IsValid(forwarder));
		Assert.True(ContainsGenerated(forwarder.Root.Origin,
			HirGeneratedPurpose.ForwardingThunk, HirGeneratedRole.ForwardingAdapter));

		var (_, foreachContext) = AnalyzeProject("ForEach/BoundForeachBody.cvl");
		Assert.False(foreachContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, foreachContext.Diagnostics.Diagnostics));
		var foreachFunction = Assert.Single(foreachContext.DeclaredFunctionSymbols.Keys,
			declaration => declaration.Name == "SumBoundForeach");
		var foreachBody = Assert.IsType<HirBody>(foreachContext.GetHirBody(foreachFunction));
		Assert.True(HirVerifier.IsValid(foreachBody));
		var loops = foreachBody.Operations.OfType<HirForeach>().ToArray();
		Assert.NotEmpty(loops);
		Assert.All(loops, loop =>
		{
			var origin = Assert.IsType<HirGeneratedOrigin>(loop.Origin);
			Assert.Equal(HirGeneratedPurpose.ForeachLowering, origin.Purpose);
			Assert.Equal(HirGeneratedRole.LoopControl, origin.Role);
			Assert.Equal(loop.Origin, loop.Selection.Origin);
			Assert.Equal(loop.Origin, foreachBody.Locals[loop.Item.Ordinal].Origin);
		});

		var (_, formattingContext) = AnalyzeProject("FormattingContracts/BoundFormattingBody.cvl");
		Assert.False(formattingContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, formattingContext.Diagnostics.Diagnostics));
		var formattingFunction = Assert.Single(formattingContext.DeclaredFunctionSymbols.Keys,
			declaration => declaration.Name == "PrintBoundFormatting");
		var formattingBody = Assert.IsType<HirBody>(formattingContext.GetHirBody(formattingFunction));
		Assert.True(HirVerifier.IsValid(formattingBody));
		var formats = formattingBody.Operations.OfType<HirConsoleFormat>().ToArray();
		Assert.NotEmpty(formats);
		Assert.All(formats, formatting =>
		{
			var origin = Assert.IsType<HirGeneratedOrigin>(formatting.Origin);
			Assert.Equal(HirGeneratedPurpose.FormattingLowering, origin.Purpose);
			Assert.Equal(HirGeneratedRole.FormattingOperation, origin.Role);
			Assert.IsType<HirWrittenOrigin>(origin.TriggerOrigin);
		});

		var (_, genericContext) = AnalyzeProject("Generics/BoundGenericBodies.cvl");
		Assert.False(genericContext.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, genericContext.Diagnostics.Diagnostics));
		var caller = Assert.Single(genericContext.DeclaredFunctionSymbols.Keys,
			declaration => declaration.Name == "Calculate");
		var callerBody = Assert.IsType<HirBody>(genericContext.GetHirBody(caller));
		var calls = callerBody.Operations.OfType<HirCall>().ToArray();
		Assert.Equal(2, calls.Length);
		foreach (var call in calls)
		{
			var generated = Assert.Single(genericContext.MonomorphizedFunctionDecls, declaration =>
				genericContext.GetSelectedCallableIdentity(genericContext.GetGeneratedFunctionSymbol(declaration))
					.Equals(call.Signature.Callable));
			var specialized = Assert.IsType<HirBody>(genericContext.GetHirBody(generated));
			Assert.True(HirVerifier.IsValid(specialized));
			var instantiated = Assert.IsType<HirInstantiatedOrigin>(specialized.Root.Origin);
			Assert.Equal(specialized.Specialization, instantiated.InstanceKey);
			Assert.Equal(specialized.SourceExtent, Assert.IsType<HirWrittenOrigin>(instantiated.Definition));
			var demand = Assert.IsType<HirWrittenOrigin>(instantiated.DemandOrigin);
			Assert.True(demand.Revision.IsSame(specialized.SourceExtent!.Revision));
		}
	}

	[Fact]
	public void VerifierRejectsStaleForeignCrossBodyAndUnknownGeneratedOrigins()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var calculate = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Calculate");
		var main = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Main");
		var body = Assert.IsType<HirBody>(context.GetHirBody(calculate));
		var otherBody = Assert.IsType<HirBody>(context.GetHirBody(main));
		Assert.True(HirVerifier.IsValid(body));
		Assert.True(HirVerifier.IsValid(otherBody));
		var extent = body.SourceExtent!;
		var span = body.Root.Origin.Span;

		var staleRevision = new HirSnapshotRevision(new object());
		var stale = HirOrigin.Written(extent.FilePath, staleRevision, span);
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { Origin = stale } }));

		var foreign = HirOrigin.Written("foreign.cvl", extent.Revision, span);
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { Origin = foreign } }));

		var crossBody = otherBody.Root.Origin;
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { Origin = crossBody } }));

		var unknownRole = HirOrigin.Generated(extent, HirGeneratedPurpose.ForwardingThunk, (HirGeneratedRole)999);
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { Origin = unknownRole } }));

		var unknownPurpose = HirOrigin.Generated(extent, (HirGeneratedPurpose)999, HirGeneratedRole.ForwardingAdapter);
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { Origin = unknownPurpose } }));

		var cyclic = CreateCyclicGeneratedOrigin();
		Assert.False(HirVerifier.IsValid(body with { Root = body.Root with { Origin = cyclic } }));
		Assert.False(HirVerifier.IsValid(body with { SourceExtent = null }));
	}

	[Fact]
	public void VerifierRejectsWrongDefaultParameterAndCallOrigins()
	{
		var (_, context) = AnalyzeProject("DefaultFunctionParameters/ScalarBoundBody.cvl");
		Assert.False(context.Diagnostics.HasErrors,
			string.Join(Environment.NewLine, context.Diagnostics.Diagnostics));
		var calculate = Assert.Single(context.DeclaredFunctionSymbols.Keys, declaration => declaration.Name == "Calculate");
		var body = Assert.IsType<HirBody>(context.GetHirBody(calculate));
		var call = Assert.Single(body.Operations.OfType<HirCall>());
		var omitted = Assert.IsType<HirDefault>(body.GetOperation(call.Arguments[1]));
		var defaulted = Assert.IsType<HirDefaultedOrigin>(omitted.Origin);

		HirBody WithOrigin(HirOrigin origin)
		{
			return body with
			{
				Operations = body.Operations.SetItem(omitted.Id.Ordinal, omitted with { Origin = origin })
			};
		}

		Assert.False(HirVerifier.IsValid(WithOrigin(HirOrigin.Defaulted(
			defaulted.ParameterOrigin, defaulted.CallOrigin, defaulted.ParameterOrdinal + 1))));
		Assert.False(HirVerifier.IsValid(WithOrigin(HirOrigin.Defaulted(
			defaulted.CallOrigin, defaulted.ParameterOrigin, defaulted.ParameterOrdinal))));
		Assert.False(HirVerifier.IsValid(WithOrigin(HirOrigin.Defaulted(
			defaulted.CallOrigin, defaulted.CallOrigin, defaulted.ParameterOrdinal))));

		var staleParameter = HirOrigin.Written(defaulted.ParameterOrigin.FilePath,
			new HirSnapshotRevision(new object()), defaulted.ParameterOrigin.Span);
		Assert.False(HirVerifier.IsValid(WithOrigin(HirOrigin.Defaulted(
			staleParameter, defaulted.CallOrigin, defaulted.ParameterOrdinal))));
	}

	[Fact]
	public void RecoveryOriginsRetainDiagnosticSpansWithoutFakeOffsetZero()
	{
		var (_, context) = AnalyzeProject("Generics/BoundRecoveryBodies.cvl");
		Assert.True(context.Diagnostics.HasErrors);
		var declaration = Assert.Single(context.DeclaredFunctionSymbols.Keys,
			candidate => candidate.Name == "InvalidBoundBody");
		var recovery = Assert.IsType<HirUnavailableBody>(context.GetHirBodyResult(declaration));
		Assert.Equal(HirUnavailableBodyKind.Recovery, recovery.Kind);
		var bodyOrigin = Assert.IsType<HirWrittenOrigin>(recovery.Origin);
		Assert.NotEqual(new TextSpan(0, 0), bodyOrigin.Span);
		Assert.True(bodyOrigin.Span.Length > 0);
		Assert.False(bodyOrigin.Revision.IsSame(new HirSnapshotRevision(new object())));
		Assert.NotEmpty(recovery.Diagnostics);
		foreach (var diagnostic in recovery.Diagnostics)
		{
			var origin = Assert.IsType<HirWrittenOrigin>(diagnostic.Origin);
			Assert.True(origin.Span.Length > 0);
			Assert.NotEqual(new TextSpan(0, 0), origin.Span);
			var original = Assert.Single(context.Diagnostics.Diagnostics, candidate =>
				candidate.Id == diagnostic.Id && candidate.Span.Equals(origin.Span));
			Assert.Equal(original.Context.FilePath, origin.FilePath);
			Assert.False(context.Diagnostics.HasErrors && string.IsNullOrWhiteSpace(origin.FilePath));
		}
	}

	private static bool ContainsGenerated(HirOrigin? origin, HirGeneratedPurpose purpose, HirGeneratedRole role)
	{
		return origin switch
		{
			HirGeneratedOrigin generated => generated.Purpose == purpose && generated.Role == role
				|| ContainsGenerated(generated.TriggerOrigin, purpose, role),
			HirInstantiatedOrigin instantiated => ContainsGenerated(instantiated.Definition, purpose, role)
				|| ContainsGenerated(instantiated.DemandOrigin, purpose, role),
			HirDefaultedOrigin defaulted => ContainsGenerated(defaulted.ParameterOrigin, purpose, role)
				|| ContainsGenerated(defaulted.CallOrigin, purpose, role),
			_ => false
		};
	}

	private static HirGeneratedOrigin CreateCyclicGeneratedOrigin()
	{
		var cyclic = (HirGeneratedOrigin)RuntimeHelpers.GetUninitializedObject(typeof(HirGeneratedOrigin));
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		typeof(HirGeneratedOrigin).GetField("<TriggerOrigin>k__BackingField", flags)!.SetValue(cyclic, cyclic);
		typeof(HirGeneratedOrigin).GetField("<Purpose>k__BackingField", flags)!
			.SetValue(cyclic, HirGeneratedPurpose.FormattingLowering);
		typeof(HirGeneratedOrigin).GetField("<Role>k__BackingField", flags)!
			.SetValue(cyclic, HirGeneratedRole.FormattingOperation);
		return cyclic;
	}
}
