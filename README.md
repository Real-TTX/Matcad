<div align="center">

<img src="docs/images/logo.svg" width="88" alt="Matcad" />

# Matcad

**A web UI for the Caddy reverse proxy.**

Routes, wildcard HTTPS via DNS providers, a built-in login portal, request
statistics, Docker discovery and Caddyfile import. Two containers, no cloud,
no config files to hand-edit. Installable as an app on your phone and desktop.

</div>

![The Matcad dashboard: Caddy's state, the traffic of the last 24 hours, what needs attention and the live requests](docs/images/dashboard.png)

---

## What this is about

Caddy is a fantastic reverse proxy with automatic HTTPS, but running it usually
means editing a Caddyfile by hand and juggling DNS credentials, wildcard
certificates and per-site authentication. Matcad puts a UI on top of Caddy and
drives it through its JSON admin API: you click a route together, pick "reverse
proxy" or "redirect", protect it with a login if you want, and Matcad pushes the
whole config to Caddy. You keep Caddy's rock-solid proxying and auto-HTTPS, and
lose the YAML-in-your-head part.

## At a glance

**Routes**
- A **hierarchical domain tree** built automatically from your host names; every domain folds away, and *Add a subdomain* is the last entry of its group
- Each route is a **reverse proxy** or a **redirect** with 301, 302, 307 or 308 (307/308 keep the method, a POST stays a POST;
  to any URL, or pick an existing domain from a list; optionally keeping the path and query)
- Per route: **block common exploits** (SQL injection or script in the query, `/.git`, `/.env`, ...),
  **HSTS**, **compression** (zstd/gzip) and **blocked IP addresses** (set on the route page; the REST API keeps them)
- **Response headers** per route: set or remove headers of the answer (`X-Content-Type-Options`, `Referrer-Policy`, drop `Server` or
  `X-Powered-By`), also over what the upstream sends; values are visible ASCII without line breaks or `{ }` (route page and REST API)
- **TLS passthrough** routes: `*.my.example.com` covers every name below the domain at any depth (`anna.my.example.com`,
  `app.anna.my.example.com`); Caddy hands HTTPS for them on by the server name (SNI) to an upstream that terminates TLS itself
  (its own certificate), and plain HTTP for them to a second upstream - no certificate from Caddy, no redirect to HTTPS. All other
  routes are served as before; a route of its own for a name below the domain keeps that name. Optionally (**catch-all**) one such
  route also takes every name no route of Matcad serves, for domains of people that point to it by CNAME. See below
- **Locations** per route: a path (`/api` covers `/api` and everything below it) with its own upstream - optionally stripping the
  path - or a redirect; the most specific path wins, guards, login and headers of the route hold for every path (route page only)
- **Several upstreams** per route with **load balancing** (round robin, least connections, first available) and an **active health
  check** (path, interval, expected status such as `200` or `2xx`); an upstream that fails is left out until it answers again, and the
  routes list shows how many upstreams are healthy (as Matcad sees them from its container; route page only). The routes list also
  says when each route last got a request, and shows "Answers 503" with the reason for a route Matcad keeps closed (a login without
  users, a country rule without its GeoIP database, an invalid guard)
- Plain HTTP to a known host is **redirected to HTTPS** (308, path and query kept)
- **Unknown hosts** (*Settings -> General*): a host without a route gets Caddy's default (plain HTTP to HTTPS), a small 404 page, a redirect
  or a closed connection
- **Skip TLS verification** per route for HTTPS backends with self-signed certs
- Add a subdomain to an existing domain with one click
- **Guards and upstream headers** (optional; in the route editor the guards are under *Access*, the Host header and the headers to the
  upstream under *Connection*): refuse every request that lacks a secret header or does not come from an allowed IP address, send another
  `Host` header (and TLS server name) to the upstream and set your own headers on the request to it - the building blocks for a chain of
  two proxies, see below
- **Country rules** (region block): a route lets in only the listed countries, or all but them (403 for the rest), with a default
  for every route under *Settings -> Region*; the GeoIP database (DB-IP Country Lite) is fetched by itself as soon as a rule needs it,
  then once a month. See below
- **One route editor** for all of it: one page with the sections Host, Target, Access, Connection, Paths, Response and Logging and an
  index beside them (on a narrow screen behind a button in the top bar); a section the chosen target does not have is hidden, what is
  rarely set is folded with its state beside it, and a refused save keeps what you typed and goes to the first refused field

**Certificates (automatic HTTPS)**
- **Wildcard certificates** via the ACME DNS-01 challenge
- One `*.domain` certificate also covers the apex and every subdomain, so those
  routes need no provider of their own; the UI shows exactly what each cert covers
- A clear **warning** when a host would get its own individual certificate
- **Propagation delay / timeout** tuning for slow DNS providers (e.g. netcup)
- A **Certificates** page: every certificate with what it covers, its expiry and the state of the last
  TLS check (every six hours, or *Check now*); a new certificate is checked by itself 30 seconds after the routes
  stop changing (until then it says *Not checked yet*, here and on the dashboard), and one with a problem again after
  2, 10 and 30 minutes

**Authentication**
- Two kinds of authentication, named the same on every page: **Basic Auth** and **Matcad login**
- **Basic Auth** (browser dialog), managed user list with bcrypt hashes; saving one without users
  warns when routes use it (they answer 503 until it has one)
- **Accounts** sign in with a username or an e-mail address; administrators manage
  everything, users work with routes and authentications (not settings, users or
  DNS provider credentials)
- A **Matcad login**: a login portal (Caddy `forward_auth`) with its own users and
  **per-domain branding** (title, colour, logo, welcome text, logo position); a signed-in
  visitor sees who is signed in and signs out on the same page (`/auth/portal?auth=<id>`).
  The sign-in cookie is never passed on to a site behind Caddy: while a Matcad login exists,
  every proxy Matcad generates removes it from the request (whatever login the route has
  itself); only Matcad's own pages get it
- **Password guessing is slowed down** per account and per client, on the Matcad sign-in
  and the login portal alike (a held-back attempt answers `429` and the page says to wait,
  not that the password was wrong); an IPv6 client counts by its `/64` network, and a limit
  that tripped holds even while a flood of attempts from many addresses fills the counters.
  A browser that signed in to the account before (it keeps a cookie for 90 days) still gets
  in, so nobody can lock you out by guessing your name
- **Users** (*Administration -> Users*, administrators): every account with its role and, with
  MatIdentity, how it signs in, with search, filters and sorting; the last administrator cannot be
  deleted
- Choose how unauthenticated visitors see it: **inline** on the site, a **redirect**
  to a login host, or a plain **401**

**On your phone**
- **Installable app (PWA)** with the Matcad icon, safe-area and notch handling for iOS and
  Android, and no accidental zooming
- When the server cannot be reached you get a clear **offline page and banner** that
  reconnect on their own, and nothing you typed is thrown away

**Insight**
- A **dashboard** with Caddy's state, the requests, blocked requests and server errors of the last 24 hours (one bar an hour, each opens its requests), what
  **needs attention** (failing health checks, routes that answer 503 because Matcad keeps them closed, certificates that
  fail or run out soon, country rules without their GeoIP database, hosts whose upstream answered 502/504) and the live
  requests; a fresh install shows its first steps in place of the traffic
- A **live log** (*Live log* in the menu): every request as Caddy answers it, newest first, with pause, only the 4xx, the 5xx or the blocked ones, a text
  filter and the client's country; host, client and country open their statistics. It says *Off* only when the live log is switched off; after a sign-out the page goes to
  the sign-in, a lost connection shows *Disconnected* and comes back by itself, and a tab in the background gives its
  connection back until it is shown again
- In the top bar: the state of Caddy (a dot when it cannot be reached or refused the last config), and a badge on
  *Certificates* while one failed or runs out within 14 days
- **Logs you control** (*Settings -> Logs*): store the requests for the statistics, show them live, both or neither
  (then Caddy writes no access log at all), how long and how many to keep, and a button that deletes the stored requests;
  a route can be left out of the log (*Logging* in the route editor). Headers are never written; the stored requests and the
  live log keep the path without its query string (Caddy's own `access.log` on the `caddy-logs` volume - the current file and
  one rolled file of 10 MB - still has the whole address until it rolls over)
- **Blocked** (in the menu): what your rules turned away - **every country with its number**, its share and what was let through, the
  rule behind it (with the way to change it), over time, by host, client and path, and the requests themselves. A blocked request
  is no error in the statistics
- **Statistics** for the last hour, day, 7 or 30 days or everything, with filters (host, status class or code, method, path, country, client): key figures, traffic over
  time with its errors (the hours in your browser's time zone, with a table of the numbers), status codes as shares of all requests and
  **top hosts, paths, clients and countries**, each of which filters the page; the routes list opens the requests of a host.
  Countries need *Countries in the log* (*Settings -> Region*)
- An **audit log** (*Administration -> Audit log*): who changed which route, provider, authentication, setting or user, who deleted
  the stored requests, and which accounts had their sign-in held back

**Getting your config in**
- **Caddyfile import**: paste a Caddyfile, preview what maps to routes / providers /
  auth - every route with what becomes of it (new, skipped, refused, kept as extra JSON or not imported, with
  the reason). A site becomes a route only when Matcad understands all of it; any other site is kept as
  extra JSON, or not imported when it would lose its protection there (a client certificate, a listen address,
  a route that answers for its host). Kept sites go from http:// to https:// like the routes; a kept wildcard
  site gets no certificate, because its DNS challenge is not taken over. A name that a wildcard before it
  answers for in the Caddyfile does not become a route. Each wildcard gets the DNS provider of its own credentials;
  one that is stored already is reused, and one with settings Matcad cannot store (route53) is not taken over. Only a wildcard route has the DNS challenge:
  the preview marks a name that had it and now has to be reachable from the internet. The running Caddy reads the Caddyfile, so it has to be reachable; routes
  are checked like on the route page
- **Docker discovery**: turn running containers into routes via labels
- **Backup / restore** (*Settings -> Backup*) in Matcad's own format, plus a raw Caddy-JSON escape hatch
  (*Settings -> Caddy*); a backup is checked before it replaces anything, and the Caddy admin address of
  this installation stays

**DNS providers**
- netcup, Cloudflare, DigitalOcean, Hetzner, Route53, Gandi, deSEC and OVH baked in,
  plus a **Custom** type for any compiled-in `caddy-dns` module
- **MatOS Services** (`acmedns`): the free address `<name>.my.mattiverse.de` of a MatOS gets one
  wildcard certificate through the DNS challenge of MatOS Services (its API is acme-dns's); MatOS
  sets this provider up itself with a credential that may set only that name's `_acme-challenge` record
- A **Test connection** button that checks the provider's API before you rely on it (netcup, Cloudflare)
- Stored credentials are never shown again (an empty field keeps them)

**Settings** (administrators): one tab each, and a tab loads only what it shows
- *General*: base domain, the Matcad host and whether it is open under it, the login portal, unknown hosts
- *Caddy*: whether Caddy answers and how the last push went (with *Push the config again*), the admin address,
  the ACME e-mail address and the DNS propagation times, the extra JSON, and the config Matcad generates next to
  the one Caddy runs (secrets hidden)
- *Logs*: the two log switches, retention, what is stored (with *Delete*)
- *Region*: the default country rule, *Countries in the log*, the GeoIP database (state, *Update now*)
- *Docker*: discovery and the containers it sees
- *Backup*: download, restore, the Caddyfile import, *Run the setup* and, while Matcad is empty, the example data
- A refused form keeps what you typed and shows each error at its field; nothing is saved

## Screenshots

All screenshots show a demo installation with invented domains, upstreams and traffic.

### Routes and the certificate picture

![The routes list grouped by domain with certificate badges, guards, upstream health, the last request and a route that answers 503](docs/images/routes.png)

Routes are grouped by domain, the port bindings of the REST API in a group of their own. Each one shows its target (a
redirect with its code, more upstreams as "+1" with "2/2 healthy" from the health check), the authentication, a "Guarded"
tag when IP lists or a required header are set, a country rule of its own (the default one stands above the list), "Not logged" when it is left out of the log, when it
last got a request, and at a glance whether its certificate is a wildcard, covered by one, individual, or Caddy-internal.
A route Matcad keeps closed says "Answers 503" with the reason (a Basic Auth without users, a country rule without its
GeoIP database, a guard that cannot be built), one whose target did not answer lately "Answers 502". The list filters by status (active, inactive, answers 503, answers 502/504) and by
protection (login, no login, guarded, country rule).

In the editor **Test connection** asks every target and looks up the DNS name before anything is saved, and the page says who answers instead when a route is
switched off, deleted or renamed - a wildcard without a login, for example.

### Certificates

![The certificates page: wildcard and individual certificates with what they cover and their challenge, one that expires soon first](docs/images/certificates.png)

Every certificate Caddy manages for the active routes: the wildcard ones with the hosts they cover and their DNS
provider, the individual ones with the HTTP challenge. Matcad asks Caddy for each one every six hours (or on *Check now*)
and shows when it expires; one that runs out within 14 days or has a problem comes first. A certificate added since the
last check says *Not checked yet* until Matcad checks it by itself, 30 seconds after the routes stop changing. When Caddy could not get a certificate, the row says
why in one sentence, with Caddy's own message folded below it: Matcad reads it from
Caddy's TLS log (`tls.log` beside the access log) and keeps the last failure per name until Caddy gets the certificate.

### Creating a route

![The route editor with its index: a wildcard host, its name and its DNS provider](docs/images/route-edit.png)

Single host or wildcard; reverse proxy, redirect or TLS passthrough. Pick "Wildcard" and the host
becomes `*.your-domain` with the DNS provider for its certificate; for a single host
the line under the field says whether a wildcard covers it or it gets its own certificate. The editor is one page of sections
(Host, Target, Access, Connection, Paths, Response, Logging) with an index; the buttons stay in reach while you scroll.

### Route options: load balancing, health checks and locations

![The Connection and Paths sections of a route: a second upstream, round robin, a health check and two locations](docs/images/route-options.png)

Under *Connection* more upstreams with round robin, least connections or first available and an active health check (path,
interval, expected status); under *Paths* locations: paths such as `/api` with their own upstream (optionally stripping the
path) or a redirect; under *Response* compression and embedding in a frame. A redirect route can keep the path and answers
301, 302, 307 or 308.

### Access, response headers and guards

![The Access and Response sections of a route: Basic Auth, the country rule, IP lists, a required header, the exploit filter, HSTS and response headers](docs/images/route-access.png)

Under *Access* an authentication per route, the guards described below, blocked IP addresses, the country rule and a
filter for common exploits; under *Response* HSTS and response headers to set or remove (over what the upstream sends).

### Guards and upstream headers in detail

A route can be closed to everything but one other proxy, for example an *edge* Matcad that forwards a customer domain to the
system address of a site on another server, whose Matcad only takes requests from the edge:

| Property | What it does |
|---|---|
| Required header (name + value) | A request without exactly this header and value gets **403** before authentication, the framing strip or the proxy run. The value needs at least 16 characters of visible ASCII (no spaces) and must not contain `*`, `{` or `}` (Caddy would read them as a wildcard or a placeholder). The header is removed from the request before it goes to the upstream, so the website behind never sees it (an upstream header cannot have the same name). |
| Allowed IP addresses | One address or CIDR range per line (IPv4/IPv6). The direct connection must be in the list, otherwise **403**. It is the TCP peer, not `X-Forwarded-For`; behind Docker Desktop or a NAT that can be the gateway address. With both guards, both must pass. |
| Host header to the upstream | Sent instead of the visitor's host. For an `https://` upstream it is also the TLS server name (SNI and certificate check). |
| Headers to the upstream | Set on every request to the upstream, replacing a header of the same name the visitor sent. Not `Host` (own field), `Content-Length`, `Transfer-Encoding`, `Connection`. |

The values of the secret headers are never shown again (not by the pages, the REST API, or the config view on *Settings -> Caddy*, and
Matcad has Caddy leave every header out of its access log). A guard that cannot be built (for example from a damaged backup)
answers 503 instead of serving the route open. A backup file contains the values: keep it safe.

REST (`X-Api-Key`): `POST /api/v1/routes` takes the optional fields `upstreamHost` (string), `upstreamHeaders`
(`[{"name": "...", "value": "..."}]`), `requireHeader` (`{"name": "...", "value": "..."}`) and `allowedIps` (`["10.0.0.0/8", "203.0.113.7"]`).
On an update a field that is **missing** stays as it is, `null` removes it, a value replaces it (the older fields keep meaning "this is the
whole route"). Invalid values answer 400 with the field and the reason, and nothing is saved. Responses show `upstreamHost` and `allowedIps`
as they are and the headers as `{"name": "X-Edge", "valueSet": true}` - never the value. `GET /api/v1/status` lists
`"capabilities": ["routeGuards", "responseHeaders", "passthrough", "passthroughCatchAll", "certificateReasons", "providerTestReason"]`; a client that sets a guard has to check for it, because an older Matcad ignores fields it does not
know and would leave the route open. `GET /api/v1/routes/{id}` returns one editable route.

### Country rules (region block)

Under *Access* in the route editor a route gets a rule by country: **only these countries** or **all but these** (picked by
name, stored as two-letter codes such as `DE AT CH`); every other request gets **403**. *Default* takes the rule of
*Settings -> Region*, which holds for every route without one of its own (Docker and port routes too) - but not for the
Matcad host itself, so a default cannot lock you out, and not for TLS passthrough routes (Caddy does not see their requests). Private networks (LAN, VPN, Docker) pass unless you switch that off. The country is the one of
the address Caddy sees: behind another proxy or a NAT that is the proxy's, so put the rule on the proxy in front.

The rule needs the GeoIP database: Matcad downloads [DB-IP Country Lite](https://db-ip.com) (CC BY 4.0, *IP geolocation by DB-IP*) once a
month while a rule or the countries in the log need it (and not at all otherwise), into `/caddy-logs/geoip` (the volume it shares with
Caddy), and *Settings -> Region* shows its state with an *Update now* button. The first change that needs it (on the route page, in the
settings, through the REST API or a restored backup) starts the download at once; a restore that needs it says so with a warning, since a
backup does not carry the database. A download that has not finished after five minutes is stopped and tried again at the next check (every
six hours, or *Update now*). Until it is there, a route with a rule answers **503** instead
of being served open; so does it when the Caddy image is too old to know the GeoIP module (every other change still reaches Caddy). The
dashboard and `/api/health` (`geoip`) say so. Without internet access set `Matcad__GeoIpUrl=""` and put the file there yourself as
`country-YYYY-MM.mmdb`; `Matcad__GeoIpUrl` can also name another source (`{yyyy-MM}` stands for the month). The rule is set on the route
page only; the REST API keeps it as the route has it.

*Countries in the log* (*Settings -> Region*, off by default) adds the country of each client to the live log and the statistics (top
countries, a country filter). The live log page, the statistics, *Settings -> Region* and the route editor carry the credit
*IP geolocation by DB-IP* that the licence of the database asks for.

![Settings -> Region: the state of the GeoIP database, the default country rule and the countries in the log](docs/images/settings-region.png)

### Response headers and TLS passthrough through the REST API

**Response headers.** `POST /api/v1/routes` takes `responseHeaders`: `[{"name": "...", "value": "..."}]`, where an **empty value removes**
the header from the answer and any other value sets it (over what the upstream sends). For example, to let MatOS frame an app that cannot
say so itself:

```json
{ "host": "app.example.com", "target": "proxy", "upstream": "http://app:8080", "enabled": true, "managedBy": "matos",
  "responseHeaders": [
    { "name": "X-Frame-Options", "value": "" },
    { "name": "Content-Security-Policy", "value": "frame-ancestors 'self' https://matos.example.com" } ] }
```

Missing keeps the headers the route has, `null` (or `[]`) removes them all, a list replaces them. The rules are the route page's: a name is
an HTTP token (letters, digits and ``- _ . ! # $ % & ' + ^ ` | ~``, no `*`, no space, no CR/LF), at most once; a value is visible ASCII and
spaces (no CR/LF or other control characters, no space at either end, no `{`/`}`); `Content-Length`, `Content-Encoding`, `Transfer-Encoding`
and the like cannot be touched, `Strict-Transport-Security` not while HSTS is on, and `X-Frame-Options` cannot be *set* while
`allowEmbedding` is on (which also strips `frame-ancestors` from the upstream's CSP - send your own CSP without `allowEmbedding`). Anything
invalid answers 400 with the reason, and nothing is saved. Every route answer (`GET /routes`, `/routes/manual`, `/routes/{id}`, the POST)
shows them the same way: `"responseHeaders": [{"name": "X-Frame-Options", "value": ""}, ...]` (not secrets: every visitor gets them).

**TLS passthrough.** `"target": "passthrough"` with `passthroughUpstream` (host:port that speaks TLS, no scheme):

```json
{ "host": "*.my.example.com", "target": "passthrough", "passthroughUpstream": "matos-services:8443",
  "upstream": "http://matos-services:8081", "enabled": true, "managedBy": "matos" }
```

- `host` is `*.` and a domain with at least one dot (`my.example.com` alone is read the same way); it covers every name **below** the
  domain at any depth, not the domain itself.
- On **443** Caddy reads the server name of the TLS ClientHello and hands the connection on unopened to `passthroughUpstream` (the
  [caddy-l4](https://github.com/mholt/caddy-l4) listener wrapper, compiled into the `matcad-caddy` image); the upstream shows its own
  certificate. Every other connection goes on to Caddy's TLS and HTTP as before. A route of its own for a name below the domain
  (`own.my.example.com`) keeps that name.
- On **80** plain HTTP for those names goes to `upstream` (optional; without it they get the unknown-host answer). No redirect to HTTPS, and
  Caddy never asks for a certificate for them (they are matched by a regexp, never by a host matcher).
- Nothing that works on a request applies (Caddy does not see them on HTTPS): `authenticationId`, the guards and the upstream headers are
  refused (400; send `null` to drop what a route had), `responseHeaders` too; the page options are dropped, except *Log the requests of
  this route*, which keeps applying to the plain HTTP of the domain (Caddy never sees the HTTPS requests, so they are never logged).
- The answers carry `"target": "passthrough"`, `"passthroughUpstream": "matos-services:8443"`, `"upstream"` (the HTTP one) and, in
  `GET /routes`, `"certKind": "Passthrough"`. Other routes answer `"target": "proxy"` or `"redirect"` and `"passthroughUpstream": null`.
  `managedBy` works as for every route (missing keeps it).
- **Catch-all** (`"catchAll": true`, *Also every name no route serves* on the route page): the route also takes the names no route of
  Matcad serves, for example people's own domains that point to it (`shop.anna.de CNAME anna.my.example.com`). On **443** a TLS
  connection whose server name no route has goes unopened to `passthroughUpstream`: Matcad's sites always win (exact hosts, its wildcards
  such as `*.example.org`, the Matcad host of the system route and the Docker routes are left out of the match), the passthrough zones come
  first, and a ClientHello **without** a server name (a client that dialled an IP address) goes on to Caddy as before. On **80** a request for
  a host no route has goes to `upstream` - no redirect, no certificate (it has no host matcher) - after the routes of the extra JSON and before
  the unknown-host answer, which then only answers HTTPS for names that have a certificate. At most one route has it (another one: 409).
  Missing keeps what the route has; `false` turns it off; only `"target": "passthrough"` takes it (400 otherwise). The answers show
  `"catchAll": true|false` on every route; `GET /api/v1/status` lists `passthroughCatchAll`. Names that only the extra JSON
  (Settings -> Caddy) serves are not known to it: on 443 they would be passed on too.
- The same POST without `"target": "passthrough"` makes the route an ordinary one again (the call describes the whole route).

The generated Caddy config (only with a passthrough route; without one the server has no `listener_wrappers` at all):

```json
"matcad": {
  "listen": [":80", ":443"],
  "listener_wrappers": [
    { "wrapper": "layer4", "routes": [ {
        "match": [ { "tls": { "sni_regexp": { "pattern": "(?i)^(?:[a-z0-9_-]+\\.)+my\\.example\\.com\\.?$" } },
                     "not": [ { "tls": { "sni": ["own.my.example.com"] } } ] } ],
        "handle": [ { "handler": "proxy", "upstreams": [ { "dial": ["matos-services:8443"] } ] } ] } ] },
    { "wrapper": "tls" } ],
  "routes": [ ...the host routes as before...,
    { "match": [ { "protocol": "http",
                   "vars_regexp": { "{http.request.host}": { "pattern": "(?i)^(?:[a-z0-9_-]+\\.)+my\\.example\\.com\\.?$" } } } ],
      "handle": [ { "handler": "headers", "response": { "deferred": true, "delete": ["Alt-Svc"] } },
                  { "handler": "reverse_proxy", "upstreams": [ { "dial": "matos-services:8081" } ] } ],
      "terminal": true } ]
}
```

The `Alt-Svc` header Caddy adds would announce its own HTTP/3 for names it has no certificate for, so it is removed there.

With `catchAll` a last layer4 entry follows,
`{ "match": [ { "tls": { "sni_regexp": { "pattern": "^.+$" } }, "not": [ { "tls": { "sni": [ <every host route of Matcad, wildcards included> ] } } ] } ], "handle": [ <proxy to passthroughUpstream> ] }`,
and, after the routes of the extra JSON and before the unknown-host answer, `{ "match": [ { "protocol": "http" } ], "handle": [ <Alt-Svc removed>, <reverse_proxy to upstream> ] }`.

### Statistics

![The statistics of the last 7 days: requests, error rate, duration, clients, traffic per day, status codes and the top hosts, paths and clients](docs/images/statistics.png)

Choose the period or click a bar, filter by host, status class or code, method, path, country or client address, then read the key figures (requests,
error rate, server errors, duration, clients), traffic over time with its errors and what was blocked, the status codes as shares of all
requests and the top hosts, paths, clients and countries - each of them filters the page, and a chosen host
leads to its route. The latest matching requests are listed below, 25 at a time, back to the oldest. While the request history is off the page shows what was stored
before and says so.

### Blocked

![Blocked requests: every country with its number, share, what was let through, clients and the last time](docs/images/blocked.png)

What a country rule, a list of addresses, a required header or the exploit filter refused. **Countries** lists every country with its
number of blocked requests, its share, the requests that were let through, the addresses and the last time; a click shows only that
country, with *Allow ...* when the default rule is what refuses it. *Rules* names the rule behind the numbers and opens it. Search for a country, an address
or a host. Countries are known while a country rule is set or *Countries in the log* is on. Requests stored before version 0.18 get their reason
where it is certain: the refusals of the country rule. Refused requests of a route that is left out of the log are not counted; the page names such routes.

### Live log

![The live log: every request as Caddy answers it, newest first, with its status, duration and client](docs/images/live-log.png)

Every request as Caddy answers it, newest first: pause to read, show only the 4xx, the 5xx or the blocked ones, or filter by host, path, status, address or country.

### The login portal, branded per authentication

![The login page of an authentication: title, welcome text, accent colour and logo with a live preview](docs/images/auth-branding.png)

A *Matcad login* shows a real login page you brand per domain: title,
accent colour, logo, welcome text and logo placement, with a live preview.

### Audit log

![The audit log: who created or changed which route, authentication, setting or user](docs/images/audit-log.png)

Who changed what, on the pages or through the API: names only (of the settings, too), never a value, kept for a year. Long lists are paged,
and the search stays in every link.

### First-run setup

| Setup wizard | Providers |
|---|---|
| ![The setup wizard at the step for domains and login](docs/images/setup-wizard.png) | ![The DNS providers list](docs/images/providers.png) |

A fresh install starts empty and walks you through account, domains and login, an optional
DNS provider and done - one page per step, with each error at its field. You can skip it and set things up later,
or run it again under *Settings -> Backup*. Until the first route exists the dashboard lists the first steps.

### On your phone

| Dashboard | Menu | Editing a route |
|---|---|---|
| ![The dashboard on a phone](docs/images/mobile-dashboard.png) | ![The menu as a drawer on a phone](docs/images/mobile-menu.png) | ![The route editor on a phone](docs/images/mobile-route-edit.png) |

The same interface scales down to a phone: a drawer menu, table rows
become cards, and the app respects the notch and the home indicator once installed.

## Quick start

Ready-made images are published to the GitHub Container Registry, multi-arch
(`linux/amd64` and `linux/arm64`), so they run on x86 servers and on ARM
(Raspberry Pi, ARM VPS) alike.

| Image | Built from | Use it for |
|---|---|---|
| `ghcr.io/real-ttx/matcad:latest` | version tags on `main` | releases |
| `ghcr.io/real-ttx/matcad-caddy:latest` | version tags on `main` | the bundled Caddy |

### Just run it

Copy this into `docker-compose.yml` and start it - nothing else needed:

```yaml
name: matcad

services:
  caddy:
    image: ghcr.io/real-ttx/matcad-caddy:latest
    restart: unless-stopped
    ports:
      - "80:80"
      - "443:443"
      - "443:443/udp"
    volumes:
      - caddy-data:/data
      - caddy-logs:/caddy-logs

  matcad:
    image: ghcr.io/real-ttx/matcad:latest
    restart: unless-stopped
    depends_on:
      - caddy
    ports:
      - "4433:4433"
    volumes:
      - matcad-data:/data
      - caddy-logs:/caddy-logs

volumes:
  matcad-data:
  caddy-data:
  caddy-logs:
```

```bash
docker compose up -d
```

Caddy serves ports **80/443**; the Matcad UI is on **4433**. Open
**http://localhost:4433** and sign in with **`admin` / `admin`** - Matcad makes you
choose your own password (and, if you like, an e-mail address you can sign in with)
before anything else. Updating is just `docker compose pull && docker compose up -d`
(it pulls both images; see [Updating](#updating) for what the first start of a new version does).

> Keep the UI (port 4433) off the public internet - put it behind Caddy with a
> Matcad login, or on your VPN. Repeated wrong passwords hold a login back for a few
> minutes (per account and per client address), except in a browser that signed in
> to that account before.

### Install it as an app

Matcad is a Progressive Web App. Open the UI over **HTTPS** (for example through
Caddy: set *Matcad host* under *Settings -> General*) or on `localhost`, then:

- **iOS (Safari):** Share, *Add to Home Screen*
- **Android / desktop (Chrome, Edge):** the install button in the address bar or menu

Installed, Matcad opens full screen with its own status bar colour. Because it
controls a live system, pages are **not** stored for offline use and nothing is
queued for later: if Matcad cannot be reached you see an offline page (or, on an
open page, a banner) that reconnects automatically and refreshes the page afterwards.

### DNS providers and wildcard certificates

For a `*.domain` wildcard certificate, add a DNS provider under *Providers*
(there is a **Test connection** button), then create a wildcard route and point
it at that provider. Single hosts use Caddy's HTTP challenge and need no provider.
The bundled Caddy ships these `caddy-dns` modules: netcup, cloudflare,
digitalocean, hetzner, route53, gandi, desec, ovh, acmedns. To use others, build the
Caddy image yourself (see below) with an extended `CADDY_DNS_MODULES`.

### Optional: Docker discovery

To turn running containers into routes via labels
(`matcad.enable=true`, `matcad.host`, `matcad.port`, `matcad.auth`), mount the
Docker socket read-only into the `matcad` service:

```yaml
    volumes:
      - matcad-data:/data
      - caddy-logs:/caddy-logs
      - /var/run/docker.sock:/var/run/docker.sock:ro
```

The endpoint (*Settings -> Docker*) is `unix:///var/run/docker.sock` by default; `tcp://host:2375`
reaches a Docker socket proxy instead (Matcad only lists containers: `CONTAINERS=1`).

## Ports and volumes

| | |
|---|---|
| `80`, `443`, `443/udp` | Caddy - HTTP, HTTPS, HTTP/3 |
| `4433` | Matcad UI (`/healthz` answers `ok`; the image has a Docker health check) |
| `matcad-data` -> `/data` | SQLite database, JSON config, DataProtection keys |
| `caddy-data` -> `/data` | TLS certificates |
| `caddy-logs` (shared) | access logs and the TLS log (`tls.log`: why a certificate could not be made) Caddy writes and Matcad reads, and the GeoIP database (`geoip/`) Matcad downloads and Caddy reads; mounted at `/caddy-logs` in both containers, since Caddy is told the file's path as Matcad sees it |

The images carry sensible defaults, so no environment variables are required.
Everything else is configured in the UI under *Settings* and stored on the data
volume; an update keeps all of it, including databases from older versions: the
schema is upgraded on start (an old `admin` / `admin` account has to pick a new
password then). `Matcad__ApiKey` enables the REST API, `Matcad__Port` changes
the UI port, `Matcad__Caddy__AdminUrl` names Caddy's admin API (default
`http://caddy:2019`; the *Caddy admin address* of the settings wins when it is filled in),
`Matcad__GeoIpUrl` changes where the GeoIP database comes from (empty: no downloads; see
*Country rules*).
No route can lead to Caddy's admin port (`2019`): it would publish the whole proxy config.

A config file on the volume that cannot be read (broken JSON) is never written over: Matcad
keeps a copy (`<name>.corrupt-<time>`), shows administrators which file it is, sends nothing
to Caddy and refuses changes to it until the file is fixed and Matcad restarted, or a backup
is restored. A refused change answers `409` with `{"error": "..."}` under `/api` (a `503` of
`/api/v1` keeps meaning "no API key"), and removing an app's route through `/api/bindings` is refused too
while `routes.json` cannot be read. Only `sequences.json` (the id counters) is milder: new
routes, DNS providers and authentications are refused, but the config still reaches Caddy.

## The `/data` volume

```
/data
├─ matcad.db        SQLite database (users, sessions, audit log, request log)
├─ matcad.db.pre-LeanRequestLog
│                   the database as it was before the update converted the request log (see Updating)
├─ logingest.offset how far Matcad has read Caddy's access log
├─ config/          JSON configuration (providers, routes with their app bindings, authentications, settings)
├─ matplatform/     MatPlatform's store (made only when it keeps something): the Connections area, and
│                   people.json - the role, permissions and quotas MatIdentity sent for each person at
│                   their last sign-in (a person's entry goes when their user is deleted)
└─ keys/            DataProtection keys (sessions, portal and known-device cookies survive restarts)
```

## Updating

`docker compose pull && docker compose up -d` brings both images. When you come from a version before the reworked
interface (the one with the live log and the settings tabs):

- **Update the Caddy image too.** Country rules need `matcad-caddy` with the GeoIP module. With an older Caddy
  image every route with a country rule answers **503** (everything else is served and every change still
  reaches Caddy) until the new `matcad-caddy` runs.
- **The first start converts the request log** to a leaner table (the time as a number, no bookkeeping columns). Every
  stored request is kept; on a large log the start takes a while. Before the conversion Matcad keeps a copy of the database
  as `/data/matcad.db.pre-LeanRequestLog` (about as large as the database, without its free pages; also for a database of
  Matcad 0.5.0 or earlier). The copy needs free disk space of about three times the used size of the database (the copy and
  the conversion after it); without that, or when the copy fails, Matcad starts all the same and its log says so - the way
  back then needs a copy of the data volume from before the update.
- **Then it rebuilds the database file once** (an SQLite `VACUUM`, so the retention can give freed space back to the
  disk from then on). It needs free disk space of about twice the used size of the database. When there is not that much,
  or the rebuild fails, Matcad skips it with a warning in its log and starts normally; the retention still deletes old
  requests, the file just does not shrink. Every later start tries again, and so does *Delete the stored requests* under
  *Settings -> Logs* (which leaves little to rebuild): free some space, then restart or delete the stored requests.

**Going back to an older image** needs that copy: an older Matcad started on the converted database deletes its whole
request log and stops recording requests. To go back, stop the `matcad` container, move `matcad.db` (and
`matcad.db-wal` / `matcad.db-shm` if they are there) aside, rename `matcad.db.pre-LeanRequestLog` to `matcad.db` and
start the older image. What changed in the database since the update (users, sessions, audit entries, requests) is
lost; the configuration (JSON) stays, but an older version ignores what it does not know - routes with a country rule
are then served without it. The Matcad image has no shell; use a small container on the volume for the files, for
example `docker run --rm -it -v matcad_matcad-data:/data busybox sh` (the volume is `<project>_matcad-data`). Once you
stay on the new version you can delete the copy.

The Matcad image itself is smaller now: it runs on the chiseled .NET image without a shell (so `docker exec ... sh`
into it no longer works) and carries no Caddy of its own - the Caddyfile import asks the running Caddy.

## Provisioning (for Mattiverse)

Mattiverse installs Docker apps and uses Matcad as its engine for routes,
certificates, DNS providers and logins: it writes them through the REST API, and
they stay visible and editable here. None of this is needed for normal use;
without these variables Matcad behaves exactly as described above.

| Environment variable | Effect |
|---|---|
| `Matcad__ApiKey` | Turns on the REST API (`/api/v1`, header `X-Api-Key`). Without a key the API answers `503`. |
| `MAT_API_KEY` | The key of the platform API (`/api/state`, `/api/configure`, `/api/actions`, `/api/bindings`, header `X-Api-Key`). Not set: the platform API takes `Matcad__ApiKey`, so Mattiverse needs one key only. Neither set: only a token of MatIdentity opens it, and nobody can bind an app. |
| `MAT_FRAME_ANCESTORS` | The addresses (origins) that may show Matcad in a frame, separated by spaces, such as `http://localhost:8030 https://mattiverse.example.com`: Mattiverse sets its own, so it can open Matcad in the window of its home screen. With it, answers carry `frame-ancestors 'self' <origins>` instead of `X-Frame-Options`; anything that is not an origin (a path, `*`) is left out. Not set: nobody may frame Matcad. |
| `MATIDENTITY_AUTHORITY` | The address of MatIdentity (`https://id.example.com`). Set: sign-in through MatIdentity (see below). Not set: the local sign-in only, as always. |
| `MATIDENTITY_CLIENT_ID` | The client of Matcad in MatIdentity. Default: `matcad`. |
| `MATIDENTITY_CLIENT_SECRET` | Its secret. |
| `MATIDENTITY_INTERNAL_URL` | Optional: where Matcad reaches MatIdentity from inside Docker (`http://matidentity:2300`); the browser keeps using `MATIDENTITY_AUTHORITY`. |
| `MATCAD_ADMIN_PASSWORD` | On the first start (no user yet) the `admin` login gets this password, the forced password change is skipped and the setup wizard counts as done, so a headless install is usable right away. It needs at least 8 characters (the rule of every Matcad password) and must not be `admin`; otherwise it is ignored with a warning and `admin` / `admin` applies as usual. It has no effect once a user exists. |

```bash
docker run -d -p 4433:4433 -v matcad-data:/data \
  -e Matcad__ApiKey=change-me -e MATCAD_ADMIN_PASSWORD=a-long-password \
  ghcr.io/real-ttx/matcad:latest
```

- **Health check:** `GET /healthz` answers `200` with `ok`, without a login and
  without a redirect to the login or setup page.
- **Status:** `GET /api/v1/status` returns `app` (`matcad`), `version` and
  `apiVersion` (`1`) next to the counts it always had.
- **Setup wizard:** `PUT /api/v1/settings` also takes `"setupCompleted": true|false`;
  `GET /api/v1/settings` returns it.
- **`managedBy`:** routes, DNS providers and authentications take an optional
  `"managedBy": "mattiverse"` on `POST`. It is stored in the config, returned by
  every `GET` and shown as a **Managed by Mattiverse** badge in the lists
  ("Created by Mattiverse. Manual changes may be overwritten."). Leave the field out
  of an update to keep the stored value, send `""` to clear it. Editing the object in
  the UI keeps it.
- **DNS provider secrets:** `GET /api/v1/providers` (and the answer of the `POST`) shows every
  secret credential as `"(hidden)"` (the fields the type marks `secret` in `/api/v1/provider-types`; for
  a type Matcad does not know, every key that contains key, secret, password or token). Sent back
  on `POST /api/v1/providers` with the `id`, `"(hidden)"` keeps the stored value of that key; a new
  provider (or a key the provider does not have) refuses it with `400`.
- **Testing a DNS account:** `POST /api/v1/providers/test` answers `{ok, message, reason}`: `reason`
  is `credentials` (the provider refused the account, or a field is missing), `unreachable` (the
  provider could not be asked: network, timeout, 5xx, rate limit, maintenance), `untested` (no
  test for this type, `ok` is `null`) or `null` when `ok` is true. Capability `providerTestReason`.
- **Why a certificate is missing:** `GET /api/v1/certificates` also has `problems`:
  `[{host, error, at}]`, the last failure Caddy logged for each name of the current plan (a host
  or `*.domain`), in plain words; a later success clears it. Capability `certificateReasons`.

### Platform API and sign-in through MatIdentity

Matcad speaks the platform contract of the Mat apps (MatDesign `docs/PLATFORM.md`,
shared code in `src/Matcad/MatPlatform/`, a copy of MatPlatform 2.4.0, contract 2), next to the
engine API above, which does not change:

| Endpoint | Access | What |
|---|---|---|
| `GET /api` | anonymous | the description: pages, tiles, settings, buttons, roles (`admin`, `user`), what Matcad provides (`web.route`) and uses (`identity.oidc`, optional) |
| `GET /api/health` | anonymous | `ok` / `degraded` / `down` with the checks `database`, `caddy` (degraded while Caddy does not answer or refused the last config), `config` (only when a config file could not be read: degraded, nothing is pushed to Caddy unless it is only `sequences.json`), `administrators` (only when there is none: degraded) and `geoip` (only while a country rule is in effect: degraded while the GeoIP database is missing or Caddy refused the rules); `503` only for `down` |
| `GET /api/state[/{key}]` | key or token | the values of the tiles |
| `GET`/`PUT /api/configure` | key or token | the few settings |
| `POST /api/actions/{id}` | key or token | the buttons |
| `GET /api/bindings`, `PUT`/`DELETE /api/bindings/web.route/{app}` | key only | the routes that make apps reachable (see below) |
| `GET /api/connections` | key or token | what the Connections page shows, as JSON |
| `GET /api/widgets/{id}` | key or token | the rows of a list widget (Matcad has none: `404`) |
| `GET /api/quotas/{subject}` | key or machine token | what a person uses of the quotas (Matcad sets none: always `404`; a person's token gets `403`) |

- **Tiles:** active routes (with how many are switched off), hosts whose upstream could
  not be reached in the last hour (Caddy answered `502`/`504`, from the access log; no value,
  "Request log off", while both logs are switched off),
  certificates Caddy manages, the next certificate expiry (warning under 14 days,
  error under 3), certificate errors (its text names the first one with the reason Caddy logged, such as
  `*.example.org: DNS challenge: timed out waiting for record to fully propagate (and 1 more)`, and a failure Caddy logged
  for a certificate the check has not seen yet counts too), DNS providers and Caddy's state (admin API
  reachable, last config taken). The certificates are checked by a TLS handshake with
  Caddy for each of them every six hours, on request, and 30 seconds after a change of the
  routes brought a new one (`Matcad__Caddy__TlsAddress`, default: the host of the admin API
  on port 443).
- **Settings:** base domain, Matcad host, ACME e-mail address, login portal mode (the
  same values as *Settings -> General*; the ACME e-mail address is under *Settings -> Caddy*).
- **Buttons:** open Matcad, Routes, Certificates, *Push the config to Caddy again*,
  *Check the certificates now*.
- **Health check:** the image's `HEALTHCHECK` asks `/api/health` (`dotnet Matcad.dll
  --healthcheck`); an unreachable Caddy is `degraded`, so Matcad is not restarted for
  it. `/healthz` stays the plain liveness probe.

**Making apps reachable: the capability `web.route`.** Matcad provides `web.route` to the
other apps: a binding is a route to the app, from a name of the domain (`host`) or, for a
Mattiverse without a domain, from a port of its own on Caddy (`port`). A broker
(Mattiverse) binds each app it installs with the platform key:

```http
PUT /api/bindings/web.route/matdrive
X-Api-Key: <MAT_API_KEY>

{ "version": 1, "managedBy": "mattiverse",
  "consumer": { "name": "MatDrive", "internalUrl": "http://mattiverse-matdrive-web:4810" },
  "params": { "host": "drive.example.com" } }

200 { "variables": { "MAT_PUBLIC_URL": "https://drive.example.com" } }
```

Without a domain:

```http
PUT /api/bindings/web.route/matdrive
X-Api-Key: <MAT_API_KEY>

{ "version": 1, "managedBy": "mattiverse",
  "consumer": { "name": "MatDrive", "internalUrl": "http://mattiverse-matdrive-web:4810" },
  "params": { "port": "8101", "publicHost": "nas.local" } }

200 { "variables": { "MAT_PUBLIC_URL": "http://nas.local:8101" } }
```

- The parameters are texts. Send `host` **or** `port`, not both (`400` on `port`):
  - `host`: a name of a domain (no IP address, wildcard, scheme, path or port).
  - `port`: `1024` to `65535`; `2019` (and `80`, `443`) are Caddy's own and refused (`400`).
    Caddy gets a server of its own on that port (`port_<n>`, listening on `:<n>`, plain HTTP,
    no host matching); the app's container publishes no port itself, the broker publishes
    this one on the `caddy` container. `publicHost` (optional, only with `port`) is the name
    or IP address the browser uses for the machine (`nas.local`, `192.168.1.20`,
    `localhost`, `fd00::20`): no scheme, path or port (`400` on `publicHost`).
- The route goes to the app's `internalUrl` (http or https, no path), is named after the app,
  carries `managedBy` and is built and checked like a route of the REST API; then the config
  goes to Caddy. A host route's certificate is Matcad's as for any route (the wildcard
  certificate when one covers the name). When Caddy is not reachable the route is stored
  anyway and reaches Caddy with the next push (the binding holds; Matcad logs it).
- `MAT_PUBLIC_URL` is `https://<host>`, or `http://<host>` for a development name under
  `.localhost`; for a port `http://<publicHost>:<port>` (an IPv6 address in brackets:
  `http://[fd00::20]:8101`). A port without `publicHost` has no public address: the answer
  carries `"MAT_PUBLIC_URL": ""`, which means "not set" (Matcad does not know the name the
  browser uses, and `localhost` would be wrong).
- **One route per app:** the route remembers the app it belongs to. The same request twice is
  one route; a new `host` or `port` moves it, also from a host to a port when the domain is
  removed and back when it comes; what an administrator added to it (an authentication,
  guards, options, switched off) stays. A route with locations (paths of their own) cannot
  become a port route: `409` on `port` until they are removed.
- **Routes that were there before:** a route for the host or port that the same tool made
  (`managedBy` equal, no app yet: what Mattiverse made through `/api/v1` before the bindings)
  becomes the binding. A route made by hand (no `managedBy`), by another tool or bound to
  another app is never taken over: `409` with `{"errors": {"host": "..."}}` (or `"port"`),
  nothing changes. A missing or invalid `host`, `port` or address is `400`.
- `GET /api/bindings` lists the bound apps (app, name, `managedBy`, since);
  `DELETE /api/bindings/web.route/matdrive?managedBy=mattiverse` removes the route (and the
  port's server), but only one that `managedBy` manages (`404` otherwise; without
  `managedBy`, any; `409` while `routes.json` cannot be read).
- `/api/v1`: a bound route is a route like any other there, and an update of it through
  `/api/v1` or the route page keeps it bound. Its JSON has the added field `binding`: the app
  whose binding it is (`"matdrive"`), `null` for every other route, so a tool that cleans up
  its own routes by `managedBy` can leave the bindings alone.

**Connections** (*Administration -> Connections*, administrators): the Connections area of the
platform contract. It shows what Matcad uses (sign-in through MatIdentity, set by the
`MATIDENTITY_*` variables) and what it offers: the apps bound to `web.route`, who manages
each, and *Remove*. *Connect an app by hand* asks for a name only, and a route needs a host
or a port and the app's address: Matcad refuses it with that message. Without Mattiverse, add
the route on the Routes page. *New key* of a bound app changes nothing (a route has no key) and
shows its `MAT_PUBLIC_URL`.

**Sign-in through MatIdentity** (only with `MATIDENTITY_AUTHORITY`): the sign-in page
goes straight to MatIdentity and comes back signed in (redirect address
`/signin-oidc`, signed-out address `/signout-callback-oidc`, back-channel logout
`POST /signout-backchannel`). A person is matched by
the claim `sub`; the first sign-in creates a user without a password (with the
person's e-mail address when no other account uses it). A backup carries the link. An account
whose user name or e-mail address is the person's e-mail address (or preferred user name) is **not**
taken over by the name alone: the person signs in once with that account's password
(`/Login?local=1&link=1`, with a Cancel button) and only then is it connected. When
MatIdentity gives Matcad's role (claim `role`: `admin` or `user`) the user follows it
at every sign-in, but the last admin is never demoted. The sign-out ends the session
at MatIdentity too. When the person signs out at MatIdentity (or an administrator ends
their sessions there), MatIdentity posts a signed logout token to `/signout-backchannel`:
Matcad deletes the session that began with its `sid` (with `sub` alone every session of
the linked user), writes it to the audit log, and the next request of that browser lands
on the sign-in page.

**The local way in stays:** `/Login?local=1` shows the local form at any time. Matcad
is often the proxy in front of MatIdentity itself; when MatIdentity cannot be reached,
the sign-in page falls back to the local form after at most ten seconds, so the admin
always gets in with its password.

## How it is built

- **matcad**: ASP.NET Core 10 (Razor Pages), UI on port 4433, on the chiseled .NET image (no shell). Configuration is
  stored as **JSON**, its own state (users, sessions, request logs) in **SQLite**
  (EF Core migrations, PascalCase names) - both on the data volume.
- **caddy**: a custom build (via `xcaddy`, Caddy 2.11.9) with the DNS modules, caddy-l4 (TLS passthrough) and
  caddy-maxmind-geolocation compiled in, at pinned versions. Matcad
  generates the full Caddy JSON config and pushes it through the **admin API** on
  every change and at startup, so Caddy always reflects the UI.
- Caddy writes JSON access logs (without headers) to a shared volume; Matcad tails them into a lean SQLite
  table (time, host, method, path without query, status, duration, client, country, the rule that refused it) and streams new entries
  to the dashboard and the live log over **Server-Sent Events** - each only while it is switched on.
- The interface is server-rendered with a little plain JavaScript - **no build step**.
  It is built on **MatUi**, the toolkit of the Mat apps' design system (MatDesign): the airy look with rounded cards and soft shadows, light and dark, a drawer menu on
  phones. The toolkit is copied into `src/Matcad/wwwroot/matui`; `scripts/update-matui.ps1` brings a newer one.
- Images are **multi-arch** (`linux/amd64` + `linux/arm64`), cross-compiled so both
  build without emulation.

## Development

```bash
# dev stack: local build, a whoami test upstream, Caddy admin on :2019
./scripts/deploy.ps1
```

- UI: <http://localhost:4433>
- Caddy admin (dev only): <http://localhost:2019/config/>
- Tests: `dotnet test tests/Matcad.Tests` (unit tests plus the whole app started in memory)

The DNS modules of the Caddy image are listed twice: in `.env` (`CADDY_DNS_MODULES`, for local builds and
`scripts/deploy.ps1`) and in `.github/workflows/release.yml` (`env.CADDY_DNS_MODULES`, for the published image) -
add more from <https://github.com/caddy-dns> to both and rebuild.
The Caddyfile import asks that Caddy (`POST /adapt` of its admin API), so the
Matcad image needs no Caddy of its own.

## Branches and versioning

| Branch | Purpose |
|---|---|
| `main` | Release - a version tag (`v0.9.1`) builds and publishes the images to GHCR |
| `dev` | Development |

`Major`/`Minor`/`build` live in [`version.json`](version.json). Publishing to GHCR
happens on a version tag via GitHub Actions.
