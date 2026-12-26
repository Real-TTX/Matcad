namespace Matcad.Services;

/// <summary>
/// Why a rule of Matcad turned a request away: Caddy writes the code into the access-log line (<see cref="LogField"/>, the handler
/// <c>log_append</c> beside the 403), the ingest stores it, the page "Blocked" and the live log name it. Only these codes are ever stored.
/// </summary>
public static class Refusals
{
    /// <summary>The field of the access-log line. Caddy sets it, a visitor cannot: it stands beside "request", not in it.</summary>
    public const string LogField = "matcad_refused";

    /// <summary>The country rule (the route's own or the default).</summary>
    public const string Country = "country";
    /// <summary>The address is one of the blocked ones.</summary>
    public const string Address = "address";
    /// <summary>The route lets only listed addresses in, and this is none of them.</summary>
    public const string NotAllowed = "notallowed";
    /// <summary>The required header is missing or has another value.</summary>
    public const string Header = "header";
    /// <summary>The path or the query looks like an attack ("Block common exploits").</summary>
    public const string Exploit = "exploit";

    /// <summary>The codes with their name on the pages, in the order Caddy checks them.</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> All =
    [
        (NotAllowed, "Address not allowed"), (Address, "Blocked address"), (Header, "Missing header"), (Country, "Country rule"), (Exploit, "Exploit attempt"),
    ];

    /// <summary>The code when it is a known one, else null.</summary>
    public static string? Of(string? code) => All.FirstOrDefault(r => r.Code == code).Code;

    /// <summary>The name of a code: "Country rule".</summary>
    public static string NameOf(string? code) => All.FirstOrDefault(r => r.Code == code).Name ?? "Blocked";
}
