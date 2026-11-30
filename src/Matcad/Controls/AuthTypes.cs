using Matcad.Config;

namespace Matcad.Controls;

/// <summary>The words of the pages for the kinds of authentication: the route editor's choice, the list with its filter and the editor all say
/// the same (the enum names are code, not words).</summary>
public static class AuthTypes
{
    /// <summary>The kinds in the order the pages offer them.</summary>
    public static IReadOnlyList<AuthType> All { get; } = [AuthType.BasicAuth, AuthType.Matcad];

    /// <summary>"Basic Auth" or "Matcad login".</summary>
    public static string DisplayName(AuthType type) => type switch
    {
        AuthType.BasicAuth => "Basic Auth",
        AuthType.Matcad => "Matcad login",
        _ => type.ToString(),
    };

    /// <summary>What a visitor gets, for the choice in the editor.</summary>
    public static string Hint(AuthType type) => type switch
    {
        AuthType.BasicAuth => "the browser's own dialog",
        AuthType.Matcad => "a login page, then back",
        _ => "",
    };
}
