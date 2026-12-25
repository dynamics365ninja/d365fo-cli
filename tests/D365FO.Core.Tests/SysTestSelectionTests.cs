using System.Text.Json;
using System.Xml.Linq;
using D365FO.Core.Eval;
using D365FO.Core.Ops;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// A requested test that did not run must not look like one that passed. The fake runner does what
/// SysTestConsole.17.0 does: <c>/test:</c> and <c>/tst:</c> each write a whole new document.
/// </summary>
public sealed class SysTestSelectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"d365fo-systest-sel-{Guid.NewGuid():N}");
    private string Results => Path.Combine(_dir, "results.xml");
    private string Calls => Path.Combine(_dir, "calls.txt");

    public SysTestSelectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private static string Document(string suite, params string[] cases) =>
        $"<test-results success=\"true\"><test-suite name=\"{suite}\"><results>"
        + string.Concat(cases.Select(c => $"<test-case name=\"{c}\" success=\"true\" skipped=\"false\" />"))
        + "</results></test-suite></test-results>";

    /// <summary>A runner that logs its arguments and writes one document for /test:, another for /tst:.</summary>
    private string Runner(string classes, string methods, int methodsExit = 0)
    {
        File.WriteAllText(Path.Combine(_dir, "test.xml"), classes);
        File.WriteAllText(Path.Combine(_dir, "tst.xml"), methods);
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(_dir, "runner.cmd");
            File.WriteAllText(cmd, $"""
                @echo off
                setlocal enabledelayedexpansion
                echo %*>>"{Calls}"
                set kind=test
                for %%a in (%*) do (
                  set "a=%%~a"
                  if /i "!a:~0,5!"=="/tst:" set kind=tst
                  if /i "!a:~0,5!"=="/xml:" set "out=!a:~5!"
                )
                if %kind%==tst if not {methodsExit}==0 (
                  echo There is no class with the name NoSuchTest. If it's a recently created class make sure it was built.
                  exit /b {methodsExit}
                )
                copy /y "{_dir}\%kind%.xml" "%out%" >nul
                copy /b "%out%"+,, "%out%" >nul
                exit /b 0
                """.ReplaceLineEndings("\r\n"));
            return cmd;
        }
        var sh = Path.Combine(_dir, "runner.sh");
        File.WriteAllText(sh, $$"""
            #!/bin/sh
            echo "$*" >> "{{Calls}}"
            kind=test
            for a in "$@"; do
              case "$a" in /tst:*) kind=tst;; /xml:*) out="${a#/xml:}";; esac
            done
            if [ $kind = tst ] && [ {{methodsExit}} -ne 0 ]; then
              echo "There is no class with the name NoSuchTest. If it's a recently created class make sure it was built."
              exit {{methodsExit}}
            fi
            cat "{{_dir}}/$kind.xml" > "$out"
            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private static JsonElement Data(SdlcRunner.TestRunOutcome outcome)
    {
        Assert.True(outcome.Result.Ok, outcome.Result.Error?.Message);
        return JsonSerializer.SerializeToElement(outcome.Result.Data);
    }

    private static string[] NotRun(JsonElement data) =>
        data.GetProperty("results").GetProperty("notRun").EnumerateArray().Select(e => e.GetString()!).ToArray();

    [Fact]
    public void A_request_is_split_into_classes_and_methods()
    {
        var s = SysTestSelection.Parse(["FmATest", "FmBTest.one, FmBTest.two", "fmatest", "FMATest.three", " "]);

        Assert.Equal(["FmATest"], s.Classes);
        Assert.Equal(["FmBTest.one", "FmBTest.two"], s.Methods);
        Assert.Equal(["FMATest.three"], s.Covered);
    }

    [Theory]
    [InlineData("FmATest", "FmATest.one", true)]
    [InlineData("fmatest", "FmATest.one", true)]
    [InlineData("FmATest", "FmATestOther.one", false)]
    [InlineData("FmATest", "FmATest[FmConfig].one", true)]
    [InlineData("FmATest[FmConfig]", "FmATest[FmConfig].one", true)]
    [InlineData("FmATest[FmOther]", "FmATest[FmConfig].one", false)]
    [InlineData("FmATest.one", "FmATest.ONE", true)]
    [InlineData("FmATest.one", "FmATest.one#2", true)]
    [InlineData("FmATest.one", "FmATest[FmConfig].one", true)]
    [InlineData("FmATest.one", "FmATest.oneMore", false)]
    public void A_result_name_answers_a_request(string requested, string caseName, bool ran)
    {
        var results = SysTestResults.Parse(Document("Root", caseName))!;

        Assert.Equal(ran ? [] : new[] { requested }, SysTestSelection.Parse([requested]).NotIn(results));
    }

    [Fact]
    public void A_suite_class_ran_when_its_suite_has_cases()
    {
        Assert.Empty(SysTestSelection.Parse(["FmSuite"]).NotIn(SysTestResults.Parse(Document("FmSuite", "FmATest.one"))!));
        Assert.Equal(["FmSuite"], SysTestSelection.Parse(["FmSuite"]).NotIn(SysTestResults.Parse(Document("FmSuite"))!));
    }

    [Fact]
    public void Classes_and_methods_run_in_two_calls_and_give_one_result()
    {
        var runner = Runner(Document("Classes", "FmATest.one", "FmATest.two"), Document("Methods", "FmBTest.three"));

        var outcome = SdlcRunner.RunTests(runner, ["FmBTest.three", "FmATest"], null, Results, parallel: false);

        var calls = File.ReadAllLines(Calls);
        Assert.Equal(2, calls.Length);
        Assert.Contains("/test:FmATest", calls[0]);
        Assert.DoesNotContain("FmBTest", calls[0]);
        Assert.Contains("/tst:FmBTest.three", calls[1]);
        var data = Data(outcome);
        Assert.True(outcome.Clean);
        Assert.Equal(3, data.GetProperty("results").GetProperty("passed").GetInt32());
        Assert.Empty(NotRun(data));
        Assert.Equal(["FmATest.one", "FmATest.two", "FmBTest.three"],
            XDocument.Load(Results).Descendants("test-case").Select(e => (string)e.Attribute("name")!));
    }

    [Fact]
    public void A_class_the_runner_dropped_is_reported()
    {
        var runner = Runner(Document("Classes", "FmATest.one"), "");

        var outcome = SdlcRunner.RunTests(runner, ["FmATest", "FmMissingTest"], null, null, parallel: false);

        Assert.False(outcome.Clean);
        var data = Data(outcome);
        Assert.Equal(["FmMissingTest"], NotRun(data));
        Assert.False(data.GetProperty("results").GetProperty("clean").GetBoolean());
        Assert.Contains(outcome.Result.Warnings!, w => w.Contains("FmMissingTest", StringComparison.Ordinal));
    }

    [Fact]
    public void A_granularity_filter_makes_it_a_warning()
    {
        var runner = Runner(Document("Classes", "FmATest.one"), "");

        var outcome = SdlcRunner.RunTests(runner, ["FmATest", "FmOtherTest"], "UnitTest", null, parallel: false);

        Assert.True(outcome.Clean);
        Assert.Equal(["FmOtherTest"], NotRun(Data(outcome)));
        Assert.Contains(outcome.Result.Warnings!, w => w.Contains("FmOtherTest", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_that_stopped_the_runner_are_reported_beside_the_classes()
    {
        var runner = Runner(Document("Classes", "FmATest.one"), "", methodsExit: 35);

        var outcome = SdlcRunner.RunTests(runner, ["FmATest", "NoSuchTest.one"], null, Results, parallel: false);

        Assert.False(outcome.Clean);
        Assert.Equal(["NoSuchTest.one"], NotRun(Data(outcome)));
        Assert.Contains(outcome.Result.Warnings!, w => w.Contains("There is no class NoSuchTest", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_methods_of_an_unknown_class_are_an_error_that_names_it()
    {
        var outcome = SdlcRunner.RunTests(Runner("", "", methodsExit: 35), ["NoSuchTest.one"], null, null, parallel: false);

        Assert.False(outcome.Result.Ok);
        Assert.Equal("TESTS_FAILED", outcome.Result.Error!.Code);
        Assert.Contains("There is no class NoSuchTest", outcome.Result.Error.Message);
    }
}
