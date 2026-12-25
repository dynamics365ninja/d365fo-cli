using D365FO.Core.Extract;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// <c>empty-table-method</c> reads the body block after the declaration: delegates are skipped,
/// and a doc comment before the declaration no longer hides an empty override.
/// </summary>
public class EmptyTableMethodHeuristicTests
{
    [Fact]
    public void A_delegate_is_not_an_empty_override()
    {
        Assert.False(MetadataExtractor.IsMethodBodyEmpty("""
            /// <summary>
            /// Raised when a child category is deleted.
            /// </summary>
            delegate void deleteChildCategory(RefRecId _categoryRecId, EventHandlerResult _result)
            {
            }
            """));
    }

    [Fact]
    public void A_static_method_is_not_an_override()
    {
        Assert.False(MetadataExtractor.IsMethodBodyEmpty("""
            [SysObsolete('Not called.', true)]
            static void onStartup(str _buildNumber)
            {
            }
            """));
    }

    [Fact]
    public void An_empty_override_after_a_doc_comment_is_reported()
    {
        Assert.True(MetadataExtractor.IsMethodBodyEmpty("""
            /// <summary>
            /// Inserts the record.
            /// </summary>
            public void insert()
            {
            }
            """));
    }

    [Fact]
    public void An_empty_override_with_attributes_and_a_multi_line_header_is_reported()
    {
        Assert.True(MetadataExtractor.IsMethodBodyEmpty("""
            [Hookable(false)]
            public void update(
                boolean _dropCache = true)
            {
                ;
            }
            """));
    }

    [Fact]
    public void A_body_that_calls_super_or_explains_itself_is_not_empty()
    {
        Assert.False(MetadataExtractor.IsMethodBodyEmpty("public void insert()\n{\n    super();\n}"));
        Assert.False(MetadataExtractor.IsMethodBodyEmpty("public void delete()\n{\n    // Rows are kept for the audit trail.\n}"));
    }

    [Fact]
    public void A_brace_in_a_string_or_a_missing_body_is_not_empty()
    {
        Assert.False(MetadataExtractor.IsMethodBodyEmpty("public str text()\n{\n    return \"}\";\n}"));
        Assert.False(MetadataExtractor.IsMethodBodyEmpty(""));
    }
}
