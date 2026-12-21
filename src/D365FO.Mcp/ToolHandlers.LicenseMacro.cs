using D365FO.Core;
using D365FO.Core.Scaffolding;

namespace D365FO.Mcp;

/// <summary><c>generate_object</c> with <c>objectType=license-code</c> and <c>macro-dictionary</c>, XML-only.</summary>
public sealed partial class ToolHandlers
{
    public ToolResult<object> GenerateLicenseCode(
        string name, string? label, string? certificate, string? publicKey, string? group, string? package,
        string? type, string[]? prerequisites)
    {
        if (string.IsNullOrWhiteSpace(name)) return Required("name", "objectType=license-code");
        try
        {
            var doc = LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec(
                name, label, certificate, publicKey, group, package, type, prerequisites ?? []));
            return ToolResult<object>.Success(new { name, kind = "AxLicenseCode", certificate, xml = Aot(doc) });
        }
        catch (ArgumentException ex) { return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message); }
    }

    public ToolResult<object> GenerateMacroDictionary(string name, string[]? defines)
    {
        if (string.IsNullOrWhiteSpace(name)) return Required("name", "objectType=macro-dictionary");
        if (defines is not { Length: > 0 }) return Required("defines", "objectType=macro-dictionary");
        try
        {
            var doc = LicenseAndMacroScaffolder.MacroDictionary(name, defines.Select(LicenseAndMacroScaffolder.ParseDefine).ToList());
            return ToolResult<object>.Success(new { name, kind = "AxMacroDictionary", macros = defines.Length, xml = Aot(doc) });
        }
        catch (ArgumentException ex) { return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message); }
    }
}
