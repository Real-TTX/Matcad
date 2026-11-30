using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Matcad.Controls;

/// <summary>One line of the error summary at the top of a form (rule FORM-03, the partial <c>_ErrorSummary</c>): a link to the field (its id),
/// named by the label of the field, with the message that also stands at the field.</summary>
public sealed record ErrorSummaryItem(string Id, string Label, string Message)
{
    /// <summary>The errors of <paramref name="state"/> for the given fields, in the order of the form: key in the model state, id of the control, label.</summary>
    public static List<ErrorSummaryItem> From(ModelStateDictionary state, params (string Key, string Id, string Label)[] fields)
    {
        var items = new List<ErrorSummaryItem>();
        foreach (var (key, id, label) in fields)
            if (state.TryGetValue(key, out var entry) && entry.Errors.Count > 0)
                items.Add(new ErrorSummaryItem(id, label, entry.Errors[0].ErrorMessage));
        return items;
    }
}
