using System.Xml.Linq;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using D365FO.Core.Scaffolding;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>generate class</c>: <c>--access</c> and <c>--abstract</c> reach the declaration, and a base
/// class that is final or internal gives a warning before a class that does not compile is written.
/// </summary>
public sealed class ClassBaseRulesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"classbase-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly MetadataRepository _repo;

    public ClassBaseRulesTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "index.sqlite");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("Foundation") with
        {
            Classes = new[]
            {
                Class("ImportBase", "internal abstract class ImportBase\n{\n}", isFinal: false),
                Class("SealedBase", "public final class SealedBase\n{\n}", isFinal: true),
                Class("OpenBase", "public class OpenBase\n{\n}", isFinal: false),
                Class("HiddenBase", "[InternalUseOnly]\npublic class HiddenBase\n{\n}", isFinal: false),
            },
        });
    }

    public void Dispose()
    {
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ExtractedClass Class(string name, string declaration, bool isFinal)
    {
        var file = Path.Combine(_dir, name + ".xml");
        new XDocument(new XElement("AxClass",
            new XElement("Name", name),
            new XElement("SourceCode", new XElement("Declaration", new XCData(declaration))))).Save(file);
        return new ExtractedClass(name, null, false, isFinal, file, Array.Empty<ExtractedMethod>());
    }

    [Theory]
    [InlineData(false, false, true, "public final class ConJob")]
    [InlineData(false, false, false, "public class ConJob")]
    [InlineData(true, false, true, "internal final class ConJob")]
    [InlineData(true, true, true, "internal abstract class ConJob")]
    [InlineData(false, true, false, "public abstract class ConJob")]
    public void Access_and_abstract_reach_the_declaration(bool isInternal, bool isAbstract, bool isFinal, string header)
    {
        var doc = XppScaffolder.Class("ConJob", null, isFinal, null, null, null, isInternal, isAbstract);

        Assert.Equal(header + "\n{\n}", doc.Descendants("Declaration").Single().Value);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("", true, false)]
    [InlineData("public", true, false)]
    [InlineData("Internal", true, true)]
    [InlineData("private", false, false)]
    [InlineData("protected", false, false)]
    public void Access_accepts_public_and_internal_only(string? access, bool valid, bool isInternal)
    {
        Assert.Equal(valid, XppScaffolder.TryParseClassAccess(access, out var parsed));
        Assert.Equal(isInternal, parsed);
    }

    [Fact]
    public void A_public_class_on_an_internal_base_is_told_to_be_internal()
    {
        var warning = Assert.Single(ClassBaseRules.Check(_repo, "ConImport", "ImportBase", isInternal: false, installTo: "Foundation"));

        Assert.Contains("--access internal", warning);
    }

    [Fact]
    public void An_internal_class_on_an_internal_base_of_its_own_model_is_fine()
        => Assert.Empty(ClassBaseRules.Check(_repo, "ConImport", "ImportBase", isInternal: true, installTo: "Foundation"));

    [Fact]
    public void An_internal_base_of_another_model_cannot_be_extended_at_all()
    {
        var warning = Assert.Single(ClassBaseRules.Check(_repo, "ConImport", "ImportBase", isInternal: true, installTo: "Contoso"));

        Assert.Contains("model 'Foundation'", warning);
        Assert.Contains("model 'Contoso'", warning);
    }

    [Fact]
    public void A_final_base_is_reported()
        => Assert.Contains("is final", Assert.Single(ClassBaseRules.Check(_repo, "ConJob", "SealedBase", false, "Contoso")));

    [Fact]
    public void An_internal_use_only_base_is_reported()
        => Assert.Contains("[InternalUseOnly]", Assert.Single(ClassBaseRules.Check(_repo, "ConJob", "HiddenBase", false, "Contoso")));

    [Theory]
    [InlineData("OpenBase")]
    [InlineData("NotInTheIndex")]
    [InlineData(null)]
    public void A_public_base_or_one_the_index_does_not_know_gives_no_warning(string? extends)
        => Assert.Empty(ClassBaseRules.Check(_repo, "ConJob", extends, false, "Contoso"));
}
