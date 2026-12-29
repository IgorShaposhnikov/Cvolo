using Cvolo.Analysis.Symbols;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.AST.Statements;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Safety;

/// <summary>
/// Validates lambda bodies as safe-callable bodies through the shared safety traversal and owns
/// the active capture-set stack used to reject mutation of captured values during body analysis.
/// </summary>
internal sealed class LambdaBodySafetyValidator(
	BindingContext context,
	UnsafeContextValidator unsafeContext,
	Func<ExpressionSyntax, string?> getBaseIdentifierName,
	Action<ExpressionSyntax, SymbolTable> checkExpressionSafety,
	Action<BlockStatementSyntax, SymbolTable, FunctionDeclarationSyntax> checkBlockSafety)
{
	/// <summary>
	/// The function whose body is currently being walked for lambda block bodies.
	/// </summary>
	private FunctionDeclarationSyntax? _enclosingFunc;

	/// <summary>
	/// Captured-variable sets of the lambdas currently being checked.
	/// </summary>
	private readonly Stack<HashSet<string>> _lambdaCaptureSets = [];
	private readonly Func<ExpressionSyntax, string?> _getBaseIdentifierName = getBaseIdentifierName;
	private readonly Action<ExpressionSyntax, SymbolTable> _checkExpressionSafety = checkExpressionSafety;
	private readonly Action<BlockStatementSyntax, SymbolTable, FunctionDeclarationSyntax> _checkBlockSafety = checkBlockSafety;

	/// <summary>
	/// Clears per-function lambda-body state and records the function that owns block bodies.
	/// </summary>
	public void Reset(FunctionDeclarationSyntax function)
	{
		_lambdaCaptureSets.Clear();
		_enclosingFunc = function;
	}

	/// <summary>
	/// Validates a lambda body in a safe tier after capture policy has been applied, preserving the
	/// existing parameter scope construction and recursive traversal order.
	/// </summary>
	public void Validate(LambdaExpressionSyntax lambda, SymbolTable scope, HashSet<string> capturedNames)
	{
		// Lambda bodies are validated as safe-callable bodies regardless of the
		// enclosing tier (§21.3). Check the body inside a child scope holding the
		// lambda parameters, pushing the capture set for captured-field checks.
		var lambdaScope = new SymbolTable(scope);

		if (context.Facts.Lambdas.TryGetValue(lambda, out var lambdaInfo))
		{
			for (var i = 0; i < lambda.Parameters.Count && i < lambdaInfo.ParameterTypes.Count; i++)
			{
				lambdaScope.Declare(new VariableSymbol(
					lambda.Parameters[i].Name,
					lambdaInfo.ParameterTypes[i],
					false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter
				});
			}
		}
		else
		{
			foreach (var parameter in lambda.Parameters)
			{
				lambdaScope.Declare(new VariableSymbol(parameter.Name, TypeSymbol.Int, false)
				{
					IsInitialized = true,
					Origin = OriginKind.Parameter
				});
			}
		}

		_lambdaCaptureSets.Push(capturedNames);
		var savedTier = unsafeContext.PopOrSafe();
		unsafeContext.Push(SafetyTier.Safe);

		try
		{
			if (lambda.ExpressionBody is not null)
			{
				_checkExpressionSafety(lambda.ExpressionBody, lambdaScope);
			}
			else if (lambda.BlockBody is not null)
			{
				_checkBlockSafety(lambda.BlockBody, lambdaScope, _enclosingFunc!);
			}
		}
		finally
		{
			unsafeContext.Pop();

			if (savedTier != SafetyTier.Safe)
			{
				unsafeContext.Push(savedTier);
			}

			_lambdaCaptureSets.Pop();
		}
	}

	/// <summary>
	/// Enforces the existing prohibition on assigning to captured variables while a lambda body
	/// is being checked, preserving the original diagnostic text and ordering.
	/// </summary>
	public void ValidateCapturedAssignment(BinaryExpressionSyntax assignment)
	{
		// §8.2 Captured variables (immutable snapshots / borrows) may not be assigned
		// or mutated while the enclosing lambda body is being checked (CVL1312/1313).
		if (_lambdaCaptureSets.Count > 0)
		{
			var leftBase = _getBaseIdentifierName(assignment.Left);
			if (leftBase is not null && _lambdaCaptureSets.Peek().Contains(leftBase))
			{
				var message = $"Cannot assign to captured variable '{leftBase}': captured variables are immutable within the lambda body.";
				var diagnosticId = assignment.Left is MemberAccessExpressionSyntax
					? DiagnosticIds.CapturedFieldMutation
					: DiagnosticIds.CapturedFieldAssignment;
				context.Diagnostics.Report(
					context.CurrentUnit!.Context,
					assignment.Span,
					message,
					diagnosticId);
			}
		}
	}
}
