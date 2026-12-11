using Dapper;

namespace D365FO.Core.Index;

public sealed partial class MetadataRepository
{
    /// <summary>What the index knows about the type of one table field.</summary>
    /// <param name="Owner">The table that declares the field: the one asked for, a table it extends, or the target of a table extension.</param>
    /// <param name="Type">"ExtendedDataType" or "EnumType" (older rows), or null.</param>
    /// <param name="EdtName">The EDT (or, with Type "EnumType", the enum) the field is typed by.</param>
    /// <param name="EnumType">Since schema v25: the enum of a field typed directly by an enum.</param>
    public sealed record FieldTypeRow(string Owner, string? Type, string? EdtName, string? EnumType);

    /// <summary>
    /// The type of <paramref name="fieldName"/> on <paramref name="tableName"/>: a field of the table,
    /// one a table extension adds to it, or one inherited from a table it extends. Null when the
    /// index has no such field.
    /// </summary>
    public FieldTypeRow? GetFieldType(string tableName, string fieldName)
    {
        using var conn = OpenReadOnly();
        var owner = tableName;
        for (int depth = 0; depth < InheritanceWalkLimit && !string.IsNullOrEmpty(owner); depth++)
        {
            var row = conn.QueryFirstOrDefault<FieldTypeRow>(@"
                SELECT t.Name AS Owner, tf.Type, tf.EdtName, tf.EnumType
                  FROM TableFields tf JOIN Tables t ON tf.TableId = t.TableId
                 WHERE t.Name = @owner COLLATE NOCASE AND tf.Name = @field COLLATE NOCASE
                UNION ALL
                SELECT ef.TargetTable AS Owner, ef.Type, ef.EdtName, ef.EnumType
                  FROM ExtensionFields ef
                 WHERE ef.TargetTable = @owner COLLATE NOCASE AND ef.Name = @field COLLATE NOCASE
                LIMIT 1", new { owner, field = fieldName });
            if (row is not null) return row;

            var parent = conn.QueryFirstOrDefault<string?>(
                "SELECT TableExtends FROM Tables WHERE Name = @owner COLLATE NOCASE AND TableExtends IS NOT NULL LIMIT 1",
                new { owner });
            if (parent is null || parent.Equals(owner, StringComparison.OrdinalIgnoreCase)) return null;
            owner = parent;
        }
        return null;
    }
}
