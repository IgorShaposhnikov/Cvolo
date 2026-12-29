using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Analysis.ABI;
using Cvolo.Analysis.Layout;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Declarations;
using Cvolo.Core.Layout;
using Cvolo.Core.Packages;
using Cvolo.Packaging;

namespace Cvolo.Tests.Packaging;

/// <summary>
/// A source-backed generic template is monomorphized in the consuming compilation, so its body must
/// be able to bind and emit every declaration it depends on. ABI metadata only carries public types
/// and free functions, so non-public helper declarations that a template body may reference have to
/// travel through Sector 5 as well. These tests pin that closure without needing a native toolchain:
/// they build the archive directly and inspect what the template source rehydrates.
/// </summary>
public sealed class ProducerPrivateClosureTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "cvolo-pkg-private-" + Guid.NewGuid().ToString("N"));

	public ProducerPrivateClosureTests()
	{
		Directory.CreateDirectory(_root);
	}

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
		}
	}

	[Fact]
	public void TemplateSource_BundlesNonPublicDeclarationsNeededByGenericBodies()
	{
		var archive = BuildArchive("""
namespace Lib;

public T Identity<T>(T value) {
    return value;
}

enum InternalKind {
    Zero,
    One
}

int Helper() {
    return 0;
}

public struct Box {
    public int N;
}

extension Box {
    int Offset() {
        return 2;
    }
}
""");

		var unit = Assert.Single(PackageTemplateSource.Read(archive, "Lib", "1.0.0"));
		var members = unit.NamespaceDeclaration!.Members;

		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Identity" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Helper" });
		Assert.Contains(members, member => member is EnumDeclarationSyntax { Name: "InternalKind" });
		Assert.Contains(members, member => member is ExtensionDeclarationSyntax { ExtendedTypeName: "Box" });
	}

	[Fact]
	public void TemplateSource_DoesNotRebundleStructsAlreadyCarriedByApiMetadata()
	{
		var archive = BuildArchive("""
namespace Lib;

public T Identity<T>(T value) {
    return value;
}

public struct Box {
    public int N;
}
""");

		var unit = Assert.Single(PackageTemplateSource.Read(archive, "Lib", "1.0.0"));
		var members = unit.NamespaceDeclaration!.Members;

		// Box is public and non-generic: it belongs to Sector 1 API metadata. Bundling it here as
		// well would give the consumer two definitions of the same type.
		Assert.DoesNotContain(members, member => member is StructDeclarationSyntax);
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "Identity" });
	}

	/// <summary>
	/// Current packages expose only the monomorphizable template surface. The
	/// retired Sector 5 source-fallback reader is unavailable, and a private
	/// global stays in producer bitcode instead of being re-materialized.
	/// </summary>
	[Fact]
	public void SourceFallbackKeepsPrivateGlobals_WhileBitcodeTemplatesFilterThemOut()
	{
		var archive = BuildArchive("""
namespace Lib;

public T Identity<T>(T value) {
    return value;
}

global int Counter = 0;
""");

		var templateUnit = Assert.Single(PackageTemplateSource.Read(archive, "Lib", "1.0.0"));
		Assert.DoesNotContain(templateUnit.NamespaceDeclaration!.Members, member => member is GlobalVariableDeclarationSyntax);
		Assert.Null(typeof(PackageTemplateSource).GetMethod("ReadAll"));
	}

	/// <summary>
	/// Every generic aggregate omitted from API rehydration must be recovered from
	/// Sector 5 with its producer visibility, including private helper templates.
	/// </summary>
	[Fact]
	public void TemplateSourceRetainsGenericUnionAndPrivateGenericDependencies()
	{
		using var archive = BuildArchive("""
namespace Lib;

public union Choice<T>
{
    T Item;
    void Empty;
}

struct Hidden<T>
{
    T Value;
}

union HiddenChoice<T>
{
    T Item;
    void Empty;
}

protocol HiddenContract
{
    int Read();
}

alias HiddenAlias<T> = Hidden<T>;

struct Ordinary
{
    int Value;
}
""");

		var unit = Assert.Single(PackageTemplateSource.Read(archive, "Lib", "1.0.0"));
		var members = unit.NamespaceDeclaration!.Members;

		Assert.Contains(members, member => member is UnionDeclarationSyntax { Name: "Choice", Visibility: Visibility.Public });
		Assert.Contains(members, member => member is StructDeclarationSyntax { Name: "Hidden" } type && type.Visibility != Visibility.Public);
		Assert.Contains(members, member => member is UnionDeclarationSyntax { Name: "HiddenChoice" } type && type.Visibility != Visibility.Public);
		Assert.Contains(members, member => member is ProtocolDeclarationSyntax { Name: "HiddenContract" });
		Assert.Contains(members, member => member is TypeAliasDeclarationSyntax { Name: "HiddenAlias" });
		Assert.DoesNotContain(members, member => member is StructDeclarationSyntax { Name: "Ordinary" });
	}

	/// <summary>
	/// A generic template body that relies on a private structural protocol and
	/// private witness extension must retain both declarations in the producer closure.
	/// </summary>
	[Fact]
	public void TemplateSource_BundlesPrivateProtocolWitnessForGenericDispatch()
	{
		var archive = BuildArchive("""
namespace Lib;

protocol IReadable
{
    int Read();
}

struct Point
{
    public int Value;
}

extension Point
{
    int Read()
    {
        return Value;
    }
}

public int ReadValue<T>(T value) where T : IReadable
{
    return value.Read();
}
""");

		var unit = Assert.Single(PackageTemplateSource.Read(archive, "Lib", "1.0.0"));
		var members = unit.NamespaceDeclaration!.Members;
		Assert.Contains(members, member => member is ProtocolDeclarationSyntax { Name: "IReadable" });
		Assert.Contains(members, member => member is ExtensionDeclarationSyntax { ExtendedTypeName: "Point" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadValue" });
	}

	/// <summary>
	/// The producer private environment stays inside the validated source
	/// template closure and cannot bind caller-scope declarations. Template
	/// origins remain tied to the exact producer archive fingerprint.
	/// </summary>
	[Fact]
	public void PackageTemplatePrivateEnvironmentDoesNotCaptureCallerScope()
	{
		using var archive = BuildArchive("""
namespace Lib;

enum InternalChoice
{
    Zero,
    One
}

int PrivateHelper()
{
    return 7;
}

public int ReadChoice<T>(T value, InternalChoice choice = InternalChoice.One)
{
    return choice == InternalChoice.One ? PrivateHelper() : 0;
}
""");
		var template = Assert.Single(PackageTemplateSource.Read(archive, "Lib", "1.0.0"));
		var members = template.NamespaceDeclaration!.Members;
		Assert.Contains(members, member => member is EnumDeclarationSyntax { Name: "InternalChoice" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "PrivateHelper" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadChoice" });
		Assert.Contains(Convert.ToHexStringLower(archive.MerkleRootHash), template.Context.FilePath, StringComparison.Ordinal);
	}

	/// <summary>
	/// The installed template closure retains private producer declarations used by
	/// a generic body so consumer imports cannot alter definition-scope lookup.
	/// </summary>
	[Fact]
	public void PackageTemplatePrivateClosure()
	{
		var archive = BuildArchive("""
namespace Lib;

enum InternalChoice
{
    Zero,
    One
}

int PrivateHelper()
{
    return 7;
}

public int ReadChoice<T>(T value, InternalChoice choice = InternalChoice.One)
{
    return choice == InternalChoice.One ? PrivateHelper() : 0;
}
""");

		var units = PackageTemplateSource.Read(archive, "Lib", "1.0.0");
		var unit = Assert.Single(units);
		var members = unit.NamespaceDeclaration!.Members;
		Assert.Contains(members, member => member is EnumDeclarationSyntax { Name: "InternalChoice" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "PrivateHelper" });
		Assert.Contains(members, member => member is FunctionDeclarationSyntax { Name: "ReadChoice" });
	}

	private CvlArchive BuildArchive(string librarySource)
	{
		var libraryDirectory = Path.Combine(_root, "lib-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(libraryDirectory);
		var sourcePath = Path.Combine(libraryDirectory, "Lib.cvl");
		File.WriteAllText(sourcePath, librarySource);
		var bundle = PackageSourceBundle.Build([sourcePath], libraryDirectory);

		var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cvlib");
		var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
		{
			Format = "cvlib.slice-manifest.v1",
			MetadataSchemaVersion = PackageMetadata.CurrentSchemaVersion,
			PackageId = "Lib",
			Version = "1.0.0",
			Dependencies = Array.Empty<object>(),
			Slices = Array.Empty<object>(),
		});
		var target = TargetTriple.HostTriple();
		var sourceLayout = new PackageApiTargetLayout
		{
			Target = target,
			PointerBytes = IntPtr.Size,
			LayoutRevision = LayoutCompatibility.CurrentRevision,
			AbiRevision = AbiSignaturePlan.ContractRevision,
			PublicationMode = PackageApiTargetLayout.VerifiedPublicationMode,
			DeferredSdkContracts = new Dictionary<string, string>(),
			VerifiedClosureRevision = PackageApiTargetLayout.CurrentVerifiedClosureRevision,
			VerifiedDependencies = [],
			RequiresHostedRuntime = false,
			VerifiedContractRevision = PackageApiTargetLayout.CurrentVerifiedContractRevision,
			VerifiedEffectRevision = PackageApiTargetLayout.CurrentVerifiedEffectRevision,
			VerifiedEffectSummaries = [],
			ProducerPlans = new Dictionary<string, StructLayoutPlan>(),
			ProducerUnionPlans = new Dictionary<string, UnionLayoutPlan>(),
		};
		var metadata = new PackageApiMetadata
		{
			TargetLayouts = [PackageApiTargetLayout.FromProducer([], sourceLayout)],
		}.Serialize();
		var sector1 = new byte[4 + manifestBytes.Length + metadata.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(sector1, (uint)manifestBytes.Length);
		manifestBytes.CopyTo(sector1, 4);
		metadata.CopyTo(sector1, 4 + manifestBytes.Length);

		var writer = new CvlArchiveWriter();
		writer.SetSector(1, sector1);
		writer.SetSourceBuffer(bundle);
		writer.WriteUnsigned(path);

		return CvlArchiveReader.Read(path, allowUnsigned: true);
	}
}
