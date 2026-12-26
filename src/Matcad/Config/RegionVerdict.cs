namespace Matcad.Config;

/// <summary>What the country rule of a route does with an address (<see cref="RouteGuards.DecideRegion"/>).</summary>
public enum RegionVerdict
{
    /// <summary>Let through: by the rule, or because there is none.</summary>
    Allowed,
    /// <summary>403.</summary>
    Blocked,
    /// <summary>The rule holds but there is no GeoIP database: the route answers 503 to everybody.</summary>
    NoDatabase,
    /// <summary>The stored rule is not valid: 503 to everybody.</summary>
    InvalidRule,
}

/// <summary>What the GeoIP database says about an address: the code as it is in the file, null = it knows none. <see cref="Failed"/>: it could not be asked.</summary>
public readonly record struct CountryAnswer(string? Code, bool Failed);
