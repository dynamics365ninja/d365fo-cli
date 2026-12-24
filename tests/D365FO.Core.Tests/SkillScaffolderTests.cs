using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Journal;
using D365FO.Core.Scaffolding;
using D365FO.Mcp;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>AxSkill</c>: the SKILL.md checks the platform's skill sync applies, the element shape, and
/// the element and its SKILL.md folder written, undone and deleted as one object.
/// </summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class SkillScaffolderTests : IDisposable
{
    private const string GoodSkill =
        "---\n" +
        "name: contoso-rental-check\n" +
        "description: Checks a rental agreement before it is confirmed.\n" +
        "fno-is-listed: true\n" +
        "metadata:\n" +
        "  version: 1.0.0\n" +
        "  author: Contoso\n" +
        "---\n" +
        "# Rental check\n\nRead the agreement and confirm the dates.\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"skill-{Guid.NewGuid():N}");
    private readonly string? _prevIndexDb;

    public SkillScaffolderTests()
    {
        Directory.CreateDirectory(_dir);
        _prevIndexDb = Environment.GetEnvironmentVariable("D365FO_INDEX_DB");
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", Path.Combine(_dir, "index", "d365fo-index.sqlite"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_INDEX_DB", _prevIndexDb);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string ElementPath(string name = "ContosoRentalSkill")
        => Path.Combine(_dir, "ContosoCore", "ContosoExt", "AxSkill", name + ".xml");

    // ---- SKILL.md checks ----------------------------------------------------

    [Fact]
    public void Front_matter_is_read_as_the_skill_sync_reads_it()
    {
        var fm = SkillScaffolder.ParseFrontMatter(GoodSkill);
        Assert.True(fm.HasFrontMatter);
        Assert.Equal("contoso-rental-check", fm.Name);
        Assert.Equal("1.0.0", fm.Version);
        Assert.Equal("Contoso", fm.Author);
        Assert.Equal("true", fm.Listed);
    }

    [Fact]
    public void A_block_scalar_description_and_quoted_values_are_read_whole()
    {
        var fm = SkillScaffolder.ParseFrontMatter(
            "---\r\nname: 'contoso-x'\r\ndescription: |\r\n  First line.\r\n  Second line.\r\n---\r\nbody");
        Assert.Equal("contoso-x", fm.Name);
        Assert.Equal("First line.\nSecond line.", fm.Description);
    }

    [Theory]
    [InlineData("# no front matter\nbody", "no front matter")]
    [InlineData("---\nname: contoso-x\ndescription: d\n", "no front matter")]   // never closed
    [InlineData("---\ndescription: d\n---\n", "no `name`")]
    [InlineData("---\nname: Contoso_Check\ndescription: d\n---\n", "is invalid")]
    [InlineData("---\nname: -contoso\ndescription: d\n---\n", "is invalid")]
    [InlineData("---\nname: contoso-x\n---\n", "no `description`")]
    [InlineData("---\nname: contoso-x\ndescription: d\nmetadata:\n  version: 1.0\n---\n", "MAJOR.MINOR.PATCH")]
    [InlineData("---\nname: contoso-x\ndescription: d\nmetadata:\n  version: 01.0.0\n---\n", "MAJOR.MINOR.PATCH")]
    [InlineData("---\nname: contoso-x\ndescription: d\nfno-is-listed: yes\n---\n", "fno-is-listed")]
    [InlineData("", "empty")]
    public void A_skill_md_the_skill_sync_would_refuse_is_refused(string markdown, string expected)
    {
        var problems = SkillScaffolder.InstructionProblems(markdown);
        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void A_description_over_the_table_field_size_is_refused()
    {
        var md = $"---\nname: contoso-x\ndescription: {new string('d', SkillScaffolder.DescriptionMax + 1)}\n---\n";
        Assert.Contains(SkillScaffolder.InstructionProblems(md), p => p.Contains("1000", StringComparison.Ordinal));
    }

    [Fact]
    public void A_good_skill_md_has_no_problems()
        => Assert.Empty(SkillScaffolder.InstructionProblems(GoodSkill));

    [Theory]
    [InlineData("../escape.md", "leaves the skill folder")]
    [InlineData("C:/abs.md", "absolute")]
    [InlineData("/abs.md", "absolute")]
    [InlineData("SKILL.md", "instructions, not a resource")]
    [InlineData("a//b.md", "empty segment")]
    public void A_resource_outside_the_skill_folder_is_refused(string path, string expected)
    {
        var (normalized, problem) = SkillScaffolder.NormalizeResourcePath(path);
        Assert.Null(normalized);
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void Prepare_normalizes_resource_paths_and_refuses_duplicates()
    {
        var ok = SkillScaffolder.Prepare(GoodSkill, [new("references\\catalogue.md", "x")]);
        Assert.Null(ok.Error);
        Assert.Equal("references/catalogue.md", Assert.Single(ok.Resources).RelativePath);

        var dup = SkillScaffolder.Prepare(GoodSkill, [new("a.md", "x"), new("A.md", "y")]);
        Assert.Contains("listed twice", dup.Error);
    }

    [Fact]
    public void Skill_files_are_crlf_without_a_bom()
    {
        var bytes = SkillScaffolder.FileBytes("\uFEFFa\nb\r\nc");
        Assert.Equal("a\r\nb\r\nc", Encoding.UTF8.GetString(bytes));
        Assert.NotEqual(0xEF, bytes[0]);
    }

    // ---- element --------------------------------------------------------------

    /// <summary>
    /// The MCP server's tests hold the bridge's own round trip of this shape: Metadata.V1, the
    /// children in contract order. An element out of order is dropped by the reader without a word.
    /// </summary>
    [Fact]
    public void The_element_is_written_in_contract_order_in_the_v1_namespace()
    {
        var path = ElementPath();
        var doc = SkillScaffolder.Skill("ContosoRentalSkill",
            SkillScaffolder.InstructionsPath("ContosoCore", "ContosoExt", "ContosoRentalSkill"),
            ["references/catalogue.md"], "ContosoRentalSkillsFlight");
        ScaffoldFileWriter.Write(doc, path);

        var root = XDocument.Load(path).Root!;
        Assert.Equal("Microsoft.Dynamics.AX.Metadata.V1", root.Name.NamespaceName);
        Assert.Equal(["Name", "Instructions", "Resources", "FeatureClass"], root.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(@"ContosoCore\ContosoExt\AxSkill\ContosoRentalSkill\SKILL.md", root.Elements().First(e => e.Name.LocalName == "Instructions").Value);
        Assert.Equal("references/catalogue.md", root.Descendants().First(e => e.Name.LocalName == "RelativePath").Value);
    }

    /// <summary>
    /// Packages paths are Windows paths. The MCP server's first CI run failed on a Linux host
    /// because a host path API did not treat the backslash as a separator.
    /// </summary>
    [Theory]
    [InlineData(@"C:\Packages\ContosoCore\ContosoExt\AxSkill\ContosoRentalSkill.xml")]
    [InlineData(@"K:\AosService\PackagesLocalDirectory/ContosoCore/ContosoExt/AxSkill/ContosoRentalSkill.xml")]
    [InlineData("/mnt/packages/ContosoCore/ContosoExt/AxSkill/ContosoRentalSkill.xml")]
    public void Package_and_model_come_from_a_windows_path_on_any_host(string path)
    {
        Assert.Equal(("ContosoCore", "ContosoExt"), SkillScaffolder.PackageAndModelOf(path));
        Assert.True(SkillScaffolder.IsElementPath(path));
    }

    [Fact]
    public void A_path_outside_an_axskill_folder_names_no_model()
        => Assert.Equal((null, null), SkillScaffolder.PackageAndModelOf(@"C:\staging\ContosoRentalSkill.xml"));

    // ---- write, undo, delete ----------------------------------------------------

    private ScaffoldFileWriter.WriteResult WriteSkill(bool overwrite = false, string instructions = GoodSkill)
    {
        var prepared = SkillScaffolder.Prepare(instructions, [new("references/catalogue.md", "catalogue\n")]);
        Assert.Null(prepared.Error);
        var doc = SkillScaffolder.Skill("ContosoRentalSkill",
            SkillScaffolder.InstructionsPath("ContosoCore", "ContosoExt", "ContosoRentalSkill"),
            prepared.Resources.Select(r => r.RelativePath));
        return ScaffoldFileWriter.Write(doc, ElementPath(), overwrite, companions: SkillScaffolder.Companions(prepared));
    }

    private string SkillDir => Path.Combine(_dir, "ContosoCore", "ContosoExt", "AxSkill", "ContosoRentalSkill");

    [Fact]
    public void The_element_and_its_skill_folder_are_written_together()
    {
        var res = WriteSkill();

        Assert.True(File.Exists(res.Path));
        var skillMd = File.ReadAllBytes(Path.Combine(SkillDir, "SKILL.md"));
        Assert.Contains("\r\n", Encoding.UTF8.GetString(skillMd));
        Assert.NotEqual(0xEF, skillMd[0]);
        Assert.True(File.Exists(Path.Combine(SkillDir, "references", "catalogue.md")));
        Assert.Equal(2, res.Companions.Count);
    }

    [Fact]
    public void One_undo_step_removes_the_element_and_the_skill_folder()
    {
        WriteSkill();

        var undo = UndoEngine.Undo(ModificationJournal.ForIndex(), steps: 1, dryRun: false);

        Assert.True(undo.AllOk, undo.Steps.FirstOrDefault()?.Error);
        Assert.False(File.Exists(ElementPath()));
        Assert.False(Directory.Exists(SkillDir));
    }

    [Fact]
    public void Undoing_a_create_keeps_a_file_added_to_the_skill_folder_since()
    {
        WriteSkill();
        var added = Path.Combine(SkillDir, "references", "added-by-hand.md");
        File.WriteAllText(added, "not in the journal");

        var undo = UndoEngine.Undo(ModificationJournal.ForIndex(), steps: 1, dryRun: false);

        Assert.True(undo.AllOk, undo.Steps.FirstOrDefault()?.Error);
        Assert.Equal("not in the journal", File.ReadAllText(added));
        Assert.False(File.Exists(ElementPath()));
        Assert.False(File.Exists(Path.Combine(SkillDir, "SKILL.md")));
    }

    [Fact]
    public void A_delete_stopped_by_an_open_skill_file_can_still_be_undone()
    {
        if (!OperatingSystem.IsWindows()) return; // an open file does not block its removal elsewhere
        WriteSkill();
        var skillMd = Path.Combine(SkillDir, "SKILL.md");
        var before = File.ReadAllBytes(skillMd);
        using (File.Open(skillMd, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<Exception>(() => ScaffoldFileWriter.Delete(ElementPath()));

        var undo = UndoEngine.Undo(ModificationJournal.ForIndex(), steps: 1, dryRun: false);

        Assert.True(undo.AllOk, undo.Steps.FirstOrDefault()?.Error);
        Assert.True(File.Exists(ElementPath()));
        Assert.Equal(before, File.ReadAllBytes(skillMd));
        Assert.True(File.Exists(Path.Combine(SkillDir, "references", "catalogue.md")));
    }

    [Fact]
    public void Undoing_an_overwrite_puts_the_previous_skill_md_back()
    {
        WriteSkill();
        var before = File.ReadAllBytes(Path.Combine(SkillDir, "SKILL.md"));
        WriteSkill(overwrite: true, instructions: GoodSkill.Replace("1.0.0", "1.1.0"));
        Assert.Contains("1.1.0", File.ReadAllText(Path.Combine(SkillDir, "SKILL.md")));

        var undo = UndoEngine.Undo(ModificationJournal.ForIndex(), steps: 1, dryRun: false);

        Assert.True(undo.AllOk, undo.Steps.FirstOrDefault()?.Error);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(SkillDir, "SKILL.md")));
        Assert.True(File.Exists(ElementPath()));
    }

    [Fact]
    public void An_existing_skill_md_refuses_the_write_without_overwrite_before_anything_is_written()
    {
        Directory.CreateDirectory(SkillDir);
        File.WriteAllText(Path.Combine(SkillDir, "SKILL.md"), "someone else's");

        Assert.Throws<IOException>(() => WriteSkill());
        Assert.False(File.Exists(ElementPath()));
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(SkillDir, "SKILL.md")));
    }

    [Fact]
    public void Delete_takes_the_skill_folder_and_undo_restores_it_byte_for_byte()
    {
        WriteSkill();
        var skillMd = File.ReadAllBytes(Path.Combine(SkillDir, "SKILL.md"));

        var deleted = ScaffoldFileWriter.Delete(ElementPath());

        Assert.Equal(SkillDir, deleted.CompanionDirectory);
        Assert.False(Directory.Exists(SkillDir));

        var undo = UndoEngine.Undo(ModificationJournal.ForIndex(), steps: 1, dryRun: false);

        Assert.True(undo.AllOk, undo.Steps.FirstOrDefault()?.Error);
        Assert.True(File.Exists(ElementPath()));
        Assert.Equal(skillMd, File.ReadAllBytes(Path.Combine(SkillDir, "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(SkillDir, "references", "catalogue.md")));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/x.md")]
    public void A_companion_path_from_the_journal_cannot_leave_its_folder(string relativePath)
        => Assert.Throws<InvalidOperationException>(() => ScaffoldFileWriter.CompanionTarget(SkillDir, relativePath));

    // ---- MCP ----------------------------------------------------------------------

    [Fact]
    public void Generate_object_skill_writes_the_element_and_its_skill_md()
    {
        var db = Path.Combine(_dir, "mcp.sqlite");
        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        try
        {
            var handlers = new ToolHandlers(repo);
            var args = JsonSerializer.Serialize(new
            {
                objectType = "skill",
                name = "ContosoRentalSkill",
                instructions = GoodSkill,
                resources = new[] { new { relativePath = "references/catalogue.md", content = "c" } },
                featureClass = "ContosoRentalSkillsFlight",
                @out = ElementPath(),
            });
            using var parsed = JsonDocument.Parse(args);
            var result = ToolCatalog.All.Single(d => d.Name == "generate_object").Invoke(handlers, parsed.RootElement);
            var envelope = JsonDocument.Parse(D365Json.Serialize(result)).RootElement.Clone();

            Assert.True(envelope.GetProperty("ok").GetBoolean(), envelope.ToString());
            Assert.Equal(@"ContosoCore\ContosoExt\AxSkill\ContosoRentalSkill\SKILL.md",
                envelope.GetProperty("data").GetProperty("instructions").GetString());
            Assert.True(File.Exists(Path.Combine(SkillDir, "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(SkillDir, "references", "catalogue.md")));
        }
        finally
        {
            SqlitePool.ReleaseFor(db);
        }
    }

    [Fact]
    public void Generate_object_skill_refuses_a_bad_skill_md_and_writes_nothing()
    {
        var db = Path.Combine(_dir, "mcp2.sqlite");
        var repo = new MetadataRepository(db);
        repo.EnsureSchema();
        try
        {
            var handlers = new ToolHandlers(repo);
            var result = handlers.GenerateSkill("ContosoRentalSkill", "---\nname: Bad_Name\ndescription: d\n---\n", null, null,
                null, null, null, null, ElementPath(), false);

            Assert.False(result.Ok);
            Assert.Equal("SKILL_REFUSED", result.Error!.Code);
            Assert.False(File.Exists(ElementPath()));
        }
        finally
        {
            SqlitePool.ReleaseFor(db);
        }
    }
}
