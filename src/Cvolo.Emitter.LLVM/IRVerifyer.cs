using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Cvolo.Emitter.LLVM;

/// <summary>
/// Verifies emitted LLVM modules and dumps both failed and original IR on verification errors.
/// </summary>
public sealed class IRVerifier(string diagnosticsDirectory)
{
	/// <summary>
	/// Verifies an LLVM module, writing a diagnostic dump when verification fails.
	/// </summary>
	/// <param name="module">Module to verify.</param>
	/// <param name="noOptimizedModule">Original unoptimized module for the diagnostic dump.</param>
	public void VerifyModule(LLVMModuleRef module, LLVMModuleRef noOptimizedModule)
	{
		try
		{
			// 1. Trigger the verification on the active module
			module.Verify(LLVMVerifierFailureAction.LLVMReturnStatusAction);
		}
		catch (ExternalException exception)
		{
			var error = exception.Message;
			var finalLogPath = diagnosticsDirectory;

			try
			{
				// Ensure the CompilationDiagnostics directory exists safely
				Directory.CreateDirectory(diagnosticsDirectory);

				// Use a safe, OS-compliant timestamp format (e.g., "llvm_error_20260903_192215.ll")
				var safeTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
				var fileName = $"llvm_error_{safeTimestamp}.ll";

				finalLogPath = Path.Combine(diagnosticsDirectory, fileName);

				// 2. Dump diagnostic data detailing both states of the IR
				using var writer = new StreamWriter(finalLogPath);

				writer.WriteLine("; ======================================================================");
				writer.WriteLine("; INTERNAL COMPILER ERROR: INVALID LLVM IR DETECTED");
				writer.WriteLine($"; Error Details: {error.Replace("\n", "\n; ")}");
				writer.WriteLine("; ======================================================================");
				writer.WriteLine();

				writer.WriteLine("; --- POST-OPTIMIZATION IR (FAILED VERIFICATION) ---");
				writer.WriteLine(module.PrintToString());
				writer.WriteLine();

				if (noOptimizedModule.Handle != IntPtr.Zero)
				{
					writer.WriteLine("; --- PRE-OPTIMIZATION IR (ORIGINAL FRONTEND OUTPUT) ---");
					writer.WriteLine(noOptimizedModule.PrintToString());
				}
			}
			catch (Exception dumpException)
			{
				// Fallback inside the message string if writing fails completely
				finalLogPath = $"{diagnosticsDirectory} (Failed to write dump: {dumpException.Message})";
			}

			// 3. Report a high-level error to the user
			var message = $"Internal Compiler Error: The compiler generated invalid LLVM IR.\n" +
				$"Error details: {error}\n" +
				$"A diagnostic dump of the generated IR has been saved to '{finalLogPath}'.\n" +
				$"Please report this issue to the Cvolo maintainers.";

			Console.WriteLine(message);

			throw new InvalidOperationException(message, exception);
		}
	}
}
