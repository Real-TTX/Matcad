using Matcad.Services;

namespace Matcad.Controls;

/// <summary>
/// The row under the toolbar of the statistics and of "Blocked" (the partial <c>_Period</c>): the periods, the span of an opened bar with the way
/// back, and the ways on.
/// </summary>
/// <param name="UrlOf">The page with another period and everything else kept.</param>
public sealed record PeriodModel(LogPeriod Period, Func<LogPeriod, string> UrlOf, IReadOnlyList<PeriodAction> Actions);

public sealed record PeriodAction(string Icon, string Text, string Href);
