using System.Xml.Linq;

namespace Cvolo.Packaging;

/// <summary>
/// Updates package references in a .cvlproj file while preserving the surrounding XML structure.
/// </summary>
public static class ProjectManifestWriter
{
	/// <summary>
	/// Adds a package reference or updates the version of an existing reference with the same ID.
	/// </summary>
	/// <param name="manifest">
	/// The project manifest whose project file is updated.
	/// </param>
	/// <param name="id">
	/// The package ID to add or update.
	/// </param>
	/// <param name="range">
	/// The version range written to the package reference.
	/// </param>
	public static void AddPackageReference(ProjectManifest manifest, string id, string range)
	{
		var doc = XDocument.Load(manifest.ProjectPath);
		var root = doc.Root ?? throw new InvalidDataException("Project file has no root element.");
		var existing = root
			.Elements("ItemGroup")
			.Elements("PackageReference")
			.FirstOrDefault(reference =>
				string.Equals((string?)reference.Attribute("Include"), id, StringComparison.OrdinalIgnoreCase));
		if (existing is not null)
		{
			existing.SetAttributeValue("Version", range);
			Save(doc, manifest.ProjectPath);

			return;
		}

		var itemGroup = root
			.Elements("ItemGroup")
			.FirstOrDefault(group => group
				.Elements("PackageReference")
				.Any());
		if (itemGroup is null)
		{
			itemGroup = new XElement("ItemGroup");
			root.Add(itemGroup);
		}

		itemGroup.Add(new XElement(
			"PackageReference",
			new XAttribute("Include", id),
			new XAttribute("Version", range)));
		Save(doc, manifest.ProjectPath);
	}

	/// <summary>
	/// Removes every package reference with the given package ID.
	/// </summary>
	/// <param name="manifest">
	/// The project manifest whose project file is updated.
	/// </param>
	/// <param name="id">
	/// The package ID whose references are removed.
	/// </param>
	/// <returns>
	/// <see langword="true"/> when at least one reference was removed; otherwise <see langword="false"/>.
	/// </returns>
	public static bool RemovePackageReference(ProjectManifest manifest, string id)
	{
		var doc = XDocument.Load(manifest.ProjectPath);
		var references = doc.Root
			?.Elements("ItemGroup")
			.Elements("PackageReference")
			.Where(reference =>
				string.Equals((string?)reference.Attribute("Include"), id, StringComparison.OrdinalIgnoreCase))
			.ToList() ?? [];

		foreach (var reference in references)
		{
			reference.Remove();
		}

		if (references.Count > 0)
		{
			Save(doc, manifest.ProjectPath);
		}

		return references.Count > 0;
	}

	/// <summary>
	/// Persists the modified project document back to its file.
	/// </summary>
	/// <param name="doc">
	/// The project XML document to save.
	/// </param>
	/// <param name="path">
	/// The destination project file path.
	/// </param>
	private static void Save(XDocument doc, string path)
	{
		doc.Save(path);
	}
}
