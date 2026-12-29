using Cvolo.Analysis.Symbols;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.AST.Expressions;
using Cvolo.Core.Diagnostics;

namespace Cvolo.Analysis.Passes.Declaration;

/// <summary>
/// Validates compiler-recognized attributes and applies their declaration-time semantic effects.
/// </summary>
/// <remarks>
/// Attribute syntax is erased before LLVM emission. This service centralizes declaration-time
/// target/context validation, warning suppression, function-symbol flags, and the specialized
/// payload parsing used by FFI/export attributes without changing declaration-pass ordering.
/// </remarks>
internal sealed class AttributeValidator(BindingContext context)
{
	// M1 attribute model: only System.* intrinsics exist. Their [AttributeUsage]-style rules
	// (syntactic target x safety context, per spec section 4) are modeled compiler-side until
	// the language has enums/inheritance to declare them in source.
	private static readonly Dictionary<string, (string[] Targets, SafetyTier[] Contexts)> IntrinsicAttributes = new()
	{
		["UnsafeBody"] = (["Function", "Method", "Constructor", "Destructor"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["NoAlias"] = (["Function", "Method", "Parameter"], [SafetyTier.Unbound, SafetyTier.Unsafe]),
		["SuppressWarning"] = (["Struct", "Function", "Method", "Constructor", "Destructor", "Parameter"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["Flags"] = (["Struct"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["NonExhaustive"] = (["Struct"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["StrictMutability"] = (["Struct"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["Intrinsic"] = (["Function", "Method"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["MustUse"] = (["Function", "Method", "Constructor", "Struct", "Union", "Enum"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["Error"] = (["Struct", "Union", "Enum"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["Result"] = (["Union"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["Inline"] = (["Function", "Method", "Constructor"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["NeverInline"] = (["Function", "Method", "Constructor"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["LibraryImport"] = (["ExternBlock"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["ImportName"] = (["ExternBlockFunction"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["ExposeName"] = (["Function"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
		["SequentialLayout"] = (["Struct"], [SafetyTier.Safe, SafetyTier.Unbound, SafetyTier.Unsafe]),
	};

	private static readonly HashSet<string> KnownWarningIds =
	[
		DiagnosticIds.UnsafeBodyNoEffect,
		DiagnosticIds.UnknownAttribute,
		DiagnosticIds.UnboundNoRefParams,
		DiagnosticIds.AutoInferMutationWarning,
		DiagnosticIds.MustUseIgnoredWarning,
		DiagnosticIds.InlineOnRecursiveFunction,
		DiagnosticIds.LargeCopyWarning,
		DiagnosticIds.NoAliasContractViolation
	];

	/// <summary>
	/// Returns the canonical compiler-recognized attribute names in declaration order.
	/// </summary>
	public static IReadOnlyCollection<string> IntrinsicAttributeNames
	{
		get => IntrinsicAttributes.Keys;
	}

	/// <summary>
	/// Normalizes a possibly qualified attribute name and removes the optional <c>Attribute</c>
	/// suffix, returning null when the resulting name is not compiler-recognized.
	/// </summary>
	public string? NormalizeName(string attributeName)
	{
		var simple = attributeName;
		if (simple.Contains('.'))
		{
			simple = simple[(simple.LastIndexOf('.') + 1)..];
		}

		if (simple.EndsWith("Attribute", StringComparison.Ordinal))
		{
			simple = simple[..^"Attribute".Length];
		}

		if (IntrinsicAttributes.ContainsKey(simple))
			return simple;

		return null;
	}

	/// <summary>
	/// Verifies attributes against their syntactic target and safety context and returns the
	/// canonical keys whose applications are valid.
	/// </summary>
	public List<string> Verify(
		IReadOnlyList<AttributeSyntax> attributes,
		string syntacticTarget,
		List<string>? suppressedWarnings = null,
		SafetyTier safetyTier = SafetyTier.Safe)
	{
		var applied = new List<string>();
		var seen = new HashSet<string>();
		var unknownAttributes = new List<AttributeSyntax>();

		foreach (var attribute in attributes)
		{
			var key = NormalizeName(attribute.Name);
			if (key is null)
			{
				// Preserve the hybrid stance: unknown attributes are erased at codegen but warned
				// after the full list is scanned so SuppressWarning works regardless of order.
				unknownAttributes.Add(attribute);

				continue;
			}

			if (key == "LibraryImport")
			{
				var message = "Attribute '[LibraryImport]' can only be applied to an extern block.";
				ReportDiagnostic(attribute, message, DiagnosticIds.LibraryImportOnNonBlock);

				continue;
			}

			if (key == "ImportName")
			{
				var message = "Attribute '[ImportName]' can only be applied to a function declaration inside an extern block.";
				ReportDiagnostic(attribute, message, DiagnosticIds.ImportNameOutsideBlock);

				continue;
			}

			if (key == "ExposeName")
			{
				var message = "[ExposeName] can only be applied to functions marked for binary export via the `expose` modifier.";
				ReportDiagnostic(attribute, message, DiagnosticIds.ExposeNameOutsideExport);

				continue;
			}

			if (!seen.Add(key))
			{
				var message = $"Duplicate attribute '[{key}]'.";
				ReportDiagnostic(attribute, message, DiagnosticIds.DuplicateAttribute);

				continue;
			}

			var (targets, contexts) = IntrinsicAttributes[key];
			if (!targets.Contains(syntacticTarget))
			{
				var message = $"Attribute '[{key}]' cannot be applied to {syntacticTarget.ToLowerInvariant()} declarations.";
				ReportDiagnostic(attribute, message, DiagnosticIds.AttributeCannotBeAppliedToDeclarations);

				continue;
			}

			if (!contexts.Contains(safetyTier))
			{
				var message = $"Attribute '[{key}]' cannot be applied in {safetyTier} context.";
				ReportDiagnostic(attribute, message, DiagnosticIds.AttributeCannotBeAppliedInContext);

				continue;
			}

			if (key == "SuppressWarning")
			{
				ApplySuppressWarning(attribute, suppressedWarnings);

				continue;
			}

			applied.Add(key);
		}

		foreach (var unknown in unknownAttributes)
		{
			if (suppressedWarnings?.Contains(DiagnosticIds.UnknownAttribute) == true)
				continue;

			var message = $"Unknown attribute '{unknown.Name}'; it will be ignored.";
			ReportWarning(unknown, message, DiagnosticIds.UnknownAttribute);
		}

		return applied;
	}

	/// <summary>
	/// Rejects [SequentialLayout] on declaration kinds whose registrar does not go through
	/// <see cref="Verify"/> (notably enums and unions, which pass other target strings).
	/// </summary>
	public void VerifyNoSequentialLayout(IReadOnlyList<AttributeSyntax> attributes, string declarationKind)
	{
		foreach (var attribute in attributes)
		{
			if (NormalizeName(attribute.Name) != "SequentialLayout")
				continue;

			var message = $"Attribute '[SequentialLayout]' cannot be applied to {declarationKind.ToLowerInvariant()} declarations.";
			ReportDiagnostic(
				attribute,
				message,
				DiagnosticIds.AttributeCannotBeAppliedToDeclarations);
		}
	}

	/// <summary>
	/// Applies already-validated function attributes to the resolved function symbol and copies
	/// declaration-level warning suppressions onto that symbol.
	/// </summary>
	public void ApplyFunctionAttributes(
		List<string> appliedKeys,
		FunctionSymbol symbol,
		List<string> suppressedWarnings,
		IReadOnlyList<AttributeSyntax>? attributes = null)
	{
		if (appliedKeys.Contains("UnsafeBody"))
		{
			symbol.IsUnsafeBody = true;
		}

		if (appliedKeys.Contains("NoAlias"))
		{
			symbol.IsNoAlias = true;
		}

		if (appliedKeys.Contains("MustUse") && attributes is not null)
		{
			var (isMustUse, mustUseMessage) = ExtractMustUse(attributes);
			symbol.IsMustUse = isMustUse;
			symbol.MustUseMessage = mustUseMessage;
		}

		if (appliedKeys.Contains("Intrinsic") && attributes is not null)
		{
			var intrinsicAttribute = attributes.FirstOrDefault(attribute =>
				attribute.Name is "Intrinsic" or "System.Intrinsic" or "IntrinsicAttribute");
			if (intrinsicAttribute is not null && intrinsicAttribute.Arguments.Count > 0)
			{
				if (intrinsicAttribute.Arguments[0] is StringLiteralExpressionSyntax intrinsicLiteral)
				{
					symbol.IntrinsicName = intrinsicLiteral.Value;
				}
			}
		}

		var inline = appliedKeys.Contains("Inline");
		var neverInline = appliedKeys.Contains("NeverInline");
		if (inline && neverInline)
		{
			var conflicting = attributes?.FirstOrDefault(IsInlineAttribute);
			if (conflicting is not null)
			{
				var attributeName = NormalizeName(conflicting.Name);
				var message = $"Attribute '[{attributeName}]' cannot be combined with the other inlining attribute on the same declaration.";
				ReportDiagnostic(conflicting, message, DiagnosticIds.ConflictingInlineAttributes);
			}
		}

		if (inline)
		{
			symbol.IsInline = true;
		}

		if (neverInline)
		{
			symbol.IsNeverInline = true;
		}

		foreach (var warningId in suppressedWarnings)
		{
			symbol.SuppressedWarnings.Add(warningId);
		}
	}

	/// <summary>
	/// Returns whether the attribute is one of the two inlining attributes whose combination is conflicting.
	/// </summary>
	private bool IsInlineAttribute(AttributeSyntax attribute)
	{
		var normalized = NormalizeName(attribute.Name);

		return normalized is "Inline" or "NeverInline";
	}

	/// <summary>
	/// Reports the existing advisory warning when an inline-marked function directly references
	/// itself and the warning is not suppressed.
	/// </summary>
	public void WarnIfInlineRecursive(
		FunctionDeclarationSyntax function,
		FunctionSymbol symbol,
		IReadOnlyCollection<string> suppressedWarnings)
	{
		if (!symbol.IsInline)
			return;

		if (!function.HasBody)
			return;

		if (suppressedWarnings.Contains(DiagnosticIds.InlineOnRecursiveFunction))
			return;

		if (!BodyReferencesFunction(function.Body!, function.Name))
			return;

		var message = $"Function '{function.Name}' is recursive; LLVM may ignore the '[Inline]' hint.";
		ReportWarning(function, message, DiagnosticIds.InlineOnRecursiveFunction);
	}

	/// <summary>
	/// Extracts the binary export symbol override from a validated <c>[ExposeName]</c> attribute.
	/// </summary>
	public string? ExtractExposeName(AttributeSyntax attr)
	{
		if (attr.Arguments.Count == 1 && attr.Arguments[0] is StringLiteralExpressionSyntax literal)
			return literal.Value;

		var message = "Attribute '[ExposeName]' requires exactly one string literal argument naming the exported symbol.";
		ReportDiagnostic(
			attr,
			message,
			DiagnosticIds.AttributeExposeNameRequiresExactlyOneStringLiteralArgumentNa);

		return null;
	}

	/// <summary>
	/// Applies one <c>[LibraryImport]</c> attribute to the accumulated native library name and
	/// platform-specific path overrides.
	/// </summary>
	public (string? LibraryName, string? WinPath, string? LinuxPath, string? MacPath) ExtractLibraryImport(
		AttributeSyntax attr,
		string? libraryName,
		string? winPath,
		string? linuxPath,
		string? macPath)
	{
		for (var i = 0; i < attr.Arguments.Count; i++)
		{
			var argumentName = attr.ArgumentNames.Count > i ? attr.ArgumentNames[i] : null;
			var argumentExpression = attr.Arguments[i];
			if (argumentExpression is not StringLiteralExpressionSyntax literal)
			{
				var message = "Attribute '[LibraryImport]' arguments must be string literals (the library name, then optional 'win'/'linux'/'mac' native paths).";
				ReportDiagnostic(
					attr,
					message,
					DiagnosticIds.AttributeLibraryImportArgumentsMustBeStringLiteralsTheLibrar);

				continue;
			}

			if (argumentName is null)
			{
				if (libraryName is not null)
				{
					var message = "Attribute '[LibraryImport]' accepts at most one positional argument: the library name.";
					ReportDiagnostic(
						attr,
						message,
						DiagnosticIds.AttributeLibraryImportAcceptsAtMostOnePositionalArgumentTheL);

					continue;
				}

				libraryName = literal.Value;
			}
			else
			{
				switch (argumentName)
				{
					case "win":
						winPath = literal.Value;

						break;

					case "linux":
						linuxPath = literal.Value;

						break;

					case "mac":
						macPath = literal.Value;

						break;

					default:
						var message = $"Unknown [LibraryImport] named argument '{argumentName}'. Supported names are 'win', 'linux' and 'mac'.";
						ReportDiagnostic(attr, message, DiagnosticIds.UnknownLibraryImportNamedArgumentSupportedNamesAreWinLinuxAn);

						break;
				}
			}
		}

		return (libraryName, winPath, linuxPath, macPath);
	}

	/// <summary>
	/// Extracts the native symbol override from a validated <c>[ImportName]</c> attribute.
	/// </summary>
	public string? ExtractImportName(AttributeSyntax attr)
	{
		if (attr.Arguments.Count != 1 || attr.Arguments[0] is not StringLiteralExpressionSyntax literal)
		{
			var message = "Attribute '[ImportName]' requires exactly one string literal argument naming the native symbol.";
			ReportDiagnostic(
				attr,
				message,
				DiagnosticIds.AttributeImportNameRequiresExactlyOneStringLiteralArgumentNa);

			return null;
		}

		return literal.Value;
	}

	/// <summary>
	/// Extracts the optional message carried by a <c>[MustUse]</c> attribute while preserving the
	/// existing diagnostic for invalid argument shapes.
	/// </summary>
	public (bool IsMustUse, string? Message) ExtractMustUse(IReadOnlyList<AttributeSyntax> attributes)
	{
		foreach (var attribute in attributes)
		{
			if (NormalizeName(attribute.Name) != "MustUse")
				continue;

			if (attribute.Arguments.Count == 0)
				return (true, null);

			if (attribute.Arguments.Count == 1 && attribute.Arguments[0] is StringLiteralExpressionSyntax stringLiteral)
				return (true, stringLiteral.Value);

			var message = "Attribute '[MustUse]' expects at most one string literal argument.";
			ReportDiagnostic(attribute, message, DiagnosticIds.AttributeMustUseExpectsAtMostOneStringLiteralArgument);

			return (true, null);
		}

		return (false, null);
	}

	/// <summary>
	/// Validates one <c>[SuppressWarning]</c> payload and records the warning id when recognized.
	/// </summary>
	private void ApplySuppressWarning(AttributeSyntax attribute, List<string>? suppressedWarnings)
	{
		if (attribute.Arguments.Count != 1 || attribute.Arguments[0] is not StringLiteralExpressionSyntax literal)
		{
			var message = "Attribute '[SuppressWarning]' requires exactly one string literal argument.";
			ReportDiagnostic(
				attribute,
				message,
				DiagnosticIds.AttributeSuppressWarningRequiresExactlyOneStringLiteralArgum);

			return;
		}

		var warningId = literal.Value;
		if (!KnownWarningIds.Contains(warningId))
		{
			// The warning id argument is invalid, not the attribute syntax itself.
			// Highlight the literal (including its quotes), preserving full-attribute
			// spans for placement and target errors elsewhere in this validator.
			var message = $"Unknown warning id '{warningId}'.";
			ReportDiagnostic(literal, message, DiagnosticIds.UnknownWarningId);

			return;
		}

		suppressedWarnings?.Add(warningId);
	}

	/// <summary>
	/// Returns true when the syntax tree contains a direct call whose simple function name matches
	/// the supplied declaration name.
	/// </summary>
	private static bool BodyReferencesFunction(SyntaxNode node, string functionName)
	{
		if (node is CallExpressionSyntax call && call.FunctionName == functionName)
			return true;

		foreach (var child in node.GetChildren())
		{
			if (BodyReferencesFunction(child, functionName))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Reports an attribute diagnostic with the supplied diagnostic id in the current source file.
	/// </summary>
	private void ReportDiagnostic(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.Report(currentFileContext, node.Span, message, diagnosticId);
	}

	/// <summary>
	/// Reports an attribute warning with the supplied diagnostic id in the current source file.
	/// </summary>
	private void ReportWarning(SyntaxNode node, string message, string diagnosticId)
	{
		var currentFileContext = context.FileContexts[context.CurrentUnit!];
		context.Diagnostics.ReportWarning(currentFileContext, node.Span, message, diagnosticId);
	}
}
