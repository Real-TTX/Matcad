using Matcad.Config;

namespace Matcad.Controls;

/// <summary>What the host cell of a route row needs (<c>_RouteName.cshtml</c>): the route and its label under the base domain.</summary>
public sealed record RouteNameModel(RouteConfig Route, string Label, string BaseDomain, string? Login = null);
