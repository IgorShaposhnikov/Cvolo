using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;

namespace Cvolo.Analysis.Symbols.Structs;

/// <summary>
/// One named field of a struct type together with its storage type and metadata.
/// </summary>
public sealed class StructFieldSymbol(string name, TypeSymbol type)
{
	/// <summary>
	/// Source name of the field.
	/// </summary>
	public string Name { get; } = name;

	/// <summary>
	/// Declared type of the field.
	/// </summary>
	public TypeSymbol Type { get; } = type;

	/// <summary>
	/// Origin of the field binding in the declaration.
	/// </summary>
	public OriginKind Origin { get; set; } = OriginKind.Local;

	/// <summary>
	/// True when the field was inserted to break a recursive value-layout cycle.
	/// </summary>
	public bool IsCycleCut { get; set; } = false;

	/// <summary>
	/// The field's visibility tier; defaults to private per the Strict Safe Defaults rule.
	/// </summary>
	public Visibility Visibility { get; set; } = Visibility.Private;
}
