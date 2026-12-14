using System.Diagnostics;
using System.Text.Json;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>labels audit --base &lt;ref&gt;</c>: the label changes a branch made in some languages and not
/// in the others. The untranslated check also reports old debt, so a pull request needs the
/// narrower answer: what did this change leave behind?
/// </summary>
public sealed class LabelParityTests : IDisposable
{
    private readonly string _repoRoot = Path.Combine(Path.GetTempPath(), $"d365fo-label-parity-{Guid.NewGuid():N}");
    private readonly string _model;

    public LabelParityTests()
    {
        _model = Path.Combine(_repoRoot, "Metadata", "Fleet", "Fleet");
        Directory.CreateDirectory(_model);
        Git("init", "-q");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");

        // At the base: an old key already missing in da (debt the parity check must not report).
        WriteLabels("en-us", "Plan=Plan", "Kpi=Key figure", "Old=Old text", "Gone=Gone", "Debt=Debt");
        WriteLabels("da", "Plan=Plan", "Kpi=Nøgletal", "Old=Gammel tekst", "Gone=Væk");
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        Git("branch", "base");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repoRoot, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_repoRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void A_key_added_in_one_language_only_is_reported()
    {
        WriteLabels("en-us", "Plan=Plan", "Kpi=Key figure", "Old=Old text", "Gone=Gone", "Debt=Debt", "New=New");
        WriteLabels("da", "Plan=Plan", "Kpi=Nøgletal", "Old=Gammel tekst", "Gone=Væk");

        var parity = Parity();

        var added = Assert.Single(parity.GetProperty("added").EnumerateArray());
        Assert.Equal("@Fleet:New", added.GetProperty("label").GetString());
        Assert.Equal(["en-us"], Strings(added, "addedIn"));
        Assert.Equal(["da"], Strings(added, "missingIn"));
    }

    [Fact]
    public void Old_debt_is_left_to_the_untranslated_check()
    {
        // Debt has been missing in da since the base, so this branch did not cause it.
        var parity = Parity();

        Assert.Equal(0, parity.GetProperty("counts").GetProperty("added").GetInt32());
        Assert.Equal(0, parity.GetProperty("counts").GetProperty("changed").GetInt32());
        Assert.Equal(0, parity.GetProperty("counts").GetProperty("removed").GetInt32());
    }

    [Fact]
    public void A_text_changed_in_one_language_is_reported_with_the_languages_that_kept_the_old_text()
    {
        WriteLabels("en-us", "Plan=Plan", "Kpi=Key performance indicator", "Old=Old text", "Gone=Gone", "Debt=Debt");

        var changed = Assert.Single(Parity().GetProperty("changed").EnumerateArray());

        Assert.Equal("@Fleet:Kpi", changed.GetProperty("label").GetString());
        Assert.Equal(["en-us"], Strings(changed, "changedIn"));
        Assert.Equal(["da"], Strings(changed, "unchangedIn"));
    }

    [Fact]
    public void A_text_changed_in_every_language_and_a_comment_change_are_not_reported()
    {
        WriteLabels("en-us", "Plan=Plan", " ;A comment", "Kpi=KPI", "Old=Old text", "Gone=Gone", "Debt=Debt");
        WriteLabels("da", "Plan=Plan", " ;En kommentar", "Kpi=KPI", "Old=Gammel tekst", "Gone=Væk");

        Assert.Empty(Parity().GetProperty("changed").EnumerateArray());
    }

    [Fact]
    public void A_key_removed_from_one_language_only_is_reported()
    {
        WriteLabels("da", "Plan=Plan", "Kpi=Nøgletal", "Old=Gammel tekst");

        var removed = Assert.Single(Parity().GetProperty("removed").EnumerateArray());

        Assert.Equal("@Fleet:Gone", removed.GetProperty("label").GetString());
        Assert.Equal(["da"], Strings(removed, "removedIn"));
        Assert.Equal(["en-us"], Strings(removed, "stillIn"));
    }

    [Fact]
    public void Committed_and_uncommitted_changes_both_count()
    {
        WriteLabels("en-us", "Plan=Plan", "Kpi=Key figure", "Old=Old text", "Gone=Gone", "Debt=Debt", "Committed=C");
        Git("commit", "-q", "-am", "branch");
        WriteLabels("en-us", "Plan=Plan", "Kpi=Key figure", "Old=Old text", "Gone=Gone", "Debt=Debt", "Committed=C", "Working=W");

        var labels = Parity().GetProperty("added").EnumerateArray().Select(a => a.GetProperty("label").GetString()).ToList();

        Assert.Equal(["@Fleet:Committed", "@Fleet:Working"], labels);
    }

    [Fact]
    public void A_ref_that_git_would_read_as_an_option_is_refused()
    {
        Assert.Null(LabelParity.Run(_model, "--all", 50, out var error));
        Assert.Contains("not a revision", error);
    }

    [Fact]
    public void An_unknown_ref_is_refused()
    {
        var result = LabelAudit.Run(null, "Fleet", _model, LabelAudit.Checks.Untranslated, baseRef: "no-such-branch");

        Assert.False(result.Ok);
        Assert.Equal("GIT_FAILED", result.Error!.Code);
        Assert.Contains("no-such-branch", result.Error.Message);
    }

    [Fact]
    public void Without_a_base_the_audit_has_no_parity_section()
    {
        var data = Data(LabelAudit.Run(null, "Fleet", _model, LabelAudit.Checks.Untranslated));

        Assert.False(data.TryGetProperty("parity", out var parity) && parity.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public void The_base_comparison_still_runs_when_the_uses_come_from_the_index()
    {
        var table = Path.Combine(_model, "AxTable", "FmVehicle.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(table)!);
        File.WriteAllText(table, "<AxTable><Name>FmVehicle</Name><Label>@Fleet:Plan</Label></AxTable>");
        WriteLabels("en-us", "Plan=Plan", "Kpi=Key figure", "Old=Old text", "Gone=Gone", "Debt=Debt", "New=New");
        var dbPath = Path.Combine(_repoRoot, "index.sqlite");
        try
        {
            var repo = new MetadataRepository(dbPath);
            repo.EnsureSchema();
            var batch = new D365FO.Core.Extract.MetadataExtractor { CaptureMethodSource = true }
                .ExtractModel(_model, "Fleet", isCustom: true);
            repo.ApplyExtract(batch, sourceFingerprint: null, indexMethodSource: true);

            var data = Data(LabelAudit.Run(repo, "Fleet", _model, LabelAudit.Checks.All, baseRef: "base"));

            Assert.Equal(1, data.GetProperty("scanned").GetProperty("usesFrom").GetProperty("index").GetInt32());
            Assert.Equal("@Fleet:New", Assert.Single(data.GetProperty("parity").GetProperty("added").EnumerateArray())
                .GetProperty("label").GetString());
            Assert.DoesNotContain("@Fleet:Plan", data.GetProperty("unused").EnumerateArray().Select(e => e.GetString()));
        }
        finally
        {
            SqlitePool.ReleaseFor(dbPath);
        }
    }

    private JsonElement Parity()
        => Data(LabelAudit.Run(null, "Fleet", _model, LabelAudit.Checks.Untranslated, baseRef: "base")).GetProperty("parity");

    private static JsonElement Data(ToolResult<object> result)
    {
        Assert.True(result.Ok, result.Error?.Message);
        return JsonSerializer.SerializeToElement(result.Data, D365Json.Options);
    }

    private static List<string> Strings(JsonElement e, string name)
        => e.GetProperty(name).EnumerateArray().Select(s => s.GetString()!).ToList();

    private void WriteLabels(string language, params string[] lines)
    {
        var dir = Path.Combine(_model, "AxLabelFile", "LabelResources", language);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"Fleet.{language}.label.txt"), string.Join("\r\n", lines) + "\r\n",
            new System.Text.UTF8Encoding(true));
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repoRoot, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {err.Result}");
    }
}
