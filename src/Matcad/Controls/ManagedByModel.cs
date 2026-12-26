namespace Matcad.Controls;

/// <summary>An object that another tool writes through the API (<c>ManagedBy</c>), for the alert of its edit page (<c>_ManagedBy</c>) and the
/// question before it is deleted: both say the same. <paramref name="What"/> is the word for it: route, authentication, provider.</summary>
public sealed record ManagedByModel(string? ManagedBy, string What)
{
    /// <summary>"Mattiverse manages this route and may overwrite your changes.", or null when nobody manages it.</summary>
    public string? Sentence => Ui.ManagedByName(ManagedBy) is { } name ? $"{name} manages this {What} and may overwrite your changes." : null;

    /// <summary><paramref name="question"/> with the sentence behind it, for <c>data-confirm</c>.</summary>
    public string Ask(string question) => Sentence is { } sentence ? $"{question} {sentence}" : question;
}
