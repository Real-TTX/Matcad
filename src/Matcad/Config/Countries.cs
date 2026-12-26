using System.Collections.Frozen;

namespace Matcad.Config;

/// <summary>
/// The ISO 3166-1 alpha-2 country codes with their English names, plus XK (Kosovo, which the GeoIP databases use). A fixed table on purpose:
/// <c>RegionInfo</c> needs culture data, and the image runs with <c>InvariantGlobalization</c>, where it throws - the tests have full culture
/// data and would not notice.
/// </summary>
public static class Countries
{
    /// <summary>Code (upper case) -> English short name.</summary>
    public static readonly FrozenDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AD"] = "Andorra", ["AE"] = "United Arab Emirates", ["AF"] = "Afghanistan", ["AG"] = "Antigua and Barbuda", ["AI"] = "Anguilla",
        ["AL"] = "Albania", ["AM"] = "Armenia", ["AO"] = "Angola", ["AQ"] = "Antarctica", ["AR"] = "Argentina", ["AS"] = "American Samoa",
        ["AT"] = "Austria", ["AU"] = "Australia", ["AW"] = "Aruba", ["AX"] = "Åland Islands", ["AZ"] = "Azerbaijan",
        ["BA"] = "Bosnia and Herzegovina", ["BB"] = "Barbados", ["BD"] = "Bangladesh", ["BE"] = "Belgium", ["BF"] = "Burkina Faso",
        ["BG"] = "Bulgaria", ["BH"] = "Bahrain", ["BI"] = "Burundi", ["BJ"] = "Benin", ["BL"] = "Saint Barthélemy", ["BM"] = "Bermuda",
        ["BN"] = "Brunei", ["BO"] = "Bolivia", ["BQ"] = "Caribbean Netherlands", ["BR"] = "Brazil", ["BS"] = "Bahamas", ["BT"] = "Bhutan",
        ["BV"] = "Bouvet Island", ["BW"] = "Botswana", ["BY"] = "Belarus", ["BZ"] = "Belize",
        ["CA"] = "Canada", ["CC"] = "Cocos (Keeling) Islands", ["CD"] = "Congo (Democratic Republic)", ["CF"] = "Central African Republic",
        ["CG"] = "Congo (Republic)", ["CH"] = "Switzerland", ["CI"] = "Côte d'Ivoire", ["CK"] = "Cook Islands", ["CL"] = "Chile",
        ["CM"] = "Cameroon", ["CN"] = "China", ["CO"] = "Colombia", ["CR"] = "Costa Rica", ["CU"] = "Cuba", ["CV"] = "Cape Verde",
        ["CW"] = "Curaçao", ["CX"] = "Christmas Island", ["CY"] = "Cyprus", ["CZ"] = "Czechia",
        ["DE"] = "Germany", ["DJ"] = "Djibouti", ["DK"] = "Denmark", ["DM"] = "Dominica", ["DO"] = "Dominican Republic", ["DZ"] = "Algeria",
        ["EC"] = "Ecuador", ["EE"] = "Estonia", ["EG"] = "Egypt", ["EH"] = "Western Sahara", ["ER"] = "Eritrea", ["ES"] = "Spain",
        ["ET"] = "Ethiopia",
        ["FI"] = "Finland", ["FJ"] = "Fiji", ["FK"] = "Falkland Islands", ["FM"] = "Micronesia", ["FO"] = "Faroe Islands", ["FR"] = "France",
        ["GA"] = "Gabon", ["GB"] = "United Kingdom", ["GD"] = "Grenada", ["GE"] = "Georgia", ["GF"] = "French Guiana", ["GG"] = "Guernsey",
        ["GH"] = "Ghana", ["GI"] = "Gibraltar", ["GL"] = "Greenland", ["GM"] = "Gambia", ["GN"] = "Guinea", ["GP"] = "Guadeloupe",
        ["GQ"] = "Equatorial Guinea", ["GR"] = "Greece", ["GS"] = "South Georgia and the South Sandwich Islands", ["GT"] = "Guatemala",
        ["GU"] = "Guam", ["GW"] = "Guinea-Bissau", ["GY"] = "Guyana",
        ["HK"] = "Hong Kong", ["HM"] = "Heard Island and McDonald Islands", ["HN"] = "Honduras", ["HR"] = "Croatia", ["HT"] = "Haiti",
        ["HU"] = "Hungary",
        ["ID"] = "Indonesia", ["IE"] = "Ireland", ["IL"] = "Israel", ["IM"] = "Isle of Man", ["IN"] = "India",
        ["IO"] = "British Indian Ocean Territory", ["IQ"] = "Iraq", ["IR"] = "Iran", ["IS"] = "Iceland", ["IT"] = "Italy",
        ["JE"] = "Jersey", ["JM"] = "Jamaica", ["JO"] = "Jordan", ["JP"] = "Japan",
        ["KE"] = "Kenya", ["KG"] = "Kyrgyzstan", ["KH"] = "Cambodia", ["KI"] = "Kiribati", ["KM"] = "Comoros", ["KN"] = "Saint Kitts and Nevis",
        ["KP"] = "North Korea", ["KR"] = "South Korea", ["KW"] = "Kuwait", ["KY"] = "Cayman Islands", ["KZ"] = "Kazakhstan",
        ["LA"] = "Laos", ["LB"] = "Lebanon", ["LC"] = "Saint Lucia", ["LI"] = "Liechtenstein", ["LK"] = "Sri Lanka", ["LR"] = "Liberia",
        ["LS"] = "Lesotho", ["LT"] = "Lithuania", ["LU"] = "Luxembourg", ["LV"] = "Latvia", ["LY"] = "Libya",
        ["MA"] = "Morocco", ["MC"] = "Monaco", ["MD"] = "Moldova", ["ME"] = "Montenegro", ["MF"] = "Saint Martin", ["MG"] = "Madagascar",
        ["MH"] = "Marshall Islands", ["MK"] = "North Macedonia", ["ML"] = "Mali", ["MM"] = "Myanmar", ["MN"] = "Mongolia", ["MO"] = "Macao",
        ["MP"] = "Northern Mariana Islands", ["MQ"] = "Martinique", ["MR"] = "Mauritania", ["MS"] = "Montserrat", ["MT"] = "Malta",
        ["MU"] = "Mauritius", ["MV"] = "Maldives", ["MW"] = "Malawi", ["MX"] = "Mexico", ["MY"] = "Malaysia", ["MZ"] = "Mozambique",
        ["NA"] = "Namibia", ["NC"] = "New Caledonia", ["NE"] = "Niger", ["NF"] = "Norfolk Island", ["NG"] = "Nigeria", ["NI"] = "Nicaragua",
        ["NL"] = "Netherlands", ["NO"] = "Norway", ["NP"] = "Nepal", ["NR"] = "Nauru", ["NU"] = "Niue", ["NZ"] = "New Zealand",
        ["OM"] = "Oman",
        ["PA"] = "Panama", ["PE"] = "Peru", ["PF"] = "French Polynesia", ["PG"] = "Papua New Guinea", ["PH"] = "Philippines",
        ["PK"] = "Pakistan", ["PL"] = "Poland", ["PM"] = "Saint Pierre and Miquelon", ["PN"] = "Pitcairn Islands", ["PR"] = "Puerto Rico",
        ["PS"] = "Palestine", ["PT"] = "Portugal", ["PW"] = "Palau", ["PY"] = "Paraguay",
        ["QA"] = "Qatar",
        ["RE"] = "Réunion", ["RO"] = "Romania", ["RS"] = "Serbia", ["RU"] = "Russia", ["RW"] = "Rwanda",
        ["SA"] = "Saudi Arabia", ["SB"] = "Solomon Islands", ["SC"] = "Seychelles", ["SD"] = "Sudan", ["SE"] = "Sweden", ["SG"] = "Singapore",
        ["SH"] = "Saint Helena, Ascension and Tristan da Cunha", ["SI"] = "Slovenia", ["SJ"] = "Svalbard and Jan Mayen", ["SK"] = "Slovakia",
        ["SL"] = "Sierra Leone", ["SM"] = "San Marino", ["SN"] = "Senegal", ["SO"] = "Somalia", ["SR"] = "Suriname", ["SS"] = "South Sudan",
        ["ST"] = "São Tomé and Príncipe", ["SV"] = "El Salvador", ["SX"] = "Sint Maarten", ["SY"] = "Syria", ["SZ"] = "Eswatini",
        ["TC"] = "Turks and Caicos Islands", ["TD"] = "Chad", ["TF"] = "French Southern Territories", ["TG"] = "Togo", ["TH"] = "Thailand",
        ["TJ"] = "Tajikistan", ["TK"] = "Tokelau", ["TL"] = "Timor-Leste", ["TM"] = "Turkmenistan", ["TN"] = "Tunisia", ["TO"] = "Tonga",
        ["TR"] = "Türkiye", ["TT"] = "Trinidad and Tobago", ["TV"] = "Tuvalu", ["TW"] = "Taiwan", ["TZ"] = "Tanzania",
        ["UA"] = "Ukraine", ["UG"] = "Uganda", ["UM"] = "U.S. Outlying Islands", ["US"] = "United States", ["UY"] = "Uruguay",
        ["UZ"] = "Uzbekistan",
        ["VA"] = "Vatican City", ["VC"] = "Saint Vincent and the Grenadines", ["VE"] = "Venezuela", ["VG"] = "British Virgin Islands",
        ["VI"] = "U.S. Virgin Islands", ["VN"] = "Vietnam", ["VU"] = "Vanuatu",
        ["WF"] = "Wallis and Futuna", ["WS"] = "Samoa",
        ["XK"] = "Kosovo",
        ["YE"] = "Yemen", ["YT"] = "Mayotte",
        ["ZA"] = "South Africa", ["ZM"] = "Zambia", ["ZW"] = "Zimbabwe",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>True for a code of the table (upper case, as <see cref="RouteGuards.NormalizeRegion"/> writes it).</summary>
    public static bool IsKnown(string code) => Names.ContainsKey(code);

    /// <summary>A code as somebody typed it or a link carries it ("be"), in the way it is stored; null when it is none of the table. Checked for ASCII
    /// letters before it is upper-cased (<see cref="RouteGuards.NormalizeRegion"/>).</summary>
    public static string? CodeOf(string? text)
    {
        var code = text?.Trim() ?? "";
        if (code.Length != 2 || !char.IsAsciiLetter(code[0]) || !char.IsAsciiLetter(code[1])) return null;
        code = code.ToUpperInvariant();
        return IsKnown(code) ? code : null;
    }

    /// <summary>The English name of a code, or the code itself when it is not in the table.</summary>
    public static string NameOf(string code) => Names.TryGetValue(code, out var name) ? name : code;

    /// <summary>A country rule in a few words for the pages: "Only AT, CH, DE", "All but CN, RU", "No rule".</summary>
    public static string Describe(RegionPolicy? policy)
    {
        var (region, error) = RouteGuards.NormalizeRegion(policy);
        if (error != null) return "An invalid country rule";
        var codes = string.Join(", ", region?.Countries ?? []);
        return region?.Mode switch
        {
            RegionModes.Allow => $"Only {codes}" + (region.AllowPrivate ? " and private networks" : ""),
            RegionModes.Block => $"All but {codes}",
            _ => "No rule",
        };
    }
}
