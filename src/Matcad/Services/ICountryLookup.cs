namespace Matcad.Services;

/// <summary>The country of a client address, for the request log and the statistics (ISO 3166-1 alpha-2, upper case), or null when it is not known.</summary>
public interface ICountryLookup
{
    string? CountryOf(string ip);
}
