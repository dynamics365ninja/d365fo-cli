using Dapper;

namespace D365FO.Core.Index;

/// <summary>A class of a model whose declaration may carry <c>[ExtensionOf(...)]</c>.</summary>
public sealed record ExtensionClassRow(string Name, string? SourcePath);

/// <summary>An event handler of a model: which method subscribes to what.</summary>
public sealed record EventSubscriberRow(
    string SubscriberClass, string SubscriberMethod, string SourceKind, string SourceObject, string? SourceMember, string? EventType);

/// <summary>An object extension of a model and the object it extends.</summary>
public sealed record ObjectExtensionRow(string Kind, string TargetName, string ExtensionName, string? SourcePath);

/// <summary>A field a table extension adds.</summary>
public sealed record ExtensionFieldRow(string TargetTable, string Name, string ExtensionName);

public sealed partial class MetadataRepository
{
    /// <summary>Classes of <paramref name="model"/> the extractor recorded as extension classes (a CoC row or the <c>_Extension</c> name).</summary>
    public IReadOnlyList<ExtensionClassRow> ListExtensionClasses(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<ExtensionClassRow>(@"
            SELECT DISTINCT c.Name AS Name, c.SourcePath AS SourcePath
            FROM Classes c JOIN Models m ON m.ModelId = c.ModelId
            WHERE m.Name = @model COLLATE NOCASE
              AND (c.Name IN (SELECT ExtensionClass FROM CocExtensions) OR c.Name LIKE '%\_Extension' ESCAPE '\')
            ORDER BY c.Name", new { model }).ToList();
    }

    public IReadOnlyList<EventSubscriberRow> ListEventSubscribers(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<EventSubscriberRow>(@"
            SELECT e.SubscriberClass, e.SubscriberMethod, e.SourceKind, e.SourceObject, e.SourceMember, e.EventType
            FROM EventSubscribers e JOIN Models m ON m.ModelId = e.ModelId
            WHERE m.Name = @model COLLATE NOCASE
            ORDER BY e.SubscriberClass, e.SubscriberMethod", new { model }).ToList();
    }

    public IReadOnlyList<ObjectExtensionRow> ListObjectExtensions(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<ObjectExtensionRow>(@"
            SELECT o.Kind, o.TargetName, o.ExtensionName, o.SourcePath
            FROM ObjectExtensions o JOIN Models m ON m.ModelId = o.ModelId
            WHERE m.Name = @model COLLATE NOCASE
            ORDER BY o.Kind, o.ExtensionName", new { model }).ToList();
    }

    /// <summary>Fields the model's table extensions add that the base table now declares itself.</summary>
    public IReadOnlyList<ExtensionFieldRow> ListExtensionFieldsInBase(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<ExtensionFieldRow>(@"
            SELECT DISTINCT x.TargetTable, x.Name, x.ExtensionName
            FROM ExtensionFields x JOIN Models m ON m.ModelId = x.ModelId
            JOIN Tables t ON t.Name = x.TargetTable COLLATE NOCASE
            JOIN TableFields f ON f.TableId = t.TableId AND f.Name = x.Name COLLATE NOCASE
            WHERE m.Name = @model COLLATE NOCASE
            ORDER BY x.TargetTable, x.Name", new { model }).ToList();
    }

    /// <summary>A class's name as the index spells it, matched without case; null when no class has it.</summary>
    public string? FindClassName(string name)
    {
        using var conn = OpenReadOnly();
        return conn.QueryFirstOrDefault<string?>(
            "SELECT Name FROM Classes WHERE Name = @name COLLATE NOCASE LIMIT 1", new { name });
    }

    /// <summary>Data sources of a form, empty when the form is not indexed.</summary>
    public IReadOnlyList<string> ListFormDataSourceNames(string form)
    {
        using var conn = OpenReadOnly();
        return conn.Query<string>(@"
            SELECT ds.Name FROM FormDataSources ds JOIN Forms f ON f.FormId = ds.FormId
            WHERE f.Name = @form COLLATE NOCASE", new { form }).ToList();
    }

    /// <summary>The file an object of a <see cref="ModelSourceFile"/> kind was read from (name case ignored), or null.</summary>
    public string? FindSourcePath(string kind, string name)
    {
        var table = SourceTables.FirstOrDefault(t => t.Kind == kind).Table;
        if (table is null) return null;
        using var conn = OpenReadOnly();
        return conn.QueryFirstOrDefault<string?>($"SELECT SourcePath FROM {table} WHERE Name = @name COLLATE NOCASE LIMIT 1", new { name });
    }

    /// <summary>The files of the extensions of one form, across all models.</summary>
    public IReadOnlyList<string> ListFormExtensionPaths(string form)
    {
        using var conn = OpenReadOnly();
        return conn.Query<string>(@"
            SELECT SourcePath FROM ObjectExtensions
            WHERE Kind = 'Form' AND TargetName = @form COLLATE NOCASE AND COALESCE(SourcePath, '') <> ''", new { form }).ToList();
    }

    /// <summary>Attributes on one method of a class, with their raw arguments.</summary>
    public IReadOnlyList<(string Name, string? RawArgs)> ListMethodAttributes(string className, string methodName)
    {
        using var conn = OpenReadOnly();
        return conn.Query<(string, string?)>(@"
            SELECT a.AttributeName, a.RawArgs FROM ClassAttributes a JOIN Classes c ON c.ClassId = a.ClassId
            WHERE c.Name = @className COLLATE NOCASE AND a.MethodName = @methodName COLLATE NOCASE",
            new { className, methodName }).ToList();
    }

    /// <summary>A table method's signature, or null when the table does not declare it.</summary>
    public string? GetTableMethodSignature(string table, string method)
    {
        using var conn = OpenReadOnly();
        return conn.QueryFirstOrDefault<string?>(@"
            SELECT tm.Signature FROM TableMethods tm JOIN Tables t ON t.TableId = tm.TableId
            WHERE t.Name = @table COLLATE NOCASE AND tm.Name = @method COLLATE NOCASE LIMIT 1",
            new { table, method });
    }

    /// <summary>
    /// Handler attributes on a model's methods, with their raw arguments: <c>[PreHandlerFor]</c>,
    /// <c>[PostHandlerFor]</c> and <c>[SubscribesTo]</c>. Delegate subscriptions are read here and not from
    /// <c>EventSubscribers</c>, whose <c>SourceMember</c> holds the class name for <c>delegateStr(Class, name)</c>.
    /// </summary>
    public IReadOnlyList<(string Class, string Method, string Attribute, string? RawArgs)> ListHandlerAttributes(string model)
    {
        using var conn = OpenReadOnly();
        return conn.Query<(string, string, string, string?)>(@"
            SELECT c.Name, a.MethodName, a.AttributeName, a.RawArgs
            FROM ClassAttributes a JOIN Classes c ON c.ClassId = a.ClassId JOIN Models m ON m.ModelId = c.ModelId
            WHERE m.Name = @model COLLATE NOCASE AND a.MethodName IS NOT NULL
              AND a.AttributeName COLLATE NOCASE IN ('PreHandlerFor', 'PostHandlerFor', 'PreHandlerForAttribute', 'PostHandlerForAttribute',
                                      'SubscribesTo', 'SubscribesToAttribute')
            ORDER BY c.Name, a.MethodName", new { model }).ToList();
    }
}
