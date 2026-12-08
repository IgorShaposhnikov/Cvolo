using Cvolo.Analysis.Semantics;
using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Structs;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Validation;

/// <summary>
/// A deliberately bounded proof domain for straight-line builtin integer stores through
/// reference parameters. Any other access, call, capture or control flow requires richer
/// effect/provenance facts and produces no automatic guarantee.
/// </summary>
internal sealed class NoAliasAnalyzer
{
	private sealed record CallObservation(CompilationContext Context, CallExpressionSyntax Call, FunctionSymbol Function, int First, int Second);

	private readonly List<CallObservation> _calls = [];

	/// <summary>
	/// Captures exact repeated local storage identities while the caller's bound scope is available.
	/// Equal addresses alone do not establish a violation; the completed callee effects must agree.
	/// </summary>
	public void RecordCall(BindingContext context, CallExpressionSyntax call, FunctionSymbol function, SymbolTable scope, FunctionDeclarationSyntax? caller)
	{
		if (function.DeclaredParameterStart != 0 || call.Arguments.Count != function.Parameters.Count)
			return;

		if (caller is not null && context.DeclaredFunctionSymbols.TryGetValue(caller, out var callerSymbol)
			&& callerSymbol.SuppressedWarnings.Contains(DiagnosticIds.NoAliasContractViolation, StringComparer.OrdinalIgnoreCase))
			return;

		var roots = new VariableSymbol?[call.Arguments.Count];
		for (var index = 0; index < call.Arguments.Count; index++)
		{
			if (!IsIntegerReference(function.Parameters[index]))
				continue;

			if (call.Arguments[index] is BorrowExpressionSyntax { IsMutable: true, Expression: IdentifierExpressionSyntax identifier }
				&& scope.Lookup(identifier.Name) is VariableSymbol { Origin: OriginKind.Local, IsGlobal: false } variable
				&& ReferenceEquals(variable.Type, TypeSymbol.Int))
			{
				roots[index] = variable;
			}
		}

		for (var first = 0; first < roots.Length; first++)
		{
			if (roots[first] is null)
				continue;

			for (var second = first + 1; second < roots.Length; second++)
			{
				if (!ReferenceEquals(roots[first], roots[second]))
					continue;

				if (function.EmitsNoAliasFor(function.Parameters[first]) || function.EmitsNoAliasFor(function.Parameters[second]))
				{
					_calls.Add(new CallObservation(context.FileContexts[context.CurrentUnit!], call, function, first, second));
				}
			}
		}
	}

	/// <summary>
	/// Produces definition proofs and warnings only after the semantic assignment bindings are final.
	/// A body that cannot be proved is neither an error nor a violation.
	/// </summary>
	public void Complete(BindingContext context)
	{
		var effects = new Dictionary<FunctionSymbol, HashSet<int>>(ReferenceEqualityComparer.Instance);
		foreach (var (declaration, function) in context.DeclaredFunctionSymbols)
		{
			if (!TryGetWrittenParameters(context, declaration, function, out var written))
				continue;

			effects.Add(function, written);
			if (written.Count == 1)
			{
				function.Parameters[written.Single()].HasProvenNoAlias = true;
			}
		}

		var warned = new HashSet<CallExpressionSyntax>(ReferenceEqualityComparer.Instance);
		foreach (var observation in _calls)
		{
			if (!effects.TryGetValue(observation.Function, out var written))
				continue;

			if (!written.Contains(observation.First) || !written.Contains(observation.Second) || !warned.Add(observation.Call))
				continue;

			context.Diagnostics.ReportWarning(observation.Context, observation.Call.ArgumentListSpan,
				$"Call to '{observation.Call.FunctionName}' violates [NoAlias]: both reference parameters write the same storage.",
				DiagnosticIds.NoAliasContractViolation);
		}
	}

	/// <summary>
	/// Proves all observable memory effects of this restricted body are unconditional writes
	/// through its original integer reference parameters, with no rebind, reads or escape.
	/// </summary>
	private static bool TryGetWrittenParameters(BindingContext context, FunctionDeclarationSyntax declaration, FunctionSymbol function, out HashSet<int> written)
	{
		written = [];
		if (!declaration.HasBody || function.IsExtern || function.IsNativeAbi || function.IsExported || function.IsVariadic
			|| function.CallableKind != CallableKind.Free || function.DeclaredParameterStart != 0
			|| declaration.GenericParameters.Count != 0 || !ReferenceEquals(function.ReturnType, TypeSymbol.Void)
			|| function.DeclaringUnit is null || context.ExternalPackageUnits.Contains(function.DeclaringUnit))
			return false;

		var parameters = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var index = 0; index < function.Parameters.Count; index++)
		{
			if (!IsIntegerReference(function.Parameters[index]))
				return false;

			if (!parameters.TryAdd(function.Parameters[index].Name, index))
				return false;
		}

		foreach (var statement in declaration.Body.Statements)
		{
			if (statement is not ExpressionStatementSyntax { Expression: BinaryExpressionSyntax { Operator: "=", Left: IdentifierExpressionSyntax identifier, Right: IntegerLiteralExpressionSyntax literal } assignment })
				return false;

			if (literal.Value > int.MaxValue || !parameters.TryGetValue(identifier.Name, out var index))
				return false;

			if (!context.ResolvedBinaryExpressions.TryGetValue(assignment, out var binding)
				|| !binding.IsSuccess || binding.BuiltinOperatorKind != BuiltinBinaryOperatorKind.Assignment
				|| context.ResolvedReferenceRebinds.Contains(assignment))
				return false;

			written.Add(index);
		}

		return written.Count > 0;
	}

	private static bool IsIntegerReference(ParameterSymbol parameter)
	{
		return parameter.Type is PointerTypeSymbol { IsMutable: true } pointer && ReferenceEquals(pointer.ReferencedType, TypeSymbol.Int);
	}
}
