# Deployment

## Reverse proxy and HTTPS

Docker clients send the password with every token request, so in production serve MobyGuard and the registry over HTTPS
through a reverse proxy. `compose.yml` publishes MobyGuard on `127.0.0.1` only, so that clients have to use the proxy.

Set your domain as `ALLOWED_HOSTS` in `.env`. MobyGuard always accepts `localhost` and `mobyguard` as well, which the
health check and the registry events use:

```bash
ALLOWED_HOSTS=registry.example.com
```

Then point Docker clients at the domain for their tokens:

```bash
REGISTRY_TOKEN_REALM=https://registry.example.com/api/v1/Token
```

This Nginx configuration serves both on one domain. Requests under `/v2/` go to the registry, all others to MobyGuard.
It reaches them by their service names, so run Nginx in the same Compose project or on its network.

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

The registry can report every push, pull and delete to MobyGuard. Pull counts, push notifications and the audit of pushes
and pulls depend on these events.

1. Generate a secret with `openssl rand -hex 32` and set it as `REGISTRY_WEBHOOK_SECRET` in `.env`.
2. Add the endpoint to the `registry` service's `environment` in `compose.yml`. Compose fills in the secret from `.env`:

```yaml
      REGISTRY_NOTIFICATIONS_ENDPOINTS: |
        - name: mobyguard
          url: http://mobyguard:8080/api/v1/Registry/events
          headers:
            X-Registry-Webhook-Secret: ["${REGISTRY_WEBHOOK_SECRET}"]
          timeout: 2s
          threshold: 3
          backoff: 1s
```

3. Run `docker compose up -d`.

## Your own registry

To keep a registry you already run, delete the `registry` service and its `registry-data` volume from `compose.yml`,
and put MobyGuard on a network it shares with the registry:

```yaml
services:
  mobyguard:
    networks:
      - default
      - registry-net

networks:
  registry-net:
    external: true
```

Set `REGISTRY_URL` in `.env` to the registry's address on that network, and give the registry the settings of the
`registry` service in `compose.yml`: token authentication against MobyGuard's certificate, with the issuer
`mobyguard-token-issuer` and the service `registry`, and deletes enabled. Copy the certificate out once MobyGuard has
started: `docker compose cp mobyguard:/app/certs/registry-auth.crt .` Events go in the registry's `config.yml`
under `notifications.endpoints`, with the fields shown above.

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

The key must be P-256 and readable by user 10001. MobyGuard does not start when only one of the two files exists.

## Container settings

MobyGuard runs as an unprivileged user. `compose.yml` also removes all Linux capabilities and makes the file system
read-only except for the database volume and `/tmp`.

The health check gives MobyGuard 60 seconds to start, including database migrations. It reports the container as
unhealthy after five failed checks in a row, about two and a half minutes.

MobyGuard listens on port 8080 in the container; `ASPNETCORE_HTTP_PORTS` changes it. To run it without Docker Compose,
start from [`appsettings.example.json`](../src/MobyGuard/appsettings.example.json).
