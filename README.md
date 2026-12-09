# SkjoldDNS

A DNS sinkhole for your home network, in the spirit of Pi-hole: it stops ads and trackers for every device by answering their DNS questions. It's built from the start to run on two or more machines that stay in sync, so the network keeps working when one of them is down. *Skjold* is Norwegian for shield.

- **Blocks ads and trackers** with the same lists as Pi-hole: hosts files, plain domain lists and Adblock-style (`||domain^`) lists.
- **Your own domains:** block or allow exact domains, domains with all their subdomains, or regular expressions. Allowing always wins.
- **Looks behind aliases:** a domain is also stopped when its answer is a CNAME pointing to a stopped domain.
- **Local DNS:** give devices on your network names, with matching reverse lookups.
- **Fast answers:** a cache that respects each answer's TTL and refreshes popular answers before they expire.
- **Two or more instances:** join a new machine with a one-time code. Changes made on any instance reach the others within milliseconds, and any instance can take over as the primary.
- **Privacy you choose:** record everything, hide domains, or hide domains and devices, and clean up what's already recorded.
- **Stats:** a live query log, a timeline, and top domains and devices.
- **API first:** everything the web UI does goes through a documented REST API, with API keys for scripts and dashboards.
- **Small:** one container with no shell, running as a non-root user, with all data in one volume.

SkjoldDNS forwards questions to upstream resolvers, such as your router or 1.1.1.1. Apart from your local names, it isn't a recursive or authoritative DNS server, and it does no DHCP.

## Contents

- [Quick start](#quick-start)
- [Replacing Pi-hole](#replacing-pi-hole)
- [Configuration](#configuration)
- [Logging in and API keys](#logging-in-and-api-keys)
- [Privacy](#privacy)
- [Two or more instances](#two-or-more-instances)
- [API](#api)
- [Troubleshooting](#troubleshooting)
- [Development](#development)

## Quick start

You need Docker with Compose. Ports 53 (DNS) and 8080 (web UI) must be free on the host.

```sh
git clone <this repository> skjold-dns
cd skjold-dns
docker compose up -d --build
```

1. Open `http://<host>:8080`, choose **Start a new setup**, and pick an admin password. DNS already works before this, but the web UI and API stay locked until a password is set.
2. Try it from another machine: `dig @<host> doubleclick.net` should answer `0.0.0.0`.
3. Point your devices at it. Usually that's the DNS server setting in your router's DHCP options, so every device picks it up.

A fresh install starts with the StevenBlack list and the upstreams 1.1.1.1 and 9.9.9.9. You can change both in the web UI. If your router redirects DNS traffic, read about [the forwarding loop](#queries-time-out-right-after-starting) before you start.

## Replacing Pi-hole

SkjoldDNS uses the same ports, so the two can't both run on one machine.

1. Note Pi-hole's upstream DNS servers (Settings → DNS), its lists, and its local DNS records.
2. Stop Pi-hole: `docker compose stop` in its folder. Leave it there, so you can go back with `docker compose start`.
3. Start SkjoldDNS. If Pi-hole served its web UI on port 80, map `"80:8080/tcp"` in `compose.yaml`.
4. Set the same upstreams (Settings → Upstream DNS), add your lists (Lists), and add your local records (Local DNS). Pi-hole's list URLs work as they are.

If Pi-hole forwarded to your router, use the router's address as SkjoldDNS's upstream too. To have it right from the first start, set `Skjold__DefaultUpstreams__0`.

## Configuration

Most settings live in the web UI and the API, and are shared by every instance. A few startup options are environment variables:

| Variable | Default | Meaning |
|---|---|---|
| `Skjold__DataDir` | `/data` (in Docker) | Database and downloaded lists |
| `Skjold__Dns__Port` | `53` | DNS port (UDP and TCP) |
| `Skjold__Dns__Address` | `::` | Address to listen on (`::` means all, IPv4 and IPv6) |
| `ASPNETCORE_HTTP_PORTS` | `8080` | Web UI and API port inside the container |
| `Skjold__InstanceName` | host name | Name shown in the UI. First start only; rename on the Instances page |
| `Skjold__DefaultUpstreams__0`, `__1`, … | `1.1.1.1`, `9.9.9.9` | Upstreams. First start only; change them under Settings |
| `Skjold__SeedDefaultAdlists` | `true` | Add the StevenBlack list on first start |
| `Skjold__AdminPassword` | – | Sets the admin password if none is set yet, skipping the first-run screen |
| `Skjold__ResetAdminPassword` | `false` | `true` clears the password at start so you can set a new one. Remove it again afterwards |

The web UI's **Settings** page has tabs for upstream DNS, the cache, how blocked domains are answered, privacy, and the password and API keys. The **Instances** page holds what belongs to one machine: its name, its address, and how many days of query history it keeps (7 by default).

## Logging in and API keys

- The web UI asks for the admin password and then remembers you for 30 days. Changing the password logs out every other browser.
- After 5 wrong passwords, an address has to wait 30 seconds between attempts.
- For scripts, dashboards and home automation, create an **API key** under Settings → Password & API keys. A key is either *read only* (stats, query log, settings) or *full access*. It's shown once. Send it as `Authorization: Bearer skj_…`. Keys can't change the password or manage keys.
- Without a password or key, only DNS, `/api/health` and the API description (`/openapi/v1.json`) are reachable.
- Forgot the password? Start once with `Skjold__ResetAdminPassword=true`, set a new one in the web UI, and remove the variable again. Lists, rules and settings are kept.
- Everything travels as plain HTTP. On a network you don't trust, put SkjoldDNS behind a reverse proxy with TLS.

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

## Two or more instances

Run SkjoldDNS on two machines, and your network keeps its DNS (and its blocking) when one of them reboots or breaks. Every machine uses the same `compose.yaml`.

1. Set up the first machine as in the [quick start](#quick-start). It becomes the **primary**.
2. On the primary, open **Instances** and choose **Add an instance**. It shows its address and a join code like `7KQF-M2XD-9RTB`, which works once and for 10 minutes.
3. On the new machine, open the web UI, choose **Join an existing setup**, and enter the address and the code. The new machine copies the lists, rules, local DNS, settings, password and API keys, and logs you in.
4. Give your devices both DNS servers, usually in your router's DHCP settings.

### How it behaves

- **Change anything anywhere.** Each replica keeps a live connection to the primary. A change is saved on the primary (a replica passes it on) and pushed to every instance, usually within a few milliseconds.
- **You see where a change landed.** The web UI waits up to 2 seconds for the other instances to confirm, then says "On all 3 instances" or "On 2 of 3 instances. skjold-2 is offline and catches up when it's back."
- **Pausing is shared.** "Pause blocking for 5 minutes" pauses every instance until the same moment. The Instances page warns when a machine's clock is more than 2 seconds off.
- **DNS never waits for the primary.** Every instance answers from its own copy. When the primary is down, DNS keeps working everywhere; only changes fail, with a message saying why.
- **Lists and logs are local.** Each instance downloads lists and keeps its query log by itself.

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
alias curl='curl -H "Authorization: Bearer $KEY"'

curl localhost:8080/api/status                          # blocking state, lists, cache
curl 'localhost:8080/api/check?domain=ads.example.com'  # would it be blocked, and by what?
curl 'localhost:8080/api/querylog?status=Blocked&limit=20'
curl 'localhost:8080/api/stats/summary?hours=24'

curl -X POST localhost:8080/api/rules -H 'content-type: application/json' \
     -d '{"type":"Block","match":"Wildcard","value":"tracker.example"}'
curl -X POST localhost:8080/api/blocking -H 'content-type: application/json' \
     -d '{"enabled":false,"durationSeconds":300}'      # pause blocking for 5 minutes
curl -X POST localhost:8080/api/local-records -H 'content-type: application/json' \
     -d '{"name":"nas.home.example","address":"192.168.1.20"}'
curl -X DELETE localhost:8080/api/cache                 # empty this instance's cache
```

With more than one instance, a change also answers with an `X-Skjold-Propagation` header: JSON with the config version and, for each instance, `Applied`, `Pending` (connected, but not confirmed within 2 seconds) or `Offline`.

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

[PLAN.md](PLAN.md) has the design decisions and what's next.

## License

[MIT](LICENSE)
