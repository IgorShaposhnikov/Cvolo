using System.Collections.Immutable;
using Cvolo.Analysis.HIR;
using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.MIR;

/// <summary>
/// Lowers ordered expressions, places, guards and evaluation recipes from
/// selected HIR into typed MIR descriptors without source re-evaluation.
/// </summary>
internal sealed partial class BodyLowerer
{
	/// <summary>
	/// Evaluates the destination once, reads its old value, then evaluates
	/// the right operand and performs the selected primitive operation.
	/// </summary>
	private void LowerCompound(HirCompoundAssignment compound)
	{
		var place = LowerPlace(compound.Place);
		var destination = ((HirPlace)_source.GetOperation(compound.Place)).Type;
		var old = _builder.AppendValue(new MirRead(compound.Origin, destination, place));
		var left = compound.LeftConversion switch
		{
			BinaryNumericConversionKind.None => old,
			BinaryNumericConversionKind.IntegerWidth => _builder.AppendValue(new MirIntegerConvert(compound.Origin, compound.OperationType, destination, old)),
			BinaryNumericConversionKind.FloatToDouble => _builder.AppendValue(new MirFloatingConvert(compound.Origin, compound.OperationType,
				destination, old, compound.LeftConversion)),
			_ => throw Unsupported(compound)
		};

		var right = LowerValue(compound.Right);
		var result = LowerBinary(compound.Origin, compound.OperationType, compound.OperationType, compound.Operator, compound.Builtin,
			left, right, compound.UseUnsignedIntegerSemantics, compound.EdgeChecks);

		if (!destination.Equals(compound.OperationType))
		{
			result = ScalarPrimitiveFacts.IsInteger(destination)
				? _builder.AppendValue(new MirIntegerConvert(compound.Origin, destination, compound.OperationType, result))
				: _builder.AppendValue(new MirScalarUnary(compound.Origin, destination,
					new ResolvedScalarUnary(ScalarUnaryKind.NumericCast, compound.OperationType, destination), result));
		}

		_builder.Append(new MirStore(compound.Origin, place, result));
	}


	private MirValueId LowerMutation(HirMutation mutation)
	{
		var place = LowerPlace(mutation.Place);
		var old = _builder.AppendValue(new MirRead(mutation.Origin, mutation.Type, place));
		var one = _builder.AppendValue(new MirIntegerConstant(mutation.Origin, mutation.Type, 1));
		var increment = mutation.Selection.Kind is ScalarUnaryKind.PrefixIncrement or ScalarUnaryKind.PostfixIncrement;
		var changed = LowerBinary(mutation.Origin, mutation.Type, mutation.Type, increment ? "+" : "-",
			BuiltinBinaryOperatorKind.IntegerArithmetic, old, one, !ScalarPrimitiveFacts.IsSignedInteger(mutation.Type), default);
		_builder.Append(new MirStore(mutation.Origin, place, changed));
		return mutation.Selection.Kind is ScalarUnaryKind.PostfixIncrement or ScalarUnaryKind.PostfixDecrement ? old : changed;
	}


	private MirValueId LowerBinary(HirOrigin origin, TypeIdentity type, TypeIdentity operationType, string spelling,
		BuiltinBinaryOperatorKind builtin, MirValueId left, MirValueId right, bool unsigned, HirIntegerEdgeChecks checks)
	{
		if (checks != default)
		{
			var scope = _builder.CurrentScope;
			var valid = _builder.CreateBlock(scope);
			var invalid = _builder.CreateBlock(scope);
			_builder.Terminate(new MirIntegerBranch(origin, left, right, checks, _builder.Edge(valid), _builder.Edge(invalid)));
			_builder.SelectBlock(invalid);
			_builder.Terminate(new MirTrap(origin, MirTrapKind.IntegerDomain));
			_builder.SelectBlock(valid);
		}

		return _builder.AppendValue(new MirScalarBinary(origin, type, operationType, spelling, builtin, left, right, unsigned) { EdgeChecks = checks });
	}


	private MirValueId LowerUnary(HirUnary unary)
	{
		var operand = LowerValue(unary.Operand);
		if (unary.Selection.Kind == ScalarUnaryKind.NumericCast && ScalarPrimitiveFacts.IsFloating(unary.Selection.OperandType)
			&& ScalarPrimitiveFacts.IsInteger(unary.Type))
		{
			var scope = _builder.CurrentScope;
			var valid = _builder.CreateBlock(scope);
			var invalid = _builder.CreateBlock(scope);
			_builder.Terminate(new MirFloatCastBranch(unary.Origin, operand, unary.Type, _builder.Edge(valid), _builder.Edge(invalid)));
			_builder.SelectBlock(invalid);
			_builder.Terminate(new MirTrap(unary.Origin, MirTrapKind.FloatingIntegerRange));
			_builder.SelectBlock(valid);
		}

		return _builder.AppendValue(new MirScalarUnary(unary.Origin, unary.Type, unary.Selection, operand));
	}


	/// <summary>
	/// Only the selected arm evaluates; a typed parameter receives its
	/// actual value. No default placeholder is introduced at the join.
	/// </summary>
	private MirValueId LowerConditional(HirConditional conditional)
	{
		var condition = LowerValue(conditional.Condition);
		var scope = _builder.CurrentScope;
		var then = _builder.CreateBlock(scope);
		var otherwise = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirBranch(conditional.Origin, condition, _builder.Edge(then), _builder.Edge(otherwise)));

		_builder.SelectBlock(then);
		Goto(conditional.Origin, join, LowerValue(conditional.Then));
		_builder.SelectBlock(otherwise);
		Goto(conditional.Origin, join, LowerValue(conditional.Else));
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(conditional.Origin, conditional.Type));
	}


	private MirValueId LowerLogical(HirBinary binary)
	{
		var left = LowerValue(binary.Left);
		var scope = _builder.CurrentScope;
		var right = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		var evaluated = _builder.Edge(right);
		var skipped = _builder.Edge(join) with { Arguments = [left] };
		var and = binary.Builtin == BuiltinBinaryOperatorKind.BooleanLogicalAnd;
		_builder.Terminate(new MirBranch(binary.Origin, left, and ? evaluated : skipped, and ? skipped : evaluated));

		_builder.SelectBlock(right);
		Goto(binary.Origin, join, LowerValue(binary.Right));
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(binary.Origin, binary.Type));
	}


	private MirValueId LowerCoalesce(HirCoalesce coalesce)
	{
		var type = ((HirValue)_source.GetOperation(coalesce.Left)).Type;
		if (_source.StorageShapes.GetValueOrDefault(type) is not HirOptionShape shape
			|| shape.IsNpo && coalesce.Mode != CoalesceResultMode.PreserveOptionalOrFallback)
			throw Unsupported(coalesce);

		var option = LowerValue(coalesce.Left);
		var scope = _builder.CurrentScope;
		var some = _builder.CreateBlock(scope);
		var none = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirOptionBranch(coalesce.Origin, option, _builder.Edge(some), _builder.Edge(none)));

		_builder.SelectBlock(some);
		var present = coalesce.Mode == CoalesceResultMode.ExtractPayloadOrFallback
			? _builder.AppendValue(new MirOptionPayload(coalesce.Origin, shape.Payload, option)) : option;
		Goto(coalesce.Origin, join, present);

		_builder.SelectBlock(none);
		if (IsOwned(type))
			_builder.Append(new MirDiscardOwner(coalesce.Origin, option));

		var fallback = LowerValue(coalesce.Right);
		if (coalesce.Mode == CoalesceResultMode.PreserveOptionalOrFallback && coalesce.RightConversion == CoalesceRightConversion.Payload)
			fallback = _builder.AppendValue(new MirTaggedValue(coalesce.Origin, type, shape.SomeOrdinal, fallback));

		Goto(coalesce.Origin, join, fallback);
		_builder.SelectBlock(join);
		return _builder.AppendValue(new MirBlockParameter(coalesce.Origin, coalesce.Type));
	}


	/// <summary>
	/// Only Some extracts a receiver and evaluates member arguments.
	/// Nonvoid chains wrap the selected result once, including an Option
	/// result; void chains join control without a fabricated value.
	/// </summary>
	private MirValueId? LowerOptionalChain(HirOptionalChain chain)
	{
		var receiverType = ((HirValue)_source.GetOperation(chain.Receiver)).Type;
		if (_source.StorageShapes.GetValueOrDefault(receiverType) is not HirOptionShape shape
			|| IsOwned(receiverType))
			throw Unsupported(chain);

		var receiver = LowerValue(chain.Receiver);
		var scope = _builder.CurrentScope;
		var some = _builder.CreateBlock(scope);
		var none = _builder.CreateBlock(scope);
		var join = _builder.CreateBlock(scope);
		_builder.Terminate(new MirOptionBranch(chain.Origin, receiver, _builder.Edge(some), _builder.Edge(none)));

		_builder.SelectBlock(some);
		var payload = _builder.AppendValue(new MirOptionPayload(chain.Origin, shape.Payload, receiver));
		var member = chain.Member switch
		{
			HirOptionalField field => LowerOptionalField(chain, field, shape, payload),
			HirOptionalMethod method => _builder.AppendValue(new MirOptionalInvoke(chain.Origin, chain.MemberType,
				method.Signature, payload, chain.Arguments.Select(LowerValue).ToImmutableArray())),
			HirOptionalDelegate callable => _builder.AppendValue(new MirDelegateInvoke(chain.Origin, chain.MemberType,
				callable.Selection, payload, chain.Arguments.Select(LowerValue).ToImmutableArray(), null)
			{
				CallableAbi = MirDelegatePlanValidator.SafeInvokeDescriptor(callable.Selection.Signature)
			}),
			_ => throw Unsupported(chain)
		};

		if (chain.Type.Equals(TypeSymbol.Void.Identity))
		{
			Goto(chain.Origin, join);
			_builder.SelectBlock(none);
			Goto(chain.Origin, join);
			_builder.SelectBlock(join);

			return null;
		}

		if (_source.StorageShapes.GetValueOrDefault(chain.Type) is not HirOptionShape result)
			throw Unsupported(chain);

		var present = _builder.AppendValue(new MirTaggedValue(chain.Origin, chain.Type, result.SomeOrdinal, member));
		Goto(chain.Origin, join, present);
		_builder.SelectBlock(none);
		var absent = _builder.AppendValue(new MirTaggedValue(chain.Origin, chain.Type, result.NoneOrdinal, null));
		Goto(chain.Origin, join, absent);
		_builder.SelectBlock(join);

		return _builder.AppendValue(new MirBlockParameter(chain.Origin, chain.Type));
	}


	/// <summary>
	/// A tagged copyable payload supplies a value projection. An NPO
	/// supplies the original guarded reference, so field access must read
	/// through its actual place rather than copy the referent.
	/// </summary>
	private MirValueId LowerOptionalField(HirOptionalChain chain, HirOptionalField field, HirOptionShape shape, MirValueId payload)
	{
		if (!shape.IsNpo)
			return _builder.AppendValue(new MirValueField(chain.Origin, chain.MemberType, payload, field.Ordinal));

		var reference = (HirReferenceShape)_source.StorageShapes[shape.Payload];
		var receiver = _builder.AppendPlace(new MirDereferenceAddress(chain.Origin, reference.Referent, reference.IsMutable, payload));
		var address = _builder.AppendPlace(new MirFieldAddress(chain.Origin, chain.MemberType, reference.IsMutable, receiver, field.Ordinal));

		return _builder.AppendValue(new MirRead(chain.Origin, chain.MemberType, address));
	}


	private void LowerAssignment(HirAssignment assignment)
	{
		var place = LowerPlace(assignment.Place);
		var value = LowerValue(assignment.Value);
		if (assignment.RebindsReference)
		{
			_builder.Append(new MirRebindReference(assignment.Origin, place, value));
		}
		else
		{
			_builder.Append(new MirStore(assignment.Origin, place, value));
		}
	}


	/// <summary>
	/// Lowers an ownership transfer into storage reached through a mutable
	/// reference. The destination place is evaluated before the staged value,
	/// matching the HIR evaluation order.
	/// </summary>
	private void LowerOwnedExternalStore(HirOwnedExternalStore store)
	{
		var place = LowerPlace(store.Place);
		var value = LowerValue(store.Value);
		_builder.Append(new MirOwnedExternalStore(store.Origin, place, value));
	}


	/// <summary>
	/// Scalar captures in a cleanup body access the actual invocation
	/// snapshot, not the local that was used to form the registration.
	/// Other locals retain the ordinary lexical storage representation.
	/// </summary>
	private MirPlaceId LowerLocalAddress(HirOrigin origin, TypeIdentity type, bool writable, HirLocalId local)
	{
		if (_activeDefer is { } defer && defer.Captures.Contains(local) && ScalarPrimitiveFacts.IsScalar(type))
		{
			if (writable)
				throw new UnsupportedOperation(origin, "A defer snapshot is readonly.");

			return _builder.AppendPlace(new MirDeferCaptureAddress(origin, type, defer.Action.Id, local));
		}

		return _builder.AppendPlace(new MirLocalAddress(origin, type, writable, local));
	}


	private MirPlaceId LowerPlace(HirOperationId id)
	{
		var operation = _source.GetOperation(id);
		if (operation is HirLocalPlace local)
			return LowerLocalAddress(local.Origin, local.Type, local.IsWritable, local.Local);

		if (operation is HirDereferencePlace dereference)
			return _builder.AppendPlace(new MirDereferenceAddress(dereference.Origin, dereference.Type, dereference.IsWritable,
				LowerValue(dereference.Reference)));

		if (operation is HirFieldPlace field)
		{
			var receiver = LowerPlace(field.Receiver);
			return _builder.AppendPlace(new MirFieldAddress(field.Origin, field.Type, field.IsWritable, receiver, field.FieldOrdinal));
		}

		if (operation is HirUnionPayloadPlace payload)
		{
			var receiver = LowerPlace(payload.Receiver);
			return _builder.AppendPlace(new MirPayloadAddress(payload.Origin, payload.Type, payload.IsWritable, receiver, payload.VariantOrdinal));
		}

		if (operation is HirIndexPlace index)
		{
			var receiver = LowerPlace(index.Receiver);
			var subscript = LowerValue(index.Index);
			if (_source.GetOperation(index.Index) is not HirInteger literal || literal.Value >= (ulong)index.Extent)
				GuardBounds(index.Origin, subscript, index.Extent);

			return _builder.AppendPlace(new MirIndexAddress(index.Origin, index.Type, index.IsWritable, receiver, subscript, index.Extent));
		}

		if (operation is HirSliceIndexPlace sliceIndex)
		{
			var slice = LowerValue(sliceIndex.Slice);
			var sliceSubscript = LowerValue(sliceIndex.Index);
			var length = _builder.AppendValue(new MirSliceLength(sliceIndex.Origin, slice));
			var scope = _builder.CurrentScope;
			var valid = _builder.CreateBlock(scope);
			var invalid = _builder.CreateBlock(scope);
			_builder.Terminate(new MirSliceBoundsBranch(sliceIndex.Origin, slice, sliceSubscript, length, _builder.Edge(valid), _builder.Edge(invalid)));
			_builder.SelectBlock(invalid);
			_builder.Terminate(new MirTrap(sliceIndex.Origin, MirTrapKind.Bounds));
			_builder.SelectBlock(valid);

			return _builder.AppendPlace(new MirSliceAddress(sliceIndex.Origin, sliceIndex.Type, slice, sliceSubscript, length));
		}

		if (operation is HirRawDereferencePlace rawDereference)
			return _builder.AppendPlace(new MirRawDereference(rawDereference.Origin, rawDereference.Type, LowerValue(rawDereference.Pointer)));

		if (operation is HirRawIndexPlace rawIndex)
			return _builder.AppendPlace(new MirRawIndex(rawIndex.Origin, rawIndex.Type, LowerValue(rawIndex.Pointer), LowerValue(rawIndex.Index)));

		if (operation is HirRawUnionFieldPlace rawField)
			return _builder.AppendPlace(new MirRawUnionAddress(rawField.Origin, rawField.Type, rawField.IsWritable, LowerPlace(rawField.Receiver), rawField.FieldOrdinal));

		if (operation is HirGlobalPlace global && _source.GlobalStorage.ContainsKey(global.Global)
			&& MirTypeContracts.SupportsValue(global.Type, _source.StorageShapes))
			return _builder.AppendPlace(new MirGlobalAddress(global.Origin, global.Type, global.IsWritable, global.Global));

		throw Unsupported(operation);
	}


	/// <summary>
	/// Bounds failure is an explicit terminating edge. The success block
	/// retains the same captured index, never a second evaluation.
	/// </summary>
	private void GuardBounds(HirOrigin origin, MirValueId index, int extent)
	{
		var scope = _builder.CurrentScope;
		var valid = _builder.CreateBlock(scope);
		var invalid = _builder.CreateBlock(scope);
		_builder.Terminate(new MirBoundsBranch(origin, index, extent, _builder.Edge(valid), _builder.Edge(invalid)));
		_builder.SelectBlock(invalid);
		_builder.Terminate(new MirTrap(origin, MirTrapKind.Bounds));
		_builder.SelectBlock(valid);
	}


	private void GuardLive(HirOrigin origin, MirPlaceId place)
	{
		var scope = _builder.CurrentScope;
		var live = _builder.CreateBlock(scope);
		var unavailable = _builder.CreateBlock(scope);
		_builder.Terminate(new MirLiveBranch(origin, place, _builder.Edge(live), _builder.Edge(unavailable)));
		_builder.SelectBlock(unavailable);
		_builder.Terminate(new MirTrap(origin, MirTrapKind.UnavailableOwner));
		_builder.SelectBlock(live);
	}


	private MirValueId LowerValue(HirOperationId id)
	{
		var operation = _source.GetOperation(id);
		switch (operation)
		{
			case HirTypeDescriptor descriptor:
				return _builder.AppendValue(new MirTypeDescriptor(descriptor.Origin, descriptor.Type, descriptor.Subject, descriptor.Name, descriptor.NameId));

			case HirEnumUnary unary:
				return _builder.AppendValue(new MirEnumUnary(unary.Origin, unary.Type, unary.Kind, unary.Enum, unary.SourceType, LowerValue(unary.Operand), unary.Mask));

			case HirString literal:
				return _builder.AppendValue(new MirStringConstant(literal.Origin, literal.Type, literal.Value));

			case HirStringView view:
				return _builder.AppendValue(new MirStringView(view.Origin, view.Type, LowerPlace(view.Storage), view.Kind));

			case HirStringComparison comparison:
				return _builder.AppendValue(new MirStringComparison(comparison.Origin, comparison.Operator, LowerValue(comparison.Left), LowerValue(comparison.Right)));

			case HirStringConcatenation concatenation:
				return _builder.AppendValue(new MirStringConcatenation(concatenation.Origin, LowerValue(concatenation.Left), LowerValue(concatenation.Right)));

			case HirStringInterpolation interpolation:
				return LowerStringInterpolation(interpolation);

			case HirRawNull literal:
				return _builder.AppendValue(new MirRawNull(literal.Origin, literal.Type));

			case HirRawAddress address:
				return _builder.AppendValue(new MirRawAddress(address.Origin, address.Type, LowerPlace(address.Place)));

			case HirRawCast cast:
				return _builder.AppendValue(new MirRawCast(cast.Origin, cast.Type, cast.SourceType, LowerValue(cast.Operand), cast.Kind));

			case HirRawBinary binary:
				return _builder.AppendValue(new MirRawBinary(binary.Origin, binary.Type, binary.PointerType, binary.Operator,
					binary.Builtin, LowerValue(binary.Left), LowerValue(binary.Right)));

			case HirRawUnionValue union:
				return _builder.AppendValue(new MirRawUnionValue(union.Origin, union.Type, union.FieldOrdinal, LowerValue(union.Value)));

			case HirFunctionDelegate function:
				return LowerFunctionDelegate(function);

			case HirBoundMethodDelegate method:
				return LowerBoundMethodDelegate(method);

			case HirLambda lambda:
				return LowerLambda(lambda);

			case HirNativeFunctionAddress address:
				return LowerNativeFunctionAddress(address);

			case HirInlineAsm assembly:
				{
					var operands = assembly.Operands.Select(operand => new MirAsmOperand(operand.Name, operand.Constraint, operand.Type,
						operand.Input is { } input ? LowerValue(input) : null, operand.Output)).ToImmutableArray();
					return _builder.AppendValue(new MirInlineAsm(assembly.Origin, assembly.Type, assembly.Template, operands, assembly.Clobbers, assembly.Options));
				}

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

			case HirFormDefault formation:
				return _builder.AppendValue(new MirFormDefault(formation.Origin, formation.Type, formation.Formation));

			case HirLocalReference local:
				{
					var storage = _source.Locals[local.Local.Ordinal];
					var place = LowerLocalAddress(local.Origin, local.Type, storage.IsMutable, local.Local);
					var borrowOnly = MirTypeContracts.IsOwned(local.Type, _source.StorageShapes)
						&& !local.Type.Equals(TypeSymbol.String.Identity);
					return _builder.AppendValue(new MirRead(local.Origin, local.Type, place) { BorrowOnly = borrowOnly });
				}

			case HirLoad load:
				{
					var borrowOnly = MirTypeContracts.IsOwned(load.Type, _source.StorageShapes)
						&& !load.Type.Equals(TypeSymbol.String.Identity);
					return _builder.AppendValue(new MirRead(load.Origin, load.Type, LowerPlace(load.Place)) { BorrowOnly = borrowOnly });
				}

			case HirSliceFromArray view:
				return _builder.AppendValue(new MirSliceView(view.Origin, view.Type, LowerPlace(view.Array), view.Extent));

			case HirSliceLength length:
				return _builder.AppendValue(new MirSliceLength(length.Origin, LowerValue(length.Slice)));

			case HirStringLength length:
				return _builder.AppendValue(new MirStringLength(length.Origin, LowerValue(length.Value)));

			case HirStringClone clone:
				return _builder.AppendValue(new MirStringClone(clone.Origin, LowerValue(clone.Value)));

			case HirStringAsCString cString:
				return _builder.AppendValue(new MirStringAsCString(cString.Origin, cString.Type, LowerValue(cString.Value)));

			case HirStringAsUtf8Pointer utf8Pointer:
				return _builder.AppendValue(new MirStringAsUtf8Pointer(utf8Pointer.Origin, utf8Pointer.Type, LowerValue(utf8Pointer.Value)));

			case HirStringTryAsCString tryAsCString:
				return _builder.AppendValue(new MirStringTryAsCString(tryAsCString.Origin, tryAsCString.Type, LowerValue(tryAsCString.Value)));

			case HirStringByteView byteView:
				return _builder.AppendValue(new MirStringByteView(byteView.Origin, byteView.Type, LowerValue(byteView.Value), byteView.AsNChar));

			case HirStringScalarAt scalarAt:
				return _builder.AppendValue(new MirStringScalarAt(scalarAt.Origin, LowerValue(scalarAt.Value), LowerValue(scalarAt.Index)));

			case HirBorrow borrow:
				{
					var place = LowerPlace(borrow.Place);
					if (_source.GetOperation(borrow.Place) is HirIndexPlace index && IsOwned(index.Type)
						&& (borrow.CapturesIndex || _source.GetOperation(index.Index) is not HirInteger))
						GuardLive(borrow.Origin, place);

					if (!borrow.CapturesIndex)
						return _builder.AppendValue(new MirBorrow(borrow.Origin, borrow.Type, place, borrow.IsMutable));

					var conflicts = ImmutableArray.CreateBuilder<MirValueId>();
					foreach (var prior in borrow.ConflictingLoans)
					{
						if (!_capturedLoans.TryGetValue(prior, out var captured))
							throw Unsupported(borrow);

						conflicts.Add(captured);
					}

					var selected = conflicts.ToImmutable();
					if (!selected.IsEmpty)
					{
						var scope = _builder.CurrentScope;
						var disjoint = _builder.CreateBlock(scope);
						var conflict = _builder.CreateBlock(scope);
						_builder.Terminate(new MirIndexConflictBranch(borrow.Origin, place, borrow.IsMutable, selected,
							_builder.Edge(disjoint), _builder.Edge(conflict)));
						_builder.SelectBlock(conflict);
						_builder.Terminate(new MirTrap(borrow.Origin, MirTrapKind.IndexConflict));
						_builder.SelectBlock(disjoint);
					}

					var loan = _builder.AppendValue(new MirBorrow(borrow.Origin, borrow.Type, place, borrow.IsMutable)
					{
						CapturesIndex = true,
						ConflictingLoans = selected
					});
					_capturedLoans.Add(borrow.Id, loan);
					return loan;
				}

			case HirReferenceQualification qualification:
				return _builder.AppendValue(new MirQualifyReference(qualification.Origin, qualification.Type, qualification.SourceType,
					LowerValue(qualification.Operand)));

			case HirOwnedMove move:
				{
					var place = LowerPlace(move.Place);
					if (move.RuntimeSelected)
						GuardLive(move.Origin, place);

					return _builder.AppendValue(new MirStageMove(move.Origin, move.Type, place, move.RuntimeSelected) { ArrayState = move.ArrayState });
				}

			case HirIsLive query:
				{
					var local = _source.Locals[query.Array.Ordinal];
					var array = _builder.AppendPlace(new MirLocalAddress(query.Origin, local.Type, local.IsMutable, local.Id));
					var index = LowerValue(query.Index);
					return _builder.AppendValue(new MirIsLive(query.Origin, array, index, query.Extent));
				}

			case HirStructValue structure:
				{
					var fields = structure.Fields.Select(field => new MirFieldValue(field.FieldOrdinal, LowerValue(field.Value))).ToImmutableArray();
					return _builder.AppendValue(new MirStructValue(structure.Origin, structure.Type, fields));
				}

			case HirArrayReplication replication:
				{
					var elements = ImmutableArray.CreateBuilder<MirValueId>(replication.Extent);
					for (var index = 0; index < replication.Extent; index++)
					{
						elements.Add(LowerValue(replication.Element));
					}

					return _builder.AppendValue(new MirArrayValue(replication.Origin, replication.Type, elements.MoveToImmutable()));
				}

			case HirArrayValue array:
				{
					var elements = array.Elements.Select(LowerValue).ToImmutableArray();
					return _builder.AppendValue(new MirArrayValue(array.Origin, array.Type, elements));
				}

			case HirOptionValue option:
				return _builder.AppendValue(new MirTaggedValue(option.Origin, option.Type, option.VariantOrdinal,
					option.Payload is { } optionPayload ? LowerValue(optionPayload) : null));

			case HirOptionPayload option:
				return _builder.AppendValue(new MirOptionPayload(option.Origin, option.Type, LowerValue(option.Option)));

			case HirUnionValue union:
				return _builder.AppendValue(new MirTaggedValue(union.Origin, union.Type, union.VariantOrdinal,
					union.Payload is { } unionPayload ? LowerValue(unionPayload) : null));

			case HirIntegerConversion conversion:
				return _builder.AppendValue(new MirIntegerConvert(conversion.Origin, conversion.Type, conversion.SourceType, LowerValue(conversion.Operand)));

			case HirFloatingConversion conversion:
				return _builder.AppendValue(new MirFloatingConvert(conversion.Origin, conversion.Type, conversion.SourceType,
					LowerValue(conversion.Operand), conversion.Kind));

			case HirUnary unary:
				return LowerUnary(unary);

			case HirUserUnary unary:
				return LowerUserOperator(unary.Origin, unary.Signature, unary.Operand);

			case HirUserBinary binary:
				return LowerUserOperator(binary.Origin, binary.Signature, binary.Left, binary.Right);

			case HirMutation mutation:
				return LowerMutation(mutation);

			case HirConditional conditional:
				return LowerConditional(conditional);

			case HirCoalesce coalesce:
				return LowerCoalesce(coalesce);

			case HirVariantTest test:
				return _builder.AppendValue(new MirVariantTest(test.Origin, LowerPatternSubject(test.Operand, test.Union), test.VariantOrdinal));

			case HirOptionalChain chain when !chain.Type.Equals(TypeSymbol.Void.Identity):
				return LowerOptionalChain(chain)!.Value;

			case HirBinary binary when binary.Builtin is BuiltinBinaryOperatorKind.BooleanLogicalAnd or BuiltinBinaryOperatorKind.BooleanLogicalOr:
				return LowerLogical(binary);

			case HirBinary binary when binary.Builtin is BuiltinBinaryOperatorKind.EnumComparison or BuiltinBinaryOperatorKind.FlagsBitwise:
				return _builder.AppendValue(new MirEnumBinary(binary.Origin, binary.Type, binary.OperationType, binary.Operator, binary.Builtin,
					LowerValue(binary.Left), LowerValue(binary.Right)));

			case HirBinary binary when ScalarPrimitiveFacts.IsScalar(binary.OperationType):
				{
					var left = LowerValue(binary.Left);
					var right = LowerValue(binary.Right);
					return LowerBinary(binary.Origin, binary.Type, binary.OperationType, binary.Operator, binary.Builtin,
						left, right, binary.UseUnsignedIntegerSemantics, binary.EdgeChecks);
				}

			case HirEnumValue enumeration:
				return _builder.AppendValue(new MirEnumConstant(enumeration.Origin, enumeration.Type, enumeration.VariantOrdinal));

			case HirResultValue result:
				{
					if (!MirTypeContracts.SupportsValue(result.Type, _source.StorageShapes))
						throw Unsupported(result);

					MirValueId? payload = result.Payload is { } operand ? LowerValue(operand) : null;
					return _builder.AppendValue(new MirResultValue(result.Origin, result.Type, result.VariantOrdinal, payload));
				}

			case HirCatchValue catcher:
				return LowerCatchValue(catcher);

			case HirCall call when call.Selection.Intrinsic is { } intrinsic && intrinsic.Matches(call.Selection):
				return _builder.AppendValue(new MirIntrinsic(call.Origin, call.Type, call.Selection, LowerArguments(call)));

			case HirCall call when MirTypeContracts.SupportsDelegateCall(call.Selection, _source.StorageShapes) && call.DelegateValue is { } callable:
				return LowerDelegateInvoke(call.Origin, call.Type, call.Selection, LowerValue(callable), LowerArguments(call), call.NativeAbi);

			case HirCall call when MirTypeContracts.SupportsNativeCall(call.Selection, _source.StorageShapes) && call.NativeAbi is { } abi:
				return _builder.AppendValue(new MirNativeInvoke(call.Origin, call.Type, call.Selection, abi, LowerArguments(call), call.VariadicConversions));

			case HirCall call when MirTypeContracts.SupportsCall(call.Selection, _source.StorageShapes):
				return LowerCall(call);

			default:
				throw Unsupported(operation);
		}
	}
}
