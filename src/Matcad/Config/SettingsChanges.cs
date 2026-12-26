using System.Text.Json;
using System.Text.Json.Nodes;

namespace Matcad.Config;

/// <summary>
/// Which settings differ between two states, by the words of the Settings page - for the audit log. Names only: a value (the extra JSON may hold
/// secrets) never leaves this class.
/// </summary>
public static class SettingsChanges
{
    // A setting without a word here is named by its property, so a new one is never missing in the log.
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        [nameof(MatcadSettings.BaseDomain)] = "Base domain",
        [nameof(MatcadSettings.PortalMode)] = "Login behaviour",
        [nameof(MatcadSettings.AuthPortalUrl)] = "Login portal address",
        [nameof(MatcadSettings.MatcadHost)] = "Matcad host",
        [nameof(MatcadSettings.SystemRouteEnabled)] = "Open Matcad under this host",
        [nameof(MatcadSettings.SetupCompleted)] = "Setup wizard",
        [nameof(MatcadSettings.LogRetentionDays)] = "Keep for (days)",
        [nameof(MatcadSettings.LogRetentionMaxRows)] = "Keep at most (requests)",
        [nameof(MatcadSettings.RequestLogEnabled)] = "Store the requests",
        [nameof(MatcadSettings.LiveLogEnabled)] = "Show requests as they arrive",
        [nameof(MatcadSettings.CaddyAdminUrl)] = "Caddy admin address",
        [nameof(MatcadSettings.AcmeEmail)] = "ACME e-mail address",
        [nameof(MatcadSettings.AcmePropagationDelaySeconds)] = "DNS propagation delay",
        [nameof(MatcadSettings.AcmePropagationTimeoutSeconds)] = "DNS propagation timeout",
        [nameof(MatcadSettings.RawCaddyJson)] = "Extra JSON",
        [nameof(MatcadSettings.UnknownHost)] = "Answer for a host without a route",
        [nameof(MatcadSettings.UnknownHostRedirect)] = "Redirect to",
        [nameof(MatcadSettings.Docker)] = "Docker",
        [nameof(MatcadSettings.DefaultRegion)] = "Default country rule",
        [nameof(MatcadSettings.LogCountries)] = "Countries in the log",
    };

    /// <summary>The names of the settings that differ, in the order of the class.</summary>
    public static IReadOnlyList<string> Between(MatcadSettings before, MatcadSettings after)
    {
        var (was, now) = (Fields(before), Fields(after));
        return now.Where(field => !JsonNode.DeepEquals(field.Value, was[field.Key])).Select(field => Labels.GetValueOrDefault(field.Key, field.Key)).ToList();
    }

    // Through JSON like Clone(), so a field added later is compared, too.
    private static JsonObject Fields(MatcadSettings settings) => JsonSerializer.SerializeToNode(settings)!.AsObject();
}
