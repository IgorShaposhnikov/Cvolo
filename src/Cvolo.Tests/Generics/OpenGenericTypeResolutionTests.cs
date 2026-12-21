using Cvolo.Analysis;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Tests.Generics;

/// <summary>
/// Open generic applications retain canonical semantic identity without materializing runtime types.
/// </summary>
/// <remarks>
/// Historical contract (before the 0.0.21 architecture migration, including baseline 243d157):
/// <![CDATA[
/// ResolveType("Box<T>") and ResolveType("Maybe<T>") returned the original template symbol.
/// ]]>
/// The old Assert.Same(templateSymbol, resolved) checks deliberately prevented premature
/// monomorphization: registering an open runtime type would enqueue synthetic extension bodies
/// whose type parameters were out of scope when the later validation queue ran.
/// INC 11.1 v0.4.7 §§2, 8.3 and 16.2 separates a generic definition from every application.
/// The definition plus ordered canonical arguments is now the identity; equality of display names
/// or fields is insufficient. Author-approved migration replaces the two Assert.Same checks
/// with distinct-identity, definition/argument and interning checks. The original prohibition on
/// materialization remains and is strengthened with queue and layout assertions.
/// No Cvolo source syntax, acceptance rule or execution result is changed by this migration.
/// If this area regresses, retain the separation: fix dependent binding or its consumers rather
/// than restoring the old template identity as a substitute for an open application.
/// </remarks>
public sealed class OpenGenericTypeResolutionTests
{
	[Fact]
	public void OpenStructTypeArgument_ReturnsDependentApplicationWithoutConcreteMaterialization()
	{
		var context = new BindingContext();
		var template = new StructDeclarationSyntax(
			new TextSpan(0, 0),
			"Box",
			new[] { "T" },
			Array.Empty<StructFieldSyntax>());
		var templateSymbol = new StructTypeSymbol("Box", []);

		context.GenericStructTemplates["Box"] = template;
		context.StructTypes["Box"] = templateSymbol;
		context.PushGenericScope("test", "Box", new[] { "T" });
		try
		{
			var resolved = Assert.IsType<StructTypeSymbol>(context.ResolveType("Box<T>"));

			// Before 0.0.21: Assert.Same(templateSymbol, resolved).
			// The old check prevented runtime materialization, but also erased the applied arguments.
			Assert.NotSame(templateSymbol, resolved);
			Assert.NotEqual(templateSymbol.Identity, resolved.Identity);
			var application = Assert.IsType<OpenGenericApplication>(resolved.OpenApplication);
			Assert.Same(templateSymbol, application.Definition);
			Assert.Equal(context.ResolveType("T"), Assert.Single(application.Arguments));
			Assert.Same(resolved, context.ResolveType("Box<T>"));

			// Preserve and strengthen the original non-materialization invariant.
			Assert.DoesNotContain("Box<T>", context.StructTypes.Keys);
			Assert.Empty(context.MonomorphizedExtensionDecls);
			Assert.False(context.LayoutService.TryGetLayout(resolved, out _));
		}
		finally
		{
			context.PopGenericScope();
		}
	}

	[Fact]
	public void OpenUnionTypeArgument_ReturnsDependentApplicationWithoutConcreteMaterialization()
	{
		var context = new BindingContext();
		var template = new UnionDeclarationSyntax(
			new TextSpan(0, 0),
			"Maybe",
			new[] { "T" },
			Array.Empty<UnionFieldSyntax>());
		var templateSymbol = new UnionTypeSymbol("Maybe", []);

		context.GenericUnionTemplates["Maybe"] = template;
		context.UnionTypes["Maybe"] = templateSymbol;
		context.PushGenericScope("test", "Maybe", new[] { "T" });
		try
		{
			var resolved = Assert.IsType<UnionTypeSymbol>(context.ResolveType("Maybe<T>"));

			// Before 0.0.21: Assert.Same(templateSymbol, resolved).
			// The old check prevented runtime materialization, but also erased the applied arguments.
			Assert.NotSame(templateSymbol, resolved);
			Assert.NotEqual(templateSymbol.Identity, resolved.Identity);
			var application = Assert.IsType<OpenGenericApplication>(resolved.OpenApplication);
			Assert.Same(templateSymbol, application.Definition);
			Assert.Equal(context.ResolveType("T"), Assert.Single(application.Arguments));
			Assert.Same(resolved, context.ResolveType("Maybe<T>"));

			// Preserve and strengthen the original non-materialization invariant.
			Assert.DoesNotContain("Maybe<T>", context.UnionTypes.Keys);
			Assert.Empty(context.MonomorphizedExtensionDecls);
			Assert.False(context.LayoutService.TryGetLayout(resolved, out _));
		}
		finally
		{
			context.PopGenericScope();
		}
	}
	/// <summary>
	/// Before 0.0.21 every open Pair spelling collapsed to the template and even an unused
	/// parameter could disappear from dependency detection. INC 11.1 requires the full ordered
	/// argument list and its declaring scope to survive without creating runtime instances.
	/// </summary>
	[Fact]
	public void OpenApplications_PreserveArgumentOrderNestedIdentityAndParameterOwner()
	{
		var context = new BindingContext();
		var template = new StructDeclarationSyntax(new TextSpan(0, 0), "Pair", ["T", "U"], []);
		var definition = new StructTypeSymbol("Pair", []);
		context.GenericStructTemplates["Pair"] = template;
		context.StructTypes["Pair"] = definition;

		context.PushGenericScope("struct", "Pair", template.GenericParameters, template);
		try
		{
			definition.PopulateFields([new StructFieldSymbol("First", context.ResolveType("T")!), new StructFieldSymbol("Second", context.ResolveType("U")!)]);
		}
		finally
		{
			context.PopGenericScope();
		}

		context.PushGenericScope("test", "FirstOwner", ["T"]);
		try
		{
			var parameter = context.ResolveType("T");
			var first = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<T, int>"));
			var second = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<int, T>"));
			var nested = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<Pair<T, int>, int>"));

			Assert.NotEqual(first.Identity, second.Identity);
			Assert.NotEqual(first.Identity, nested.Identity);
			Assert.Same(first, context.ResolveType("Pair<T, int>"));
			Assert.Equal(parameter, first.FindField("First")!.Type);
			Assert.Same(TypeSymbol.Int, first.FindField("Second")!.Type);
			Assert.Same(TypeSymbol.Int, second.FindField("First")!.Type);
			Assert.Equal(parameter, second.FindField("Second")!.Type);
			Assert.Same(first, nested.FindField("First")!.Type);

			context.PushGenericScope("test", "SecondOwner", ["T"]);
			try
			{
				var other = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<T, int>"));
				Assert.Equal(first.Name, other.Name);
				Assert.NotEqual(first.Identity, other.Identity);
			}
			finally
			{
				context.PopGenericScope();
			}

			Assert.Same(first, context.ResolveType("Pair<T, int>"));
			Assert.Single(context.StructTypes);
			Assert.Empty(context.MonomorphizedExtensionDecls);
			Assert.False(context.LayoutService.TryGetLayout(first, out _));
		}
		finally
		{
			context.PopGenericScope();
		}
	}

	/// <summary>
	/// The open key may be requested before declaration completion; subsequent member queries
	/// must observe completed definition facts without replacing the dependent identity.
	/// </summary>
	[Fact]
	public void OpenApplication_ObservesCompletedDefinition()
	{
		var context = new BindingContext();
		var template = new StructDeclarationSyntax(new TextSpan(0, 0), "Box", ["T"], []);
		var definition = new StructTypeSymbol("Box", []);
		definition.MarkLayoutIncomplete();
		context.GenericStructTemplates["Box"] = template;
		context.StructTypes["Box"] = definition;
		context.PushGenericScope("struct", "Box", template.GenericParameters, template);
		try
		{
			var application = Assert.IsType<StructTypeSymbol>(context.ResolveType("Box<T>"));
			var identity = application.Identity;
			Assert.Empty(application.Fields);

			definition.PopulateFields([new StructFieldSymbol("Value", context.ResolveType("T")!)]);
			Assert.Same(application, context.ResolveType("Box<T>"));
			Assert.Equal(identity, application.Identity);
			Assert.Equal(context.ResolveType("T"), Assert.Single(application.Fields).Type);
			Assert.False(context.LayoutService.TryGetLayout(application, out _));
		}
		finally
		{
			context.PopGenericScope();
		}
	}

	/// <summary>
	/// Before the 0.0.21 architecture migration, generic delegate resolution returned the
	/// declaration whenever an argument was dependent, losing the applied signature.
	/// INC 11.1 section 8.3 keeps the defining declaration and ordered arguments in the key.
	/// Signature completion remains independent of identity and concrete return eligibility.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void OpenDelegate_PreservesNominalFamilyAndProjectedSignature(bool isNative)
	{
		var context = new BindingContext();
		var convention = isNative ? "C" : null;
		var span = new TextSpan(0, 0);
		var declaration = new DelegateDeclarationSyntax(span, "U", "Transform", ["T", "U"], [], isNative: isNative, callingConvention: convention);
		var definition = new DelegateTypeSymbol("Transform", TypeSymbol.Void, [], declaration.GenericParameters, [], isNative, convention);
		context.GenericDelegateTemplates["Transform"] = declaration;
		context.DelegateTypes["Transform"] = definition;

		context.PushGenericScope("delegate", "Transform", declaration.GenericParameters, declaration);
		try
		{
			var first = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("Transform<T, int>"));
			var second = Assert.IsType<DelegateTypeSymbol>(context.ResolveType("Transform<int, T>"));
			Assert.NotEqual(definition.Identity, first.Identity);
			Assert.NotEqual(first.Identity, second.Identity);
			Assert.Same(definition, first.OpenApplication!.Definition);
			Assert.Same(first, context.ResolveType("Transform<T, int>"));

			// Request identities before the signature is complete, then complete the definition.
			var parameter = context.ResolveType("T")!;
			definition.CompleteSignature(context.ResolveType("U")!, [new ParameterSymbol("value", parameter)]);

			Assert.Same(TypeSymbol.Int, first.ReturnType);
			Assert.Equal(parameter, Assert.Single(first.Parameters).Type);
			Assert.Equal(parameter, second.ReturnType);
			Assert.Same(TypeSymbol.Int, Assert.Single(second.Parameters).Type);
			Assert.Equal(isNative, first.IsNative);
			Assert.Equal(convention, first.CallingConvention);
			Assert.False(first.IsInstantiation);
			Assert.False(context.LayoutService.TryGetLayout(first, out _));
			Assert.Single(context.DelegateTypes);
			Assert.Empty(context.MonomorphizedExtensionDecls);
		}
		finally
		{
			context.PopGenericScope();
		}
	}

	/// <summary>
	/// Before 0.0.21 an open interface or protocol application resolved to its bare definition.
	/// INC 11.1 section 8.3 retains argument order and owner identity independently of conformance.
	/// Resolving a dependent contract must not publish a concrete conformance or physical layout.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void OpenContract_PreservesArgumentsWithoutPublishingConcreteConformance(bool isProtocol)
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		TypeSymbol definition;
		if (isProtocol)
		{
			var declaration = new ProtocolDeclarationSyntax(span, "Contract", ["A", "B"], []);
			var protocol = new ProtocolTypeSymbol("Contract", [], declaration.GenericParameters, null, new HashSet<string>());
			context.ProtocolTemplates["Contract"] = declaration;
			context.ProtocolTypes["Contract"] = protocol;
			definition = protocol;
		}
		else
		{
			var declaration = new InterfaceDeclarationSyntax(span, "Contract", ["A", "B"], []);
			var interfaceType = new InterfaceTypeSymbol("Contract", declaration);
			context.InterfaceTemplates["Contract"] = declaration;
			context.InterfaceTypes["Contract"] = interfaceType;
			definition = interfaceType;
		}

		context.PushGenericScope("test", "Owner", ["T"]);
		try
		{
			var first = Assert.IsAssignableFrom<TypeSymbol>(context.ResolveType("Contract<T, int>"));
			var second = Assert.IsAssignableFrom<TypeSymbol>(context.ResolveType("Contract<int, T>"));
			Assert.NotEqual(definition.Identity, first.Identity);
			Assert.NotEqual(first.Identity, second.Identity);
			Assert.Same(first, context.ResolveType("Contract<T, int>"));
			Assert.Same(definition, first.OpenApplication!.Definition);
			Assert.Equal(context.ResolveType("T"), first.OpenApplication.Arguments[0]);
			Assert.Same(TypeSymbol.Int, first.OpenApplication.Arguments[1]);

			if (isProtocol)
			{
				var protocol = Assert.IsType<ProtocolTypeSymbol>(first);
				Assert.Equal(definition.Name, protocol.TemplateName);
				Assert.Null(protocol.GenericTypeArguments);
				Assert.Single(context.ProtocolTypes);
			}
			else
			{
				var interfaceType = Assert.IsType<InterfaceTypeSymbol>(first);
				Assert.False(interfaceType.IsClosed);
				Assert.Equal(first.OpenApplication.Arguments, interfaceType.TypeArguments);
				Assert.Single(context.InterfaceTypes);
			}

			Assert.Empty(context.Conformance);
			Assert.False(context.LayoutService.TryGetLayout(first, out _));
		}
		finally
		{
			context.PopGenericScope();
		}
	}

	/// <summary>
	/// Identically spelled arguments from independent owners remain distinct even when
	/// nested in a constructed type or wrapped by a reference.
	/// </summary>
	[Fact]
	public void StructuredSubstitution_PreservesDependentArgumentOwner()
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		var declaration = new StructDeclarationSyntax(span, "Pair", ["T", "U"], []);
		var definition = new StructTypeSymbol("Pair", []);
		context.GenericStructTemplates["Pair"] = declaration;
		context.StructTypes["Pair"] = definition;

		context.PushGenericScope("test", "First", ["T"]);
		var first = context.ResolveType("T")!;
		context.PopGenericScope();
		context.PushGenericScope("test", "Second", ["T"]);
		var second = context.ResolveType("T")!;
		context.PopGenericScope();

		var firstSubstitution = context.CreateGenericSubstitution(declaration, declaration.GenericParameters, [first, TypeSymbol.Int]);
		var secondSubstitution = context.CreateGenericSubstitution(declaration, declaration.GenericParameters, [second, TypeSymbol.Int]);
		var firstReference = Assert.IsType<PointerTypeSymbol>(context.ResolveType("ref Pair<T, U>", firstSubstitution));
		var secondReference = Assert.IsType<PointerTypeSymbol>(context.ResolveType("ref Pair<T, U>", secondSubstitution));
		Assert.Equal(firstReference.Name, secondReference.Name);
		Assert.NotEqual(firstReference.Identity, secondReference.Identity);
		Assert.Same(first, firstReference.ReferencedType.OpenApplication!.Arguments[0]);
		Assert.Same(second, secondReference.ReferencedType.OpenApplication!.Arguments[0]);
		Assert.Same(TypeSymbol.Int, firstReference.ReferencedType.OpenApplication.Arguments[1]);
		Assert.Same(firstReference, context.ResolveType("ref Pair<T, U>", firstSubstitution));
		Assert.Single(context.StructTypes);
		Assert.Empty(context.MonomorphizedExtensionDecls);
	}

	/// <summary>
	/// The method's lexical T may shadow an owner T, but their bound parameter
	/// identities retain independent arguments.
	/// </summary>
	[Fact]
	public void StructuredSubstitution_ComposesDistinctOwnerAndMethodParameters()
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		var owner = new StructDeclarationSyntax(span, "Box", ["T"], []);
		var method = new FunctionDeclarationSyntax(span, "T", "Read", ["T"], [], null!);
		context.PushGenericScope("struct", "Box", owner.GenericParameters, owner);
		var ownerParameter = context.ResolveType("T")!.Identity;
		context.PopGenericScope();
		context.PushGenericScope("method", "Read", method.GenericParameters, method);
		var methodParameter = context.ResolveType("T")!.Identity;
		context.PopGenericScope();

		var ownerSubstitution = context.CreateGenericSubstitution(owner, owner.GenericParameters, [TypeSymbol.Int]);
		var methodSubstitution = context.CreateGenericSubstitution(method, method.GenericParameters, [TypeSymbol.Long]);
		var combined = ownerSubstitution.WithInner(methodSubstitution);

		Assert.NotEqual(ownerParameter, methodParameter);
		Assert.True(combined.TryGetArgument(ownerParameter, out var ownerArgument));
		Assert.True(combined.TryGetArgument(methodParameter, out var methodArgument));
		Assert.Same(TypeSymbol.Int, ownerArgument);
		Assert.Same(TypeSymbol.Long, methodArgument);
		Assert.Same(TypeSymbol.Long, context.ResolveType("T", combined));
		Assert.Same(TypeSymbol.Int, context.ResolveType("T", ownerSubstitution));
	}

	/// <summary>
	/// Alias validation is dependent and a finite nested use of the same alias
	/// is not a recursive alias declaration.
	/// </summary>
	[Fact]
	public void GenericAliasValidationDoesNotMaterializeInventedArguments()
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		var box = new StructDeclarationSyntax(span, "Box", ["T"], []);
		context.GenericStructTemplates["Box"] = box;
		context.StructTypes["Box"] = new StructTypeSymbol("Box", []);
		var alias = new TypeAliasDeclarationSyntax(span, "Wrap", "Box<T>", ["T"]);
		context.TypeAliases["Wrap"] = alias;

		var validated = Assert.IsType<StructTypeSymbol>(context.ResolveAliasForValidation("Wrap", alias));
		Assert.NotNull(validated.OpenApplication);
		Assert.Single(context.StructTypes);
		Assert.Empty(context.MonomorphizedExtensionDecls);
		var nested = context.ResolveType("Wrap<Wrap<int>>");
		Assert.NotNull(nested);
		Assert.Empty(context.ReportedAliasCycles);
		Assert.Same(nested, context.ResolveType("Box<Box<int>>"));
	}

	/// <summary>
	/// Same-spelled parameters owned by an enclosing generic type and a method remain distinct
	/// through scope lookup, combined substitution and composite type substitution.
	/// </summary>
	[Fact]
	public void NestedGenericParameterIdentity()
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		var ownerDeclaration = new StructDeclarationSyntax(span, "Outer", ["T"], [new StructFieldSyntax(span, "T", "Value")]);
		var ownerDefinition = new StructTypeSymbol("Outer", []);
		context.GenericStructTemplates["Outer"] = ownerDeclaration;
		context.StructTypes["Outer"] = ownerDefinition;
		var methodDeclaration = new FunctionDeclarationSyntax(span, "T", "Map", ["T"], [], null!);
		var pairDeclaration = new StructDeclarationSyntax(span, "Pair", ["T", "U"],
			[new StructFieldSyntax(span, "T", "First"), new StructFieldSyntax(span, "U", "Second")]);
		var pairDefinition = new StructTypeSymbol("Pair", []);
		context.GenericStructTemplates["Pair"] = pairDeclaration;
		context.StructTypes["Pair"] = pairDefinition;

		context.PushGenericScope("struct", "Outer", ["T"], ownerDeclaration);
		var ownerParameter = context.ResolveType("T")!;
		context.PopGenericScope();
		context.PushGenericScope("method", "Map", ["T"], methodDeclaration);
		var methodParameter = context.ResolveType("T")!;
		context.PopGenericScope();

		Assert.NotEqual(ownerParameter.Identity, methodParameter.Identity);

		var ownerSubstitution = context.CreateGenericSubstitution(ownerDeclaration, ownerDeclaration.GenericParameters, [TypeSymbol.Int]);
		var methodSubstitution = context.CreateGenericSubstitution(methodDeclaration, methodDeclaration.GenericParameters, [TypeSymbol.Long]);
		var combined = ownerSubstitution.WithInner(methodSubstitution);

		Assert.True(combined.TryGetArgument(ownerParameter.Identity, out var ownerArgument));
		Assert.True(combined.TryGetArgument(methodParameter.Identity, out var methodArgument));
		Assert.Same(TypeSymbol.Int, ownerArgument);
		Assert.Same(TypeSymbol.Long, methodArgument);
		Assert.Same(TypeSymbol.Long, context.ResolveType("T", combined));

		var pairSubstitution = context.CreateGenericSubstitution(pairDeclaration, pairDeclaration.GenericParameters, [ownerParameter, methodParameter]);
		var pair = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<T, U>", pairSubstitution));
		Assert.Same(ownerParameter, pair.OpenApplication!.Arguments[0]);
		Assert.Same(methodParameter, pair.OpenApplication.Arguments[1]);

		var substituted = Assert.IsType<StructTypeSymbol>(context.SubstituteType(pair, combined));
		Assert.Equal(context.ResolveType("Pair<int, long>")!.Identity, substituted.Identity);
		Assert.Same(TypeSymbol.Int, substituted.FindField("First")!.Type);
		Assert.Same(TypeSymbol.Long, substituted.FindField("Second")!.Type);

		Assert.Same(methodParameter, context.SubstituteType(methodParameter, ownerSubstitution));
		var partiallySubstituted = Assert.IsType<StructTypeSymbol>(context.SubstituteType(pair, ownerSubstitution));
		Assert.Same(TypeSymbol.Int, partiallySubstituted.OpenApplication!.Arguments[0]);
		Assert.Equal(methodParameter.Identity, partiallySubstituted.OpenApplication.Arguments[1].Identity);
	}

	/// <summary>
	/// Structured substitution preserves nested constructed arguments, aliases and every
	/// pointer, reference, array and slice qualifier without textual type tokens.
	/// </summary>
	[Fact]
	public void StructuredSubstitution_CoversNestedFormsAndQualifiers()
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		var boxDeclaration = new StructDeclarationSyntax(span, "Box", ["T"], [new StructFieldSyntax(span, "T", "Value")]);
		var boxDefinition = new StructTypeSymbol("Box", []);
		context.GenericStructTemplates["Box"] = boxDeclaration;
		context.StructTypes["Box"] = boxDefinition;
		var pairDeclaration = new StructDeclarationSyntax(span, "Pair", ["T", "U"],
			[new StructFieldSyntax(span, "T", "First"), new StructFieldSyntax(span, "U", "Second")]);
		var pairDefinition = new StructTypeSymbol("Pair", []);
		context.GenericStructTemplates["Pair"] = pairDeclaration;
		context.StructTypes["Pair"] = pairDefinition;
		context.TypeAliases["IntBox"] = new TypeAliasDeclarationSyntax(span, "IntBox", "Box<int>", []);

		var substitution = context.CreateGenericSubstitution(pairDeclaration, ["T", "U"], [TypeSymbol.Int, TypeSymbol.String]);
		var boxInt = context.ResolveType("Box<int>")!;
		var boxString = context.ResolveType("Box<string>")!;
		var aliasIntBox = context.ResolveType("IntBox")!;
		Assert.Equal(boxInt.Identity, aliasIntBox.Identity);
		Assert.Equal(boxInt.Identity, context.ResolveType("Box<T>", substitution)!.Identity);

		var nested = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<Box<T>, Box<U>>", substitution));
		Assert.Equal(boxInt.Identity, nested.FindField("First")!.Type.Identity);
		Assert.Equal(boxString.Identity, nested.FindField("Second")!.Type.Identity);
		Assert.NotEqual(nested.FindField("First")!.Type.Identity, nested.FindField("Second")!.Type.Identity);

		var mutableReference = Assert.IsType<PointerTypeSymbol>(context.ResolveType("refvar Box<T>", substitution));
		Assert.True(mutableReference.IsMutable);
		Assert.Equal(boxInt.Identity, mutableReference.ReferencedType.Identity);
		var readonlyReference = Assert.IsType<PointerTypeSymbol>(context.ResolveType("ref Box<T>", substitution));
		Assert.False(readonlyReference.IsMutable);
		Assert.Equal(boxInt.Identity, readonlyReference.ReferencedType.Identity);
		var rawPointer = Assert.IsType<RawPointerTypeSymbol>(context.ResolveType("Box<T>*", substitution));
		Assert.Equal(boxInt.Identity, rawPointer.ElementType.Identity);
		var slice = Assert.IsType<SliceTypeSymbol>(context.ResolveType("Box<T>[]", substitution));
		Assert.Equal(boxInt.Identity, slice.ElementType.Identity);
		var array = Assert.IsType<ArrayTypeSymbol>(context.ResolveType("Box<T>[2]", substitution));
		Assert.Equal(2, array.Size);
		Assert.Equal(boxInt.Identity, array.ElementType.Identity);

		context.PushGenericScope("struct", "Pair", pairDeclaration.GenericParameters, pairDeclaration);
		var ownerFirst = context.ResolveType("T")!;
		var ownerSecond = context.ResolveType("U")!;
		context.PopGenericScope();
		var openSubstitution = context.CreateGenericSubstitution(pairDeclaration, ["T", "U"], [ownerFirst, ownerSecond]);
		var openPair = Assert.IsType<StructTypeSymbol>(context.ResolveType("Pair<Box<T>, Box<U>>", openSubstitution));
		var concretePair = Assert.IsType<StructTypeSymbol>(context.SubstituteType(openPair, substitution));
		Assert.Equal(context.ResolveType("Pair<Box<int>, Box<string>>")!.Identity, concretePair.Identity);
		Assert.Equal(boxInt.Identity, concretePair.FindField("First")!.Type.Identity);
		Assert.Equal(boxString.Identity, concretePair.FindField("Second")!.Type.Identity);
	}

	/// <summary>
	/// Open applications with distinct dependent arguments remain distinct from each other and
	/// from the bare definition without demanding concrete layout or materialization.
	/// </summary>
	[Fact]
	public void OpenTypeDistinctArguments()
	{
		var context = new BindingContext();
		var span = new TextSpan(0, 0);
		var declaration = new StructDeclarationSyntax(span, "Box", ["T"], []);
		var definition = new StructTypeSymbol("Box", []);
		context.GenericStructTemplates["Box"] = declaration;
		context.StructTypes["Box"] = definition;

		context.PushGenericScope("struct", "FirstOwner", ["T"]);
		var first = Assert.IsType<StructTypeSymbol>(context.ResolveType("Box<T>"));
		context.PushGenericScope("struct", "SecondOwner", ["T"]);
		var second = Assert.IsType<StructTypeSymbol>(context.ResolveType("Box<T>"));

		Assert.NotEqual(definition.Identity, first.Identity);
		Assert.NotEqual(definition.Identity, second.Identity);
		Assert.NotEqual(first.Identity, second.Identity);
		Assert.NotSame(first, second);
		Assert.NotEqual(first.OpenApplication!.Arguments[0].Identity, second.OpenApplication!.Arguments[0].Identity);
		Assert.Single(context.StructTypes);
		Assert.Empty(context.MonomorphizedExtensionDecls);
		Assert.False(context.LayoutService.TryGetLayout(first, out _));
		Assert.False(context.LayoutService.TryGetLayout(second, out _));

		context.PopGenericScope();
		context.PopGenericScope();
	}

}
