using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>batch-no-cango</c>: <c>RunBaseBatch.canGoBatch()</c> returns true, so only a subclass whose
/// override returns false cannot go to batch. A subclass that inherits the method is fine.
/// </summary>
public class BatchNoCangoHeuristicTests : IDisposable
{
    private readonly string _workRoot = Path.Combine(Path.GetTempPath(), $"d365fo-cango-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_workRoot, true); } catch { }
    }

    [Theory]
    [InlineData("public boolean canGoBatch()\n{\n    return false;\n}", true)]
    [InlineData("public boolean canGoBatch()\n{\n    return true;\n}", false)]
    [InlineData("public boolean canGoBatch()\n{\n    // return true;\n    return false;\n}", true)]
    [InlineData("public boolean canGoBatch()\n{\n    /* return false; */\n    return this.isBatchable();\n}", false)]
    [InlineData("public boolean canGoBatch()\n{\n    if (inquiryOnly)\n    {\n        return false;\n    }\n    return true;\n}", false)]
    [InlineData("public boolean canGoBatch()\n{\n    if (this.parmDetailSummary() == TaxReportDetailSummary::Detail)\n    {\n        return false;\n    }\n    return !this.parmIsPreview();\n}", false)] // TaxReport
    [InlineData("public boolean canGoBatch()\n{\n    if (inquiryOnly)\n    {\n        return false;\n    }\n    return super();\n}", false)]
    public void An_override_switches_batch_off_only_when_it_returns_false(string source, bool expected)
        => Assert.Equal(expected, MetadataExtractor.CanGoBatchReturnsFalse(source));

    [Fact]
    public void A_subclass_that_inherits_canGoBatch_can_go_to_batch()
    {
        var model = Path.Combine(_workRoot, "Contoso", "Contoso");
        Directory.CreateDirectory(Path.Combine(model, "AxClass"));
        File.WriteAllText(Path.Combine(model, "AxClass", "ContosoPostJob.xml"), """
            <AxClass>
              <Name>ContosoPostJob</Name>
              <SourceCode>
                <Declaration>class ContosoPostJob extends RunBaseBatch
            {
            }</Declaration>
                <Methods>
                  <Method><Name>run</Name><Source>public void run() { }</Source></Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);
        File.WriteAllText(Path.Combine(model, "AxClass", "ContosoInquiryJob.xml"), """
            <AxClass>
              <Name>ContosoInquiryJob</Name>
              <SourceCode>
                <Declaration>class ContosoInquiryJob extends RunBaseBatch
            {
            }</Declaration>
                <Methods>
                  <Method><Name>canGoBatch</Name><Source>public boolean canGoBatch() { return false; }</Source></Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);

        var batch = Assert.Single(new MetadataExtractor().ExtractAll(_workRoot).ToList());
        var classes = batch.Classes.ToDictionary(c => c.Name);

        Assert.True(classes["ContosoPostJob"].IsRunBaseBatch);
        Assert.True(classes["ContosoPostJob"].HasCanGoBatch);
        Assert.False(classes["ContosoInquiryJob"].HasCanGoBatch);
    }
}
