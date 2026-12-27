using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Packages;
using Cvolo.Drivers;
using Cvolo.Packaging;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// Bodyless builtin extension declarations are visible to package compilation, but only the
/// ordinary body-bearing extension helper is published as package template source.
/// </summary>
public sealed class PackageBuiltinExtensionUsageTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-pkg-builtin-" + Guid.NewGuid().ToString("N"));

	public PackageBuiltinExtensionUsageTests()
	{
		Directory.CreateDirectory(_root);
	}

	[Fact]
	public void PackedExtensionUsingFormatterBuiltin_PreservesOrdinaryHelperOnly()
	{
		var libraryDirectory = Path.Combine(_root, "liblabels");
		Directory.CreateDirectory(libraryDirectory);
		File.WriteAllText(Path.Combine(libraryDirectory, "Labels.cvlproj"), """
<Project Sdk="Cvolo.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <AssemblyName>Labels</AssemblyName>
    <PackageId>Labels</PackageId>
    <Version>1.0.0</Version>
  </PropertyGroup>
</Project>
""");
		File.WriteAllText(Path.Combine(libraryDirectory, "Labels.cvl"), """
namespace Labels;

public struct Label {
    public string Name;
}

public extension Label {
    public void WriteTo(refvar Formatter formatter) {
        formatter.Write(Name);
    }
}
""");

		var signingKey = Path.Combine(_root, "labels.key");
		File.WriteAllBytes(signingKey, Enumerable.Range(64, 32).Select(i => (byte)i).ToArray());
		var packagePath = Path.Combine(_root, "Labels.1.0.0.cvlib");
		PackPipeline.Execute(libraryDirectory, new PackOptions
		{
			OutputPath = packagePath,
			SigningKeyPath = signingKey,
			Targets = [TargetTriple.HostTriple()]
		});

		using var archive = CvlArchiveReader.Read(packagePath);
		var templateUnit = Assert.Single(PackageTemplateSource.Read(archive, "Labels", "1.0.0"));
		var extension = Assert.Single(
			templateUnit.NamespaceDeclaration!.Members
				.OfType<ExtensionDeclarationSyntax>()
				.Where(declaration => declaration.ExtendedTypeName == "Label"));
		var method = Assert.Single(extension.Methods);
		Assert.Equal("WriteTo", method.Name);
		Assert.True(method.HasBody);
		Assert.False(method.IsBuiltin);
	}

	public void Dispose()
	{
		GC.SuppressFinalize(this);
		if (Directory.Exists(_root))
			Directory.Delete(_root, recursive: true);
	}
}
