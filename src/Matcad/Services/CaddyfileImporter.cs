using System.Text.Json.Nodes;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>
/// Maps Caddy JSON (produced by <see cref="CaddyfileAdapter"/>) into Matcad's model. Understands the common building blocks - a site block's
/// host list, named host matchers with per-host <c>handle</c> blocks (each becomes its own route), <c>reverse_proxy</c>, redirects,
/// <c>http_basic</c> and ACME DNS providers. It fails closed: a block becomes routes only when every part of it is understood and carried over,
/// else the whole block is kept as extra JSON - or not imported at all when it would lose its protection there. No imported route may answer
/// for a host of a block that is not imported as a route (<see cref="Settle"/>).
/// </summary>
public class CaddyfileImporter
{
    public class ImportRoute
    {
        public RouteConfig Route { get; init; } = new();
        public List<BasicAuthUser> BasicUsers { get; init; } = new();
        /// <summary>The DNS provider of a wildcard, one of <see cref="Plan.Providers"/>.</summary>
        public ProviderConfig? Provider { get; init; }
        /// <summary>Its certificate came from the DNS challenge, and no wildcard route has that one after the import.</summary>
        public bool LosesDns { get; set; }
    }

    public record Plan(
        List<ImportRoute> Routes,
        List<ProviderConfig> Providers,
        string RawRemainder,
        List<KeptBlock> Kept);

    /// <summary>A block that becomes no route: its hosts, why, and whether it can stay as extra JSON (else it is not imported at all).</summary>
    public record KeptBlock(string Hosts, string Reason, bool AsExtraJson = true);

    /// <summary>Providers of one type can belong to different accounts or zones: the same is only one with the same credentials.</summary>
    public static bool SameProvider(ProviderConfig a, ProviderConfig b) => Same(a.Type, b.Type) && a.Credentials.Count == b.Credentials.Count
        && a.Credentials.All(c => b.Credentials.TryGetValue(c.Key, out var value) && value == c.Value);

    /// <summary>
    /// The route an import entry becomes, built by the rules of the route page (<see cref="RouteEditor.Apply"/>) instead of taken as it
    /// comes out of the adapter: one route Caddy refuses (a host with a placeholder, a wildcard without a DNS provider, ...) would make every
    /// later push fail. <paramref name="providerId"/> is the DNS provider the entry gets (null: none); the authentication is set by the caller.
    /// Returns the refusal (then <paramref name="route"/> is of no use), or null.
    /// </summary>
    public static string? BuildRoute(ImportRoute entry, long? providerId, out RouteConfig route)
    {
        var r = entry.Route;
        var redirect = r.Upstream == null && r.FallbackUrl != null;
        var options = RouteEditor.OptionsOf(new RouteConfig()) with
        {
            RedirectKeepPath = r.RedirectKeepPath,
            RedirectKeepMethod = r.RedirectKeepMethod,
        };
        var form = new RouteForm(r.Host, r.Wildcard, redirect, r.Upstream, r.InsecureSkipVerify, r.FallbackUrl, r.RedirectPermanent,
            AuthenticationId: null, providerId, AcmeEmail: null, Enabled: true, r.Name, AllowEmbedding: false, ListenPort: null, Options: options);
        route = new RouteConfig();
        return RouteEditor.Apply(form, route);
    }

    /// <param name="existing">The routes Matcad has already (<see cref="RouteProvider.All"/>): they answer before the extra JSON.</param>
    /// <param name="extraJson">The extra JSON that is stored now: no imported route may hide its blocks.</param>
    public Plan Analyze(string adaptedJson, IReadOnlyList<RouteConfig>? existing = null, string? extraJson = null)
    {
        var kept = new List<KeptBlock>();
        var routes = new List<ImportRoute>();
        var providers = new List<ProviderConfig>();

        JsonObject? root;
        try { root = JsonNode.Parse(adaptedJson) as JsonObject; }
        catch { return new Plan(routes, providers, "", kept); }
        if (root == null) return new Plan(routes, providers, "", kept);

        // --- Providers from TLS automation (ACME DNS) ---
        var dnsPolicies = new List<DnsPolicy>();
        var policies = root["apps"]?["tls"]?["automation"]?["policies"] as JsonArray;
        foreach (var pol in policies?.OfType<JsonObject>() ?? [])
        {
            var subjects = pol["subjects"] as JsonArray;
            var dns = (pol["issuers"] as JsonArray)?.Select(i => i?["challenges"]?["dns"]?["provider"]).OfType<JsonObject>().FirstOrDefault();
            if (Text(dns?["name"]) is not { Length: > 0 } type)
            {
                dnsPolicies.Add(new DnsPolicy(subjects, null, null));
                continue;
            }
            var settings = dns!.Where(kv => kv.Key != "name" && kv.Value != null).ToList();
            // Matcad writes every credential as a text; Caddy refuses its whole configuration when a number or a list comes as one.
            if (settings.Where(kv => Text(kv.Value) == null).Select(kv => kv.Key).FirstOrDefault() is { } key)
            {
                dnsPolicies.Add(new DnsPolicy(subjects, null, NotCarried("Its DNS provider", key)));
                continue;
            }
            var names = subjects?.Select(Text).OfType<string>().ToList() ?? [];
            var zone = names.FirstOrDefault(n => n.StartsWith("*.", StringComparison.Ordinal))?[2..] ?? names.FirstOrDefault();
            var found = new ProviderConfig
            {
                Name = zone == null ? $"Imported {type}" : $"Imported {type} ({zone})",
                Type = type,
                Credentials = settings.ToDictionary(kv => kv.Key, kv => Text(kv.Value)!),
            };
            var provider = providers.FirstOrDefault(p => SameProvider(p, found));
            if (provider == null) providers.Add(provider = found);
            dnsPolicies.Add(new DnsPolicy(subjects, provider, null));
        }

        // --- HTTP routes ---
        var blocks = new List<Block>();
        var toHttps = new List<List<string>>();
        var automated = (root["apps"]?["tls"]?["certificates"]?["automate"] as JsonArray)?.Select(Text).OfType<string>().ToList() ?? [];
        foreach (var srv in (root["apps"]?["http"]?["servers"] as JsonObject)?.Select(kv => kv.Value).OfType<JsonObject>() ?? [])
        {
            var plainHttp = srv["listen"] is JsonArray { Count: > 0 } listen && listen.All(l => Text(l) == ":80");
            // The extra JSON goes into the one server for :80 and :443, and that trusts no proxy: client_ip would be the address of the proxy.
            var notKept = plainHttp ? "The extra JSON would serve it on https:// too."
                : srv["trusted_proxies"] != null || srv["client_ip_headers"] != null ? "The extra JSON would lose its trusted proxies." : null;
            var siteBlocks = (srv["routes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            // a.example.com, :443 { ... } matches every host: Caddy names the host only among its certificates.
            var unnamed = plainHttp ? [] : automated.Except(siteBlocks.SelectMany(HostsOf), StringComparer.OrdinalIgnoreCase).ToList();
            var before = new List<string>(); // the hosts of the blocks Caddy asks first
            var allToHttps = false;
            foreach (var site in siteBlocks)
            {
                var (route, hosts, conditional) = (site, HostsOf(site), !TryHostMatch(site["match"], out _));
                // http:// that only goes to https:// is what Matcad does for every route, and the redirect below for a kept block.
                if (plainHttp && !conditional && ToHttps(route, hosts) is { } own)
                {
                    toHttps.Add(own);
                    if (own.Count == hosts.Count)
                    {
                        before.AddRange(hosts);
                        allToHttps |= hosts.Count == 0;
                        continue;
                    }
                    hosts = hosts.Except(own).ToList();
                    route = (JsonObject)route.DeepClone();
                    route["match"] = new JsonArray(new JsonObject { ["host"] = new JsonArray(hosts.Select(h => (JsonNode?)h).ToArray()) });
                }
                var block = new Block(route, srv, hosts, conditional, notKept) { Unnamed = hosts.Count == 0 ? unnamed : [] };
                blocks.Add(block);
                if ((ServerReason(srv, hosts) ?? IssuerReason(policies, hosts)) is { } lost) block.Refuse(lost, Fate.NotImported);
                else if (block.Unnamed.Count > 0) block.Refuse($"Its host {string.Join(", ", unnamed)} is only in Caddy's TLS settings.", Fate.NotImported);
                else if (allToHttps) block.Refuse("In the Caddyfile a redirect of every host to https:// answers before it.", Fate.NotImported);
                else if (MapBlock(block, dnsPolicies) is { } reason) block.Refuse(reason, Fate.Kept);
                block.LeaveOutAnswered(before);
                if (!conditional) before.AddRange(HostsOf(site));
            }
        }
        Settle(blocks, existing ?? [], ExtraParts(extraJson));
        routes.AddRange(blocks.Where(b => b.Fate == Fate.Routes).SelectMany(b => b.Routes));
        // The DNS challenge belongs to a wildcard route: every name that has none of these needs the HTTP or the TLS challenge.
        var wildcards = (existing ?? []).Where(e => e is { Enabled: true, Wildcard: true, ProviderId: > 0 } && e.Host.StartsWith("*.", StringComparison.Ordinal)).Select(e => e.Host)
            .Concat(routes.Where(r => r.Provider != null && existing?.Any(e => Same(e.Host, r.Route.Host)) != true && BuildRoute(r, long.MaxValue, out _) == null).Select(r => r.Route.Host))
            .DistinctBy(h => h[2..], StringComparer.OrdinalIgnoreCase).ToDictionary(h => h[2..], StringComparer.OrdinalIgnoreCase);
        // The certificate of a wildcard route is for its domain too, but only when that is a route.
        bool NeedsHttp(string host, bool route) => !host.Contains('*') && HasDns(policies, [host])
            && CertificatePlanner.ForHost(host, wildcards) is var cert && (cert.Kind == CertificatePlanner.CertKind.Individual || (!route && Same(cert.Subject, $"*.{host}")));
        foreach (var r in routes) r.LosesDns = NeedsHttp(r.Route.Host, route: true);
        foreach (var b in blocks)
        {
            // The rest of a wildcard needs no row: a name without a target got no answer before either.
            var empty = b.Empty.Where(h => !h.StartsWith("*.", StringComparison.Ordinal)).ToList();
            // The DNS challenge is in Caddy's TLS settings, not in the block: as extra JSON a wildcard would get no certificate.
            var note = b.Fate != Fate.Kept ? null : HasDns(policies, b.Hosts.Where(h => h.Contains('*')).ToList()) ? NoCertificate : b.Hosts.Any(h => NeedsHttp(h, route: false)) ? NoDns : null;
            if (b.Fate != Fate.Routes)
            {
                kept.Add(new KeptBlock(b.Names, note != null ? $"{b.Reason} {note}" : b.Reason, b.Fate == Fate.Kept));
                continue;
            }
            if (empty.Count > 0) kept.Add(new KeptBlock(string.Join(", ", empty), NoTarget, AsExtraJson: false));
            foreach (var (host, by) in b.Answered.Where(a => !routes.Any(r => Same(r.Route.Host, a.Host))))
                kept.Add(new KeptBlock(host, $"In the Caddyfile {(Same(by, host) ? "an earlier block" : by)} answers for it.", AsExtraJson: false));
        }
        // Nothing else in the file and no route is for these hosts: nobody redirects them.
        var answered = blocks.SelectMany(b => b.Hosts).Concat((existing ?? []).Where(e => e.Enabled).Select(e => e.Host)).ToList();
        foreach (var hosts in toHttps.Select(own => own.Where(h => !answered.Any(a => Covers(a, h))).ToList()).Where(h => h.Count > 0))
            kept.Add(new KeptBlock(string.Join(", ", hosts), "Matcad redirects to https:// only for the hosts of its routes.", AsExtraJson: false));

        var rawBlocks = blocks.Where(b => b.Fate == Fate.Kept).Select(b => b.Json).ToList();
        var rawRoutes = new JsonArray(rawBlocks.Select(b => b.DeepClone()).ToArray());

        var rawRemainder = "";
        if (rawRoutes.Count > 0)
        {
            rawRoutes.Insert(0, HttpsRedirect(rawBlocks));
            var remainder = new JsonObject
            {
                ["apps"] = new JsonObject
                {
                    ["http"] = new JsonObject
                    {
                        ["servers"] = new JsonObject { ["matcad"] = new JsonObject { ["routes"] = rawRoutes } }
                    }
                }
            };
            rawRemainder = remainder.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }
        return new Plan(routes, providers, rawRemainder, kept);
    }

    private enum Fate { Routes, Kept, NotImported }

    /// <summary>A TLS policy, for its subjects or (none) for every host: the provider of its DNS challenge (null: it has none), or why that one cannot be taken over.</summary>
    private sealed record DnsPolicy(JsonArray? Subjects, ProviderConfig? Provider, string? Lost);

    /// <summary>One top-level route of the adapted JSON (a site block) and what becomes of it. Conditional: it matches more than the host.
    /// NotKept: why it cannot stay as extra JSON.</summary>
    private sealed record Block(JsonObject Json, JsonObject Server, List<string> Hosts, bool Conditional, string? NotKept)
    {
        public List<ImportRoute> Routes { get; } = [];
        /// <summary>The hosts it names without a target (only while it becomes routes).</summary>
        public List<string> Empty { get; } = [];
        /// <summary>The hosts it has only in the TLS settings.</summary>
        public List<string> Unnamed { get; init; } = [];
        /// <summary>The hosts that never reach it, each with the pattern that answers for them.</summary>
        public List<(string Host, string By)> Answered { get; } = [];
        public Fate Fate { get; private set; }
        public string Reason { get; private set; } = "";
        public string Names => Hosts.Count > 0 ? string.Join(", ", Hosts) : "Every host";

        /// <summary>
        /// Caddy asks a block with a wildcard among its hosts (*.example.com, status.lab.example.com) before a later one for pub.example.com; Matcad asks the
        /// exact host first. A route for it would answer instead of the wildcard, without its login. The same goes for a host that an earlier block
        /// only sends to https://.
        /// </summary>
        public void LeaveOutAnswered(List<string> before)
        {
            foreach (var r in Routes.ToList())
            {
                if (before.FirstOrDefault(p => AnswersFor(p, r.Route.Host)) is not { } by) continue;
                Answered.Add((r.Route.Host, by));
                Routes.Remove(r);
            }
        }

        public void Refuse(string reason, Fate fate)
        {
            Fate = fate;
            if (!Reason.Contains(reason, StringComparison.Ordinal)) Reason = $"{Reason} {reason}".TrimStart();
            if (fate == Fate.Kept && NotKept != null) Refuse(NotKept, Fate.NotImported);
        }
    }

    /// <summary>Hosts that no imported route may answer for: a block that becomes no route, or a route that is refused. First: Caddy asks it first and it has another
    /// condition (a path) or no host at all, so it matters also for a host it has only through its wildcard or because it takes every request.</summary>
    private sealed record Part(List<string> Hosts, bool First = false, string Where = "is not imported as a route");

    /// <summary>
    /// Decides for all blocks together. The routes of Matcad stand before the extra JSON and end the request, so a route that covers a host of a
    /// block that is no route would take its requests without its login or condition; the same goes for a kept block that covers one which is
    /// not imported at all. A block only ever moves from routes to kept to not imported, until nothing changes any more.
    /// </summary>
    private static void Settle(List<Block> blocks, IReadOnlyList<RouteConfig> existing, List<Part> extraParts)
    {
        OneRoutePerHost(blocks);
        var serving = existing.Where(e => e.Enabled && e.ListenPort is not > 0).ToList();
        bool Refused(ImportRoute r) => BuildRoute(r, r.Provider is null ? null : long.MaxValue, out _) != null;
        // Skipped because the host has a route already. When that one is switched off, nothing answers for the host.
        bool Skipped(ImportRoute r) => existing.Any(e => !e.IsDerived && Same(e.Host, r.Route.Host));
        bool Off(ImportRoute r) => Skipped(r) && !serving.Any(e => Same(e.Host, r.Route.Host));

        for (var changed = true; changed;)
        {
            changed = false;
            // The routes first: one that is none in the end takes nothing from a kept block.
            foreach (var b in blocks.OrderBy(b => b.Fate).ToList())
            {
                var before = blocks.TakeWhile(o => o != b).ToList();
                // A block on a port of its own (:8443) loses nothing to a route: that answers on :80 and :443 only.
                IEnumerable<Part> Parts(Fate fate) => blocks.Where(o => o != b && o.Fate == fate && OnWebPort(o.Server))
                    .SelectMany(o => PartsOf(o.Json, before.Contains(o) && (o.Conditional || (o.Hosts.Count == 0 && o.Server == b.Server))));
                var imported = blocks.Where(o => o.Fate == Fate.Routes).ToList();
                var missing = Parts(Fate.NotImported)
                    .Concat(blocks.Where(o => OnWebPort(o.Server)).Select(o => new Part(o.Unnamed)))
                    .Concat(imported.Select(o => new Part(o.Empty)))
                    .Concat(imported.SelectMany(o => o.Routes).Where(r => Refused(r) || Off(r)).Select(r => new Part([r.Route.Host]))).ToList();
                string? reason = null;
                if (b.Fate == Fate.Routes)
                {
                    var hosts = b.Routes.Where(r => !Refused(r) && !Skipped(r)).Select(r => r.Route.Host).ToList();
                    if (hosts.Count == 0) continue;
                    reason = Covering(hosts, Parts(Fate.Kept).Concat(missing).Concat(extraParts));
                }
                else if (b.Fate == Fate.Kept)
                {
                    var self = new[] { new Part(b.Hosts) };
                    var first = serving.FirstOrDefault(e => e.PassthroughCatchAll || (e.IsPassthrough
                        ? b.Hosts.Any(h => h.EndsWith("." + e.PassthroughZone, StringComparison.OrdinalIgnoreCase))
                        : Covering([e.Host], self) != null));
                    // Caddy asks a wildcard first that is not kept in front of it: the block would answer without it, and without its login.
                    var lost = before.Where(o => o.Server == b.Server && !o.Conditional && o.Fate != Fate.Kept).SelectMany(o => o.Hosts)
                        .FirstOrDefault(p => b.Hosts.Any(h => AnswersFor(p, h)));
                    // Without a host in one of its addresses (a.example.com, :443/x*) it is for every host.
                    reason = first != null ? $"The route {first.Host} would answer before it."
                        : Covering(PartsOf(b.Json, false).Last().Hosts, missing) ?? (lost != null ? $"In the Caddyfile {lost} answers before it, and that block is not kept." : null);
                }
                if (reason == null) continue;
                b.Refuse(reason, b.Fate == Fate.Kept ? Fate.NotImported : Fate.Kept);
                changed = true;
            }
        }
    }

    /// <summary>Two blocks for one host: in one server the first answers, so the other is of no use. On :80 and :443 they are both in use, and a
    /// route is for both ports: they have to say the same.</summary>
    private static void OneRoutePerHost(List<Block> blocks)
    {
        var seen = new Dictionary<string, (Block Block, ImportRoute Route)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in blocks.Where(b => b.Fate == Fate.Routes))
            foreach (var r in b.Routes.ToList())
            {
                if (seen.TryAdd(r.Route.Host, (b, r))) continue;
                var (first, other) = seen[r.Route.Host];
                if (first.Server == b.Server || Content(r) == Content(other)) { b.Routes.Remove(r); continue; }
                var reason = $"http:// and https:// of {r.Route.Host} do different things.";
                first.Refuse(reason, Fate.NotImported);
                b.Refuse(reason, Fate.NotImported);
            }

        static string Content(ImportRoute r) => string.Join('\n', new object?[] { r.Route.Upstream, r.Route.InsecureSkipVerify, r.Route.FallbackUrl, r.Route.RedirectKeepPath,
            r.Route.RedirectPermanent, r.Route.RedirectKeepMethod }.Concat(r.BasicUsers.SelectMany(u => new[] { u.Username, u.PasswordHash })));
    }

    /// <summary>The reason why something that answers for <paramref name="hosts"/> (none: for all) must not be there: it would take the requests of one
    /// of the <paramref name="parts"/>.</summary>
    private static string? Covering(List<string> hosts, IEnumerable<Part> parts)
    {
        foreach (var p in parts)
        {
            if (p.Hosts.Count == 0)
            {
                if (p.First) return $"It would also answer for a block without a host, which {p.Where}.";
                continue;
            }
            var hit = p.Hosts.FirstOrDefault(h => hosts.Count == 0 || hosts.Any(by => Covers(by, h) || ((p.First || h.LastIndexOf('*') > 0) && Overlap(by, h))));
            if (hit != null) return $"It would also answer for {hit}, which {p.Where}.";
        }
        return null;
    }

    /// <summary>The host matcher of Caddy: a * stands for one label. A host that Caddy fills in later ({env.SITE}) can be any name of a wildcard.</summary>
    private static bool Covers(string pattern, string host)
    {
        if (Same(pattern, host)) return true;
        if (!pattern.Contains('*')) return false;
        if (host.Contains('{')) return true;
        var (p, h) = (pattern.Split('.'), host.Split('.'));
        return p.Length == h.Length && p.Zip(h).All(l => l.First == "*" || Same(l.First, l.Second));
    }

    /// <summary>True when a block for <paramref name="pattern"/> that Caddy asks first leaves nothing of a host to the later ones.</summary>
    private static bool AnswersFor(string pattern, string host) => !host.Contains('{') && Covers(pattern, host);

    /// <summary>True when there can be a name that both stand for.</summary>
    private static bool Overlap(string a, string b)
    {
        if (a.Contains('{') || b.Contains('{')) return true;
        var (x, y) = (a.Split('.'), b.Split('.'));
        return x.Length == y.Length && x.Zip(y).All(l => l.First == "*" || l.Second == "*" || Same(l.First, l.Second));
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The blocks of the stored extra JSON (what cannot be read is ignored there as well, <see cref="CaddyService"/>).</summary>
    private static List<Part> ExtraParts(string? extraJson)
    {
        if (string.IsNullOrWhiteSpace(extraJson)) return [];
        try
        {
            var routes = ((JsonNode.Parse(extraJson) as JsonObject)?["apps"]?["http"]?["servers"]?["matcad"]?["routes"] as JsonArray)?.OfType<JsonObject>()
                .Where(r => !(IsPlainHttp(r) && ToHttps(r, HostsOf(r))?.Count == HostsOf(r).Count)).ToList() ?? []; // Matcad redirects the hosts of its routes itself
            return routes.SelectMany(r => PartsOf(r, !TryHostMatch(r["match"], out _) || (r != routes[^1] && HostsOf(r).Count == 0), "is in the extra JSON")).ToList();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return []; }
    }

    private static IEnumerable<Part> PartsOf(JsonObject route, bool first, string where = "is not imported as a route")
    {
        var hosts = HostsOf(route);
        yield return new Part(hosts, first, where);
        // a.example.com/x, :443/y { ... } is one block for a host and for every host.
        if (hosts.Count > 0 && ((JsonArray)route["match"]!).Any(m => m?["host"] == null)) yield return new Part([], first, where);
    }

    /// <summary>The hosts a block names (none: it is for every host).</summary>
    private static List<string> HostsOf(JsonObject route) =>
        (route["match"] as JsonArray)?.OfType<JsonObject>().SelectMany(m => (m["host"] as JsonArray)?.Select(h => h?.ToString() ?? "") ?? [])
            .Where(h => h.Length > 0).Distinct().ToList() ?? [];

    // What a server may have besides its routes without a site losing protection by not having it any more.
    private static readonly string[] HarmlessServerKeys =
    [
        "listen", "routes", "errors", "tls_connection_policies", "logs", "automatic_https", "protocols", "trusted_proxies", "trusted_proxies_strict", "client_ip_headers",
        "read_timeout", "read_header_timeout", "write_timeout", "idle_timeout", "keepalive_interval", "max_header_bytes", "enable_full_duplex", "metrics",
    ];

    /// <summary>What Caddy stores at the server instead of in the route - a listen address, client certificates, error pages - is in no route and
    /// not in the extra JSON either: the reason, or null.</summary>
    private static string? ServerReason(JsonObject server, List<string> hosts)
    {
        if (server["listen"] is { } listen && (listen is not JsonArray addresses || addresses.Any(a => Text(a) is not (":80" or ":443"))))
            return $"It listens on {(listen is JsonArray list ? string.Join(", ", list) : listen)}, a route always on :80 and :443.";
        if (Unknown(server, HarmlessServerKeys) is { } key) return $"Its server has {key}, which Matcad does not have.";
        foreach (var policy in (server["tls_connection_policies"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (Unknown(policy, "match") is not { } setting || !IsFor(policy["match"]?["sni"] as JsonArray, hosts)) continue;
            return policy["client_authentication"] != null ? "It asks for a client certificate." : $"It has a TLS setting of its own ({setting}).";
        }
        foreach (var route in (server["errors"]?["routes"] as JsonArray)?.OfType<JsonObject>() ?? [])
            if (IsFor(new JsonArray(HostsOf(route).Select(h => (JsonNode?)h).ToArray()), hosts)) return "It has error pages (handle_errors), which a route does not have.";
        return null;
    }

    /// <summary>A certificate that is not from ACME (tls internal): a route would ask a public authority for it.</summary>
    private static string? IssuerReason(JsonArray? policies, List<string> hosts) =>
        policies?.OfType<JsonObject>().Where(p => IsFor(p["subjects"] as JsonArray, hosts))
            .SelectMany(p => (p["issuers"] as JsonArray)?.OfType<JsonObject>() ?? []).Select(i => Text(i["module"]))
            .Where(m => m is not ("acme" or "zerossl")).Select(m => $"Its certificate is from the issuer {m}, which a route does not have.").FirstOrDefault();

    private static bool IsFor(JsonArray? names, List<string> hosts) =>
        names is not { Count: > 0 } || names.Any(n => Text(n) is { } name && hosts.Any(h => Covers(name, h)));

    /// <summary>False when the server has only ports of its own, neither :80 nor :443. What cannot be read counts as one of the two.</summary>
    private static bool OnWebPort(JsonObject server) => server["listen"] is not JsonArray { Count: > 0 } listen
        || listen.Any(l => Text(l) is not { } address || !int.TryParse(address[(address.LastIndexOf(':') + 1)..], out var port) || port is 80 or 443);

    /// <summary>True when one of the hosts has its certificate from the DNS challenge, its own or that of its wildcard (Caddy uses it for both).</summary>
    private static bool HasDns(JsonArray? policies, List<string> hosts) =>
        hosts.Count > 0 && policies?.OfType<JsonObject>().Any(p => IsFor(p["subjects"] as JsonArray, hosts)
            && (p["issuers"] as JsonArray)?.Any(i => i?["challenges"]?["dns"] != null) == true) == true;

    /// <summary>
    /// http:// to https:// for the blocks that are kept. Caddy did that by itself; in the one server for :80 and :443 they would answer plain HTTP
    /// (and ask for a password there), and Matcad's own redirect knows only the hosts of its routes.
    /// </summary>
    private static JsonObject HttpsRedirect(List<JsonObject> kept)
    {
        var sets = kept.SelectMany(r => r["match"] is JsonArray { Count: > 0 } match ? match.OfType<JsonObject>() : [new JsonObject()]).ToList();
        var hosts = sets.SelectMany(m => m["host"] as JsonArray ?? []).Select(Text).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var matchers = new JsonArray();
        if (hosts.Count > 0) matchers.Add(new JsonObject { ["host"] = new JsonArray(hosts.Select(h => (JsonNode?)h).ToArray()), ["protocol"] = "http" });
        foreach (var everyHost in sets.Where(m => m["host"] == null))
        {
            var matcher = everyHost.DeepClone();
            matcher["protocol"] = "http";
            matchers.Add(matcher);
        }
        return new JsonObject
        {
            ["match"] = matchers,
            ["handle"] = new JsonArray(new JsonObject
            {
                ["handler"] = "static_response",
                ["status_code"] = 308,
                ["headers"] = new JsonObject { ["Location"] = new JsonArray(SameWithHttps) },
            }),
            ["terminal"] = true,
        };
    }

    private static bool IsPlainHttp(JsonObject route) => route["match"] is JsonArray { Count: > 0 } match && match.All(m => Text(m?["protocol"]) == "http");

    /// <summary>The hosts that a block sends to themselves with https://, when a redirect is its only content (with or without {uri}: Matcad's own
    /// redirect keeps the path); null when there is none. A block for every host has no hosts to name: empty.</summary>
    private static List<string>? ToHttps(JsonObject route, List<string> hosts)
    {
        var at = route["handle"];
        while (at is JsonArray { Count: 1 } list && list[0] is JsonObject one && one["match"] == null)
        {
            if (Text(one["handler"]) is null or "subroute") { at = one["handle"] ?? one["routes"]; continue; }
            if (Text(one["handler"]) != "static_response" || one["headers"]?["Location"] is not JsonArray { Count: 1 } location || Text(location[0]) is not { } target) return null;
            target = target.EndsWith(KeepUri, StringComparison.Ordinal) ? target[..^KeepUri.Length] : target.TrimEnd('/');
            if (target + KeepUri == SameWithHttps) return hosts;
            return hosts.Where(h => Same(target, $"https://{h}")).ToList() is { Count: > 0 } own ? own : null;
        }
        return null;
    }

    private const string KeepUri = "{http.request.uri}";
    private const string SameWithHttps = "https://{http.request.host}" + KeepUri;
    private const string NoCertificate = "It gets no certificate there, its DNS challenge is not kept.";
    /// <summary>What a name needs that had its certificate from the DNS challenge and is under no wildcard route now.</summary>
    public const string NoDns = "Without the DNS challenge: the name has to be reachable from the internet.";
    private const string OtherCondition = "It has a condition other than the host.";
    private const string NoTarget = "It has no proxy and no redirect.";
    private const string NotBcrypt = "Its passwords are not bcrypt hashes.";
    private const string Responds = "It answers by itself (respond), which a route does not have.";
    private const string Unreadable = "It has a part that cannot be read.";
    private const string UnreadablePassword = "It has a password that cannot be read.";

    /// <summary>Maps one site block into Matcad routes. Returns why the block can't be fully represented (then it has no routes), or null.</summary>
    private static string? MapBlock(Block block, List<DnsPolicy> dnsPolicies)
    {
        if (block.Conditional) return OtherCondition;
        if (block.Hosts.Count == 0) return "It names no host.";
        if (block.Json["handle"] is not JsonArray { Count: > 0 } handle) return "It does nothing.";
        var named = new List<string>();
        if (CheckHandlers(handle, named) is { } reason) return reason;

        // The block is understood. Each host its matchers name, then the rest of its own hosts: the way a request for it takes through the block.
        var routes = new List<ImportRoute>();
        string? refused = null;
        foreach (var host in named.Where(n => block.Hosts.Any(h => Covers(h, n))).Concat(block.Hosts).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var c = new Collected();
            if (Walk(handle, host, c) is { } refusal) return refusal;
            if (c.Upstream != null || c.Redirect != null)
            {
                // Caddy takes the first policy that is for the host.
                var dns = host.StartsWith("*.", StringComparison.Ordinal) ? dnsPolicies.FirstOrDefault(p => IsFor(p.Subjects, [host])) : null;
                if (dns?.Lost is { } lost) return lost;
                routes.Add(RouteOf(host, c, dns?.Provider));
            }
            // What the block refuses for a host it names has to stay refused. For the rest of its wildcard (handle { abort }) no route does that:
            // a name without one gets the answer for unknown hosts.
            else if (c.Refused != null && !host.StartsWith("*.", StringComparison.Ordinal)) return c.Refused;
            else { block.Empty.Add(host); refused ??= c.Refused; }
        }
        // A host without a target gets nothing from Caddy; it must not get the target of the wildcard beside it.
        if (routes.Count == 0 || Covering(routes.Select(r => r.Route.Host).ToList(), [new Part(block.Empty)]) != null) return refused ?? NoTarget;
        block.Routes.AddRange(routes);
        return null;
    }

    private static ImportRoute RouteOf(string host, Collected c, ProviderConfig? provider)
    {
        var r = new RouteConfig
        {
            Host = host,
            Name = host,
            Wildcard = host.StartsWith("*."),
            Upstream = c.Upstream,
            InsecureSkipVerify = c.InsecureSkipVerify,
            FallbackUrl = c.Redirect,
            RedirectKeepPath = c.RedirectKeepPath,
            RedirectPermanent = c.RedirectPermanent,
            RedirectKeepMethod = c.RedirectKeepMethod,
            Enabled = true
        };
        return new ImportRoute { Route = r, BasicUsers = c.BasicUsers, Provider = provider };
    }

    /// <summary>What a request for one host meets.</summary>
    private sealed class Collected
    {
        public string? Upstream;
        public bool InsecureSkipVerify;
        public string? Redirect;
        public bool RedirectKeepPath;
        public bool RedirectPermanent;
        public bool RedirectKeepMethod;
        public readonly List<BasicAuthUser> BasicUsers = [];
        public readonly HashSet<string> Groups = [];
        public string? Refused;
        public bool Ended;
    }

    /// <summary>Parses a match array. Returns false if it contains anything other than hosts (path/header/etc. can't be modelled).
    /// hosts is null for "no matcher" (catch-all).</summary>
    private static bool TryHostMatch(JsonNode? match, out List<string>? hosts)
    {
        hosts = null;
        if (match is null or JsonArray { Count: 0 }) return true;
        if (match is not JsonArray sets) return false;
        var result = new List<string>();
        foreach (var set in sets)
        {
            if (set is not JsonObject { Count: 1 } only || only["host"] is not JsonArray { Count: > 0 } names) return false;
            foreach (var name in names)
            {
                if (Text(name) is not { Length: > 0 } host) return false;
                result.Add(host);
            }
        }
        hosts = result;
        return true;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The first property that is none of the known ones, or null.</summary>
    private static string? Unknown(JsonObject o, params string[] known) => o.Select(kv => kv.Key).FirstOrDefault(k => !known.Contains(k));

    private static string NotCarried(string what, string key) => $"{what} has {key}, which the import does not take over.";

    /// <summary>
    /// Goes through the whole block, also what a request may never reach: the first thing a route cannot have, or null.
    /// <paramref name="named"/> gets the hosts of the matchers.
    /// </summary>
    private static string? CheckHandlers(JsonNode? handlers, List<string> named)
    {
        if (handlers == null) return null;
        if (handlers is not JsonArray list) return Unreadable;
        foreach (var node in list)
        {
            if (node is not JsonObject h || Text(h["handler"]) is not { Length: > 0 } handler) return Unreadable;
            var reason = handler switch
            {
                "subroute" => CheckSubroute(h, named),
                "reverse_proxy" => CheckProxy(h),
                "static_response" => CheckResponse(h),
                "authentication" => ReadUsers(h, []),
                // The handler has the name of its directive, but root (a folder with files) becomes "vars".
                _ => $"It uses {(handler == "vars" ? "root or vars" : handler)}, which a route does not have.",
            };
            if (reason != null) return reason;
        }
        return null;
    }

    private static string? CheckSubroute(JsonObject h, List<string> named)
    {
        if (Unknown(h, "handler", "routes") is { } key) return NotCarried("It", key);
        if (h["routes"] is not (null or JsonArray)) return Unreadable;
        foreach (var node in h["routes"] as JsonArray ?? [])
        {
            if (node is not JsonObject route) return Unreadable;
            if (Unknown(route, "match", "handle", "group", "terminal") is { } other) return NotCarried("It", other);
            // Only the whole first label can be a wildcard: how any other pattern lies to the hosts of the block is not worked out here.
            if (!TryHostMatch(route["match"], out var hosts) || hosts?.Any(n => n.LastIndexOf('*') > 0 || (n[0] == '*' && !n.StartsWith("*.", StringComparison.Ordinal))) == true)
                return OtherCondition;
            named.AddRange(hosts ?? []);
            if (CheckHandlers(route["handle"], named) is { } reason) return reason;
        }
        return null;
    }

    private static string? CheckProxy(JsonObject h)
    {
        // A reverse_proxy with handle_response is a forward_auth-style verifier (Authelia/Authentik/Matcad): taken as the upstream, the
        // site would lose its login.
        if (h["handle_response"] != null) return "Its sign-in is another service (forward_auth).";
        if (Unknown(h, "handler", "upstreams", "transport") is { } key) return NotCarried("Its reverse_proxy", key);
        if (h["upstreams"] is not JsonArray { Count: > 0 } upstreams) return "Its reverse_proxy has no target.";
        if (upstreams.Count > 1) return "Its reverse_proxy has more than one target.";
        if (upstreams[0] is not JsonObject upstream || Unknown(upstream, "dial") != null || Text(upstream["dial"]) is not { } dial) return Unreadable;
        // A unix socket or a placeholder is no host:port a route can dial.
        if (!RouteEditor.IsUpstream(dial)) return $"Its target {dial} is no host and port.";
        if (h["transport"] is not { } transport) return null;
        // reverse_proxy https://..., with or without tls_insecure_skip_verify.
        return transport is JsonObject t && Unknown(t, "protocol", "tls") == null && Text(t["protocol"]) == "http"
            && (t["tls"] is null || (t["tls"] is JsonObject tls && Unknown(tls, "insecure_skip_verify") == null))
            ? null : NotCarried("Its reverse_proxy", "a transport of its own");
    }

    private static string? CheckResponse(JsonObject h)
    {
        // Whether it may refuse depends on the host (MapBlock); an answer with content is lost for any.
        if (IsRefusal(h)) return null;
        if (h["headers"]?["Location"] == null) return Responds;
        if (Unknown(h, "handler", "headers", "status_code") is { } key) return NotCarried("Its redirect", key);
        if (h["headers"] is not JsonObject { Count: 1 } || h["headers"]!["Location"] is not JsonArray { Count: 1 } location || Text(location[0]) is not { Length: > 0 } target)
            return NotCarried("Its redirect", "headers");
        // redir https://target{uri} keeps the path; any other placeholder cannot be modelled (and a route refuses braces).
        if (target.EndsWith(KeepUri, StringComparison.Ordinal)) target = target[..^KeepUri.Length];
        if (target.Contains('{') || target.Contains('}')) return "Its redirect target has a placeholder.";
        return h["status_code"]?.ToString() is null or "301" or "302" or "307" or "308" ? null : NotCarried("Its redirect", $"the status {h["status_code"]}");
    }

    /// <summary>abort, or a respond with an error status and nothing but a text.</summary>
    private static bool IsRefusal(JsonObject h) => h["abort"] != null
        || (Unknown(h, "handler", "body", "status_code", "close") == null && int.TryParse(h["status_code"]?.ToString(), out var status) && status is >= 400 and < 600);

    private static string? ReadUsers(JsonObject h, List<BasicAuthUser> users)
    {
        // A login that cannot be taken over keeps the whole block as it is: a route without it would open the site.
        if (Unknown(h, "handler", "providers") != null || h["providers"] is not JsonObject { Count: 1 } providers || providers["http_basic"] is not JsonObject basic)
            return "Its sign-in is not basic_auth.";
        // A route always writes bcrypt, so with any other hash (basic_auth argon2id) nobody could sign in any more.
        if (basic["hash"]?["algorithm"] is { } algorithm && algorithm.ToString() != "bcrypt") return NotBcrypt;
        if (Unknown(basic, "accounts", "hash", "hash_cache") is { } key) return NotCarried("Its basic_auth", key);
        if (basic["accounts"] is not JsonArray { Count: > 0 } accounts) return "Its basic_auth has no users.";
        foreach (var node in accounts)
        {
            if (Text(node?["username"]) is not { Length: > 0 } user || Text(node?["password"]) is not { Length: > 0 } pw) return UnreadablePassword;
            // Caddy writes the hash as it is ("$2a$...") or, in older versions, in Base64; "$" is no letter of Base64.
            if (!pw.StartsWith('$'))
            {
                try { pw = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(pw)); }
                catch (FormatException) { return UnreadablePassword; }
            }
            if (!PasswordHashing.IsBcrypt(pw)) return NotBcrypt;
            users.Add(new BasicAuthUser { Username = user, PasswordHash = pw });
        }
        return null;
    }

    /// <summary>
    /// The way of a request for <paramref name="host"/> through handlers that <see cref="CheckHandlers"/> understood, as Caddy goes it: in order, of a
    /// group only the first route that matches, until something answers. Returns why a route cannot do the same, or null.
    /// </summary>
    private static string? Walk(JsonArray? handlers, string host, Collected c)
    {
        foreach (var h in handlers?.OfType<JsonObject>() ?? [])
        {
            if (c.Ended) return null;
            switch (Text(h["handler"]))
            {
                case "subroute":
                    foreach (var route in (h["routes"] as JsonArray)?.OfType<JsonObject>() ?? [])
                    {
                        TryHostMatch(route["match"], out var hosts);
                        if (hosts?.Any(m => Covers(m, host)) == false) continue;
                        if (Text(route["group"]) is { } group && !c.Groups.Add(group)) continue;
                        if (Walk(route["handle"] as JsonArray, host, c) is { } reason) return reason;
                        if (route["terminal"]?.ToString() == "true") c.Ended = true;
                        if (c.Ended) return null;
                    }
                    break;
                case "authentication":
                    // Two logins one after the other need both; one list of users would let in who has either.
                    if (c.BasicUsers.Count > 0) return "It asks for two logins.";
                    if (ReadUsers(h, c.BasicUsers) is { } unreadable) return unreadable;
                    break;
                case "reverse_proxy":
                    var tls = h["transport"]?["tls"];
                    c.Upstream = (tls != null ? "https://" : "http://") + Text(h["upstreams"]![0]!["dial"]);
                    c.InsecureSkipVerify = tls?["insecure_skip_verify"]?.ToString() == "true";
                    c.Ended = true;
                    break;
                case "static_response" when IsRefusal(h):
                    c.Refused = h["abort"] != null ? "It refuses requests (abort), which a route does not have." : Responds;
                    c.Ended = true;
                    break;
                case "static_response":
                    var target = Text(h["headers"]!["Location"]![0])!;
                    c.RedirectKeepPath = target.EndsWith(KeepUri, StringComparison.Ordinal);
                    c.Redirect = c.RedirectKeepPath ? target[..^KeepUri.Length] : target;
                    c.RedirectPermanent = h["status_code"]?.ToString() is "301" or "308";
                    c.RedirectKeepMethod = h["status_code"]?.ToString() is "307" or "308";
                    c.Ended = true;
                    break;
            }
        }
        return null;
    }
}
