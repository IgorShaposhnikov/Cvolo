using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// Validates compiler-recognized intrinsic declarations and intrinsic expression forms.
/// </summary>
/// <remarks>
/// This service centralizes the existing <c>[Intrinsic]</c> declaration marker together with
/// <c>nameof</c> and <c>typeof</c> semantic checks. It reuses the active expression validator through
/// callbacks and does not introduce a separate AST traversal.
/// </remarks>
internal sealed class IntrinsicValidator(
	BindingContext context,
	Action<ExpressionSyntax, SymbolTable> validateExpression,
	Func<ExpressionSyntax, SymbolTable, TypeSymbol?> getExpressionType,
	Func<ExpressionSyntax, string?> getBaseIdentifierName)
{
	/// <summary>
	/// Returns whether a bodyless function is decorated with one of the accepted intrinsic markers.
	/// </summary>
	public bool IsIntrinsicDeclaration(FunctionDeclarationSyntax function)
	{
		return function.Attributes.Any(attribute =>
			attribute.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute");
	}

	/// <summary>
	/// Validates a <c>nameof</c> expression and its static or runtime member target.
	/// </summary>
	public void ValidateNameof(NameofExpressionSyntax nameofExpression, SymbolTable scope)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		var argument = nameofExpression.Argument;
		context.FactsWriter.NameofValues.Remove(nameofExpression);

		if (GetNameofFoldedName(argument) is not { } foldedName)
		{
			var message = "Operator `nameof` cannot be applied to an expression with an empty identifier node.";
			context.Diagnostics.Report(
				currentFileContext,
				nameofExpression.Span,
				message,
				DiagnosticIds.NameofExpressionInvalid);

			return;
		}

		// A static or type receiver such as `nameof(StructName.Field)` must not bind the base as a variable.
		var handledStaticReceiver = TryHandleStaticNameofReceiver(
			nameofExpression,
			argument,
			foldedName,
			scope,
			currentFileContext);
		if (handledStaticReceiver)
			return;

		// A bare type name such as `nameof(Point)` needs no instance binding.
		if (!IsBareTypeName(argument, scope))
		{
			validateExpression(argument, scope);
		}

		if (argument is MemberAccessExpressionSyntax memberAccess)
		{
			if (getExpressionType(memberAccess, scope) is null)
			{
				ReportInvalidNameof(currentFileContext, memberAccess.Span, memberAccess.MemberName);

				return;
			}
		}
		else if (argument is IdentifierExpressionSyntax identifier)
		{
			if (IsUnresolvedIdentifier(identifier, scope))
			{
				ReportInvalidNameof(currentFileContext, identifier.Span, identifier.Name);

				return;
			}
		}

		context.FactsWriter.NameofValues[nameofExpression] = foldedName;
	}

	/// <summary>
	/// Handles a <c>nameof</c> argument whose receiver names a static type instead of a variable.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the argument used a static type receiver and was handled;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private bool TryHandleStaticNameofReceiver(
		NameofExpressionSyntax nameofExpression,
		ExpressionSyntax argument,
		string foldedName,
		SymbolTable scope,
		CompilationContext currentFileContext)
	{
		if (argument is not MemberAccessExpressionSyntax member)
			return false;

		var baseName = getBaseIdentifierName(member.Expression);
		if (baseName is null)
			return false;

		if (scope.Lookup(baseName) is VariableSymbol)
			return false;

		if (context.ResolveType(baseName) is not { } staticType)
			return false;

		if (!TryValidateStaticNameof(staticType, member))
		{
			ReportInvalidNameof(currentFileContext, member.Span, member.MemberName);

			return true;
		}

		context.FactsWriter.NameofValues[nameofExpression] = foldedName;

		return true;
	}

	/// <summary>
	/// Returns whether a <c>nameof</c> argument is a bare type name that needs no expression validation.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the identifier does not name a variable and resolves as a type;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private bool IsBareTypeName(ExpressionSyntax argument, SymbolTable scope)
	{
		if (argument is not IdentifierExpressionSyntax identifier)
			return false;

		if (scope.Lookup(identifier.Name) is VariableSymbol)
			return false;

		return context.ResolveType(identifier.Name) is not null;
	}

	/// <summary>
	/// Returns whether an identifier is neither a variable nor a resolvable type in the nameof scope.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the identifier cannot be resolved as a variable or type;
	/// otherwise <see langword="false"/>.
	/// </returns>
	private bool IsUnresolvedIdentifier(IdentifierExpressionSyntax identifier, SymbolTable scope)
	{
		if (scope.Lookup(identifier.Name) is VariableSymbol)
			return false;

		return context.ResolveType(identifier.Name) is null;
	}

	/// <summary>
	/// Reports the shared invalid-symbol diagnostic for an unresolved <c>nameof</c> argument.
	/// </summary>
	private void ReportInvalidNameof(CompilationContext currentFileContext, TextSpan span, string name)
	{
		var message = $"The name {name} does not exist in the current context. Cannot evaluate `nameof`.";
		context.Diagnostics.Report(
			currentFileContext,
			span,
			message,
			DiagnosticIds.NameofInvalidSymbolError);
	}

	/// <summary>
	/// Validates that a <c>typeof</c> expression names a known semantic type.
	/// </summary>
	public void ValidateTypeof(TypeofExpressionSyntax typeofExpression)
	{
		context.FactsWriter.TypeofConstants.Remove(typeofExpression);

		if (context.ResolveType(typeofExpression.TypeName) is not { } subject)
		{
			var currentFileContext = context.FileContexts[context.CurrentUnit!];
			var message = $"Type {typeofExpression.TypeName} could not be found. Cannot evaluate `typeof`.";
			context.Diagnostics.Report(
				currentFileContext,
				typeofExpression.Span,
				message,
				DiagnosticIds.TypeofInvalidTypeError);

			return;
		}

		if (context.ResolveType("Type") is { } descriptor)
		{
			var name = typeofExpression.TypeName;
			context.FactsWriter.TypeofConstants[typeofExpression] = new TypeofConstant(
				descriptor,
				subject.Identity,
				name,
				TypeofConstant.ComputeId(name));
		}
	}

	/// <summary>
	/// Returns the statically foldable name represented by a <c>nameof</c> argument.
	/// </summary>
	private static string? GetNameofFoldedName(ExpressionSyntax expression)
	{
		return expression switch
		{
			IdentifierExpressionSyntax identifier => identifier.Name,
			MemberAccessExpressionSyntax member => member.MemberName,
			_ => null
		};
	}

	/// <summary>
	/// Validates a static <c>nameof</c> member path against a semantic aggregate or enum type.
	/// </summary>
	private static bool TryValidateStaticNameof(TypeSymbol type, MemberAccessExpressionSyntax member)
	{
		var segments = new List<string>();
		ExpressionSyntax current = member;

		while (current is MemberAccessExpressionSyntax nestedMember)
		{
			segments.Insert(0, nestedMember.MemberName);
			current = nestedMember.Expression;
		}

		if (current is not IdentifierExpressionSyntax)
			return false;

		var currentType = type;

		foreach (var segment in segments)
		{
			currentType = currentType switch
			{
				StructTypeSymbol structType => structType.FindField(segment)?.Type,
				UnionTypeSymbol unionType => unionType.FindField(segment)?.Type,
				EnumTypeSymbol enumType => enumType.FindVariant(segment) is null ? null : TypeSymbol.Int,
				_ => null
			};

			if (currentType is null)
				return false;
		}

		return true;
	}
}
