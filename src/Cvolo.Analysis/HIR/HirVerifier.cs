using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Verifies the initial scalar vocabulary without consulting syntax or resolving
/// a callable again. Later operation families extend this exhaustive boundary.
/// </summary>
internal static class HirVerifier
{
	internal static bool IsValid(HirBody body)
	{
		if (body.Signature.Callable.IsDependent || body.Signature.ReturnType.IsDependent
			|| body.Locals.Length < body.Signature.Parameters.Length)
			return false;

		for (var index = 0; index < body.Locals.Length; index++)
		{
			var local = body.Locals[index];
			if (local.Id != new HirLocalId(body.Revision, index) || local.Type.IsDependent
				|| local.Origin.FilePath != body.Root.Origin.FilePath || local.Origin.DefaultParameter is not null)
				return false;

			var parameter = index < body.Signature.Parameters.Length;
			if (local.IsParameter != parameter || (parameter && !local.Type.Equals(body.Signature.Parameters[index].Type)))
				return false;
		}

		var uses = new int[body.Operations.Length];
		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			if (operation.Id != new HirOperationId(body.Revision, index)
				|| operation.Origin.FilePath != body.Root.Origin.FilePath
				|| (operation is HirDefault) != operation.Origin.DefaultParameter.HasValue)
				return false;

			if (operation is HirValue value && value.Type.IsDependent)
				return false;

			HirValue? Operand(HirOperationId id)
			{
				if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= index)
					return null;

				uses[id.Ordinal]++;
				return body.Operations[id.Ordinal] as HirValue;
			}

			HirLocal? Local(HirLocalId id)
			{
				if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= body.Locals.Length)
					return null;

				return body.Locals[id.Ordinal];
			}

			switch (operation)
			{
				case HirInteger integer when integer.Type.Equals(TypeSymbol.Int.Identity):
				case HirBoolean boolean when boolean.Type.Equals(TypeSymbol.Bool.Identity):
					break;

				case HirDefault argument when argument.Value.HasValidPayload():
					break;

				case HirLocalReference reference when Local(reference.Local) is { } local && local.Type.Equals(reference.Type):
					break;

				case HirBinary binary:
				{
					var left = Operand(binary.Left);
					var right = Operand(binary.Right);
					if (left is null || right is null || !left.Type.Equals(binary.OperationType) || !right.Type.Equals(binary.OperationType)
						|| binary.Builtin is BuiltinBinaryOperatorKind.None or BuiltinBinaryOperatorKind.Assignment)
						return false;

					break;
				}

				case HirCall call:
				{
					if (!call.Selection.IsValid() || call.Selection.ReceiverParameterCount != 0 || call.Selection.IsDelegate
						|| call.Selection.IsVariadic || call.Signature.Callable.IsDependent || !call.Type.Equals(call.Signature.ReturnType)
						|| call.Arguments.Length != call.Signature.Parameters.Length
						|| call.WrittenArgumentCount < 0 || call.WrittenArgumentCount > call.Arguments.Length)
						return false;

					for (var argumentIndex = 0; argumentIndex < call.Arguments.Length; argumentIndex++)
					{
						var argument = Operand(call.Arguments[argumentIndex]);
						var parameter = call.Signature.Parameters[argumentIndex];
						if (argument is null || !argument.Type.Equals(parameter.Type)
							|| argument.Origin != call.Selection.Arguments[argumentIndex].Origin)
							return false;

						if (argumentIndex < call.WrittenArgumentCount)
						{
							if (argument is HirDefault)
								return false;
						}
						else if (argument is not HirDefault omitted || omitted.Value != parameter.Default
							|| omitted.Origin.DefaultParameter != argumentIndex)
						{
							return false;
						}
					}

					break;
				}

				case HirDeclaration declaration:
				{
					var initializer = Operand(declaration.Initializer);
					var local = Local(declaration.Local);
					if (initializer is null || local is null || local.IsParameter || !local.Type.Equals(initializer.Type))
						return false;

					break;
				}

				case HirReturn ret:
					if (ret.Value is { } returned)
					{
						if (Operand(returned) is not { } result || !result.Type.Equals(body.Signature.ReturnType))
							return false;
					}
					else if (!body.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
					{
						return false;
					}

					break;

				case HirExpressionStatement statement when Operand(statement.Value) is HirCall call && call.Type.Equals(TypeSymbol.Void.Identity):
					break;

				default:
					return false;
			}
		}

		var previous = -1;
		foreach (var statement in body.Root.Statements)
		{
			if (!ReferenceEquals(statement.Revision, body.Revision) || statement.Ordinal <= previous
				|| statement.Ordinal >= body.Operations.Length || body.Operations[statement.Ordinal] is HirValue)
				return false;

			uses[statement.Ordinal]++;
			previous = statement.Ordinal;
		}

		return uses.All(count => count == 1);
	}
}
