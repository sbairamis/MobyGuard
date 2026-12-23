# Deployment

## Reverse proxy and HTTPS

Docker clients send the password with every token request, so in production serve MobyGuard and the registry over HTTPS
through a reverse proxy. `compose.yml` publishes both on `127.0.0.1` only, so that clients have to use the proxy.

`compose.yml` includes one: [Caddy](https://caddyserver.com), which gets and renews a certificate by itself. Point
your domain's DNS at the server, open ports 80 and 443, and set in `.env`:

```bash
DOMAIN=registry.example.com
REGISTRY_TOKEN_REALM=https://registry.example.com/api/v1/Token
```

Then start everything with the `https` profile:

```bash
docker compose --profile https up -d
docker login registry.example.com
```

Caddy sends requests under `/v2/` to the registry and all others to MobyGuard, and redirects plain HTTP to HTTPS.
MobyGuard answers to `DOMAIN` unless `ALLOWED_HOSTS` says otherwise.

### Another proxy

To use a proxy you already run, leave out the profile, set `ALLOWED_HOSTS` to your domain alongside
`REGISTRY_TOKEN_REALM`, and route the same way. This Nginx configuration does that: requests under `/v2/` go to the
registry, all others to MobyGuard. It reaches them by their service names, so run Nginx in the same Compose project or
on its network.

```nginx
server {
    listen 443 ssl http2;
    server_name registry.example.com;

    ssl_certificate     /etc/letsencrypt/live/registry.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/registry.example.com/privkey.pem;

    # Allow large image layers.
    client_max_body_size 0;
    chunked_transfer_encoding on;

    location /v2/ {
        proxy_pass                          http://registry:5000;
        proxy_set_header  Host              $http_host;
        proxy_set_header  X-Real-IP         $remote_addr;
        proxy_set_header  X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header  X-Forwarded-Proto $scheme;
        proxy_read_timeout                  900;
    }

    location / {
        proxy_pass                          http://mobyguard:8080;
        proxy_set_header  Host              $http_host;
        proxy_set_header  X-Real-IP         $remote_addr;
        proxy_set_header  X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header  X-Forwarded-Proto $scheme;
    }
}
```

### Client addresses

Sign-in lockouts and the audit log use the client's address. MobyGuard takes it from the `X-Forwarded-For` header, and
the scheme from `X-Forwarded-Proto`, when the proxy connects from loopback or a private network (`10.0.0.0/8`,
`172.16.0.0/12`, `192.168.0.0/16` or `fc00::/7`). A Docker network shared with MobyGuard qualifies, and nothing has to
be configured.

From any other address the headers are ignored, so that clients cannot choose the address recorded for them. A proxy
that connects from a public address therefore has three effects: all clients share one limit for failed sign-ins and
count as the same network (see [Sign-in lockouts](operations.md#sign-in-lockouts)), the audit log records the proxy's
address, and session cookies are not marked `Secure`. MobyGuard logs a warning.

## Registry events

The registry reports every push, pull and delete to MobyGuard. Pull counts, push notifications and the audit of pushes
and pulls depend on these events. `compose.yml` sets them up, and `REGISTRY_WEBHOOK_SECRET` in `.env` proves to
MobyGuard that they come from the registry: Compose does not start without it. To change the secret, set a new one and
run `docker compose up -d`.

## Your own registry

To keep a registry you already run, use `compose.mobyguard-only.yml` in place of `compose.yml`. It runs MobyGuard
alone, without a registry or a reverse proxy, and joins the Docker network the registry is on:

```bash
curl -fsSL https://raw.githubusercontent.com/sbairamis/MobyGuard/master/compose.mobyguard-only.yml -o compose.yml
```

In `.env`, set `REGISTRY_NETWORK` to that network (`registry-net` if empty) and `REGISTRY_URL` to the registry's
address on it, such as `http://registry:5000`. MobyGuard does not start without the network.

Give the registry the settings of the `registry` service in `compose.yml`: token authentication against MobyGuard's
certificate, with the issuer `mobyguard-token-issuer` and the service `registry`, and deletes enabled. Copy the
certificate out once MobyGuard has started: `docker compose cp mobyguard:/app/certs/registry-auth.crt .`

Registry events are optional here. To get pull counts, registry activity in the audit log and push notifications, set
`REGISTRY_WEBHOOK_SECRET` in `.env` and add the same secret to the registry's `config.yml`:

```yaml
notifications:
  endpoints:
    - name: mobyguard
      url: http://mobyguard:8080/api/v1/Registry/events
      headers:
        X-Registry-Webhook-Secret: ["<REGISTRY_WEBHOOK_SECRET>"]
      timeout: 2s
      threshold: 3
      backoff: 1s
```

## Signing key

On first start MobyGuard creates a P-256 key and a self-signed certificate, valid for ten years. The key is kept in the
`signing-key` volume, which only MobyGuard mounts; the registry reads the certificate from the `certs` volume. Back up
both volumes: with a new key, every registry that trusts the old certificate refuses MobyGuard's tokens.

To use a key of your own, put it in `keys/registry-auth.key` and its certificate in `certs/registry-auth.crt`, and
mount the two folders in place of the volumes with a `compose.override.yml`. The key stays out of the registry's
container:

```yaml
services:
  mobyguard:
    volumes:
      - ./keys:/app/keys:ro
      - ./certs:/app/certs:ro
  registry:
    volumes:
      - ./certs:/certs:ro
```

With `compose.mobyguard-only.yml`, leave out the `registry` part. The key must be P-256 and readable by user 10001.
MobyGuard does not start when only one of the two files exists.

## Container settings

MobyGuard runs as an unprivileged user. `compose.yml` also removes all Linux capabilities and makes the file system
read-only except for the database volume and `/tmp`.

The health check gives MobyGuard 60 seconds to start, including database migrations. It reports the container as
unhealthy after five failed checks in a row, about two and a half minutes.

MobyGuard listens on port 8080 in the container; `ASPNETCORE_HTTP_PORTS` changes it. To run it without Docker Compose,
start from [`appsettings.example.json`](../src/MobyGuard/appsettings.example.json).

## Resource usage

Measured with v3.0.0 and the `compose.yml` stack, under a small team's load: about 20 image pushes, 1,083 pulls, every
dashboard page including a retention preview, and 200 `docker login` requests in a row.

| | MobyGuard |
|---|---|
| Image | 74 MB download, 245 MB on disk |
| Memory, idle | 60–70 MiB |
| Memory, in use | 100–150 MiB |
| Data | 4.5 MB database, plus the signing key |

- .NET sizes its memory use by the number of CPUs. The lower figures are with one CPU, the higher ones with 16.
- CPU use is close to zero when idle. Each `docker login` takes about 76 ms of one CPU, almost all of it the password
  check, which is slow on purpose. One CPU handles about 13 sign-ins a second.
- Retention runs over thousands of tags were not part of the test and use more memory while they run.

For comparison, [Harbor](https://goharbor.io/docs/install-config/installation-prereqs/), which bundles its own
registry, lists 2 CPUs and 4 GB of memory as its minimum.
