namespace Matcad.Controls;

/// <summary>The buttons under a list of requests (the partial <c>_Older</c>): the older ones, and back to the newest. Null = no such button.</summary>
public sealed record OlderModel(string? OlderUrl, string? NewestUrl);
