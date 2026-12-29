using Cvolo.Analysis.Symbols.Base;

namespace Cvolo.Analysis.Semantics;

/// <summary>
/// Selected compile-time type descriptor. The historical spelling-based ID
/// is observable data, not a replacement for canonical semantic identity.
/// </summary>
internal sealed record TypeofConstant(TypeSymbol Descriptor, TypeIdentity Subject, string Name, uint Id)
{
	/// <summary>
	/// Preserves the existing FNV-1a calculation over the source name.
	/// </summary>
	internal static uint ComputeId(string value)
	{
		unchecked
		{
			var hash = 2166136261U;

			foreach (var character in value)
			{
				hash ^= character;
				hash *= 16777619;
			}

			return hash;
		}
	}
}
