namespace Cvolo.Compiler.Tooling;

/// <summary>
/// One source declaration of a symbol: the document it lives in, the full declaration range, and
/// the name selection span used for editor navigation.
/// </summary>
public sealed record SymbolDefinition(DocumentId DocumentId, TextSpan Range, TextSpan SelectionSpan);

/// <summary>
/// One source document extracted from a package version.
/// </summary>
public sealed record PackageSourceDocument(
	string PackageId,
	string Version,
	string RelativePath,
	string FilePath,
	string Source);

/// <summary>
/// One source declaration inside a package document.
/// </summary>
public sealed record PackageSourceDefinition(
	string FilePath,
	string Source,
	TextSpan Range,
	TextSpan SelectionSpan);
