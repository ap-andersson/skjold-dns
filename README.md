# SkjoldDNS

A small, clean DNS sinkhole for your home network, in the spirit of Pi-hole, built from the start to run on two or more machines. *Skjold* is Norwegian for shield.

- **Blocks ads and trackers** using the same lists as Pi-hole: hosts files, plain domain lists and Adblock-style (`||domain^`) lists.
- **Your own domains:** block or allow exact domains, whole domains with their subdomains, or regular expressions. Allowing always wins.
- **Local DNS:** give devices on your network names (A and AAAA records), with matching reverse lookups.
- **Remembers answers:** a response cache that respects each answer's TTL, refreshes popular answers before they expire, and has an optional minimum like Pi-hole's.
- **Looks behind aliases:** a domain is also stopped when its answer is a CNAME to a stopped domain.
- **Several instances:** one primary where you make changes, and any number of replicas that join it with a one-time code and copy its lists, domains, settings and password. Every instance keeps its own copy, so DNS keeps working when another one is down.
- **API first:** everything the web UI does goes through a documented REST API (OpenAPI at `/openapi/v1.json`).
- **Built-in stats:** the query log, a timeline, top domains and devices.
- **Runs in Docker:** one small container (no shell), with data in one volume.

It forwards queries to upstream resolvers, such as your router or 1.1.1.1. Apart from your local names, it is not a recursive or authoritative DNS server, and it does no DHCP.

## Quick start (Docker)

```sh
docker compose up -d --build
```

Then:
- Open `http://<host>:8080`, choose **Start a new setup** and an admin password. DNS already works before that, but the UI and API stay locked until a password is set.
- Point a device's DNS (or your router's DHCP DNS setting) at `<host>`.
- A fresh install starts with the StevenBlack list and the upstreams 1.1.1.1 and 9.9.9.9. You can change both in the UI.

> **Client IPs:** with Docker bridge networking, queries may all appear to come from the Docker gateway. If you want per-device stats, use host networking; see the comments in `compose.yaml`.

### Configuration

Most things are configured in the UI or through the API. A few startup options are set as environment variables:

| Variable | Default | Meaning |
|---|---|---|
| `Skjold__DataDir` | `/data` (in Docker) | Database and downloaded lists |
| `Skjold__Dns__Port` | `53` | DNS port (UDP and TCP) |
| `Skjold__Dns__Address` | `::` | Address to listen on (`::` = all, IPv4 and IPv6) |
| `ASPNETCORE_HTTP_PORTS` | `8080` | Web UI and API port |
| `Skjold__InstanceName` | host name | First start only |
| `Skjold__DefaultUpstreams__0`, `__1`, … | `1.1.1.1`, `9.9.9.9` | First start only |
| `Skjold__AdminPassword` | – | Sets the admin password if none is set yet (skips the first-run screen) |
| `Skjold__ResetAdminPassword` | `false` | `true` clears the password at start, so you can set a new one. Remove it again afterwards. Ignored on a replica: reset it on the primary |

## Logging in and API keys

- The web UI asks for the admin password and then remembers you for 30 days. Changing the password (Settings) logs out every other browser.
- After 5 wrong passwords, an address has to wait 30 seconds between attempts.
- For scripts and dashboards, create an **API key** in Settings: *read only* (stats, query log, settings) or *full access*. The key is shown once. Send it as `Authorization: Bearer skj_…`. Keys can't change the password or manage keys.
- Forgot the password? Start once with `Skjold__ResetAdminPassword=true`, set a new one in the UI, and remove the variable again. Lists, rules and settings are kept.
- Without a password or key, only DNS, `/api/health` and the API description (`/openapi/v1.json`) are reachable.
- Everything travels as plain HTTP, so on an untrusted network put SkjoldDNS behind a reverse proxy with TLS.

## Privacy

Settings → Privacy decides what the query log records, for every instance:

- **Show and record everything** (the default).
- **Hide domains:** entries keep the time, the device, the result and how long it took, but not the domain. Rules and local records that matched aren't named either, since they name the domain.
- **Hide domains and clients:** also leaves out which device asked.

Counts, charts and percentages on the overview keep working at every level. Changing the level affects new entries only. To clean up what's already recorded, use **Remove domain data**, **Remove domain and client data** or **Clear all logs**. These run on every instance; an instance that's offline runs them when it's back. Removed data is overwritten in the database file, not just unlinked. Each instance deletes entries older than its history setting (Instances page, 7 days by default).

## Two or more instances

Every machine uses the same compose file. Then:

1. Set up the first one as usual: open its web page and choose **Start a new setup**. It becomes the primary.
2. On the primary, open **Instances** and choose **Add an instance**. It shows its address and a join code like `7KQF-M2XD-9RTB`, which works once and for 10 minutes.
3. On the new machine, open its web page, choose **Join an existing setup**, and enter the address and the code. It copies the primary's lists, rules, local DNS, settings, password and API keys, and logs you in.
4. Hand out both DNS servers to your devices (usually in your router's DHCP settings).

The password and API keys are the same on every instance. You can make changes on any instance:

- Each replica keeps a live connection to the primary. A change is saved on the primary (a replica passes it on) and pushed to every instance at once, usually within a few milliseconds on a LAN.
- The UI waits up to 2 seconds for the other instances to confirm, then says where the change applies: "On all 3 instances", or "On 2 of 3 instances. skjold-2 is offline and catches up when back."
- "Pause blocking for 5 minutes" pauses every instance until the same moment. The Instances page warns when an instance's clock is more than 2 seconds off.
- When the primary can't be reached, DNS keeps working everywhere with the current settings, but changes fail with a clear message until it's back.

Each instance downloads lists and keeps its query log by itself.

- **Remove** an instance on the primary's Instances page: it stops getting changes, and its page says so. DNS on it keeps running with what it has.
- **Leave the group** on a replica: it keeps its copy and is managed on its own from then on.
- An instance that is already set up (and has no members) can also join another one from its Instances page. Its own configuration is replaced; the query history stays.
- **Make this the primary** (on a replica's Instances page) moves the primary role, for example before taking the old primary down, or when it has died. The other instances follow within seconds; instances that are down follow when they come back.
  - If the old primary is reachable, it hands over and becomes a replica right away.
  - If it was down, it learns about the new primary when it comes back. It then shows a banner, keeps answering DNS with its own settings and refuses changes, until you choose **Rejoin as a replica** (its settings are replaced by the new primary's) or **Leave the group**.
- The instances talk plain HTTP. Joining sends the group's password hash and key hashes to the new instance, so do it on a network you trust.

## API

Every endpoint is listed at `/openapi/v1.json`. With an API key in `$KEY`, a few examples:

```sh
alias curl='curl -H "Authorization: Bearer $KEY"'
curl localhost:8080/api/status
curl -X POST localhost:8080/api/rules -H 'content-type: application/json' \
     -d '{"type":"Block","match":"Wildcard","value":"tracker.example"}'
curl 'localhost:8080/api/check?domain=ads.example.com'
curl -X POST localhost:8080/api/blocking -H 'content-type: application/json' \
     -d '{"enabled":false,"durationSeconds":300}'
curl 'localhost:8080/api/querylog?status=Blocked&limit=20'
curl 'localhost:8080/api/stats/summary?hours=24'
curl -X POST localhost:8080/api/local-records -H 'content-type: application/json' \
  -d '{"name":"nas.home.example","address":"192.168.1.20"}'
curl localhost:8080/api/cache          # cache stats for this instance; DELETE empties it
```

With more than one instance, every change also answers with an `X-Skjold-Propagation` header: JSON with the config version and, per instance, `Applied`, `Pending` (connected, not confirmed within 2 s) or `Offline`.

## Development

You need the .NET 10 SDK and Node 22+.

```sh
# API + DNS (DNS on port 1053 in development, UI/API on http://localhost:5080)
dotnet run --project src/Skjold.Server

# Web UI with hot reload on http://localhost:5173 (proxies /api to :5080)
cd web && npm install && npm run dev

# Tests
dotnet test

# After changing the API: regenerate the TypeScript types (server must be running)
cd web && npm run gen:api

# Try it
dig @127.0.0.1 -p 1053 doubleclick.net
```

The project is laid out like this:

```
src/Skjold.Dns/      DNS wire format, filtering, list parsing, upstream forwarding, UDP/TCP listener
src/Skjold.Server/   ASP.NET Core host: REST API, SQLite storage, list updates, query log, stats, sync
web/                 React UI (Vite, TypeScript, TanStack Query, shadcn/ui, Recharts)
tests/               xUnit tests, including end-to-end DNS over real sockets, joining and primary/replica sync
```

See [PLAN.md](PLAN.md) for decisions, design notes and what's next.

## License

MIT
