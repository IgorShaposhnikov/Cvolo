using Cvolo.Core.AST.Expressions;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM.Codegen.Emitters;

/// <summary>
/// Physical LLVM inline-assembly transport for verified selected operands.
/// </summary>
internal static class PhysicalAssemblyEmitter
{
	/// <summary>
	/// Builds an inline-assembly call from physical operand constraints and
	/// already lowered argument values without consulting source expressions.
	/// </summary>
	/// <param name="builder">LLVM instruction builder emitting the call.</param>
	/// <param name="template">Assembly template text.</param>
	/// <param name="options">Inline-assembly dialect and behavior options.</param>
	/// <param name="outputs">Output operand names and constraints.</param>
	/// <param name="inputs">Input operand names and constraints.</param>
	/// <param name="clobbers">Register names clobbered by the assembly.</param>
	/// <param name="returnType">Return type of the inline-assembly call.</param>
	/// <param name="arguments">Already lowered argument values.</param>
	/// <returns>
	/// The emitted inline-assembly call value.
	/// </returns>
	internal static LLVMValueRef EmitSelectedAssembly(LLVMBuilderRef builder, string template, AsmOptions options,
		IReadOnlyList<(string? Name, string Constraint)> outputs, IReadOnlyList<(string? Name, string Constraint)> inputs,
		IReadOnlyList<string> clobbers, LLVMTypeRef returnType, LLVMValueRef[] arguments)
	{
		var constraints = outputs.Concat(inputs).Select(operand => operand.Constraint).ToList();
		constraints.AddRange(clobbers.Select(clobber => $"~{{{clobber}}}"));

		if ((options & AsmOptions.Intel) != 0)
		{
			constraints.Add("inteldialect");
		}

		var rewritten = InlineAsmRewriteTemplate(template, outputs, inputs);
		var type = LLVMTypeRef.CreateFunction(returnType, arguments.Select(argument => argument.TypeOf).ToArray());
		var assembly = LLVMValueRef.CreateConstInlineAsm(type, rewritten, string.Join(",", constraints),
			(options & AsmOptions.Volatile) != 0, (options & AsmOptions.AlignStack) != 0);

		return builder.BuildCall2(type, assembly, arguments, returnType.Kind == LLVMTypeKind.LLVMVoidTypeKind ? "" : "asm");
	}

	/// <summary>
	/// Rewrites named inline-assembly placeholders to positional LLVM operands.
	/// </summary>
	/// <param name="template">Assembly template text containing optional named placeholders.</param>
	/// <param name="outputs">Output operand names and constraints.</param>
	/// <param name="inputs">Input operand names and constraints.</param>
	/// <returns>
	/// The assembly template with named placeholders rewritten to operand indices.
	/// </returns>
	private static string InlineAsmRewriteTemplate(string template, IReadOnlyList<(string? Name, string Constraint)> outputs,
		IReadOnlyList<(string? Name, string Constraint)> inputs)
	{
		var all = outputs.Concat(inputs).ToList();
		var named = new Dictionary<string, int>(StringComparer.Ordinal);

		for (var index = 0; index < all.Count; index++)
		{
			if (all[index].Name is not null)
			{
				named[all[index].Name!] = index;
			}
		}

		var builder = new System.Text.StringBuilder();

		for (var index = 0; index < template.Length; index++)
		{
			if (template[index] == '%' && index + 1 < template.Length && template[index + 1] == '[')
			{
				var close = template.IndexOf(']', index + 2);
				if (close > index + 2)
				{
					var name = template[(index + 2)..close];
					if (named.TryGetValue(name, out var operandIndex))
					{
						builder.Append('$').Append(operandIndex);
						index = close;

						continue;
					}
				}
			}

			builder.Append(template[index]);
		}

		return builder.ToString();
	}
}
