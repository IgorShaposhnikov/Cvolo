using System.Collections.Immutable;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Lifts the admitted scalar binding product into body-local typed operations.
/// Only completed ordinary binding or its validated replay may enter here.
/// This adapter does not select overloads or infer types for unsupported nodes.
/// </summary>
internal sealed class ScalarHirBuilder(BindingContext context, string filePath)
{
	private readonly HirBodyRevision _revision = new();
	private readonly List<HirOperation> _operations = [];
	private readonly List<HirLocal> _locals = [];
	private readonly Dictionary<string, HirLocal> _scope = new(StringComparer.Ordinal);
	private readonly Dictionary<CallExpressionSyntax, HirOperationId> _calls = new(ReferenceEqualityComparer.Instance);

	internal sealed record Publication(HirBody Body, ImmutableDictionary<CallExpressionSyntax, HirOperationId> Calls);

	internal Publication? Build(FunctionDeclarationSyntax declaration, FunctionSymbol callable)
	{
		if (callable.DeclaredParameterStart != 0 || callable.Parameters.Count != declaration.Parameters.Count
			|| callable.Parameters.Any(parameter => !IsScalar(parameter.Type))
			|| (!IsScalar(callable.ReturnType) && callable.ReturnType != TypeSymbol.Void))
			return null;

		for (var index = 0; index < callable.Parameters.Count; index++)
		{
			var parameter = callable.Parameters[index];
			if (!AddLocal(parameter.Name, parameter.Type, declaration.Parameters[index], true, false, out _))
				return null;
		}

		var statements = ImmutableArray.CreateBuilder<HirOperationId>();
		foreach (var statement in declaration.Body.Statements)
		{
			if (BindStatement(statement) is not { } operation)
				return null;

			statements.Add(operation);
		}

		var body = new HirBody(_revision, Signature(callable), [.. _locals],
			new HirRegion(Origin(declaration.Body), statements.ToImmutable()), [.. _operations]);
		if (!HirVerifier.IsValid(body))
			return null;

		return new Publication(body, _calls.ToImmutableDictionary(ReferenceEqualityComparer.Instance));
	}

	private static bool IsScalar(TypeSymbol type)
	{
		return type == TypeSymbol.Int || type == TypeSymbol.Bool;
	}

	private HirOrigin Origin(SyntaxNode syntax)
	{
		return new HirOrigin(filePath, syntax.Span);
	}

	private HirOperationId NextId()
	{
		return new HirOperationId(_revision, _operations.Count);
	}

	private T Add<T>(T operation) where T : HirOperation
	{
		_operations.Add(operation);
		return operation;
	}

	private bool AddLocal(string name, TypeSymbol type, SyntaxNode syntax, bool isParameter, bool isMutable, out HirLocal local)
	{
		local = new HirLocal(new HirLocalId(_revision, _locals.Count), type.Identity, Origin(syntax), isParameter, isMutable);
		if (!_scope.TryAdd(name, local))
			return false;

		_locals.Add(local);
		return true;
	}

	private HirSignature Signature(FunctionSymbol callable)
	{
		return new HirSignature(context.GetSelectedCallableIdentity(callable), callable.Name, callable.ReturnType.Identity,
			[.. callable.Parameters.Select(parameter => new HirParameter(parameter.Type.Identity, parameter.DefaultArgument))]);
	}

	private HirOperationId? BindStatement(SyntaxNode statement)
	{
		switch (statement)
		{
			case VariableDeclarationSyntax { Initializer: { } initializer } declaration:
			{
				if (!context.VariableSymbols.TryGetValue(declaration, out var symbol) || !IsScalar(symbol.Type)
					|| BindValue(initializer) is not { } value || !value.Type.Equals(symbol.Type.Identity)
					|| !AddLocal(symbol.Name, symbol.Type, declaration, false, symbol.IsMutable, out var local))
					return null;

				return Add(new HirDeclaration(NextId(), Origin(statement), local.Id, value.Id)).Id;
			}

			case ReturnStatementSyntax ret:
			{
				var value = ret.Expression is null ? null : BindValue(ret.Expression);
				if (ret.Expression is not null && value is null)
					return null;

				return Add(new HirReturn(NextId(), Origin(ret), value?.Id)).Id;
			}

			case ExpressionStatementSyntax { Expression: CallExpressionSyntax call }:
			{
				if (BindCall(call) is not { } value || !value.Type.Equals(TypeSymbol.Void.Identity))
					return null;

				return Add(new HirExpressionStatement(NextId(), Origin(statement), value.Id)).Id;
			}

			default:
				return null;
		}
	}

	private HirValue? BindValue(ExpressionSyntax expression)
	{
		switch (expression)
		{
			case IntegerLiteralExpressionSyntax integer when TypeSymbol.IntegerLiteralType(integer.Value, integer.LiteralType) == TypeSymbol.Int:
				return Add(new HirInteger(NextId(), Origin(integer), TypeSymbol.Int.Identity, integer.Value));

			case BooleanLiteralExpressionSyntax boolean:
				return Add(new HirBoolean(NextId(), Origin(boolean), TypeSymbol.Bool.Identity, boolean.Value));

			case IdentifierExpressionSyntax identifier when _scope.TryGetValue(identifier.Name, out var local):
				return Add(new HirLocalReference(NextId(), Origin(identifier), local.Type, local.Id));

			case BinaryExpressionSyntax binary:
				return BindBinary(binary);

			case CallExpressionSyntax call:
				return BindCall(call);

			default:
				return null;
		}
	}

	private HirValue? BindBinary(BinaryExpressionSyntax binary)
	{
		if (!context.ResolvedBinaryExpressions.TryGetValue(binary, out var selected) || !selected.IsSuccess
			|| selected.IsUserDefined || selected.HasIntegerEdgeGuards
			|| selected.LeftConversion is not { IsIdentity: true } || selected.RightConversion is not { IsIdentity: true }
			|| selected.ResultType is not { } result || !IsScalar(result)
			|| selected.OperationType is not { } operation || !IsScalar(operation)
			|| BindValue(binary.Left) is not { } left || BindValue(binary.Right) is not { } right)
			return null;

		return Add(new HirBinary(NextId(), Origin(binary), result.Identity, operation.Identity,
			selected.Operator, selected.BuiltinOperatorKind, left.Id, right.Id));
	}

	private HirCall? BindCall(CallExpressionSyntax call)
	{
		if (!context.ResolvedCalls.TryGetValue(call, out var selected) || selected.CallableKind != CallableKind.Free
			|| selected.DeclaredParameterStart != 0 || selected.IsVariadic || selected.IsExtern
			|| selected.IsNativeAbi || selected.IsUnsafeBody || selected.RequiresNoAliasPrecondition
			|| selected.IntrinsicName is not null || selected.Parameters.Any(parameter => !IsScalar(parameter.Type))
			|| (!IsScalar(selected.ReturnType) && selected.ReturnType != TypeSymbol.Void)
			|| context.GetEffectiveCallArguments(call).Count != selected.Parameters.Count)
			return null;

		var selection = context.GetCallSelection(call);
		if (selection is null || selection.Arguments.Length != selected.Parameters.Count || selection.ReceiverParameterCount != 0)
			return null;

		var defaults = context.GetSelectedCallDefaults(call);
		if (call.WrittenArgumentCount + defaults.Count != selected.Parameters.Count)
			return null;

		var arguments = ImmutableArray.CreateBuilder<HirOperationId>();
		for (var index = 0; index < selected.Parameters.Count; index++)
		{
			var parameter = selected.Parameters[index];
			HirValue? argument;
			if (index < call.WrittenArgumentCount)
			{
				argument = BindValue(call.Arguments[index]);
			}
			else
			{
				var omitted = defaults[index - call.WrittenArgumentCount];
				if (omitted != parameter.DefaultArgument)
					return null;

				var origin = new HirOrigin(filePath, call.ArgumentListSpan, index);
				argument = Add(new HirDefault(NextId(), origin, parameter.Type.Identity, omitted));
			}

			if (argument is null || !argument.Type.Equals(parameter.Type.Identity)
				|| selection.Arguments[index].Conversion is null)
				return null;

			arguments.Add(argument.Id);
		}

		var operation = Add(new HirCall(NextId(), Origin(call), selected.ReturnType.Identity, selection, arguments.ToImmutable()));
		if (!_calls.TryAdd(call, operation.Id))
			return null;

		return operation;
	}
}
