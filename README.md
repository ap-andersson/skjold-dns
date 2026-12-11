<p align="center">
  <img src="web/public/logo.svg" alt="SkjoldDNS logo" width="140">
</p>

<h1 align="center">SkjoldDNS</h1>

<p align="center">
  A DNS sinkhole for your home network, built to run on two or more machines in sync.
</p>

<p align="center">
  <a href="https://github.com/ap-andersson/skjold-dns/actions/workflows/ci.yml"><img src="https://github.com/ap-andersson/skjold-dns/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
  <a href="https://github.com/ap-andersson/skjold-dns/pkgs/container/skjold-dns"><img src="https://img.shields.io/badge/image-ghcr.io-2496ED?logo=docker&logoColor=white" alt="Container image"></a>
</p>

---

A DNS sinkhole for your home network, in the spirit of Pi-hole: it stops ads and trackers for every device by answering their DNS questions. It's built from the start to run on two or more machines that stay in sync, so the network keeps working when one of them is down. *Skjold* is Norwegian for shield.

- **Blocks ads and trackers** with the same lists as Pi-hole: hosts files, plain domain lists and Adblock-style (`||domain^`) lists.
- **Your own domains:** block or allow exact domains, domains with all their subdomains, or regular expressions. Allowing always wins.
- **Looks behind aliases:** a domain is also stopped when its answer is a CNAME pointing to a stopped domain.
- **Keeps Firefox and Apple devices on it:** answers their checks so Firefox doesn't switch to its own DNS over HTTPS and iCloud Private Relay doesn't take lookups past it, like Pi-hole does.
- **Local DNS:** give devices on your network names, with matching reverse lookups.
- **Fast answers:** a cache that respects each answer's TTL and refreshes popular answers before they expire.
- **Keeps working when the router hiccups:** identical questions share one upstream question, a lost packet is sent again, and when no upstream answers, a recent answer from the cache is given instead of an error.
- **Two or more instances:** join a new machine with a one-time code. Changes made on any instance reach the others within milliseconds, and any instance can take over as the primary.
- **Privacy you choose:** record everything, hide domains, or hide domains and devices, and clean up what's already recorded.
- **Stats:** a live query log, a timeline, and top domains and devices, for one instance or all of them added up.
- **A log in plain words:** starts, changes and problems (an upstream that stopped answering, a replica that lost the primary), with when each began and ended, and a dot in the menu for new warnings.
- **Firefox extension:** pause blocking and see the share stopped today from the toolbar.
- **API first:** everything the web UI does goes through a documented REST API, with API keys for scripts and dashboards.
- **Small:** one container with no shell, running as a non-root user, with all data in one volume.

SkjoldDNS forwards questions to upstream resolvers, such as your router or 1.1.1.1. Apart from your local names, it isn't a recursive or authoritative DNS server, and it does no DHCP.

## Contents

- [Quick start](#quick-start)
- [Keep it on your home network](#keep-it-on-your-home-network)
- [Replacing Pi-hole](#replacing-pi-hole)
- [Configuration](#configuration)
- [Logging in and API keys](#logging-in-and-api-keys)
- [Privacy](#privacy)
- [HTTPS](#https)
- [The log](#the-log)
- [Two or more instances](#two-or-more-instances)
- [API](#api)
- [Firefox extension](#firefox-extension)
- [Troubleshooting](#troubleshooting)
- [How it works](#how-it-works)
- [Development](#development)
- [Roadmap](#roadmap)

## Quick start

You need Docker with Compose. Ports 53 (DNS) and 9443 (web UI) must be free on the host. Images are published for amd64 and arm64 (Raspberry Pi 4 and newer).

```sh
mkdir skjold-dns && cd skjold-dns
curl -LO https://raw.githubusercontent.com/ap-andersson/skjold-dns/main/compose.yaml
docker compose up -d
```

Where the data is kept (settings, lists, query log) is up to you:

- **In a Docker volume** (what `compose.yaml` does): nothing more to do. Docker gives the volume to the container's user.
- **In a folder next to `compose.yaml`**, easy to see and back up: create it and give it to the user the container runs as (1654) before the first start, then change the volume line to `./data:/data` (`./data:/data:Z` on Fedora/RHEL with SELinux):

  ```sh
  mkdir data && sudo chown 1654:1654 data
  ```

To build from source instead, clone the repository and replace `image:` with `build: .` in `compose.yaml`.

1. Open `https://<host>:9443` and accept the certificate warning (see [HTTPS](#https)), choose **Start a new setup**, and pick an admin password. DNS already works before this, but the web UI and API stay locked until a password is set.
2. Try it from another machine: `dig @<host> doubleclick.net` should answer `0.0.0.0`.
3. Point your devices at it. Usually that's the DNS server setting in your router's DHCP options, so every device picks it up.

A fresh install starts with the StevenBlack list and the upstreams 1.1.1.1 and 9.9.9.9. You can change both in the web UI. If your router redirects DNS traffic, read about [the forwarding loop](#queries-time-out-right-after-starting) before you start.

## Keep it on your home network

SkjoldDNS is made for a home network you trust, and it chooses ease of use over hardening. **Don't make it reachable from the internet:** no port forwards to ports 53 or 9443, and no public server without a firewall in front.

- **DNS answers anyone who can reach it.** There is no list of allowed clients; your network decides who gets there. Open to the internet, it becomes an *open resolver*: strangers use it, and attackers use it to flood other people with answers (DNS amplification).
- **HTTPS uses a certificate SkjoldDNS made itself,** so browsers warn once (see [HTTPS](#https)). The login throttle (5 wrong passwords, then 30 seconds between attempts per address) stops casual guessing, not a determined attacker.
- **A fresh instance belongs to whoever opens the web UI first,** until a password is set. Set the password right after starting it, or set `Skjold__AdminPassword` so there's never a window.
- **Each instance in a group can act as admin on the others** (it relays your changes). Protect every machine that runs SkjoldDNS, and its `data` folder, as well as you protect the password.

### Rate limit

So that one misbehaving device can't slow DNS down for everyone else, each device follows two rules (Settings → Rate limit):

- **At most 1000 queries per second** (the setting). Normal devices stay far below that, and short bursts such as a page load are fine.
- **At most a quarter of the room for waiting queries** (built in). Each instance has room for a set number of queries waiting for an upstream: 1024 by default, chosen per instance on the Instances page (512, 1024, 2048 or 4096). When an upstream stops answering, queries wait until they time out, and this rule keeps one device from taking more than a quarter of the room (256 by default), whatever the timeout is.

Queries that break a rule are answered with REFUSED, and the device shows up as *Rate limited* on the Queries page, at most once a minute. If every query reaches SkjoldDNS through one device, such as a router that forwards for the whole network, they all count as that device: raise the limit, or set it to 0 to turn both rules off.

## Replacing Pi-hole

SkjoldDNS uses the same ports, so the two can't both run on one machine.

1. Note Pi-hole's upstream DNS servers (Settings → DNS), its lists, and its local DNS records.
2. Stop Pi-hole: `docker compose stop` in its folder. Leave it there, so you can go back with `docker compose start`.
3. Start SkjoldDNS. If Pi-hole served its web UI on port 80, map `"443:9443/tcp"` in `compose.yaml` and open `https://<host>` without a port.
4. Set the same upstreams (Settings → Upstream DNS), add your lists (Lists), and add your local records (Local DNS). Pi-hole's list URLs work as they are.

If Pi-hole forwarded to your router, use the router's address as SkjoldDNS's upstream too. To have it right from the first start, set `Skjold__DefaultUpstreams__0`.

## Configuration

Most settings live in the web UI and the API, and are shared by every instance. A few startup options are environment variables:

| Variable | Default | Meaning |
|---|---|---|
| `Skjold__DataDir` | `/data` (in Docker) | Database and downloaded lists |
| `Skjold__Dns__Port` | `53` | DNS port (UDP and TCP) |
| `Skjold__Dns__Address` | `::` | Address to listen on (`::` means all, IPv4 and IPv6) |
| `ASPNETCORE_HTTPS_PORTS` | `9443` | HTTPS port for the web UI and API inside the container (see [HTTPS](#https)) |
| `ASPNETCORE_HTTP_PORTS` | *(none)* | Set to `8080` to also serve plain, unencrypted HTTP. Instances still only join each other over HTTPS. |
| `Skjold__InstanceName` | host name | Name shown in the UI. First start only; rename on the Instances page |
| `Skjold__DefaultUpstreams__0`, `__1`, … | `1.1.1.1`, `9.9.9.9` | Upstreams. First start only; change them under Settings |
| `Skjold__SeedDefaultAdlists` | `true` | Add the StevenBlack list on first start |
| `Skjold__AdminPassword` | – | Sets the admin password if none is set yet, skipping the first-run screen |
| `Skjold__ResetAdminPassword` | `false` | `true` clears the password at start so you can set a new one. Remove it again afterwards |

The web UI's **Settings** page has tabs for upstream DNS, the cache, how blocked domains are answered, the [rate limit](#rate-limit), privacy, and the password and API keys. The **Instances** page holds what belongs to one machine: its name, its address, how many days of query history it keeps (7 by default), and how many DNS questions it handles at once (1024 by default; more uses a little more memory, at most about 40 MB at 4096).

## Logging in and API keys

- The web UI asks for the admin password and then remembers you for 30 days. Changing the password logs out every other browser.
- After 5 wrong passwords, an address has to wait 30 seconds between attempts.
- For scripts, dashboards and home automation, create an **API key** under Settings → Password & API keys. A key is either *read only* (stats, query log, settings) or *full access*. It's shown once. Send it as `Authorization: Bearer skj_…`. Keys can't change the password, manage keys, or add and remove instances; those need a login.
- Without a password or key, only DNS, `/api/health` and the API description (`/openapi/v1.json`) are reachable.
- Forgot the password? Start once with `Skjold__ResetAdminPassword=true`, set a new one in the web UI, and remove the variable again. Lists, rules and settings are kept.
- The web UI and API are HTTPS only. See [HTTPS](#https).

## Privacy

Settings → Privacy decides what the query log records, on every instance:

- **Show and record everything** (the default).
- **Hide domains:** an entry keeps the time, the device, the result and how long it took, but not the domain. A matching rule or local record isn't named either, since its name is the domain.
- **Hide domains and clients:** also leaves out which device asked.

Counts, charts and percentages keep working at every level; the overview leaves out the top lists a level keeps empty. A new level applies to new entries only. To clean up what's already recorded:

| Button | Effect |
|---|---|
| **Remove domain data** | Entries stay, without domains. Stats keep their numbers |
| **Remove domain and client data** | Entries stay, without domains or devices |
| **Clear all logs** | Deletes every entry. The overview's numbers start over, since they're counted from the log |

Cleanups run on every instance. An instance that's offline runs them when it's back. Removed data is overwritten in the database file, not just unlinked. Each instance also deletes entries older than its history setting.

Questions about your own network (which device has a private address, or bare names like `nas`) are never sent to public upstreams; see [Answering a question](#answering-a-question).

## HTTPS

On first start each instance makes its own certificate (kept in its `data` folder as `https.pfx`, valid for 20 years) and serves the web UI and API over HTTPS on port 9443. No domain name or Let's Encrypt needed, but no authority vouches for it either, so each browser warns the first time. To check that you reached the right machine, compare the certificate's SHA-256 fingerprint in the browser's certificate details with the one on the **Instances** page, then accept it.

There is no plain HTTP unless you turn it on (`ASPNETCORE_HTTP_PORTS`), so the password and session never cross the network unencrypted. From scripts, use `curl -k` (skip the certificate check, fine on your own machine) or `curl --cacert` with the certificate exported from the browser.

Instances talk to each other over HTTPS and *pin* each other's certificates: each one's fingerprint is part of the group's member list, and an instance refuses any other certificate, even one a browser would trust. Keep the `data` folder when you update or move an instance: a new certificate means the others won't talk to it until it joins again.

## The log

The **Log** page tells you what happened, in sentences rather than the raw server log, kept for 30 days:

- **Errors** need you: no upstream answers, a replica can't reach the primary for more than 2 minutes, the query log can't be written, a list fails 3 times in a row, or something unexpected went wrong.
- **Warnings** are odd but handled: one upstream down while the others answer, a device hitting the rate limit, a list download failing once, an instance not heard from for 2 minutes, the server too busy to take more questions.
- **Info** is everything normal: starts and stops, instances joining and leaving, lists updated, settings changed, blocking paused, the password changed, API keys created or revoked.

A problem that goes on is one entry with a start, an end and how many times it happened, not a line per query. "Going on now" at the top lists the ones that haven't ended. Each instance keeps its own log; with two or more instances the page can show all of them together. A dot next to **Log** in the menu means there are warnings or errors you haven't looked at yet (remembered per browser). Scripts can read it at `GET /api/events`.

## Two or more instances

Run SkjoldDNS on two machines, and your network keeps its DNS (and its blocking) when one of them reboots or breaks. Every machine uses the same `compose.yaml`.

1. Set up the first machine as in the [quick start](#quick-start). It becomes the **primary**.
2. On the primary, open **Instances** and choose **Add an instance**. It shows its address (like `https://192.168.1.2:9443`), a join code like `7KQF-M2XD-9RTB`, which works once and for 10 minutes, and its certificate fingerprint.
3. On the new machine, open the web UI, choose **Join an existing setup**, and enter the address and the code. It shows the certificate it found there: check that it's the one the primary shows, then join. The new machine copies the lists, rules, local DNS, settings, password and API keys, and logs you in.
4. Give your devices both DNS servers, usually in your router's DHCP settings.

### How it behaves

- **Change anything anywhere.** Each replica keeps a live connection to the primary. A change is saved on the primary (a replica passes it on) and pushed to every instance, usually within a few milliseconds.
- **You see where a change landed.** The web UI waits up to 2 seconds for the other instances to confirm, then says "On all 3 instances" or "On 2 of 3 instances. skjold-2 is offline and catches up when it's back."
- **Pausing is shared.** "Pause blocking for 5 minutes" pauses every instance until the same moment. The Instances page warns when a machine's clock is more than 2 seconds off.
- **DNS never waits for the primary.** Every instance answers from its own copy. When the primary is down, DNS keeps working everywhere; only changes fail, with a message saying why.
- **Lists and logs are local.** Each instance downloads lists and keeps its query log by itself. The overview can still show one instance or all of them added up: the instance you're browsing asks the others when the page loads, and names any that don't answer.

### Changing the group

- **Make this the primary** (on a replica's Instances page) moves the primary role, for example before taking the old primary down for good. The other instances follow within seconds, and ones that are down follow when they come back.
  - If the old primary is reachable, it hands over and becomes a replica at once.
  - If it was down, it notices the new primary when it comes back. It keeps answering DNS with its own settings but refuses changes, and shows a banner until you choose **Rejoin as a replica** (taking the new primary's settings) or **Leave the group**.
- **Remove** an instance on the Instances page: it stops getting changes and its page says so. DNS on it keeps running with what it has.
- **Leave the group** on a replica: it keeps its copy and is managed on its own from then on.
- An instance that's already set up (and has no members) can join another group from its Instances page. Its configuration is replaced; its query history stays.

The instances talk plain HTTP. Joining sends the group's password hash and API key hashes to the new instance, so do it on a network you trust.

## API

Every endpoint is described at `/openapi/v1.json`. A few examples, with an API key in `$KEY`:

```sh
# -k: skip the certificate check (SkjoldDNS made its own certificate; see HTTPS)
alias curl='curl -k -H "Authorization: Bearer $KEY"'

curl https://localhost:9443/api/status                   # blocking state, lists, cache
curl 'https://localhost:9443/api/check?domain=ads.example.com' # would it be blocked, and by what?
curl 'https://localhost:9443/api/querylog?status=Blocked&limit=20'
curl 'https://localhost:9443/api/stats/summary?hours=24'

curl -X POST https://localhost:9443/api/rules -H 'content-type: application/json' \
     -d '{"type":"Block","match":"Wildcard","value":"tracker.example"}'
curl -X POST https://localhost:9443/api/blocking -H 'content-type: application/json' \
     -d '{"enabled":false,"durationSeconds":300}'      # pause blocking for 5 minutes
curl -X POST https://localhost:9443/api/local-records -H 'content-type: application/json' \
     -d '{"name":"nas.home.example","address":"192.168.1.20"}'
curl -X DELETE https://localhost:9443/api/cache          # empty this instance's cache
curl -X POST 'https://localhost:9443/api/adlists/update?wait=true' # download all lists again now
```

With more than one instance, a change also answers with an `X-Skjold-Propagation` header: JSON with the config version and, for each instance, `Applied`, `Pending` (connected, but not confirmed within 2 seconds) or `Offline`.

## Firefox extension

[`extension/`](extension/) has a small Firefox extension: a toolbar button to pause blocking for a while (like the switch at the top of the web UI) and the share of questions stopped in the last 24 hours. It talks to the API with a full access key. See its [README](extension/README.md) for setting it up and signing it.

## Troubleshooting

### Port 53 is already in use

Something else answers DNS on the host: often Pi-hole, or `systemd-resolved` on Ubuntu and Fedora. See which with `sudo ss -lntup | grep ':53 '`. For Pi-hole, see [Replacing Pi-hole](#replacing-pi-hole). For `systemd-resolved`, set `DNSStubListener=no` in `/etc/systemd/resolved.conf` and restart it.

### Queries time out right after starting

Look for `Dropping UDP query: too many queries in flight` in `docker logs skjold`. That's a forwarding loop. Many routers (OPNsense, pfSense and others) can catch DNS traffic to outside servers such as 1.1.1.1 and send it to the local DNS server, which is now SkjoldDNS. SkjoldDNS then ends up asking itself.

Use your router as the upstream (Settings → Upstream DNS), or exempt the SkjoldDNS machines from the router's redirect. On a fresh install, set `Skjold__DefaultUpstreams__0` to the router's address before the first start.

### "unable to open database file"

The container runs as user 1654 and must be able to write its data folder.

- **Named volume** (the default in `compose.yaml`): Docker handles this.
- **Folder on the host** (`./data:/data`): it must belong to 1654, for example `sudo chown 1654:1654 data`.
- **SELinux** (Fedora, RHEL): also add `:Z` to the mount, as in `./data:/data:Z`.

### Every query comes from the same address

With Docker's bridge network, IPv4 clients normally show their real addresses, but IPv6 clients (and some Docker setups) show up as the Docker gateway. For real addresses everywhere, use host networking: see the comments in `compose.yaml`.

## How it works

### Answering a question

1. **Local DNS records** answer first. A name with local records is answered for every type (no data for types it doesn't have), so it never leaks upstream. Each A/AAAA record also answers the reverse (PTR) lookup for its address.
2. **Firefox and iCloud Private Relay:** both ask the network before going around its DNS. Firefox asks `use-application-dns.net` before turning on its own DNS over HTTPS, and Apple devices ask `mask.icloud.com` before using iCloud Private Relay. SkjoldDNS answers "doesn't exist", which tells them to keep using it, so blocking works for them too (Pi-hole does the same). This also applies while blocking is paused. Each one can be turned off under Settings → Blocking. Someone who turns on DNS over HTTPS in Firefox's own settings still gets it.
3. **Blocking:** your own rules and the lists. An allow match always beats a block match. Blocked questions get `0.0.0.0` / `::` (other types get no data), or NXDOMAIN if you prefer.
4. **Questions about your own network stay on it:** reverse lookups of private addresses (192.168.x.x, 10.x.x.x, 172.16–31.x.x, 100.64–127.x.x, link-local, fd00::/8 and so on) and names without a dot, such as `nas`, go only to upstreams that are on your network, like your router (which knows its DHCP names). With no such upstream, SkjoldDNS answers "doesn't exist" itself, and the query log shows *Kept private*. Public resolvers can't answer these anyway and would only learn your addresses. You can turn this off under Settings → Upstream DNS.
5. **The cache**, then the **upstreams**: most questions go to the fastest, picked at random weighted by speed so the others keep being measured, and one that stops answering is skipped for 30 seconds (doubling up to 5 minutes) until one query finds it answering again. If they all seem down they're all tried anyway, with a timeout each. Settings → Upstream DNS shows how each one is doing. Each upstream query uses a fresh UDP socket and a random ID; a truncated answer is retried over TCP. If the answer contains a CNAME to a blocked domain, it's blocked.
   - Identical questions arriving at the same time are asked upstream once and all get that answer.
   - A question with no answer halfway through the timeout is sent once more, so a lost packet costs a moment rather than the whole timeout.
   - A SERVFAIL or REFUSED from one upstream is asked again at the next one.
   - An upstream that times out on a question isn't counted as down if it answered anything else meanwhile, or if it answers a quick check (the root's name servers). A resolver chasing a dead domain is slow on that name, not down.

Matching follows Pi-hole: plain and hosts-file list entries match exactly, Adblock-style `||domain^` entries match the domain and its subdomains. Your own rules are exact, wildcard (domain and subdomains) or regular expressions (.NET's non-backtracking engine, so a bad pattern can't hang it). Each list is its own frozen set, so the query log can say which list blocked a question and turning a list off needs no rebuild.

### Device names

The query log and the overview show a device's name above its address when one is known. Names come from your local DNS records, then from a reverse lookup at the upstreams on your own network: a router usually knows the names of the devices it gave addresses to. Public upstreams are never asked, so with only those, your local records are the only source. Answers are kept for an hour (ten minutes when there's no name). The device filter on the Queries page matches names too.

### The cache

Answers are kept as upstream sent them, keyed by name, type, class and EDNS flags, for the smallest TTL in the answer (min and max are settings). Negative answers live for their SOA's negative TTL, at most an hour; failures and truncated answers aren't cached. Blocking is checked before the cache, so list changes apply at once. An answer that's used in the last 10% of its life is refreshed in the background (prefetch). Each instance has its own cache, emptied when upstream or cache settings change.

When no upstream answers, an expired answer up to a day old is given instead, with a TTL of 30 seconds (RFC 8767). The query log shows it as *An old answer from Skjold's cache*, so a restarting router doesn't take the network down with it. A question no upstream could answer is answered SERVFAIL for the next 5 seconds without asking again (RFC 9520, as Unbound does), so an app retrying a broken domain doesn't hammer the upstream. Answers from the cache repeat the name exactly as it was asked, capital letters included.

TCP connections stay open until they've been quiet for 10 seconds, and several questions on one connection are answered side by side, each as soon as it's ready.

### Storage

One SQLite database for configuration and one for the query log and the event log, in the data folder, read with Dapper. The query log is written in batches from a queue, so DNS never waits for the disk; stats are SQL over the log. Downloaded lists are kept as files (with ETag/Last-Modified), so a restart doesn't need the network.

### Several instances

- The primary holds the configuration: settings, lists, rules, local records, the password hash, API key hashes and the member list. Every change raises a version.
- Each replica keeps a Server-Sent Events stream open to the primary (`/api/sync/events`) and gets the whole configuration (a few KB) on every change, then confirms the version it applied. Replicas open the connection, so the primary never needs to reach them.
- A change made on a replica is relayed to the primary with the replica's member credential, on behalf of the logged-in user.
- Members authenticate with a credential issued when they join (only its hash is stored). Every instance knows every member's hash, so after "Make this the primary" the others can check the new primary, and the stats of one instance can be read by another.
- Promotions raise a group *term*. The highest term wins, then the lowest instance id, so two primaries can't keep flipping. An old primary that comes back always asks before rejoining.

### Security notes

- The admin password is stored with PBKDF2-SHA256 (600,000 iterations); API keys and member credentials are random, and only their SHA-256 is stored.
- The UI uses an HttpOnly, SameSite=Strict cookie. Requests that change something also need an `X-Skjold` header (the UI sends it), which blocks cross-site form posts. API keys don't need it.
- Join codes can only be made by a logged-in admin, not with an API key: an instance that joins receives the password hash, the API key hashes and a member credential.
- Instances talk to each other over HTTPS with pinned certificates ([HTTPS](#https)). The web UI and API are HTTPS only. DNS answers every client that reaches it, which is fine on a home network you trust; see [Keep it on your home network](#keep-it-on-your-home-network).
- On a fresh instance, whoever opens the web UI first sets the password. Set `Skjold__AdminPassword` to avoid that.

## Development

You need the .NET 10 SDK and Node 22 or newer.

```sh
# DNS on port 1053, web UI and API on http://localhost:5080
dotnet run --project src/Skjold.Server

# Web UI with hot reload on http://localhost:5173 (passes /api on to :5080)
cd web && npm install && npm run dev

# Tests (DNS core, API, auth, sync and promotion, all in-process)
dotnet test

# After changing the API: regenerate the TypeScript types (the server must be running)
cd web && npm run gen:api

# Try it
dig @127.0.0.1 -p 1053 doubleclick.net
```

```
src/Skjold.Dns/      DNS wire format, filtering, list parsing, cache, upstream forwarding, UDP/TCP listener
src/Skjold.Server/   ASP.NET Core host: REST API, SQLite storage, list updates, query log, stats, sync
web/                 React web UI (Vite, TypeScript, TanStack Query, shadcn/ui, Recharts)
tests/               xUnit tests, including DNS over real sockets and several instances syncing
```

The TypeScript version is pinned to 5.9: `openapi-typescript` needs the TypeScript 5 API. The OpenAPI document marks every property as required, so the generated types don't make everything optional.

## Roadmap

Ideas, roughly in order of interest. None of them are promised.

- Your own certificate (for example from Let's Encrypt) instead of the one SkjoldDNS makes
- The primary serves downloaded lists to the replicas (fewer downloads, identical lists everywhere)
- Prometheus metrics endpoint
- DNS over HTTPS/TLS upstreams, and conditional forwarding (one domain to your router, the rest elsewhere)
- Local CNAME records
- Automatic primary failover
- Query log across all instances, like the overview
- Per-device and per-group rules
- Adlists from local files
- Query log: click a device or domain to filter, CSV export
- Interactive API docs on top of `/openapi/v1.json`
- A Docker health check (the image has no shell or curl), Native AOT, and fuzzing the DNS parser

## License

[MIT](LICENSE)
