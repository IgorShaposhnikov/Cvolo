using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Verifies typed operations and lexical regions without consulting syntax or resolving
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
		var regionIds = new HashSet<HirRegionId>();
		for (var index = 0; index < body.Operations.Length; index++)
		{
			var operation = body.Operations[index];
			if (operation.Id != new HirOperationId(body.Revision, index)
				|| operation.Origin.FilePath != body.Root.Origin.FilePath
				|| (operation is HirDefault) != operation.Origin.DefaultParameter.HasValue)
				return false;

			if (operation is HirValue value && value.Type.IsDependent)
				return false;

			HirOperation? Use(HirOperationId id)
			{
				if (!ReferenceEquals(id.Revision, body.Revision) || id.Ordinal < 0 || id.Ordinal >= index)
					return null;

				uses[id.Ordinal]++;
				return body.Operations[id.Ordinal];
			}

			HirValue? Operand(HirOperationId id)
			{
				return Use(id) as HirValue;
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
						|| !IsValidScalarBinary(binary))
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

				case HirLocalPlace place when Local(place.Local) is { IsMutable: true } local && local.Type.Equals(place.Type):
					break;

				case HirAssignment assignment:
				{
					if (Use(assignment.Place) is not HirLocalPlace destination || Operand(assignment.Value) is not { } assigned
						|| !destination.Type.Equals(assigned.Type) || assignment.Value.Ordinal >= assignment.Place.Ordinal)
						return false;

					break;
				}

				case HirBlock block:
					if (!CheckRegion(block.Body, index))
						return false;

					break;

				case HirIf branch:
					if (Operand(branch.Condition) is not { } condition || !condition.Type.Equals(TypeSymbol.Bool.Identity)
						|| !CheckRegion(branch.Then, index) || branch.Else is { } otherwise && !CheckRegion(otherwise, index))
						return false;

					break;

				case HirWhile loop:
					if (Operand(loop.Condition) is not { } test || !test.Type.Equals(TypeSymbol.Bool.Identity)
						|| !CheckRegion(loop.Body, index))
						return false;

					break;

				case HirFor loop:
					if (Use(loop.Initializer) is not HirDeclaration || Operand(loop.Condition) is not { } forTest
						|| !forTest.Type.Equals(TypeSymbol.Bool.Identity) || !CheckRegion(loop.Body, index)
						|| Use(loop.Increment) is not HirAssignment || loop.Initializer.Ordinal >= loop.Condition.Ordinal
						|| loop.Condition.Ordinal >= loop.Increment.Ordinal
						|| loop.Body.Statements.Any(statement => statement.Ordinal <= loop.Condition.Ordinal || statement.Ordinal >= loop.Increment.Ordinal))
						return false;

					break;

				case HirJump jump when ReferenceEquals(jump.Target.Revision, body.Revision) && jump.Target.Ordinal >= 0:
					break;

				case HirDeclaration declaration:
				{
					var local = Local(declaration.Local);
					if (local is null || local.IsParameter)
						return false;

					if (declaration.Initializer is { } initializer)
					{
						if (Operand(initializer) is not { } initialValue || !local.Type.Equals(initialValue.Type))
							return false;
					}
					else if (!local.IsMutable)
					{
						return false;
					}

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

		if (!CheckRegion(body.Root, body.Operations.Length) || !uses.All(count => count == 1)
			|| !Enumerable.Range(0, regionIds.Count).All(index => regionIds.Contains(new HirRegionId(body.Revision, index))))
			return false;

		return VerifyLexicalScope(body);

		bool CheckRegion(HirRegion region, int owner)
		{
			if (!ReferenceEquals(region.Id.Revision, body.Revision) || region.Id.Ordinal < 0 || !regionIds.Add(region.Id)
				|| region.Origin.FilePath != body.Root.Origin.FilePath || region.Origin.DefaultParameter is not null)
				return false;

			var previous = -1;
			foreach (var statement in region.Statements)
			{
				if (!ReferenceEquals(statement.Revision, body.Revision) || statement.Ordinal <= previous
					|| statement.Ordinal >= owner || body.Operations[statement.Ordinal] is HirValue or HirLocalPlace)
					return false;

				uses[statement.Ordinal]++;
				previous = statement.Ordinal;
			}

			return true;
		}
	}

	/// <summary>
	/// The admitted scalar slice has no conversions or integer edge guards.
	/// Reject mismatched selected kinds, operators and result types instead
	/// of treating every pair of equal operand types as a valid operation.
	/// </summary>
	private static bool IsValidScalarBinary(HirBinary binary)
	{
		var integer = binary.OperationType.Equals(TypeSymbol.Int.Identity);
		var boolean = binary.OperationType.Equals(TypeSymbol.Bool.Identity);
		var intResult = binary.Type.Equals(TypeSymbol.Int.Identity);
		var boolResult = binary.Type.Equals(TypeSymbol.Bool.Identity);

		return binary.Builtin switch
		{
			BuiltinBinaryOperatorKind.IntegerArithmetic => integer && intResult && binary.Operator is "+" or "-" or "*",
			BuiltinBinaryOperatorKind.IntegerBitwise => integer && intResult && binary.Operator is "&" or "|" or "^",
			BuiltinBinaryOperatorKind.IntegerComparison => integer && boolResult && binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=",
			BuiltinBinaryOperatorKind.BooleanComparison => boolean && boolResult && binary.Operator is "==" or "!=",
			BuiltinBinaryOperatorKind.BooleanLogicalAnd => boolean && boolResult && binary.Operator == "&&",
			BuiltinBinaryOperatorKind.BooleanLogicalOr => boolean && boolResult && binary.Operator == "||",
			_ => false
		};
	}

	/// <summary>
	/// Postorder alone cannot prove lexical visibility or control ancestry.
	/// Walk the structured regions with live declaration and target sets;
	/// every nonparameter local must be introduced exactly once.
	/// </summary>
	private static bool VerifyLexicalScope(HirBody body)
	{
		var declared = body.Locals.Where(local => local.IsParameter).Select(local => local.Id).ToHashSet();
		var visible = new HashSet<HirLocalId>(declared);
		var targets = new Dictionary<HirRegionId, bool>();
		return VisitRegion(body.Root) && declared.Count == body.Locals.Length;

		bool VisitRegion(HirRegion region, bool? isLoopTarget = null)
		{
			var introduced = new List<HirLocalId>();
			if (isLoopTarget is { } loop)
				targets.Add(region.Id, loop);

			foreach (var id in region.Statements)
			{
				if (!Visit(id))
					return false;

				if (body.GetOperation(id) is HirDeclaration declaration)
				{
					if (!declared.Add(declaration.Local) || !visible.Add(declaration.Local))
						return false;

					introduced.Add(declaration.Local);
				}
			}

			foreach (var local in introduced)
			{
				visible.Remove(local);
			}

			if (isLoopTarget is not null)
				targets.Remove(region.Id);

			return true;
		}

		bool VisitFor(HirFor loop)
		{
			var declaration = (HirDeclaration)body.GetOperation(loop.Initializer);
			if (!Visit(loop.Initializer) || !declared.Add(declaration.Local) || !visible.Add(declaration.Local))
				return false;

			var valid = Visit(loop.Condition) && VisitRegion(loop.Body, true) && Visit(loop.Increment);
			visible.Remove(declaration.Local);
			return valid;
		}

		bool Visit(HirOperationId id)
		{
			return body.GetOperation(id) switch
			{
				HirLocalReference reference => visible.Contains(reference.Local),
				HirLocalPlace place => visible.Contains(place.Local),
				HirBinary binary => Visit(binary.Left) && Visit(binary.Right),
				HirCall call => call.Arguments.All(Visit),
				HirAssignment assignment => Visit(assignment.Value) && Visit(assignment.Place),
				HirDeclaration { Initializer: { } initializer } => Visit(initializer),
				HirReturn { Value: { } value } => Visit(value),
				HirExpressionStatement statement => Visit(statement.Value),
				HirBlock block => VisitRegion(block.Body, block.IsBreakTarget ? false : null),
				HirIf branch => Visit(branch.Condition) && VisitRegion(branch.Then) && (branch.Else is null || VisitRegion(branch.Else)),
				HirWhile loop => Visit(loop.Condition) && VisitRegion(loop.Body, true),
				HirFor loop => VisitFor(loop),
				HirJump jump => targets.TryGetValue(jump.Target, out var isLoop) && (!jump.IsContinue || isLoop),
				_ => true
			};
		}
	}
}
