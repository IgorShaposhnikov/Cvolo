using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lowers the controlled scalar vertical slice from already selected HIR.
/// No lookup, syntax rewriting or source type inference is performed.
/// Unimplemented operation families cannot publish a partial graph.
/// </summary>
internal sealed class MirLowerer
{
	private sealed class UnsupportedOperation(HirOrigin origin, string reason) : Exception(reason)
	{
		internal HirOrigin Origin { get; } = origin;
	}

	private readonly HirBody _source;
	private readonly MirBuilder _builder;

	private MirLowerer(HirBody source)
	{
		_source = source;
		_builder = new MirBuilder(source);
	}

	internal static MirLoweringResult Lower(HirBodyResult input)
	{
		if (input is HirUnavailableBody unavailable)
			return new MirUnavailableBody(MirUnavailableKind.UnavailableHir, unavailable.Origin, unavailable.Kind.ToString(), unavailable);

		if (input is not HirConcreteBody concrete)
			throw new ArgumentException("Unknown HIR result.", nameof(input));

		var body = concrete.Body;
		if (!HirVerifier.IsValid(body))
			return new MirUnavailableBody(MirUnavailableKind.InvalidHir, body.Root.Origin, "Invalid concrete HIR.");

		if (!SupportsSignature(body.Signature) || body.Locals.Any(local => local.IsHeapAllocated || !ScalarPrimitiveFacts.IsScalar(local.Type))
			|| body.Receiver is not null || body.NativeExport is not null || body.LambdaOrigin is not null
			|| body.ForwardingThunk is not null || body.ConstructorOwner is not null || body.DestructorOwner is not null || body.AllowsUnsafe)
		{
			return new MirUnavailableBody(MirUnavailableKind.UnsupportedOperation, body.Root.Origin, "Non-scalar body contract.");
		}

		try
		{
			var graph = new MirLowerer(body).Build();
			if (!MirStructuralVerifier.IsValid(graph))
				return new MirUnavailableBody(MirUnavailableKind.InvalidGraph, body.Root.Origin, "Lowered graph failed structural verification.");

			return new MirLoweredBody(graph);
		}
		catch (UnsupportedOperation error)
		{
			return new MirUnavailableBody(MirUnavailableKind.UnsupportedOperation, error.Origin, error.Message);
		}
	}

	internal static bool SupportsSignature(HirSignature signature)
	{
		return !signature.Parameters.IsDefault && (ScalarPrimitiveFacts.IsScalar(signature.ReturnType) || signature.ReturnType.Equals(TypeSymbol.Void.Identity))
			&& signature.Parameters.All(parameter => parameter.PassingMode == HirPassingMode.Value && ScalarPrimitiveFacts.IsScalar(parameter.Type));
	}

	internal static bool SupportsCall(HirCallSelection selection)
	{
		return !selection.Arguments.IsDefault && SupportsSignature(selection.Signature) && selection.IsValid()
			&& selection.Kind is (CallableKind.Free or CallableKind.Associated) && selection.ReceiverParameterCount == 0 && !selection.IsDelegate
			&& !selection.IsNative && !selection.IsVariadic && selection.Intrinsic is null;
	}

	private MirBody Build()
	{
		_builder.AddScope(_source.Root, null);
		var entry = _builder.CreateBlock(_source.Root.Id);
		_builder.SelectBlock(entry);
		LowerRegion(_source.Root);

		if (_builder.Current is not null)
		{
			if (!_source.Signature.ReturnType.Equals(TypeSymbol.Void.Identity))
				throw new UnsupportedOperation(_source.Root.Origin, "Non-void fallthrough.");

			_builder.Terminate(new MirReturn(_source.Root.Origin, null, _builder.ExitPath()));
		}

		return _builder.Freeze(entry);
	}

	private void LowerRegion(HirRegion region)
	{
		if (!region.OwnedCleanup.IsEmpty)
			throw new UnsupportedOperation(region.Origin, "Owning scope requires cleanup elaboration.");

		foreach (var id in region.Statements)
		{
			var operation = _source.GetOperation(id);
			if (_builder.Current is null)
				throw new UnsupportedOperation(operation.Origin, "Unreachable statement lowering is not supported in this slice.");

			switch (operation)
			{
				case HirDeclaration declaration:
					_builder.Append(new MirStorageBegin(declaration.Origin, declaration.Local));
					if (declaration.Initializer is { } initializer)
					{
						var value = LowerValue(initializer);
						_builder.Append(new MirInitialize(declaration.Origin, declaration.Local, value));
					}

					break;

				case HirAssignment assignment when !assignment.RebindsReference:
				{
					var place = LowerPlace(assignment.Place);
					var value = LowerValue(assignment.Value);
					_builder.Append(new MirStore(assignment.Origin, place, value));
					break;
				}

				case HirExpressionStatement statement:
					LowerValue(statement.Value);
					break;

				case HirDiscard discard:
					LowerValue(discard.Value);
					break;

				case HirReturn returned:
				{
					MirValueId? value = returned.Value is { } operand ? LowerValue(operand) : null;
					_builder.Terminate(new MirReturn(returned.Origin, value, _builder.ExitPath()));
					break;
				}

				case HirIf conditional when conditional.PatternBinding is null:
					LowerIf(conditional, region.Id);
					break;

				case HirBlock block when !block.IsBreakTarget && !block.IsUnsafe && block.StreamInterpolationSegmentCount is null:
					LowerBlock(block, region.Id);
					break;

				default:
					throw Unsupported(operation);
			}
		}
	}

	private void LowerIf(HirIf conditional, HirRegionId scope)
	{
		var condition = LowerValue(conditional.Condition);
		_builder.AddScope(conditional.Then, scope);
		var thenEntry = _builder.CreateBlock(conditional.Then.Id);

		if (conditional.Else is not { } alternative)
		{
			var join = _builder.CreateBlock(scope);
			_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(thenEntry), _builder.Edge(join)));
			_builder.SelectBlock(thenEntry);
			LowerRegion(conditional.Then);
			if (_builder.Current is not null)
				_builder.Terminate(new MirGoto(conditional.Origin, _builder.Edge(join)));

			_builder.SelectBlock(join);
			return;
		}

		_builder.AddScope(alternative, scope);
		var elseEntry = _builder.CreateBlock(alternative.Id);
		_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(thenEntry), _builder.Edge(elseEntry)));

		_builder.SelectBlock(thenEntry);
		LowerRegion(conditional.Then);
		var thenExit = _builder.Current;

		_builder.SelectBlock(elseEntry);
		LowerRegion(alternative);
		var elseExit = _builder.Current;

		if (thenExit is null && elseExit is null)
			return;

		var continuation = _builder.CreateBlock(scope);
		if (thenExit is { } thenBlock)
		{
			_builder.SelectBlock(thenBlock);
			_builder.Terminate(new MirGoto(conditional.Origin, _builder.Edge(continuation)));
		}

		if (elseExit is { } elseBlock)
		{
			_builder.SelectBlock(elseBlock);
			_builder.Terminate(new MirGoto(conditional.Origin, _builder.Edge(continuation)));
		}

		_builder.SelectBlock(continuation);
	}

	private void LowerBlock(HirBlock block, HirRegionId scope)
	{
		_builder.AddScope(block.Body, scope);
		var entry = _builder.CreateBlock(block.Body.Id);
		_builder.Terminate(new MirGoto(block.Origin, _builder.Edge(entry)));
		_builder.SelectBlock(entry);
		LowerRegion(block.Body);
		if (_builder.Current is null)
			return;

		var continuation = _builder.CreateBlock(scope);
		_builder.Terminate(new MirGoto(block.Origin, _builder.Edge(continuation)));
		_builder.SelectBlock(continuation);
	}

	private MirPlaceId LowerPlace(HirOperationId id)
	{
		var operation = _source.GetOperation(id);
		if (operation is HirLocalPlace local)
			return _builder.AppendPlace(new MirLocalAddress(local.Origin, local.Type, local.IsWritable, local.Local));

		throw Unsupported(operation);
	}

	private MirValueId LowerValue(HirOperationId id)
	{
		var operation = _source.GetOperation(id);
		switch (operation)
		{
			case HirInteger literal:
				return _builder.AppendValue(new MirIntegerConstant(literal.Origin, literal.Type, literal.Value));

			case HirLayoutConstant layout:
				return _builder.AppendValue(new MirIntegerConstant(layout.Origin, layout.Type, layout.Value));

			case HirBoolean literal:
				return _builder.AppendValue(new MirBooleanConstant(literal.Origin, literal.Type, literal.Value));

			case HirFloating literal:
				return _builder.AppendValue(new MirFloatingConstant(literal.Origin, literal.Type, literal.Bits));

			case HirCharacter literal:
				return _builder.AppendValue(new MirCharacterConstant(literal.Origin, literal.Type, literal.Value));

			case HirDefault argument:
				return _builder.AppendValue(new MirDefaultConstant(argument.Origin, argument.Type, argument.Value));

			case HirLocalReference local:
			{
				var storage = _source.Locals[local.Local.Ordinal];
				var place = _builder.AppendPlace(new MirLocalAddress(local.Origin, local.Type, storage.IsMutable, local.Local));
				return _builder.AppendValue(new MirRead(local.Origin, local.Type, place));
			}

			case HirLoad load:
				return _builder.AppendValue(new MirRead(load.Origin, load.Type, LowerPlace(load.Place)));

			case HirIntegerConversion conversion:
				return _builder.AppendValue(new MirIntegerConvert(conversion.Origin, conversion.Type, conversion.SourceType, LowerValue(conversion.Operand)));

			case HirUnary unary when unary.Selection.Kind != ScalarUnaryKind.NumericCast:
				return _builder.AppendValue(new MirScalarUnary(unary.Origin, unary.Type, unary.Selection, LowerValue(unary.Operand)));

			case HirBinary binary when binary.EdgeChecks == default && ScalarPrimitiveFacts.IsScalar(binary.OperationType)
				&& binary.Builtin is not (BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr):
			{
				var left = LowerValue(binary.Left);
				var right = LowerValue(binary.Right);
				return _builder.AppendValue(new MirScalarBinary(binary.Origin, binary.Type, binary.OperationType, binary.Operator,
					binary.Builtin, left, right, binary.UseUnsignedIntegerSemantics));
			}

			case HirCall call when SupportsCall(call.Selection):
			{
				var arguments = ImmutableArray.CreateBuilder<MirValueId>(call.Arguments.Length);
				foreach (var argument in call.Arguments)
				{
					arguments.Add(LowerValue(argument));
				}

				return _builder.AppendValue(new MirInvoke(call.Origin, call.Type, call.Selection, arguments.MoveToImmutable()));
			}

			default:
				throw Unsupported(operation);
		}
	}

	private static UnsupportedOperation Unsupported(HirOperation operation)
	{
		return new UnsupportedOperation(operation.Origin, operation.GetType().Name);
	}
}
