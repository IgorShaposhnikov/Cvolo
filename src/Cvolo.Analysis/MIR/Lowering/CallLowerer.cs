using System.Collections.Immutable;
using Cvolo.Analysis.Formatting;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Symbols;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lowers selected calls, generated bodies, operators and formatter
/// operations through explicit MIR invocation and formatting descriptors.
/// </summary>
internal sealed partial class BodyLowerer
{
	/// <summary>
	/// Formatting keeps one sink and streams each evaluated leaf. Tagged
	/// values branch before extraction; neither nested options nor member
	/// formatting are converted to a synthetic concatenated string.
	/// </summary>
	private void LowerConsoleFormat(HirConsoleFormat formatting)
	{
		var formatValue = LowerValue(formatting.Value);
		var sink = CreateFormatSink(formatting.Origin, formatting.Context, null);
		LowerFormatPart(formatting.Origin, sink, formatValue, formatting.Selection);

		if (formatting.Context == FormattingContextKind.ConsoleWriteLine)
		{
			_builder.Append(new MirFormatText(formatting.Origin, sink, "\n"));
		}
	}

	/// <summary>
	/// Lowers each formatter segment into streaming sink writes while preserving source order.
	/// </summary>
	private void LowerFormatterWrite(HirFormatterWrite write)
	{
		var sink = CreateFormatSink(write.Origin, FormattingContextKind.FormatterWrite, write.Receiver);

		foreach (var segment in write.Segments)
		{
			switch (segment)
			{
				case HirFormatterText text:
					_builder.Append(new MirFormatText(write.Origin, sink, text.Text));
					break;

				case HirFormatterValue value:
					LowerFormatPart(write.Origin, sink, LowerValue(value.Value), value.Selection);
					break;

				default:
					throw Unsupported(write);
			}
		}
	}

	/// <summary>
	/// Lowers an interpolation into streaming segments and finishes with a typed format string.
	/// </summary>
	private MirValueId LowerStringInterpolation(HirStringInterpolation interpolation)
	{
		var sink = CreateFormatSink(interpolation.Origin, FormattingContextKind.StringInterpolation, null);

		foreach (var segment in interpolation.Segments)
		{
			switch (segment)
			{
				case HirFormatterText text:
					_builder.Append(new MirFormatText(interpolation.Origin, sink, text.Text));
					break;

				case HirFormatterValue value:
					LowerFormatPart(interpolation.Origin, sink, LowerValue(value.Value), value.Selection);
					break;

				default:
					throw Unsupported(interpolation);
			}
		}

		return _builder.AppendValue(new MirFormatStringFinish(interpolation.Origin, interpolation.Type, sink));
	}

	/// <summary>
	/// Appends and returns one explicit formatting sink for the selected context.
	/// </summary>
	private MirFormatSinkId CreateFormatSink(HirOrigin origin, FormattingContextKind context, HirLocalId? receiver)
	{
		return _builder.AppendFormatSink(new MirFormatSink(origin, context, receiver));
	}

	/// <summary>
	/// Lowers one formatting selection, branching only for option and result payloads.
	/// </summary>
	private void LowerFormatPart(HirOrigin origin, MirFormatSinkId sink, MirValueId value, HirFormattingPlan selection)
	{
		switch (selection)
		{
			case HirOptionFormatting option:
				{
					var scope = _builder.CurrentScope;
					var some = _builder.CreateBlock(scope);
					var none = _builder.CreateBlock(scope);
					var join = _builder.CreateBlock(scope);
					_builder.Terminate(new MirOptionBranch(origin, value, _builder.Edge(some), _builder.Edge(none)));

					_builder.SelectBlock(some);
					var payload = _builder.AppendValue(new MirOptionPayload(origin, option.Payload.Type, value));
					_builder.Append(new MirFormatText(origin, sink, option.Open));
					LowerFormatPart(origin, sink, payload, option.Payload);
					_builder.Append(new MirFormatText(origin, sink, option.Close));
					Goto(origin, join);

					_builder.SelectBlock(none);
					_builder.Append(new MirFormatText(origin, sink, option.NoneText));
					Goto(origin, join);
					_builder.SelectBlock(join);
					break;
				}

			case HirResultFormatting result:
				{
					var scope = _builder.CurrentScope;
					var ok = _builder.CreateBlock(scope);
					var err = _builder.CreateBlock(scope);
					var join = _builder.CreateBlock(scope);
					_builder.Terminate(new MirResultBranch(origin, value, _builder.Edge(ok), _builder.Edge(err)));

					_builder.SelectBlock(ok);
					var success = _builder.AppendValue(new MirResultPayload(origin, result.Success.Type, value, result.OkOrdinal));
					_builder.Append(new MirFormatText(origin, sink, result.Open));
					LowerFormatPart(origin, sink, success, result.Success);
					_builder.Append(new MirFormatText(origin, sink, result.Close));
					Goto(origin, join);

					_builder.SelectBlock(err);
					var error = _builder.AppendValue(new MirResultPayload(origin, result.Error.Type, value, result.ErrOrdinal));
					_builder.Append(new MirFormatText(origin, sink, result.AlternateOpen));
					LowerFormatPart(origin, sink, error, result.Error);
					_builder.Append(new MirFormatText(origin, sink, result.Close));
					Goto(origin, join);
					_builder.SelectBlock(join);
					break;
				}

			case HirPrimitiveFormatting or HirStringFormatting or HirMemberFormatting:
				_builder.Append(new MirFormatPart(origin, sink, value, selection));
				break;

			default:
				throw new UnsupportedOperation(origin, "Unsupported formatting selection.");
		}
	}

	/// <summary>
	/// A callable operator is an ordinary receiverless associated invocation.
	/// HIR already selected its signature and converted its operands; MIR
	/// neither resolves the spelling again nor applies another conversion.
	/// </summary>
	private MirValueId LowerUserOperator(HirOrigin origin, HirSignature signature, params HirOperationId[] operands)
	{
		var arguments = ImmutableArray.CreateBuilder<MirValueId>(operands.Length);
		var effective = ImmutableArray.CreateBuilder<HirCallArgument>(operands.Length);

		for (var index = 0; index < operands.Length; index++)
		{
			var operand = operands[index];
			var parameter = signature.Parameters[index];
			arguments.Add(LowerValue(operand));
			effective.Add(new HirCallArgument(index, parameter.Type, parameter.PassingMode, _source.GetOperation(operand).Origin, null, null));
		}

		var selection = new HirCallSelection(signature, CallableKind.Associated, 0, false, false, false, operands.Length, effective.MoveToImmutable())
		{
			QueryRevision = _source.SourceExtent?.Revision
		};

		return _builder.AppendValue(new MirInvoke(origin, signature.ReturnType, selection, arguments.MoveToImmutable()));
	}

	/// <summary>
	/// The selected receiver address is captured before the effective
	/// argument vector. Constructor destinations are reserved, not read.
	/// </summary>
	private MirValueId LowerCall(HirCall call)
	{
		if (call.Selection.Receiver?.Source.Kind == HirReceiverKind.ConstructorDestination)
			return LowerConstruction(call).Value;

		MirPlaceId? captured = call.ReceiverPlace is { } source ? LowerPlace(source) : null;
		var operands = LowerArguments(call);

		return _builder.AppendValue(new MirInvoke(call.Origin, call.Type, call.Selection, operands) { Receiver = captured });
	}

	/// <summary>
	/// Lowers a constructor-destination call into a construction address and explicit construct invoke.
	/// </summary>
	private (MirValueId Value, MirPlaceId Destination) LowerConstruction(HirCall call)
	{
		if (call.Selection.Receiver?.Source.Kind != HirReceiverKind.ConstructorDestination)
			throw Unsupported(call);

		if (call.ReceiverPlace is not { } receiver)
			throw Unsupported(call);

		if (_source.GetOperation(receiver) is not HirConstructionPlace destination)
			throw Unsupported(call);

		var place = _builder.AppendPlace(new MirConstructionAddress(destination.Origin, destination.Type));
		var arguments = LowerArguments(call);
		var constructValue = _builder.AppendValue(new MirConstruct(call.Origin, call.Type, place, call.Selection, arguments));

		return (constructValue, place);
	}

	/// <summary>
	/// Lowers call arguments in source order into the invocation argument vector.
	/// </summary>
	private ImmutableArray<MirValueId> LowerArguments(HirCall call)
	{
		var arguments = ImmutableArray.CreateBuilder<MirValueId>(call.Arguments.Length);

		foreach (var argument in call.Arguments)
		{
			arguments.Add(LowerValue(argument));
		}

		return arguments.MoveToImmutable();
	}

	/// <summary>
	/// Every generated callable has its own graph revision. Failure to
	/// lower a reachable generated body prevents publication of its parent.
	/// </summary>
	private MirBody LowerGenerated(HirBody source, HirOperation owner)
	{
		var loweringResult = _lowerGenerated is null ? Lower(new HirConcreteBody(source)) : _lowerGenerated(source);
		if (loweringResult is MirLoweredBody lowered)
		{
			return lowered.Body;
		}

		throw new UnsupportedOperation(owner.Origin, ((MirUnavailableBody)loweringResult).Reason);
	}

	/// <summary>
	/// Creates the unsupported-operation signal bound to the exact source operation origin.
	/// </summary>
	private static UnsupportedOperation Unsupported(HirOperation operation)
	{
		return new UnsupportedOperation(operation.Origin, operation.GetType().Name);
	}
}
