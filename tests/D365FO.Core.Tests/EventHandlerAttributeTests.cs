using D365FO.Core.Extract;
using D365FO.Core.Index;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Which handler attributes the extractor turns into <c>EventSubscribers</c> rows. The list is the
/// one the MCP server reads too, so both tools answer "who handles X" alike.
/// </summary>
/// <remarks>
/// Only five attribute names were known, matched with case. <c>PreHandlerFor</c>,
/// <c>PostHandlerFor</c> and <c>FormDataFieldEventHandler</c> were dropped, so a class with two
/// post-handlers on <c>SalesFormLetter</c> was not found. The event type was read only from
/// <c>FormEventType.Initialized</c>, while X++ writes <c>FormEventType::Initialized</c>. And
/// <c>[SubscribesTo(classStr(X), delegateStr(X, d))]</c> recorded <c>X</c> as the member, not <c>d</c>.
/// </remarks>
public sealed class EventHandlerAttributeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"d365fo-handlers-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private ExtractedEventSubscriber Single(string attribute)
    {
        var dir = Path.Combine(_root, "ContosoExt", "ContosoExt", "AxClass");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "ContosoHandlers.xml"), $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <AxClass xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <Name>ContosoHandlers</Name>
              <SourceCode>
                <Declaration><![CDATA[
            public final class ContosoHandlers
            {
            }
            ]]></Declaration>
                <Methods>
                  <Method>
                    <Name>handle</Name>
                    <Source><![CDATA[
            {{attribute}}
            public static void handle(XppPrePostArgs _args)
            {
            }
            ]]></Source>
                  </Method>
                </Methods>
              </SourceCode>
            </AxClass>
            """);
        var batch = new MetadataExtractor().ExtractAll(_root).Single(b => b.Model == "ContosoExt");
        var row = Assert.Single(batch.EventSubscribers);
        Assert.Equal(("ContosoHandlers", "handle"), (row.SubscriberClass, row.SubscriberMethod));
        return row;
    }

    [Theory]
    [InlineData("[PostHandlerFor(classStr(SalesFormLetter), methodStr(SalesFormLetter, run))]", "Post")]
    [InlineData("[PreHandlerFor(classStr(SalesFormLetter), methodStr(SalesFormLetter, run))]", "Pre")]
    [InlineData("[posthandlerfor(classstr(SalesFormLetter), methodstr(SalesFormLetter, run))]", "Post")]
    public void Pre_and_post_handlers_are_method_handlers_on_the_named_method(string attribute, string eventType)
    {
        var row = Single(attribute);

        Assert.Equal(("Method", "SalesFormLetter", "run", eventType),
            (row.SourceKind, row.SourceObject, row.SourceMember, row.EventType));
    }

    [Fact]
    public void A_post_handler_on_a_table_method_names_the_table_and_method()
    {
        var row = Single("[PostHandlerFor(tableStr(SalesLine), tableMethodStr(SalesLine, insert))]");

        Assert.Equal(("Method", "SalesLine", "insert", "Post"),
            (row.SourceKind, row.SourceObject, row.SourceMember, row.EventType));
    }

    [Fact]
    public void A_form_data_field_handler_names_the_data_source_and_field()
    {
        var row = Single("[FormDataFieldEventHandler(formDataFieldStr(CustTable, CustTable, AccountNum), FormDataFieldEventType::Modified)]");

        Assert.Equal(("FormDataField", "CustTable", "CustTable.AccountNum", "Modified"),
            (row.SourceKind, row.SourceObject, row.SourceMember, row.EventType));
    }

    [Fact]
    public void The_event_type_is_read_from_the_double_colon_form_x_plus_plus_writes()
    {
        var row = Single("[FormEventHandler(formStr(CustTable), FormEventType::Initialized)]");

        Assert.Equal(("Form", "CustTable", "Initialized"), (row.SourceKind, row.SourceObject, row.EventType));
    }

    [Fact]
    public void A_data_event_handler_spread_over_lines_with_other_casing_is_read()
    {
        var row = Single("""
            [dataEventHandler(
                tablestr(SalesLine),
                DataEventType::Inserted)]
            """);

        Assert.Equal(("Table", "SalesLine", "Inserted"), (row.SourceKind, row.SourceObject, row.EventType));
    }

    [Fact]
    public void A_delegate_subscription_names_the_delegate_not_the_class_again()
    {
        var row = Single("[SubscribesTo(classStr(SalesFormLetter), delegateStr(SalesFormLetter, postedDelegate))]");

        Assert.Equal(("Delegate", "SalesFormLetter", "postedDelegate"),
            (row.SourceKind, row.SourceObject, row.SourceMember));
    }

    // All three shapes ship: [Hookable(false), PostHandlerFor(...)] in ApplicationSuite,
    // [DataEventHandlerAttribute(...)] in ElectronicReporting.
    [Theory]
    [InlineData("[Hookable(false), PostHandlerFor(classStr(SalesTableInteraction), methodStr(SalesTableInteraction, enableHeaderActions))]", "Method", "SalesTableInteraction", "enableHeaderActions", "Post")]
    [InlineData("[SuppressBPWarning('BPParameterNotUsed', 'a, (b'), DataEventHandler(tableStr(SalesLine), DataEventType::Inserted)]", "Table", "SalesLine", null, "Inserted")]
    [InlineData("[DataEventHandlerAttribute(tableStr(SalesLine), DataEventType::Inserted)]", "Table", "SalesLine", null, "Inserted")]
    public void A_handler_in_an_attribute_list_or_with_the_Attribute_suffix_is_read(
        string attribute, string kind, string source, string? member, string eventType)
    {
        var row = Single(attribute);

        Assert.Equal((kind, source, member, eventType),
            (row.SourceKind, row.SourceObject, row.SourceMember, row.EventType));
    }

    [Fact]
    public void A_form_control_handler_names_the_control()
    {
        var row = Single("[FormControlEventHandler(formControlStr(CustTable, OkButton), FormControlEventType::Clicked)]");

        Assert.Equal(("FormControl", "CustTable", "OkButton", "Clicked"),
            (row.SourceKind, row.SourceObject, row.SourceMember, row.EventType));
    }
}
