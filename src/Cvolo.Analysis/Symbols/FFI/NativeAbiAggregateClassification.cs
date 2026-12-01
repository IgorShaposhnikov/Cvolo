using System.Runtime.InteropServices;
using Cvolo.Analysis.Layout;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Analysis.Symbols.Collections;
using Cvolo.Analysis.Symbols.Structs;

namespace Cvolo.Analysis.Symbols.FFI;

/// <summary>
/// The currently supported physical transport of a native aggregate value.
/// </summary>
public enum NativeAggregatePassKind
{
	DirectInteger,
	Indirect
}

/// <summary>
/// Target-specific native aggregate transport, independent of LLVM handles.
/// </summary>
public readonly record struct NativeAggregateAbiPlan(NativeAggregatePassKind Kind, int Size, int Alignment, int IntegerBits);

/// <summary>
/// Selects the verified native aggregate transport from the authoritative physical layout.
/// The existing unsupported 9..16-byte class and pure floating small aggregates remain rejected.
/// </summary>
public static class NativeAbiAggregateClassification
{
	private enum TargetFamily
	{
		Unsupported,
		WindowsX64,
		SysVX64,
		AArch64
	}

	public static bool RequiresTargetClassification(TypeSymbol type)
	{
		return type is StructTypeSymbol or UnionTypeSymbol { IsUnsafe: true };
	}

	/// <summary>
	/// Compatibility entry for callers supplying an explicit width without a target triple.
	/// Production binding supplies its actual layout service instead.
	/// </summary>
	public static bool IsVerifiedForDirectBoundary(TypeSymbol type, int nativePointerBytes, bool targetSupported)
	{
		return IsVerifiedForDirectBoundary(type, new TypeLayoutService(nativePointerBytes), targetSupported);
	}

	public static bool IsVerifiedForDirectBoundary(TypeSymbol type, TypeLayoutService layout, bool targetSupported)
	{
		return !RequiresTargetClassification(type) || TryGetPlan(type, layout, targetSupported, isReturn: false, out _);
	}

	/// <summary>
	/// Produces the semantic transport plan used by both declaration admission and native lowering.
	/// Unsupported targets, layouts and aggregate classes have no executable plan.
	/// </summary>
	public static bool TryGetPlan(TypeSymbol type, TypeLayoutService layout, bool targetSupported, bool isReturn, out NativeAggregateAbiPlan plan)
	{
		plan = default;
		if (!RequiresTargetClassification(type) || !targetSupported || layout.PointerBytes != 8)
			return false;

		var family = ResolveFamily(layout.TargetDisplay);
		if (family == TargetFamily.Unsupported || !layout.TryGetLayout(type, out var physical))
			return false;

		if (physical.Size <= 0 || physical.Size > int.MaxValue || physical.Alignment > int.MaxValue)
			return false;

		var size = (int)physical.Size;
		var alignment = (int)physical.Alignment;
		if (size <= 8)
		{
			if (!IsIntegerClassAggregate(type, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance)))
				return false;

			if (family == TargetFamily.WindowsX64 && size is not (1 or 2 or 4 or 8))
			{
				plan = new NativeAggregateAbiPlan(NativeAggregatePassKind.Indirect, size, alignment, 0);
				return true;
			}

			var bits = family == TargetFamily.AArch64 && !isReturn ? 64 : size * 8;
			plan = new NativeAggregateAbiPlan(NativeAggregatePassKind.DirectInteger, size, alignment, bits);
			return true;
		}

		if (size <= 16)
			return false;

		plan = new NativeAggregateAbiPlan(NativeAggregatePassKind.Indirect, size, alignment, 0);
		return true;
	}

	/// <summary>
	/// The verified SysV x64 indirect parameter transport requires LLVM byval.
	/// </summary>
	public static bool UsesSysVByVal(TypeLayoutService layout)
	{
		return ResolveFamily(layout.TargetDisplay) == TargetFamily.SysVX64;
	}

	/// <summary>
	/// Resolves only the existing supported native families; an explicit unknown triple
	/// never inherits the compiler host's calling convention.
	/// </summary>
	private static TargetFamily ResolveFamily(string target)
	{
		if (target == "host")
		{
			if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
			{
				if (OperatingSystem.IsWindows())
					return TargetFamily.WindowsX64;

				if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
					return TargetFamily.SysVX64;
			}

			if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
				(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
				return TargetFamily.AArch64;

			return TargetFamily.Unsupported;
		}

		var architecture = target.Split('-')[0].ToLowerInvariant();
		var windows = target.Contains("windows", StringComparison.OrdinalIgnoreCase);
		var sysv = target.Contains("linux", StringComparison.OrdinalIgnoreCase)
			|| target.Contains("darwin", StringComparison.OrdinalIgnoreCase)
			|| target.Contains("apple", StringComparison.OrdinalIgnoreCase);

		if (architecture is "x86_64" or "amd64")
		{
			if (windows)
				return TargetFamily.WindowsX64;

			if (sysv)
				return TargetFamily.SysVX64;
		}

		if (architecture is "aarch64" or "arm64" && (windows || sysv))
			return TargetFamily.AArch64;

		return TargetFamily.Unsupported;
	}

	private static bool IsIntegerClassAggregate(TypeSymbol type, HashSet<TypeSymbol> active)
	{
		if (type is EnumTypeSymbol enumType)
			return IsIntegerClassAggregate(enumType.StorageType, active);
		if (type is PointerTypeSymbol or RawPointerTypeSymbol)
			return true;
		if (type is DelegateTypeSymbol delegateType)
			return delegateType.IsNative;
		if (type is ArrayTypeSymbol array)
			return IsIntegerClassAggregate(array.ElementType, active);
		if (type is UnionTypeSymbol union && union.IsUnsafe)
		{
			if (!active.Add(type))
			{
				return false;
			}

			try
			{
				// An INTEGER member dominates the SysV eightbyte class. Pure FP raw unions are left
				// unverified rather than guessing their SSE class.
				return union.Fields.Where(f => !f.IsVoidVariant)
					.Any(f => IsIntegerClassAggregate(f.Type, active));
			}
			finally
			{
				active.Remove(type);
			}
		}

		if (type is StructTypeSymbol structure)
		{
			if (!active.Add(type))
			{
				return false;
			}

			try
			{
				// Within one eightbyte, the presence of any integer/pointer class member makes the
				// aggregate INTEGER under SysV; Windows x64 also transports 1/2/4/8-byte structs in
				// an integer register. Pure floating aggregates remain fail-closed here.
				return structure.Fields.Any(f => IsIntegerClassAggregate(f.Type, active));
			}
			finally
			{
				active.Remove(type);
			}
		}

		return type.Equals(TypeSymbol.SByte) || type.Equals(TypeSymbol.Byte)
			|| type.Equals(TypeSymbol.Short) || type.Equals(TypeSymbol.UShort)
			|| type.Equals(TypeSymbol.Int) || type.Equals(TypeSymbol.UInt)
			|| type.Equals(TypeSymbol.Long) || type.Equals(TypeSymbol.ULong)
			|| type.Equals(TypeSymbol.NInt) || type.Equals(TypeSymbol.NUInt)
			|| type.Equals(TypeSymbol.Char) || type.Equals(TypeSymbol.Bool);
	}
}
