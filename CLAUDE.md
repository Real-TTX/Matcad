# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code.

## What Matcad is

A web UI for the Caddy reverse proxy: routes, wildcard HTTPS through DNS providers, a login portal (forward auth), statistics,
Docker discovery, Caddyfile import. ASP.NET Core on **.NET 10**, **Razor Pages**, EF Core **SQLite** for users, sessions and the
request log, **JSON files** for configuration, plain JavaScript (no build step). Port **4433**. Matcad pushes the complete Caddy
JSON config to Caddy's admin API after every change.

Siblings that depend on it: **Mattiverse** installs Matcad (it generates `Matcad__ApiKey` and `MATCAD_ADMIN_PASSWORD`) and uses it as
its engine for routes, certificates and DNS providers (contract: `Mattiverse/docs/ENGINES.md`, client `MatcadClient.cs`; the route of each app through the
binding `PUT /api/bindings/web.route/{app}` of the platform contract), and **MatOS**
calls the REST API (`/api/v1`, header `X-Api-Key`). Keep those contracts: seeded `admin`/`admin` that must change its password (unless
`MATCAD_ADMIN_PASSWORD` is set: then that password, no forced change, wizard done), the API routes and their JSON shapes, idempotent
`POST /api/v1/routes` (same host or port = same route), `/api/v1/status` with `app`/`version`/`apiVersion`, `setupCompleted` in
`GET/PUT /settings`, and `managedBy` on routes, providers and authentications (missing = keep, `""` = clear; the lists show it with
`Ui.ManagedBy`, the edit pages keep it). New fields are only ever ADDED. The **MatCMS Cloud** (another repo) chains two proxies through the route access properties below and reads
`GET /api/v1/status` -> `capabilities` (`["routeGuards", ...]`) to know that this Matcad enforces them. MatOS (Services) uses `responseHeaders` and the TLS passthrough routes (`passthrough`, `passthroughCatchAll`).
MatOS also relies on package 3 (capabilities `certificateReasons`, `providerTestReason`): `POST /providers/test` answers `{ok, message, reason}` (`credentials` |
`unreachable` | `untested` | null when ok; `DnsTestResult`), `GET /providers` (and the POST answer) shows every secret credential as `"(hidden)"`
(`SecretRedaction.Hidden`; `ProviderTypes.IsSecretField`: the type's `secret` flag, for an unknown type or key every key with key/secret/password/token; an
empty value stays empty), and `"(hidden)"` posted back with the id keeps the stored value of that key (`MatcadApi.KeepHidden`; a new provider or a key
it does not have: 400, so `(hidden)` never becomes a credential); `GET /certificates` has `problems: [{host, error, at}]` (see "Certificate reasons").

## Build / run / test

- **Build:** `dotnet build src/Matcad/Matcad.csproj` (expected: 0 warnings). **Tests:** `dotnet test tests/Matcad.Tests`
  (unit tests plus the whole app in memory via `WebApplicationFactory`).
- **Run locally:** from `src/Matcad`, `Matcad__DataDir=<dir> Matcad__ConfigDir=<dir>/config Matcad__Port=4466 dotnet bin/Release/net10.0/Matcad.dll`.
  Port 4433 is often taken by a Docker stack on the dev PC. Razor views are compiled at build time: rebuild and restart after a
  `.cshtml` change (CSS and JS are read from disk).
- **End to end:** the Docker stack (Caddy + Matcad) driven by Playwright's own headless shell (see the `screenshots` skill).
  The image watches no files (`DOTNET_USE_POLLING_FILE_WATCHER`, `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false`): the inotify limit is the host's, so never rely on reloading appsettings.
  A very long path breaks the native SQLite library on Windows (`e_sqlite3`): run scratch projects from a short path.
- **Images:** Matcad runs on `aspnet:10.0-noble-chiseled` (no shell, no tzdata: local times are UTC; `USER 0` because existing volumes and
  the Docker socket are root's; `ASPNETCORE_HTTP_PORTS=` empty, Matcad listens on `Matcad__Port` itself) and carries no Caddy. `caddy/Dockerfile`
  pins Caddy (`caddy:2.11.9-builder` / `caddy:2.11.9`, change both) and the modules Matcad writes JSON for (`CADDY_FIXED_MODULES`: caddy-l4
  v0.1.3, caddy-maxmind-geolocation v1.0.3 - v1.0.2 is a broken tag). EF Core Design is `Publish="false"` (Roslyn stays out of the image).
  The DNS modules (`CADDY_DNS_MODULES`) are listed twice: `.env` for the local builds (compose files, `scripts/deploy.ps1`) and `env:` of
  `.github/workflows/release.yml` for the published `matcad-caddy` - change both.

## Map

```
src/Matcad
  Program.cs            pipeline, auth (session + sign-in through MatIdentity), health checks, SSE log stream, MapMatcadApi + MapMatPlatform
  Api/                  REST API for matOS / Mattiverse / the Cloud (X-Api-Key); RouteAccessFields reads the tri-state access fields
  Auth/                 session cookie scheme (SessionCookie writes it), account guard (forced password change, first-run wizard)
  Config/               JSON config (ConfigStore: immutable snapshots), RouteEditor (shared route rules), RouteGuards (rules for the access properties), RouteLocations, RouteBalancing, certificates, backup,
                        RouteBindings (the routes that are web.route bindings: bind/move/adopt/refuse, list, unbind; RouteConfig.Binding marks them),
                        Countries (the ISO 3166-1 table of the country rule)
  Data/                 EF Core context, migrations, DatabaseBootstrapper (also upgrades pre-0.6 databases)
  MatPlatform/          the platform contract of the Mat apps: a COPY of MatPlatform 2.4 from MatDesign (tools/matplatform-copy.js) - never edit
  Platform/             MatcadPlatform (the MatApiDefinition: tiles, settings, actions, provides web.route, consumes identity.oidc (optional); de+en via o.T), MatcadIdentityUsers (MatIdentity -> local user),
                        MatcadRouteBindings (IMatBindingHandler of web.route over RouteBindings, pushes to Caddy; a refusal is MatPlatform's MatBindingRefusedException -> 400/409 at /api/bindings, the message in the Connections area)
  Services/             Caddy config generator + admin client, login throttle, forward-auth tokens, log ingest (+ RecentTraffic, RequestLogMaintenance),
                        Docker discovery (DockerService over DockerEngineClient: one GET containers/json on HttpClient, unix:// tcp:// http(s):// npipe://),
                        Caddyfile import (CaddyfileAdapter = POST /adapt of the running Caddy; CaddyfileImporter maps, BuildRoute = RouteEditor.Apply),
                        ProxyMonitor / ProxyStatusService (Caddy reachability every 10 s with one small request, `GET {admin}/id/matcad-main/listen`
                        (`CaddyService.ProbeAsync`; the main server has `"@id": "matcad-main"`): 404 = Caddy runs another config (the bootstrap Caddyfile
                        again: restarted, its container recreated) and gets the config pushed again -, certificate checks (every 6 h, "Check now", and
                        once the plan has a certificate without a result and stayed the same for 30 s (`SettleTime`, `NewCertificatesDue`); a problem
                        after the first or such a check is looked at again after 2, 10 and 30 min; the result per certificate of the plan is `CheckOf`
                        (a wildcard by `*.domain`), and a row without one says "Not checked yet" on the certificates page and in the dashboard's
                        figure - both count the same rows, `Certificates.IndexModel.RowsOf`), upstream errors for the platform tiles),
                        RequestLogQueries (dashboard + statistics: pages never hold the DbContext), AuditLog (who changed what),
                        TlsLog (Caddy's TLS log lines read, a reason in plain words) + TlsLogIngestService (tails tls.log) + CertificateFailures (the last failure
                        per name, certificate-failures.json; see "Certificate reasons"), DnsCredentialTester (DnsTestResult with its reason),
                        UpstreamHealthService (health checks of the routes for the routes list),
                        GeoIpDatabase (the country database: file, checks, ICountryLookup) + GeoIpUpdateService (its monthly download)
  Pages/                Razor Pages; Shared/ has the layouts (_Layout app, _PlainLayout sign-in/setup, _PortalLayout login portal) and _Toolbar;
                        Settings/Connections = <mat-connections /> (the Connections area of MatPlatform); Settings/Index = the tabs (_Settings<Tab> partials),
                        Settings/Users = the list of the users, Settings/User = one user
  Controls/             Ui (icons, logo), tag helpers (<icon>, <mat-field>, <mat-form-buttons>), ToolbarModel, PagerModel (+ the `_Pager` partial), ErrorSummaryItem (+ `_ErrorSummary`), BrandAccent, ShellUi (the frame's state from memory), RouteUi,
                        AuthTypes (the words for the kinds of authentication), FailClosed (why a route answers 503), UsedBy (the routes that use an authentication or a provider) and ManagedByModel (+ the partials `_UsedBy`, `_ManagedBy`), HostText (host names that break only after a dot, addresses after a dot or a slash), CertificateText (the stored reason of a certificate as one sentence), RouteCertificates (which certificate serves a route, and whether it failed)
  wwwroot/              matui/ (the toolkit, a copy), css/matcad.css, js/*.js, sw.js, offline.html, manifest.webmanifest, img/
tests/Matcad.Tests
```

## Conventions

**Code:** Microsoft C# guidelines, file-scoped namespaces, short comments that explain *why*. Pages work on a copy of the stored
object and save only after validation (a rejected form must not change stored state).

**Security:** fail closed (a route that names a missing authentication, one of a type this version does not know (the API, the
authentication page and a restore refuse it; `type: BasicAuth or Matcad`) or a basic auth without users answers 503, never open;
a Docker container with an unknown `matcad.auth` label is not published; saving a Basic Auth without users that active routes use warns that
they answer 503, and a new user without a password, which is left out, is named in the warning). Sign-in is throttled per client, per account and client,
and per account (`LoginAttemptTracker`, 429 when held back): the client counter first (a client over its limit books no account keys),
keys are SHA-256 of the login cut to 256 characters, an IPv6 client counts by its /64 (`ClientOf`), the store is bounded (100 000 keys, expired
ones pruned at most once a minute, then a tenth: never a counter over its limit inside its window, client and account-on-client keys before
account keys, lowest count, oldest; room for an attempt's new keys is made before any goes in, and with nothing left to drop the attempt is
refused, no new sort until the next prune). A successful sign-in sets a known-device cookie (`KnownDevices`, DataProtection, 90 days; `matcad_device` on `/`,
`matcad_device_portal<id>` on `/auth/`): such a browser is not held back by a tripped account counter (warning + audit entry), so nobody
locks the owner out. The forward-auth cookie carries a fingerprint of the password hash, so a new password ends old sessions; the portal
signs out (`OnPostSignOut`: the cookie is deleted host-only and with the Domain it was issued with), and while any Matcad authentication exists
every reverse_proxy Matcad generates (host, port, Docker, location, passthrough plain-HTTP and catch-all routes, whatever their own login: the
cookie is issued for the base domain) removes `matcad_auth_<id>` from the Cookie header (`headers.request.replace`, `AuthCookieStrip`,
`StripsAuthCookie`); a proxy to Matcad itself keeps it (the system route, an upstream at `Matcad:SelfUpstream`, `/auth/*`, the `/auth/verify` call).
**Caddy's admin API never becomes an upstream:** `CaddyAdminAddress` - every upstream (own, extra, locations, passthrough TLS and HTTP,
a binding's `internalUrl`) on 2019 (or the `admin.listen` port of the extra JSON) is refused with the field named (`Upstream: port 2019 is
Caddy's admin API.`), a stored one answers 503 (a passthrough route is left out). Not the admin URL's port: that is Matcad's view through
a published port. Only an administrator creates or edits a manual route of `MatcadHost` (it would win over the system route; the API key is
admin-equivalent). The setup wizard's account step needs the current password for a new one unless the change is forced. The admin URL is
the settings value (non-empty), else `Matcad:Caddy:AdminUrl`, else http://caddy:2019 (`CaddyAdminUrl` defaults to `""`, the Settings page
stores `""` for a blank field). A restore checks the lists (no null entry, no twin id, known types, providers through `ProviderRules`) and
keeps this installation's `CaddyAdminUrl` (`BackupRestore.CheckConfig`, `KeepLocal`). `SecretRedaction.Redact` shows nothing rather than throw.

**Config files that cannot be read** (`ConfigStore`): broken JSON or a null entry in a list is copied to `<name>.corrupt-<yyyyMMddHHmmss>`
(UTC) and marked (`Failures`, `FailureOf`, `FailureSummary`); every write to it throws `ConfigFileFailedException` (`ConfigFailureMiddleware`:
409 `{error}` under `/api` - not 503, which means "no API key" to the clients -, a form goes back to its page with the message; an unbind of
`web.route` refuses too instead of answering 404), `CaddyService.ApplyAsync` and the re-push of `ProxyMonitor` push nothing while a file of the
Caddy config failed (`ConfigFailureSummary`: a failed sequences.json only refuses new ids, the routes still reach Caddy),
health is `degraded` (`config`), admins see an alert in the layout, the account guard does not send admins to the wizard, Program.cs does
not save its start-up adjustments over a failed settings.json. A restore (`ImportConfig`) replaces the files and clears the marks. Writes go
to `<name>.tmp` with `WriteThrough` + `Flush(true)` before the move. Settings are changed on a `MatcadSettings.Clone()` and saved - never the
instance the store hands out (it is read by other requests meanwhile).

**Platform contract and MatIdentity:** `/api`, `/api/health`, `/api/state`, `/api/configure`, `/api/actions`, `/api/bindings`, `/api/connections`,
`/api/widgets` and `/api/quotas` (both 404: Matcad has no list widget and sets no quotas) come from `MatPlatform/` (key
`MAT_API_KEY`, falling back to `Matcad__ApiKey`); `/api/v1` stays the engine API. Every MatIdentity sign-in writes the person's role, permissions
and quotas to `<data>/matplatform/people.json` (`MatAccess`); deleting the user forgets them (`AuthService.DeleteUser` -> `ForgetAsync`). With `MATIDENTITY_AUTHORITY` the sign-in page goes straight
to MatIdentity; `/Login?local=1` is always the local way in, and when MatIdentity cannot be reached (Matcad is often the proxy in front of it)
the page falls back to the local form after at most 10 s (`BackchannelTimeout`). A person is matched by `sub` (`User.ExternalSubject`, unique);
an account whose user name or e-mail is the person's address is linked only after its own password (`?link=1`, pending-link cookie). A user
created by MatIdentity has no password (`PasswordHash` empty: no local sign-in, allowed in a backup with its `ExternalSubject`). The session
keeps the ID token (`UserSession.IdToken`) so the sign-out ends at MatIdentity too.

**`web.route` (Matcad provides it):** a binding is a route (`RouteBindings`, called by `MatcadRouteBindings`), either a **host route**: `params.host` (a name of a
domain: no IP, wildcard, scheme, path or port), or a **port route** (a Mattiverse without a domain): `params.port` (digits, 1024-65535, not 2019; 80/443/2019 = "Caddy
itself") = `ListenPort`, empty host, Caddy's server `port_<n>` on `:<n>`, plain HTTP, with the optional `params.publicHost` (the name or IP the browser uses for the
machine: `nas.local`, `192.168.1.20`, `localhost`, IPv6 stored without brackets; `RouteBindings.NormalizePublicHost`, kept in `RouteBinding.PublicHost`; read only
with `port`). Both host and port = 400 `port`; neither = 400 `host` (or the name-only cases below). Upstream = `consumer.internalUrl` (http(s), no path: Caddy dials
host:port only), name = the consumer's, `ManagedBy` = the request's (`manual` is stored as null: nobody manages it), `RouteConfig.Binding` = consumer id + since
(+ publicHost). The value `publicUrl` (`MAT_PUBLIC_URL`) is `RouteBindings.PublicUrlOf(route)`: `https://<host>` (`http://` under `.localhost`), `http://<publicHost>:<port>`
(IPv6 in brackets), or for a port route without `publicHost` no value at all - the key stays out of `MatBindResult`, MatPlatform's `Variables` answers `""`, which a
MatPlatform app reads as not set (never guess `localhost`). Built by `RouteEditor.Apply` from the route it replaces (everything but host/port, upstream and name stays)
and saved by `TryUpsertRoute`, then `CaddyService.ApplyAsync` (a failure is logged, the binding holds). One route per consumer: a new host or port moves it, also host ->
port -> host (authentication, guards and options stay; a route with `Locations` cannot become a port route: 409 `port`, nothing is dropped). A route of the host or
port without a binding is **adopted** only when its `ManagedBy` equals the request's (Mattiverse's routes from `/api/v1` before the bindings; moving onto one deletes
the consumer's old route); made by hand, by another tool or bound to another consumer = 409 (`host` or `port`). Unbind matches `managedBy` (null = any).
`/api/v1` POST and the route page keep `Binding` like `ManagedBy`; the `/api/v1` route answers (`/routes`, `/routes/manual`, `/routes/{id}`, the POST) show only
the consumer as `binding` (null for other routes; ADDED so Mattiverse's cleanup of its own routes by `managedBy` skips bindings) and never take it. A refusal is MatPlatform's
`MatBindingRefusedException` (2.2.0): 400/409 `{"errors": {...}}` for a broker, the message in the Connections area. "Connect an app by hand" sends a name only and is
refused that way, so `matcad.css` leaves that form out (`.mc-connections form:has(...)`) and the page links to a new route instead; a request with neither host, port nor address for a consumer that has its route ("New key") answers its values unchanged (a port route its stored
`publicHost`). The route page only deletes a port route ("managed through the API"), so an administrator sets authentication or guards on it while it is a host route. A port route with a Matcad authentication gets the login pages on its own server (a first route `/auth/*` -> Matcad without a host matcher, like the inline login route of a host; not in redirect mode with a portal address) - without it the portal would hit the forward-auth again, forever. The Connections area is `/Settings/Connections` (admins; `ConnectionsAccess` = role Admin, `DataDirectory` = the data folder). It is English like Matcad's other pages:
`UiLanguage = _ => "en"` in the AddMatPlatform options (since MatPlatform 2.2.0). Never make an "en" culture for it: the image runs with `InvariantGlobalization`, where
`GetCultureInfo("en")` throws, while the in-memory tests have full culture data and would not notice. *Issue new* is not offered for web.route (no secret).

**Route access properties** (all optional, off by default; `RouteConfig`, rules in `Config/RouteGuards.cs`, applied by `RouteEditor.Apply` for the
page and the API alike, built in `CaddyConfigGenerator`): `UpstreamHost` (Host header to the upstream; for an `https://` upstream also
`transport.tls.server_name`), `UpstreamHeaders` (set on the upstream request), `RequireHeader` (guard: no exact header + value = 403) and
`AllowedIps` (guard: direct TCP peer not in the list = 403; IPs or CIDR, IPv4/IPv6). Things to keep true:
- The guard is the **first handler** of `BuildHandlers` (before auth, framing strip and proxy), a `subroute` of `not`-matcher routes with
  `static_response` 403 and no body (one refusal per guard, so header missing OR address wrong refuses). `BuildHandlers` is shared by host
  routes, port-bound routes and Docker routes, so the guard holds wherever the chain is used; the inline login route (`/auth/*`) of a guarded
  host carries the guard too. It also wins over the 503 of a missing authentication.
- **Fail closed:** anything configured but invalid (a restored backup or hand-edited `routes.json` can carry what the editor refuses, an IP list
  that normalises to nothing) answers 503 for the whole route, never serves it open (`BuildGuard` returns null, `RouteGuards.Check`).
- Caddy traps behind the validation: the header matcher treats `*` as a wildcard and replaces `{...}` placeholders in the value, so a required
  value with `*`, `{` or `}` is refused, and it needs 16+ visible ASCII characters (0x21-0x7E: no space, tab, NUL, umlaut - HTTP trims the
  edges of a received value, so a secret with an edge space could never match and would lock every caller out); upstream header values refuse
  braces too (Caddy would swallow them), control characters and a space at either edge. Names are HTTP tokens that start with a letter/digit;
  `Host`, `Content-Length`, `Transfer-Encoding`, `Connection` are refused (Host has its own field). Caddy sets a header under exactly the key it
  is given, so names are written canonical (`RouteGuards.CanonicalName`), otherwise `x-foo` would sit next to the visitor's `X-Foo`.
- The required header is **removed from the request before it goes upstream** (`headers.request.delete`, merged into the same `headers` object as
  the Host and the `set` entries): the website behind, its plugins and its logs must never see the secret. Caddy applies `delete` AFTER `set`, so an
  upstream header with the same name as the required header would vanish again: that clash is refused (`RouteGuards.CheckNameClash`: 400 from
  the editor and the API, 503 for a stored route that has it).
- `remote_ip` is the TCP peer, not `X-Forwarded-For`; behind Docker Desktop / userland proxy / NAT that can be the gateway. A mapped IPv4
  (`::ffff:1.2.3.4`) is stored as IPv4, a range with host bits is stored masked (`10.1.2.3/8` -> `10.0.0.0/8`).
- **Secrets never come out:** REST responses show `upstreamHost` and `allowedIps` as they are, but `upstreamHeaders` as
  `[{name, valueSet}]` and `requireHeader` as `{name, valueSet}` (also in `GET /routes`, `/routes/manual`, `/routes/{id}` and the POST answer);
  the editor sends no value back (password inputs, "Saved. Leave empty to keep it."; a blank value keeps the saved one by header name, an empty
  required-header name removes the guard); error messages name field and reason, never a value; `SecretRedaction` replaces them in the config
  shown on Settings -> Caddy; the access-log encoder (`filter`, `delete` on `request>headers`, `request>tls`, `resp_headers`) keeps every header
  out of Caddy's `access.log`, and the default logger (stderr) excludes the access lines (see "Request log and live log"; Matcad's own ingest
  stores only host/path without query/method/status/ip/duration/country). A backup file does contain them (like provider
  credentials and password hashes): treat it as a secret.
- **REST semantics of the four fields** (`Api/RouteAccessFields.cs`): missing = keep what the route being replaced has (so matOS, which does not
  know them, cannot wipe a guard), `null` = remove, a value = replace. The old fields keep "the call describes the whole route". A header entry
  without `value` (the shape of the responses) keeps the stored value of that name. A route cannot keep upstream properties while it becomes a
  redirect (400, send `null`). Invalid input: 400 with field and reason, nothing saved.
- Downgrading Matcad loses the fields silently (unknown JSON is ignored) and the route would be open; that is why clients must check `capabilities`.
- Not modelled: a Caddyfile block with `header_up` on its reverse_proxy or with a guard (`not header`) becomes no route (see "The Caddyfile import fails closed").
  The header compare in Caddy is not constant-time (a 16+ character secret over a network makes that theoretical).
- Real-Caddy check (what the unit tests cannot show): `caddy:2` container started with `{"admin":{"listen":"0.0.0.0:2019"}}`, Matcad run against it
  (`CaddyAdminUrl` in `settings.json`), echo servers merged in through `RawCaddyJson` (`static_response` bodies with `{http.request.host}`,
  `{http.request.header.X-Up}`), routes created through the REST API, then curl.

**Route options** (`BlockedIps`, `BlockExploits`, `NoLog`, `Hsts`, `Compress`, `RedirectKeepPath`, `RedirectKeepMethod` = 307/308 with `RedirectPermanent`, `ResponseHeaders`, `Locations`, `ExtraUpstreams` / `LoadBalancing` / `Health*`): set on the route page only (`RouteExtras` in
`RouteForm`; null = keep what the route has), so `POST /api/v1/routes` keeps them and the API answers keep their shape - except `ResponseHeaders`,
which the API also takes and shows (`responseHeaders: [{name, value}]`, empty value = remove; missing = keep, null = clear;
`RouteAccessFields.ResolveResponseHeaders`, then the same `RouteGuards` checks; added for MatOS, capability `responseHeaders`). Blocked IPs are part of
the guard (403, unreadable list = 503). The exploit filter is a `path_regexp` plus a CEL `expression` on `{http.request.uri.query}` (checked
against a real caddy:2). A redirect target never contains `{`/`}` (Caddy fills placeholders into `Location`; `{env.*}` would leak).
`ResponseHeaders` (set or remove, `RouteGuards.CheckResponseHeaders`) are one `headers` handler with `deferred: true` after HSTS, so they win over
(or remove) what the upstream sends: names are tokens without `*` (Caddy's delete reads it as a wildcard), canonical; values visible ASCII and
space only (no CR/LF: header injection), no edge space, no `{`/`}` (placeholders); the framing headers (`Content-Length`, `Content-Encoding`, ...)
are refused, and so are `Strict-Transport-Security` with HSTS on and setting `X-Frame-Options` with embedding allowed. A stored invalid list = 503.
**Open connections survive a change:** every proxy to an upstream has `stream_close_delay` 24h (`CaddyConfigGenerator.StreamCloseDelay`). Caddy's default cuts off
all WebSockets and other switched connections of every site whenever Matcad loads the config, also for a change of another route. The price: a connection
that is open when its route is closed or an address is blocked goes on for up to 24 hours (restart Caddy to end it at once).
`Locations` (`Config/RouteLocations.cs`): the last handler of the chain becomes a `subroute`, most specific path first (more segments, then
longer), each matching `[path, path/*]` (Caddy compares paths case-insensitively, so duplicates are judged that way), then the route's own
target without matcher. A location has one upstream (optional `rewrite` `strip_path_prefix`) or a redirect with its code; its proxy gets the
`delete` of the required header but NOT the route's `UpstreamHost` / `UpstreamHeaders` (those were set up for the route's upstream, a secret
must not reach another service). Paths: plain segments only - no `*` (wildcard), `%` (escape rules), `{ }`, `?`, `.`/`..`, and not `/auth`.
`ExtraUpstreams` / `LoadBalancing` / `HealthPath` / `HealthIntervalSeconds` / `HealthStatus` (`Config/RouteBalancing.cs`): `AllUpstreams` is
`Upstream` + the extra ones (the API only knows `upstream`, the first, and keeps the rest), all http or all https (one transport), a
`load_balancing.selection_policy` from two upstreams on, `health_checks.active` (`uri`, interval, timeout min(5, interval), `expect_status`:
a code or a class, 2 = 2xx). Caddy's admin API does not say which upstream it considers healthy, so `UpstreamHealthService` asks the same
path itself (named HTTP clients, no redirects followed; the insecure one only when the route skips TLS verification) and the routes list
shows "n/m healthy" - from Matcad's container, which is the right view when it shares the network with Caddy.
`NoLog` (route page: "Log the requests of this route" in the Logging section, for a passthrough route too, where it is about the plain-HTTP
side; `ApplyPassthrough` keeps it when the caller does not carry it) is `{"handler": "vars", "log_skip": true}` put in FRONT of the handlers, outside `BuildHandlers` (the guard stays
that chain's first handler): in `BuildRoute`, the `/auth/*` route of the host, the port server and `PassthroughHttpHandlers` - refusals of its
guard are not logged either. HTTPS of a passthrough route is never logged (Caddy does not see it).

**Request log and live log** (`MatcadSettings.RequestLogEnabled` = store the requests, `LiveLogEnabled` = the live stream; both default true,
missing keys = true; Settings -> Logs only, `/api/v1/settings` keeps its shape). `CaddyConfigGenerator`: `logging.logs.default` ALWAYS
excludes `admin.api` and `http.log.access.matcad` (else Caddy's stderr repeats every access line unfiltered, secrets included, and the admin poll
of every 10 s); only when one log is on: the `access` logger (`roll_keep` 1, the header-dropping filter encoder, keys sorted) and
`logs.default_logger_name` on `matcad` AND every `port_<n>` server; with both off no server names a logger. The system route has a non-terminal
`{host, path: /logs/stream}` log_skip route in front (the live stream lasts for hours). `LogIngestService` reads the settings every round: both
off = skip to the end of the file, poll every 10 s; history off = no insert; live off = `LogBroadcaster.Disable()` (ring cleared, streams
completed). 1 MB chunks cut at the last line break, one prepared INSERT per chunk in one transaction; path cut at `?` and to 512, host lower case
(255), method 16, IP 45; country from an optional `ICountryLookup` (DI fills it when something registers one). Caddy's own `access.log` keeps
`request.uri` with its query (only headers and TLS details are filtered out); the cut happens at the ingest. `RecentTraffic` (memory, bounded)
keeps the 502/504 hosts whenever Caddy logs, so `ProxyStatusService.CountUpstreamErrorHostsAsync` (memory + stored
rows; `UpstreamErrorHostsAsync` names them) works with the history off and is null ("Request log off" on the platform tile, "Unknown" on the dashboard) when both are off. Retention runs with the history off
too: batches of 20 000 (`RequestLogMaintenance`), then `wal_checkpoint(TRUNCATE)`, `incremental_vacuum` when the file has incremental auto-vacuum and the free pages are over a tenth,
`optimize`. `/logs/stream`: 204 when the live log is off (EventSource gives up), `event: off` and the end when it is switched off, and on every
keep-alive (15 s; `Matcad:LiveLogCheckSeconds` for the tests) the session is asked again (`AuthService.GetUserBySession`, cached): signed out,
password changed or user deleted ends the stream with `event: signedout` (the page reloads to the sign-in). `RequestLogQueries`: unix-ms timestamps, integer-division buckets (UTC; `TrafficBucket.At`
is the instant), one `GroupBy(_ => 1)` pass for the totals, the average without status 101, the logged hosts (the host filter of the
statistics) by a recursive CTE that jumps along `IxRequestLogHostTimestamp`; the dashboard asks only `Last24HoursAsync` (and `TopServerErrorHostAsync` while it has server errors). The routes list has
a column "Last request" (`LastAccessAsync`: the stored last request of each logged host merged with `RecentTraffic.LastAccess`, a
wildcard route from its one-label names without a route of their own, a port the visitor sent ignored; port bindings get none).

**Region block** (a country rule: `RouteConfig.Region`, the default `MatcadSettings.DefaultRegion`, both `RegionPolicy {Mode off|allow|block,
Countries, AllowPrivate = true}`; `LogCountries` = the countries in the log; rules in `RouteGuards.NormalizeRegion` / `EffectiveRegion`; route page
and Settings -> Region only, like `BlockedIps`). Things to keep true:
- The rule of a route is its own (`null` or "default" = the default, "off" = none whatever the default says), else `DefaultRegion`. Never for a
  passthrough route, its plain HTTP or the catch-all (Caddy does not see them; the UI says so) and not the default for the system route (the
  Matcad UI: a default cannot lock the administrator out; a manual route for the Matcad host can carry a rule). Docker and port routes inherit.
- Codes: two ASCII letters checked BEFORE upper-casing (under InvariantGlobalization `ı` upper-cases to `I`), known in `Config/Countries.cs`
  (a static table, 249 codes + XK - never `RegionInfo`, see the "en" trap above), deduplicated, sorted, upper case (the module compares exactly).
  allow/block without a code is an error.
- Caddy JSON: the LAST refusal of the guard subroute (after the IP and header refusals; the lookup costs most):
  `{"match":[{"not":[{"client_ip":{"ranges":[PrivateRanges]}},{"maxmind_geolocation":{"db_path":...,"allow_countries"|"deny_countries":[...]}}]}]}`
  -> 403; `AllowPrivate` false leaves the `client_ip` set out. The module (porech/caddy-maxmind-geolocation, in `caddy/Dockerfile`) matches an
  ALLOWED request in both modes and does not match on its own errors, so those refuse. Never `private_ranges` in JSON (Caddy expands it only in a
  Caddyfile). It reads `client_ip`, which is the TCP peer while Matcad sets no trusted proxies; the private ranges use `client_ip` too, so the two
  move together. An address without a country (private, or unknown to the database) is "UNK": allow refuses it (a private one passes with
  `AllowPrivate`), block lets it through.
- Fail closed: an invalid rule or default -> 503 GuardInvalid for the routes that have it; a rule without a usable database (or while Caddy
  refused the matcher) -> the other guards, then 503 `RegionUnavailable` - in host routes, `/auth/*` and port servers (`GuardOf` in the
  generator). `RouteGuards.Check` includes the route's rule.
- Every writer keeps it: `RouteExtras.Region` (null = keep), `OptionsOf`, `Apply`; `ApplyPassthrough` drops it. The REST API neither takes nor
  shows it (answers keep their shape). A backup with an invalid `DefaultRegion` is refused (`BackupRestore.CheckSettings`), never sanitised to
  "off" (that would open every inheriting route).
- The database (`GeoIpDatabase`): `<Matcad:CaddyLogDir>/geoip/country-YYYY-MM.mmdb` - the caddy-logs volume, the same path in both containers, so
  no compose change. Usable = 1-100 MB, the MMDB marker in the last 128 KiB, metadata MaxMind.Db reads, a type with "Country" or "City".
  `CaddyPath` = the newest usable file (the folder is looked at every 2 s, `Refresh` at once), null while Caddy refused. Caddy maps the file: never
  write one in place - download to a temp file in the folder, check, `File.Move` to the month's name; the new path changes the config, so Caddy
  loads it (an identical /load would be a no-op); older months are deleted only after a successful push.
- `CaddyService.PushAsync` clears the refusal and pushes; a refusal whose body names `maxmind_geolocation` (a matcad-caddy image without the
  module, a file Caddy cannot open) is marked and the config pushed again without the matchers: those routes answer 503, every other change
  deploys, and the next push tries again (a fixed setup recovers by itself).
- `GeoIpUpdateService`: only while something needs the database (`LogCountries`, a default, a route rule); at the start, every 6 h, after any
  change of the config while it is needed and there is no file (`ConfigStore.Changed` -> `RequestCheck`: a page, the API, a binding, a restored
  backup - the restore also says so in a `FlashWarn`, a backup carries no database) and "Update now". DB-IP Country Lite (CC BY 4.0: the link "IP geolocation by DB-IP" wherever it is used)
  `https://download.db-ip.com/free/dbip-country-lite-{yyyy-MM}.mmdb.gz`, this UTC month, on 404 the previous one; `Matcad:GeoIpUrl` replaces the
  address, empty = downloads off (air-gapped: place country-YYYY-MM.mmdb yourself; the next check pushes it). More than 100 MB is refused (also unpacked).
  One download has 5 minutes, its body included (`DownloadTimeout`; `HttpClient.Timeout` ends at the headers, a silently stalled body would hold
  every later check and "Update now" until the restart).
- Lookups (`ICountryLookup` = `GeoIpDatabase.CountryOf`, MaxMind.Db with `FileAccessMode.Memory`, the reader swapped when the file changes): null
  unless `LogCountries` or a rule needs it, a mapped IPv6 address as IPv4, any error null. `/api/health` has a `geoip` check: degraded while a rule of
  an enabled route has no usable database or Caddy refused it.
- `RouteGuards.DecideRegion` is the decision of the matcher `BuildGuard` writes, for "Check an address" (`/Settings?tab=region&ip=`): change both together, `RegionDecisionTests` compares
  them. `GeoIpDatabase.Look` works without a rule and tells "no country" from "lookup failed" (Caddy refuses the latter in both modes). While a country rule exists (`RuleExists`) "Countries in the
  log" is shown on and disabled, without a name, so the stored choice survives a save. `/Settings?tab=region&country=XX` changes only the form, never the store.
- Tests build a small MMDB themselves (`TestMmdb` in `GeoIpTests.cs`). Checked against a real Caddy (the image of `caddy/Dockerfile`) with the real
  DB-IP download: behind Docker Desktop the peer is the gateway, so the check put `trusted_proxies` (0.0.0.0/0) into the extra JSON and sent
  `X-Forwarded-For` (81.169.145.1 = DE, 8.8.8.8 = US): allow DE 200/403, block US the inverse, AllowPrivate off refuses the private gateway; a plain
  `caddy:2` without the module took the config again without the matchers (those routes 503) and recovered on the module image.

**HTTP -> HTTPS:** the main server listens on :80 and :443; Caddy inserts its automatic redirects after the last route with a host matcher,
which never got a request because the host routes match both schemes. So `Build` puts a first route `{host: [all hosts], protocol: "http"}`
-> 308 `https://{http.request.host}{http.request.uri}`. ACME HTTP-01 is answered by the server before any route; unknown hosts are not in the
list and reach the unknown-host answer; port bindings have their own servers and stay plain HTTP. Tests that look for a site route skip it
(`match[0].protocol`).

**TLS passthrough** (`RouteConfig.PassthroughUpstream` set = a passthrough route; API `"target": "passthrough"` + `passthroughUpstream`, the page's
third target; added for MatOS Services, capabilities `passthrough`, `passthroughCatchAll`): `Host` is `*.zone` (stored with `Wildcard = false`:
no DNS-01 certificate) and stands for every name BELOW the zone at any depth (a Caddy wildcard covers one label, so names are matched by
`CaddyConfigGenerator.PassthroughPattern`, an RE2 regexp). Only when such a route exists, the main server gets `listener_wrappers`
`[layer4, tls]` (caddy-l4, compiled into `caddy/Dockerfile` as `CADDY_FIXED_MODULES`, independent of the DNS list): a layer4 route per zone
(innermost first) matches `tls.sni_regexp` and `proxy`s the raw connection to `PassthroughUpstream` (host:port); host routes of names below the
zone are excluded with `not: [{tls: {sni: [...]}}]` (they keep their name). Everything unmatched continues to Caddy's TLS/HTTP unchanged; without
a passthrough route the config is byte-for-byte what it was. Plain HTTP for the zone: a route after the host routes, `{protocol: http,
vars_regexp: {"{http.request.host}": pattern}}` -> `Upstream` (optional), with `Alt-Svc` deleted (Caddy would announce its HTTP/3, which has no
certificate for those names). No host matcher anywhere = Caddy never tries a certificate and never redirects for them (checked against a real
Caddy: its "automatic TLS certificate management" lists only the normal hosts). `CertificatePlanner` gives them `CertKind.Passthrough` and leaves
them out of the plan. A passthrough route has no authentication, guards, upstream headers or response headers (refused: Caddy does not see its
requests) and no options except `NoLog` (the rest dropped, `RouteEditor.ApplyPassthrough`; `NoLog` still applies to the plain-HTTP side). **Catch-all** (`PassthroughCatchAll`, API `catchAll`, missing = keep, at
most one route: 409): a last layer4 route matches `sni_regexp ^.+$` minus `not sni` [every host route Matcad has: exact names, its wildcards
(the sni matcher reads `*.x` like the host matcher), system and Docker routes] -> people's own domains (CNAME to the zone) are passed on; a
ClientHello without SNI goes to Caddy as before. On :80 `BuildCatchAllHttpRoute` (`{protocol: http}` only) is appended by `CaddyService`
after the merge of the extra JSON and before the unknown-host route. Hosts only the extra JSON serves are unknown to the 443 exclusion.
Real check: `docker build caddy/`, run it with the admin API published, Matcad locally against it (`CaddyAdminUrl` in settings.json), upstreams
`alpine/openssl s_server -www` (own self-signed cert) and `busybox httpd`, then `openssl s_client -servername` / `curl --resolve`.

**Unknown hosts** (`MatcadSettings.UnknownHost`: `""` Caddy's default, `notfound`, `redirect` + `UnknownHostRedirect`, `drop`; Settings ->
General only, `/api/v1/settings` keeps its shape): a route without matcher that `CaddyService.BuildNode` appends AFTER the merge of the extra
JSON (its routes would be hidden otherwise). Only plain HTTP and names with a certificate get there; for others the TLS handshake fails. An
invalid stored redirect target falls back to the 404 page; a restored backup is sanitised (`BackupRestore.SanitizeSettings`).

**Pushes and what Caddy refuses:** after a change of `RawCaddyJson` call `CaddyService.ApplyExtraJsonAsync(previous)`, not `ApplyAsync`: text that Caddy refuses would block every later
push. It puts the old text back only when Caddy takes the config with it. Extra JSON must be an object. `ApplyAsync(force: true)` sends `Cache-Control: must-revalidate` (without it Caddy
ignores an unchanged config); only `RetryCertificatesAsync` ("Try again" on the certificates page) uses it, at most once a minute, because every try is an order at the authority, and not for a
rate limit; `ProxyMonitor.CheckAfterRetry` looks 15 s later. `BuildDefaultTlsPolicy` (the ACME e-mail address for the certificates of single hosts) has no subjects and must stay the LAST
policy: Caddy ignores policies behind it and refuses a second one, so `BuildNode` appends it after the merge of the extra JSON; without an address the config does not change. In front of it goes a policy with the
internal CA for the routes whose host is an IP address (Caddy orders public ones at the authority as soon as there is any policy). `AcmeAddress.Usable` leaves out every address an authority refuses (no public domain, example.org, ...):
an account that cannot be registered means no certificate at all. Caddy remembers an address it has used until it restarts.
`CaddyApplyResult.Plain` / `CaddyPush.Reason` = Caddy's answer without its wrapping. The last step of the setup reads `LastApply`; the setup is complete whatever it says.

**Certificate reasons** (why Caddy could not get a certificate; capability `certificateReasons`): `CaddyConfigGenerator` ALWAYS adds the log `tls`
(whatever the request log switches say): JSON to `<Matcad:CaddyLogDir>/tls.log` (`TlsLogIngestService.PathOf`, the shared caddy-logs volume, `roll_size_mb` 5,
`roll_keep` 1), level INFO, `include` `TlsLog.Loggers` = `tls.obtain`, `tls.renew`, `tls.issuance.acme`, `tls.issuance.acme.acme_client`, `http.acme_client` (Caddy 2.11.9 names acmez's client so: seen in a real Caddy; Caddy matches
by prefix; no `exclude`, the default stderr log keeps these lines). `TlsLogIngestService` tails it every 3 s like the access log (whole lines, offset in
`<data>/tlsingest.offset`, a smaller file starts over). `TlsLog.Parse` knows only these lines (checked against certmagic and acmez sources): `tls.obtain`/`tls.renew`
"could not get certificate from issuer" (`identifier`, `error`), "will retry" and "final attempt; giving up" (`error` only: the name from its leading
`[name]`), "certificate obtained successfully" / "certificate renewed successfully" (`identifier`: clears the name), acme_client "challenge failed"
(`identifier`, `challenge_type`, `problem.detail|title|type`) and "trying to solve challenge" (remembers the challenge type of the name, memory only); a wildcard is
`*.domain` in all of them. Anything else, or a line of another shape, is skipped (null, never an exception). `TlsLog.Plain`: "DNS challenge: " (dns-01),
"HTTP challenge: " (http-01, tls-alpn-01), else guessed from the text (`_acme-challenge`, `propagat`, `/.well-known/acme-challenge`, an ACME problem of a
challenge: a wildcard DNS, else HTTP), else "ACME: "; Caddy's text kept without the leading `[name]`, `Obtain:`, the challenge wrappers and the
`(order=...)`/`(ca=...)` URLs, cut to 300; the secret credential values of every provider and anything after key=/password:/token: or Bearer are
`(hidden)` BEFORE the cut. `CertificateFailures` (singleton): per name the newest failure (an older line read late changes nothing), a newer success clears
it, at most 500 names, `<data>/certificate-failures.json` (tmp + move; unreadable = start empty). `/certificates` `problems` = the failures of the names of
the current plan only (`PlannedNames`: the wildcard subjects, then the hosts). `ProxyStatus.CertificateProblems` (`ProxyStatusService.ProblemsOf`): a planned
certificate with a check error (reason: the log's, else the check's word) or with a failure and no check result yet; one the check found fine is not a problem
(a renewal Caddy keeps trying: the page says "The renewal failed."). The platform state `certificateErrors` = the check's count as before +
the unchecked known failures (`CertificateErrorsWithKnownFailures`), a value also before the first check when a failure is known; its text
`<certificate>: <reason> (and n more)` (`MatcadPlatform.CertificateErrors`). The certificates page shows the reason on the row (`Row.Failure`) as
one sentence (`CertificateText.Short`: names no authority, it can be another than Let's Encrypt) with Caddy's own text folded under it
(`data-mc-reason`); the API and the platform keep the stored text. A row without a check result but with a failure is an error. `Row.Tone` is what the
badge of the menu, the pill of the routes list and the page itself go by. The file `tls.log` can carry Caddy's raw error texts: it stays on the
caddy-logs volume like the access log.

**Settings pages:** `/Settings?tab=` general | caddy | logs | region | docker | backup; the tabs are links (`nav.mat-tabs`, `aria-current`;
`js/settings.js` scrolls the current one into view on a phone), only the
tab shown is drawn (`Pages/Settings/_Settings<Tab>.cshtml`) and loaded (the generated config only on caddy; the live one there too, but asked
from Caddy only while `ProxyMonitor` does not find it unreachable; the count of the stored requests and the database size only on logs). Old links: `tab=system` is backup, `tab=users` redirects to the
list `/Settings/Users` (edit: `/Settings/User`), `tab=certificates` to `/Certificates`. One save routine (`SaveAsync`) takes every settings field a
form SENDS (the default handler, `Caddy`, `Raw`, `Logs`); a field not sent keeps the stored value (a hidden `data-show-if` field is disabled and not
sent). A refused form returns `Page()` with the errors at the fields and the summary (`_SettingsErrors`), saves nothing and keeps what was typed;
the binder's own ModelState notes are dropped first (a non-nullable string counts as required for it, so `""` would read as an error; only a number
that is no number stays). Repush, ClearRequestLog, GeoIpUpdate, LoadExample and RerunSetup are forms of their own; a refused restore still
redirects with the reason at the top (a chosen file cannot be kept). Texts are short: at most one sentence per section and one hint per field.
On region the rule comes first; the GeoIP database is "Not needed yet" (grey) while neither a rule nor `LogCountries` needs it, "Missing" is red while a rule in effect does.
The example data is offered and loaded only while `ExampleData.IsEmpty` (it writes over the settings). The Caddyfile import (`/Settings/Import`) shows the
preview first: every block is a row (new, skipped, refused, kept as extra JSON or not imported, with the reason from `CaddyfileImporter.Plan.Kept`);
after it a warning instead of the toast when something was left out or Caddy did not take the config. The setup wizard (`Pages/Setup.cshtml`) is the toolkit's `mat-wizard`, one page per step; it does not ask for
the DNS propagation times: netcup gets 120 / -1 while nothing is stored (0/0), every other provider keeps Caddy's defaults. The Caddy admin address is checked by
`CaddyAdminAddress.Normalize` (`host:port` becomes `http://host:port`) and refused at its field; after the save the message tells a Caddy that cannot be
reached from one that refuses the configuration (`CaddyPush.Failure`, the answer of this very `ApplyAsync` call; `LastApply` can belong to another push).

**The Caddyfile import fails closed** (`CaddyfileImporter`): a block becomes routes only when every part of its adapted JSON is understood and carried over;
never skip an unknown handler, property or condition. `CheckHandlers` goes through the whole block (its property lists are the parts a route has), `Walk` then
follows a request for each host as Caddy does (order, `group`, first answer wins), so the login of the site reaches the routes of its handle blocks. Any other
block stays whole as extra JSON. What Caddy stores at the server (client certificates and other TLS settings, listen addresses other than :80/:443, error pages,
unknown server properties) is not in that JSON: such a block is not imported at all, nor is one from an `http://` server or behind `trusted_proxies` kept.
`Settle`: generated routes stand before the extra JSON, so no route is imported that covers (host or wildcard) a block that became no route, a refused or
switched-off route or a block of the stored extra JSON, and no block is kept that an enabled route of Matcad covers. A block without a host that stands before others
in its server takes all their requests, so no route is imported from behind it. So does a wildcard for a later exact host (Caddy moves a block with a wildcard, `*.example.com, status.lab.example.com`,
as a whole and asks it before `pub.example.com, *.pub.example.com`; Matcad asks exact hosts first): that host becomes no route (`Block.LeaveOutAnswered`), and no block is kept behind such a wildcard that is not kept itself. `a.example.com, :443 { ... }` is a block without a host too, its name only in `tls.certificates.automate`:
not imported. On an `http://` server a redirect of a host to itself with https:// (`ToHttps`, with or without `{uri}`) is Matcad's own and is left out per host, the other hosts of
the block stay (`http://example.com, http://www.example.com { redir https://example.com{uri} }`). A block on ports of its own (`:8443`)
stops no route: that answers on :80 and :443 only. A host the block names without a target is a row and no other route may answer for it; what a wildcard
block refuses for the rest of its names (`handle { abort }`, `respond 404`) becomes no route (they get the unknown-host answer), but a named host that is
refused keeps the block whole. The kept blocks get one redirect `protocol: http` -> https in front (`HttpsRedirect`: Matcad's own knows only its routes, and
a kept login would ask for the password over plain HTTP), and a kept wildcard says that it loses its DNS challenge. A name (new route or kept) that had the DNS challenge, its own or that of its wildcard, and gets no wildcard route
with a provider says that it has to be reachable from the internet (`NoDns`, `ImportRoute.LosesDns`).
A DNS provider is its type and its credentials: one per different set, each wildcard gets that of the first TLS policy for it (`acme_dns` is one for every host), a stored one with the same credentials
is reused; one with a setting that is no text (route53) is refused, because Matcad writes texts. New tests take the JSON of a real Caddy
(`tests/Matcad.Tests/CaddyfileImport.json`, made with `POST /adapt`).

**Migrations at startup:** `MigrationLock.ReleaseStaleAsync` deletes a row left in `__EFMigrationsLock` by a process stopped while it migrated
(EF Core 10 would wait for it forever); `DatabaseBootstrapper` calls it before `MigrateAsync` and logs a warning. Matcad is the only process on its
database, so a row found then is always stale.

**Audit log, what changed:** entries name fields, never values (exceptions: the former host, name or user name, and the role). `Config/ObjectChanges` holds the words: a
new property of `RouteConfig` needs a word there (`ObjectChangesTests` fails otherwise). `ConfigStore.Upsert` compares with the state written in the file, so a caller may
change the object in place; an unchanged save writes no entry; switching a route on or off is the action enabled/disabled. `AuditSubjects` finds the object by the name
before ": ", so a subject is always "name" or "name: Field, Field".

**Audit log:** `ConfigStore.Changed`, `AuthService`, `LoginAttemptTracker` (an account counter that trips) and the Logs tab's "Delete the stored
requests" feed `AuditLog` (table `AuditEntry`): actor, kind, action, name - never a value. A change of the settings names what changed
("settings: Base domain, Extra JSON", `SettingsChanges`: compared with a copy of what was written last; a new setting gets its word there); a save that
changes nothing is no entry and raises no `Changed`.

**Database:** SQLite for logic, JSON for config. Tables PascalCase and singular, key `Id` (64 bit), audit columns, index and
constraint names PascalCase without underscores. Schema changes are migrations:
`dotnet ef migrations add <Name> --project src/Matcad --output-dir Data/Migrations` (tool in `dotnet-tools.json`).
`RequestLog` is a high-volume log table WITHOUT audit columns (`Timestamp` is the time, UTC unix ms as INTEGER; rows are never edited); indexes
`IxRequestLogTimestampStatus` and `IxRequestLogHostTimestamp`. A migration that changes a column type is written by hand (`LeanRequestLog`:
new table, `INSERT ... SELECT` with the conversion, drop, rename, indexes): EF's SQLite rebuild would copy TEXT dates into an INTEGER column
unchanged. `DatabaseBootstrapper.CopyLegacyDataAsync` (pre-0.6, runs after all migrations) converts the same way. Every connection gets
`synchronous=NORMAL` and `journal_size_limit` 64 MB (`Data/SqlitePragmas`, an interceptor); the bootstrapper switches a file to
`auto_vacuum=INCREMENTAL` once (with a VACUUM, in one command: the mode lives on the connection until then) and never blocks the start with it:
skipped with a warning when the data volume has less than twice the used pages free (`DriveInfo`), a failing VACUUM is caught (`SqliteException`,
`IOException`), and the next start or "Delete the stored requests" (`ClearAsync`, whose VACUUM sets the mode and tolerates failing) tries again.
Before `LeanRequestLog` runs on an existing database, it copies it with `VACUUM INTO` to `matcad.db.pre-LeanRequestLog` (three times the used pages
free, else a warning; a failure never blocks the start): an older image empties the converted request log, so going back means putting that copy in place.

**UI:** the design system of the Mat apps, **MatUi** (the toolkit of the MatDesign project; rules and live examples are on its site,
the rule ids such as SHELL-08 are in `MatDesign/src/MatDesign.Core/RuleBook.cs`). `wwwroot/matui/` is a *copy* of one toolkit version
(`matui.css`, `matui.js`, `matui.boot.js`, `matui-icons.svg`, with its `matui.manifest.json` and `CHANGELOG.md`); `scripts/update-matui.ps1`
fetches a newer one (all six files) from a running MatDesign, then look at every page. The look is `airy` (`data-look` on `<html>` in every layout, MatDesign rule COLOR-12).
The only colour Matcad chooses is the accent: `data-app="matcad"` on `<html>` (rust `#9a3412`, registered in MatDesign's `AppRegistry` and set in
`matui.css`, kept in `Ui.App.Accent`; the blue `#2f6feb` before 0.15.1 was too close to MatCMS, Matstat and MatFile, IDENT-04). The logo
(`img/logo.svg`, the same as `favicon.svg` and `docs/images/logo.svg`) is a tile in that accent (IDENT-03): a shield with a route in the open ring
of the family, its nuances only white or the accent at lower opacity (no gradient); the PWA icons are rendered from it (192 and 512 with clear
corners, the maskable 512 and the 180 Apple icon full bleed, the motif inside the 80 % safe zone).
The menu shows `Ui.App.Tagline` ("Reverse proxy with HTTPS") on one line: it has to fit the compact menu (about 140 px at 12 px). The kinds of
authentication have one name on every page, `Controls/AuthTypes` ("Basic Auth", "Matcad login"), never the enum names.
Pages use only toolkit classes (`mat-*`): flat surfaces, a breadcrumb above every page (`ViewData["Crumbs"] = Crumbs.Of(...)`), a title
(on an edit page the name of the saved object, `Heading`, also after a refused save; its host through `HostText.Breakable`; a line under it, `PageSub`, only for what the page does not show itself: the audit log), lists as toolbar / table / actions below (`_Toolbar` partial, `ToolbarModel`), the name cell `mat-table__primary` (a record card on a phone), `mat-empty--first` on "nothing yet" (title and button, no paragraph), `_NothingMatches` for a search or filter without a result, `Ui.None` (an en dash) for no value, a long list paged by `_Pager` (`?page=` read with `PagerModel.PageOf`, never bound: Razor Pages keeps the route value `page`), a table with groups (the routes by domain) as `tbody.mat-group` with a folding heading and the add row last (LIST-16), forms as cards with the button
row under them (Save, Back, space, Delete), confirmations with `data-confirm`, dependent fields with `data-show-if`, every `td` with
`data-label` (rows become cards on a phone), icons from the sprite (`@Ui.Icon("name")` or `<icon name="..." />`; a test checks the names).
No inline styles, scripts or event handlers and no colour literals: what is Matcad's own lives in `css/matcad.css` with the prefix `mc-`
and in small page scripts (`route-edit.js`, `authentication-edit.js`, `statistics.js`, `certificates.js`, `live-log.js`, `settings.js`). Times come from `Ui.LocalTime(utc, kind)` (datetime, seconds, date, clock, day, ago) and `matcadTime` of `matcad.js` writes them in the browser's zone: `yyyy-MM-dd HH:mm`, "4 min ago" up to 7 days, the full time as tooltip. A refused form returns the page (never TempData + redirect) with the error at its field and the summary at the top (`_ErrorSummary`, on Settings `_SettingsErrors`); clear the binder's own "field is required" first (`ModelState.Clear()`), it is no message of the page. Phone width (390 px) must work; inputs are 16 px on touch
screens (no zoom on focus); do not disable pinch zoom. The login portal is served on the protected host, where Caddy proxies only
`/auth/*`: `_PortalLayout` loads the toolkit from `/auth/ui/` and `matcad.css` from `/auth/css/` with `?v=<app version>` (immutable caching by `KeepVersioned`), and takes its colour from the
authentication (`data-accent="custom"`). Its heading is the title of the authentication, else the host the visitor wants to open (only one `SafeRedirect` would
go back to, never a name out of the link alone), else "Sign in"; an unknown authentication gets no form.

**Shell, dashboard, live log** (`_Layout`, `Pages/Index`, `Pages/Logs`, CSS section `ui:shell`): `data-density="compact"` on the `<html>` of `_Layout`
only (not the plain or portal layouts). The menu: the primary "New route" first, then without a heading Dashboard, Statistics, Blocked, Live log, then Proxy (Routes,
Authentications, Certificates, DNS providers for admins) and Administration for admins (Settings, Users, Connections, Audit log); `IsCurrent` gives the
pages below /Settings that have an item of their own (Users = `/Settings/Users` and `/Settings/User`, Connections, Audit log) that item, not
Settings. The frame reads memory only (`Controls/ShellUi.cs` `ShellStatus`; never the database or Caddy per page): the badge of Routes
(red: active routes that answer 503), the badge of Certificates (red: failed; else a warning: under 14 days) and the Caddy button of the top bar (a dot when Caddy is unreachable or the last push
failed; its name says which; a link to `/Settings?tab=caddy` for admins, a plain state for users), placed before a page's own `TopbarActions`.
The dashboard: an alert (Caddy unreachable, else a failed push; the layout already shows config files that could not be read), a `mat-stats` strip
of seven `a.mat-stat` (`mc-stats7`: pairs, 4 + 3 or 7 beside each other; `ProxyStatusService.GetAsync`; the refusals with the country that has the most (`RefusalQueries.TodayAsync`); the server errors with the host that has the most of them, `TopServerErrorHostAsync`, red
from 1 % of the requests), "Needs attention" first in the markup, the bars of the last 24 hours (`RequestLogQueries.Last24HoursAsync`: 24 one-hour buckets counted
back from now, each with its 5xx and its refusals, a link to the statistics of exactly that hour; `.mc-bars--spark`, heights through `data-mc-value`; `matcad.js` gives each bar its tooltip from `data-mc-at` and `data-mc-tip`; requests in the soft `--mc-requests`, errors in the red of the toolkit). "Needs attention" has failing health checks, routes that fail
closed (`FailClosed`, one entry), certificates (one entry per cause), country rules without a usable GeoIP database, hosts with 502/504 (up to three by name, `UpstreamErrorHostsAsync`); never a repeat of the alert. While there is no route of the user's own or
from Docker, "Get started" stands instead of the bars. The live log is the partial `_LiveLog` (`LiveLogModel(Full)`: compact on the dashboard, the whole
page on `/Logs`) with `js/live-log.js` (it uses `window.matcadConnection` of `matcad.js`): a status pill, Pause/Resume (`aria-pressed`, the newest
500 lines collected meanwhile), All/4xx/5xx/Blocked (a refusal is no 4xx there; its rule stands beside the path), on /Logs a text filter (host, path, method, status, address, country) that lives in the address (`?q=&show=`), host, client and country as links to their statistics, an IPv6 address on a line of its own, two rows a line in a narrow card, and the DB-IP credit once a country shows. While the live log is off there is no
`#log-stream` (no stream is opened). "Off" only for the server's `off` event or its 204; `signedout` reloads the page; any other stream the browser
gives up on is asked once more without following redirects (204 = Off, a redirect = reload, else "Disconnected", tried again with a backoff once
`/healthz` answers, never a reload loop). A tab hidden for 5 s closes its stream and opens it again when shown (six HTTP/1.1 connections per host).

**Statistics (UI):** the period is a row of links (`nav.mat-seg`) under the toolbar, no filter: `ToolbarModel.Keep` carries it through the search form and every
address (`UrlCleared` drops the tools and keeps it). A chosen host with a route of its own (or its wildcard) offers "Open the route". The top lists are the
partial `_TopList` (`TopListModel`, with the average where `Averages` says so): one line per entry with a link that filters, on a phone the first five and "Show all" (`statistics.js`); "/" is no link,
because the path search is "contains". The list of the requests turns its page alone
(`before=<ts>-<id>`, `LogCursor`, `_Older`: 25 each, the figures stay). `from`/`to` (unix ms, `LogPeriod`) is the span of a bar and wins over `range`. `status` takes classes, exact codes
and `blocked` (`StatusFilter`); a class or a code never includes a refusal, and the error rate, the 4xx and the average duration leave refusals out. An IP address in the
search redirects to `client=`. A host filter `*.zone` is a wildcard route without the names that have a route of their own (`RequestLogQueries.OfHost`).

**Blocked** (`/Blocked`, `RefusalQueries`; what the rules of Matcad refused): in front of every 403 of the guard and the exploit filter the generator puts
`{"handler": "log_append", "key": "matcad_refused", "value": <code>}` (`Refusals`: country, address, notallowed, header, exploit), so the reason comes from Caddy's own field, never
from the status or anything a visitor sends; the ingest keeps only a known code (`RequestLog.Refusal`, partial index). Rows of before get `country` once, at the first start after
the update, where it is certain (`RefusalBackfill`). The countries are listed completely ("No country" too, `country=none`), with what was let through from them in the same time. Which rule it was is
read off the routes of today (`IndexModel.RulesOf`): the default country rule once, any other with its route and its place in the editor; a rule is a link only when the filter shows exactly its requests
(`RequestLogQueries.IsOfHost`). A bar links from the start of the chosen time (`SeriesChartModel.From`), so its page has the same number. The search redirects to the one thing it names, else offers what contains the text.
With a host filter `OfHost(rare: true)` compares `Host + ""`: the index on the host would make SQLite read every request of the host instead of the few refused ones. "Allow <country>" shows only to an administrator and only
while the default rule refuses it; it leads to the rule with the country filled in (`/Settings?tab=region&country=`), nothing changes before the save. Statistics and Blocked share `_Period`,
`_SeriesChart`, `_TopList`, `_Older` and `PageAddress`. The colour of a refusal is the grey `--mc-blocked`: settled, no alarm.

**Routes list and route editor (UI):** the list is one grouped table: a group per domain, then the port bindings as a group of their own
(`data-group=":ports"`, no add row); "No routes yet" (`mat-empty--first`) only when there is no route at all. The name cell (`_RouteName`) shows
as visible tags what is not a column: wildcard, passthrough, source, `Ui.ManagedBy`, "Guarded", the country rule (`_RegionPill`:
`RouteUi.CountryTag`, a warning pill while the GeoIP database is missing), "Not logged". An active route that fails closed shows "Answers 503"
with the reason under it (`Controls/FailClosed.cs`: the conditions and order of `CaddyConfigGenerator.BuildHandlers` - change both together; a
test builds the config for each case and compares). The certificate cell names the certificate and shows a pill (Failed, Expires soon) that leads to its row, only when it needs a look. The default country rule stands once above the table; a row
gets a country tag only for a rule that differs from it (`RouteUi.OwnRegion`). "Answers 502/504" (`status=failing`) comes from `Services/TargetFailures`: the newest answer of all hosts of a route within the last hour;
refusals and the 308 never count, nor (on a route with a login) what the login could have answered (302, 401, `/auth/`), nor answers from before the last save of the route or before the host left another
route (switched off, deleted, renamed: `ConfigStore.LeftHosts`); a redirect has no target, and with both logs off nothing is claimed. "Pending" for a certificate appears only after the monitor has
checked once. On a phone the grouped table draws its own cards
(`ui:routes` in `matcad.css`: MatUi leaves groups out of its record cards). The search (`IndexModel.Matches`) looks at host, port, name, every target and the name of the login. The toolbar filters by status (`status=closed` too) and by protection
(`guard=auth|guard|geo`). The editor is the long form of the toolkit: `mat-with-toc` with one `mat-card mat-anchor` per section (Host, Target,
Access, Connection (id `route-upstream`), Paths, Response, Logging; a section the target does not have is hidden, with its entry of the index), the index beside it
(`mat-toc[data-scrollspy]`) and, under 1100 px, the `mat-topbar__index` button (layout section `TopbarActions`) with the same index in a dialog,
the button row sticky. No tabs: a field in a hidden tab could not take the focus of the validation.
Above the first card: Open and Requests (only for a host a browser can open), the reason and the way to the repair when the route answers 503, and who
manages it (`_ManagedBy`, also part of the delete question). Rarely set blocks are `details.mc-fold` (country rule, IP addresses, required header, more
upstreams and health check): the state stands in the summary (`*State` of the page model, kept up to date by `route-edit.js`), a block with a value
or an error starts open, and a folded field is always posted - never disable it. "Skip TLS verification" shows only for an https:// upstream (or while it is on;
hidden, not disabled). The line under the host says what its certificate will be; there is no warning about it before or after the save. A refused save returns the page with what was
typed: `RouteFormErrors.FieldOf` puts the message of a rule at its field (the rules name it first: "Allowed IPs: ..."), the
`data-validation-summary` alert links to it (a row of a table by its id `LocationPaths_1`), and the index marks the section with a count; the script opens a folded block and focuses the first refused field.
"Test connection" (`RouteTester`) and the health checks connect through `Services/UpstreamProbe` only: no redirects, 5 s, the insecure client only for a route that skips TLS verification,
Caddy's admin ports refused before connecting, nothing saved, no header value of the route sent, the Host header of the route only to its own upstreams (not to the targets of paths), no more targets than a route can have.
The script takes only the result out of the answer, so typed secrets stay in the form. A form with a handler button needs an address of its own on Save (`asp-page="Edit"`), or Save repeats the handler after it. Who answers when a route is off, deleted or renamed is decided in `Config/RouteAfter` (exact host,
wildcard one level, passthrough zone, catch-all): change it together with the order of the Caddy config. `/Routes/Edit?host=` prefills a new route or leads to the one that has the host; it is
untrusted and dropped when it is no valid host. The head of Access links what was blocked in the last 7 days.
The countries are a multiple select picker (`data-picker="select"`, value "AT, CH, DE", which `SplitCountries` reads), names from `Countries.cs`.

**PWA:** `sw.js` caches static files only (the toolkit included) and serves `offline.html`, which uses the toolkit too; it never
stores pages or queues requests (signed-in views of a live system). It is registered as `/sw.js?v=<app version>`. `/healthz` is the
reachability probe for the banner and the offline page; the Docker health check asks `/api/health` of the platform contract (Caddy
unreachable = `degraded` = still healthy). `matcad.js` shows the connection banner, keeps typed
input, asks before a changed form with `data-mc-guard` (route, provider, authentication; `unsaved` = the answer to a refused save) is left, reloads clean pages after a reconnect and keeps the colour of the browser bar (`theme-color`) in step with the theme.

**Git:** commit under the user's name only, no Claude/Anthropic trailer. Branches: `main` release, `dev` development.
