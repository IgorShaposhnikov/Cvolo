using Cvolo.Analysis;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;

namespace Cvolo.Compiler.Tooling.Internal;

/// <summary>
/// Computes the editor CodeLens entries for a whole document in one batched pass. Reference counts
/// are resolved lazily, one pass per requested symbol rather than one whole-project occurrence scan,
/// and layout comes from the compiler's authoritative layout service, so the numbers shown in the
/// editor are the same numbers <c>sizeof</c>, <c>alignof</c> and <c>offsetof</c> report.
/// </summary>
internal static class CodeLensService
{
	/// <summary>
	/// The separator between the facts of one lens title, e.g. the layout facts.
	/// <para>
	/// Deliberately a comma, never <c>|</c>: an editor joins the several lenses of one line with its own
	/// <c>|</c>, so a pipe inside a title makes one lens read as two and hides where one ends. A
	/// struct declared on a single line would then show a row that looks like duplicated lenses.
	/// </para>
	/// </summary>
	private const char Separator = ',';

	/// <summary>
	/// Computes the CodeLens entries for a document selected by its identifier.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing the document and navigation index.
	/// </param>
	/// <param name="document">
	/// The document identifier to inspect.
	/// </param>
	/// <param name="options">
	/// The enabled lens categories for this request.
	/// </param>
	/// <returns>
	/// The computed CodeLens entries for the document.
	/// </returns>
	internal static IReadOnlyList<ToolingCodeLensInfo> GetCodeLenses(ProjectSnapshot snapshot, DocumentId document, ToolingCodeLensOptions options)
	{
		return GetCodeLenses(snapshot, snapshot.GetDocument(document), options);
	}

	/// <summary>
	/// Computes the CodeLens entries for a document snapshot in one batched pass.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing analysis and layout data.
	/// </param>
	/// <param name="document">
	/// The document snapshot to inspect.
	/// </param>
	/// <param name="options">
	/// The enabled lens categories for this request.
	/// </param>
	/// <returns>
	/// The computed CodeLens entries in source order.
	/// </returns>
	internal static IReadOnlyList<ToolingCodeLensInfo> GetCodeLenses(ProjectSnapshot snapshot, DocumentSnapshot document, ToolingCodeLensOptions options)
	{
		ArgumentNullException.ThrowIfNull(document);

		var navigation = snapshot.GetNavigationIndex();
		var context = snapshot.GetAnalysis().BinderContext;
		var symbols = TypeLayoutView.Flatten(navigation.DocumentSymbols(document.Id)).ToList();

		// Reference counts are gathered for exactly the lenses this document will show: the whole
		// occurrence index exists to serve whole-project queries such as highlights, and building it
		// just to count a dozen names drags in every generated identifier in the project.
		IReadOnlyDictionary<SymbolId, int> referenceCounts = new Dictionary<SymbolId, int>();
		var referenceCountsAvailable = false;

		if (options.References && context is not null)
		{
			var targets = new List<OccurrenceIndex.ReferenceCountTarget>(symbols.Count);

			foreach (var (symbol, _) in symbols)
			{
				if (!ShouldShowReferences(options, symbol.Kind, navigation.Declaration(symbol.SymbolId)))
					continue;

				targets.Add(new OccurrenceIndex.ReferenceCountTarget(
					symbol.SymbolId,
					symbol.Name));
			}

			referenceCounts = OccurrenceIndex.ReferenceCounts(snapshot, navigation, targets);
			referenceCountsAvailable = true;
		}

		var result = new List<ToolingCodeLensInfo>();

		foreach (var (symbol, owner) in symbols)
		{
			var declaration = navigation.Declaration(symbol.SymbolId);

			if (options.References && referenceCountsAvailable && ShouldShowReferences(options, symbol.Kind, declaration))
			{
				var count = referenceCounts.TryGetValue(symbol.SymbolId, out var found) ? found : 0;
				result.Add(new ToolingCodeLensInfo(
					symbol.SelectionSpan,
					ToolingCodeLensKind.References,
					$"{count} reference{(count == 1 ? string.Empty : "s")}",
					symbol.SymbolId,
					null,
					null,
					new ToolingReferenceCount(symbol.SymbolId, count)));
			}

			if (options.Layout && TypeLayoutView.TryInspect(snapshot, declaration, context, out var inspection))
			{
				result.Add(new ToolingCodeLensInfo(
					symbol.SelectionSpan,
					ToolingCodeLensKind.Layout,
					LayoutTitle(inspection),
					symbol.SymbolId,
					inspection,
					null));
			}
			else if (options.FieldLayout && TryFieldLayout(snapshot, symbol, owner, navigation, context, out var fieldLayout))
			{
				result.Add(new ToolingCodeLensInfo(
					symbol.SelectionSpan,
					ToolingCodeLensKind.Layout,
					FieldLayoutTitle(fieldLayout),
					symbol.SymbolId,
					null,
					null,
					null,
					fieldLayout));
			}

			if (options.NativeInterop && TryLinkage(navigation, symbol, out var linkage))
			{
				result.Add(new ToolingCodeLensInfo(
					symbol.SelectionSpan,
					ToolingCodeLensKind.NativeInterop,
					LinkageTitle(linkage),
					symbol.SymbolId,
					null,
					linkage));
			}
		}

		return
		[
			.. result
				.OrderBy(lens => lens.Range.Start)
				.ThenBy(lens => lens.Kind)
		];
	}

	/// <summary>
	/// Resolves the compiler-computed type layout for the declaration at one source position.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing layout data.
	/// </param>
	/// <param name="document">
	/// The document containing the requested position.
	/// </param>
	/// <param name="position">
	/// The source position whose layout is requested.
	/// </param>
	/// <returns>
	/// The layout inspection, or <see langword="null"/> when no layout is available.
	/// </returns>
	internal static TypeLayoutInspection? GetTypeLayoutAtPosition(ProjectSnapshot snapshot, DocumentSnapshot document, int position)
	{
		return TypeLayoutView.At(snapshot, document, position);
	}

	/// <summary>
	/// Resolves the compiler-computed type layout for a named type subject in a document.
	/// </summary>
	/// <param name="snapshot">
	/// The project snapshot providing layout data.
	/// </param>
	/// <param name="document">
	/// The document containing the subject declaration.
	/// </param>
	/// <param name="subject">
	/// The type name whose layout is requested.
	/// </param>
	/// <returns>
	/// The layout inspection, or <see langword="null"/> when no layout is available.
	/// </returns>
	internal static TypeLayoutInspection? GetTypeLayoutBySubject(ProjectSnapshot snapshot, DocumentSnapshot document, string subject)
	{
		return TypeLayoutView.BySubject(snapshot, document, subject);
	}

	/// <summary>
	/// Produces the compiler-computed storage facts for one field, or false when the field has no
	/// reportable layout. A field is eligible when it is a struct or union field, its containing type
	/// has an authoritative layout, and the field appears in that layout. Everything else - an
	/// unresolved generic template, an enum variant (whose storage is its backing integer, not a
	/// member list), a compiler-generated declaration with no source field, and a type whose layout
	/// the compiler cannot describe numerically - simply produces no lens rather than a guess.
	/// </summary>
	private static bool TryFieldLayout(
		ProjectSnapshot snapshot,
		DocumentSymbolInfo symbol,
		DocumentSymbolInfo? owner,
		NavigationIndex navigation,
		BindingContext? context,
		out ToolingFieldLayoutInfo fieldLayout)
	{
		fieldLayout = null!;

		if (context is null)
		{
			return false;
		}

		if (owner is null)
		{
			return false;
		}

		if (symbol.Kind is not ToolingSymbolKind.Field)
		{
			return false;
		}

		if (navigation.Declaration(owner.SymbolId) is not (StructDeclarationSyntax or UnionDeclarationSyntax))
		{
			return false;
		}

		if (!TypeLayoutView.TryInspect(snapshot, navigation.Declaration(owner.SymbolId), context, out var layout))
		{
			return false;
		}

		if (layout.Members.FirstOrDefault(member => string.Equals(member.Name, symbol.Name, StringComparison.Ordinal)) is not { } member)
		{
			return false;
		}

		var padding = layout.Padding.FirstOrDefault(region => region.Kind == ToolingPaddingKind.Internal && region.Offset + region.Size == member.Offset);
		var paddingBefore = padding is { } pad ? pad.Size : 0L;

		fieldLayout = new ToolingFieldLayoutInfo(
			layout.TypeDisplay,
			member.Name,
			member.Offset,
			member.Size,
			member.Alignment,
			paddingBefore);

		return true;
	}

	/// <summary>
	/// Decides whether a declaration gets a reference lens. A member lens is opt-in because a large
	/// struct or enum would otherwise get one line per field, and an extension block is not a
	/// first-class referenceable symbol, so no artificial "references to extension T" lens is
	/// invented for it; its members are separate symbols.
	/// </summary>
	private static bool ShouldShowReferences(ToolingCodeLensOptions options, ToolingSymbolKind kind, SyntaxNode? declaration)
	{
		if (declaration is ExtensionDeclarationSyntax)
			return false;

		if (kind is ToolingSymbolKind.Field or ToolingSymbolKind.EnumMember)
			return options.Members;

		return kind switch
		{
			ToolingSymbolKind.Struct
				or ToolingSymbolKind.Union
				or ToolingSymbolKind.Enum
				or ToolingSymbolKind.Interface
				or ToolingSymbolKind.Protocol
				or ToolingSymbolKind.Delegate
				or ToolingSymbolKind.TypeAlias
				or ToolingSymbolKind.Function
				or ToolingSymbolKind.Method
				or ToolingSymbolKind.ExtensionMethod
				or ToolingSymbolKind.AssociatedFunction
				or ToolingSymbolKind.Operator
				or ToolingSymbolKind.Constructor
				or ToolingSymbolKind.Destructor
				or ToolingSymbolKind.Global
				or ToolingSymbolKind.Constant => true,
			_ => false,
		};
	}

	/// <summary>
	/// Formats the declaration size, alignment, and padding facts into one layout lens title.
	/// </summary>
	/// <param name="layout">
	/// The layout inspection whose summary is formatted.
	/// </param>
	/// <returns>
	/// The formatted layout lens title.
	/// </returns>
	private static string LayoutTitle(TypeLayoutInspection layout)
	{
		return $"size {layout.Size}B{Separator} align {layout.Alignment}B{Separator} padding {layout.PaddingSize}B";
	}

	/// <summary>
	/// Where one field is stored. The offset comes first because that is the question a field layout
	/// lens answers; the padding that precedes the field is appended so a gap in the offsets is
	/// explained where it appears, and tail padding stays with the type summary.
	/// </summary>
	private static string FieldLayoutTitle(ToolingFieldLayoutInfo field)
	{
		return $"offset {field.Offset}B{Separator} size {field.Size}B{Separator} align {field.Alignment}B"
			+ (field.PaddingBefore > 0 ? $"{Separator} pad {field.PaddingBefore}B before" : string.Empty);
	}

	/// <summary>
	/// Formats one native linkage fact into a compact lens title.
	/// </summary>
	/// <param name="linkage">
	/// The linkage fact to format.
	/// </param>
	/// <returns>
	/// The formatted linkage lens title.
	/// </returns>
	private static string LinkageTitle(NativeLinkageInfo linkage)
	{
		var direction = linkage.Direction == NativeLinkageDirection.Import ? "import" : "export";
		var convention = string.IsNullOrEmpty(linkage.CallingConvention) ? string.Empty : $"{linkage.CallingConvention} {Separator}";
		var library = string.IsNullOrEmpty(linkage.Library) ? string.Empty : $"{linkage.Library} {Separator}";

		return $"{direction} {convention}{library}{linkage.ExternalName}";
	}

	/// <summary>
	/// Maps already-resolved interop metadata onto a linkage fact. Nothing is inferred from a call
	/// site: in particular no register assignment or ABI classification is ever reported.
	/// </summary>
	private static bool TryLinkage(NavigationIndex navigation, DocumentSymbolInfo symbol, out NativeLinkageInfo linkage)
	{
		linkage = null!;

		if (navigation.NativeInteropFor(symbol.SymbolId) is not { } interop)
			return false;

		var resolved = interop.Kind switch
		{
			NativeInteropKind.ForeignGlobal => new NativeLinkageInfo(
				NativeLinkageDirection.Import,
				interop.LibraryName,
				interop.CallingConvention,
				interop.ImportName ?? symbol.Name),
			NativeInteropKind.Export => new NativeLinkageInfo(
				NativeLinkageDirection.Export,
				null,
				interop.CallingConvention,
				symbol.Name),
			NativeInteropKind.NativeDelegate => new NativeLinkageInfo(
				NativeLinkageDirection.Import,
				interop.LibraryName,
				interop.CallingConvention,
				symbol.Name),
			_ => null,
		};
		if (resolved is null)
			return false;

		linkage = resolved;

		return true;
	}
}
