<p align="center">
  <img src="web/public/logo.png" width="120" alt="MobyGuard logo" />
</p>

<h1 align="center">MobyGuard</h1>

<p align="center">
  Access control, token authentication and a web dashboard for a self-hosted Docker registry.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10" />
  <img src="https://img.shields.io/badge/React-19-61DAFB?logo=react&logoColor=black" alt="React 19" />
  <img src="https://img.shields.io/badge/Registry-v2%20%7C%20v3-2496ED?logo=docker&logoColor=white" alt="Docker Registry v2 and v3" />
  <img src="https://img.shields.io/badge/License-MIT-green.svg" alt="MIT License" />
</p>

## Overview

MobyGuard runs alongside the official Docker registry (`registry:2` or `registry:3`) and adds what the registry
does not provide: per-repository permissions, a web interface, tag retention and notifications. It is a single
container with an embedded SQLite database, intended for teams that need more than `htpasswd` but not a full
platform such as Harbor.

## Features

- **Token authentication.** Implements the [Docker registry token specification](https://distribution.github.io/distribution/spec/auth/token/)
  with ES256-signed tokens. `docker login`, `docker push` and `docker pull` work unchanged.
- **Repository permissions.** Pull, push and delete rights per account, on one repository, a namespace (`team-a/*`)
  or all repositories (`*`).
- **Dashboard.** Browse repositories and tags, inspect manifests including multi-platform images, and see pull
  counts per repository and per tag.
- **Retention policies.** Remove old tags by count or age, protect tags by pattern, preview changes with a dry run,
  and schedule runs from hourly to monthly. A digest still used by a kept tag is never deleted.
- **Notifications.** Send push, delete and retention events to Slack, Discord or Microsoft Teams.
- **Accounts.** Administrator, user and service accounts for CI pipelines, each with an optional description.
- **Audit log.** Sign-ins, token requests, pushes, pulls, deletes and administrative changes, with client IP addresses.
- **Security.** PBKDF2 password hashing with an optional pepper, a breached-password list, sign-in lockouts and HttpOnly session cookies.

## How it works

1. The Docker client requests a token from MobyGuard at `/api/v1/Token` with the account's username and password.
2. MobyGuard checks the account's permissions and returns a signed token that allows only the permitted actions.
3. The client presents the token to the registry, which verifies it with MobyGuard's public certificate. Image data
   goes directly between the client and the registry.

The registry can also report each push, pull and delete to MobyGuard. These events feed the audit log, pull counts
and notifications.

## Quick start

### 1. Create a signing key

```bash
mkdir -p mobyguard/certs && cd mobyguard

openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -sha256 -nodes \
  -keyout certs/registry-auth.key -out certs/registry-auth.crt \
  -days 3650 -subj "/CN=mobyguard-token-issuer"

# Only MobyGuard's container user (UID 10001) may read the private key.
sudo chown 10001:10001 certs/registry-auth.key
chmod 600 certs/registry-auth.key
chmod 644 certs/registry-auth.crt
```

MobyGuard signs tokens with `registry-auth.key`. The registry needs only `registry-auth.crt` to verify them.

### 2. Configure the registry

Point the registry's token authentication at MobyGuard:

```yaml
environment:
  REGISTRY_STORAGE_DELETE_ENABLED: "true"
  REGISTRY_AUTH: token
  REGISTRY_AUTH_TOKEN_REALM: https://registry.example.com/api/v1/Token
  REGISTRY_AUTH_TOKEN_SERVICE: registry
  REGISTRY_AUTH_TOKEN_ISSUER: mobyguard-token-issuer
  REGISTRY_AUTH_TOKEN_ROOTCERTBUNDLE: /certs/registry-auth.crt
volumes:
  - ./certs/registry-auth.crt:/certs/registry-auth.crt:ro
```

Registry events (audit entries, pull counts and notifications) are optional. To enable them, generate a shared
secret with `openssl rand -hex 32` and add this endpoint to the registry's `config.yml`. Use the same secret as
`REGISTRY_WEBHOOK_SECRET` in step 3; MobyGuard refuses events while that variable is empty.

```yaml
notifications:
  endpoints:
    - name: mobyguard
      url: http://mobyguard:8080/api/v1/Registry/events
      headers:
        X-Registry-Webhook-Secret:
          - <REGISTRY_WEBHOOK_SECRET>
      timeout: 2s
      threshold: 3
      backoff: 1s
```

### 3. Create `compose.yml` and `.env`

```yaml
services:
  mobyguard:
    image: ghcr.io/sbairamis/mobyguard:${API_VERSION:-latest}
    restart: unless-stopped
    container_name: mobyguard
    ports:
      - "${API_BIND_IP:-127.0.0.1}:${API_PORT:-8080}:8080"
    volumes:
      - ${CERTS_DIR:-./certs}:/app/certs:ro
      - sqlite-data:/app/data
    environment:
      ConnectionStrings__DefaultConnection: ${SQLITE_CONN_STRING:-Data Source=/app/data/mobyguard.db}
      RegistryTokenOptions__RegistryUrl: ${REGISTRY_URL:-http://registry:5000}
      RegistryTokenOptions__WebhookSecret: ${REGISTRY_WEBHOOK_SECRET:-}
      PasswordOptions__Pepper: ${PASSWORD_PEPPER:-}
      AllowedHosts: ${ALLOWED_HOSTS:-localhost;mobyguard}
    read_only: true
    tmpfs:
      - /tmp:rw,noexec,nosuid,nodev,size=64m
    cap_drop:
      - ALL
    security_opt:
      - no-new-privileges:true
    healthcheck:
      test: ["CMD", "curl", "-fsS", "-o", "/dev/null", "http://localhost:8080/api/v1/health"]
      interval: 30s
      timeout: 10s
      retries: 5
      start_period: 60s
    networks:
      - default
      - registry-net

volumes:
  sqlite-data:

networks:
  registry-net:
    external: true
```

Copy [`.env.example`](.env.example) to `.env` and adjust the values described under [Configuration](#configuration).
The port is published on `127.0.0.1` by default so that clients reach MobyGuard through your reverse proxy.

The container is hardened: its filesystem is read-only except the database volume and `/tmp`, it has no Linux
capabilities, and it cannot gain privileges. The image runs as an unprivileged user.

The health check allows for slow moments: MobyGuard gets 60 seconds to start, including database migrations, and is
marked unhealthy only after five failed checks in a row, about two and a half minutes.

### 4. Start MobyGuard

```bash
docker network create registry-net 2>/dev/null || true
docker compose up -d
```

### 5. Create the administrator account

On first start MobyGuard prints a one-time setup token to its log:

```bash
docker compose logs mobyguard
```

Open `http://localhost:8080` (or your HTTPS address), enter the token, and create the administrator account.

## Configuration

| Variable | Default | Description |
| --- | --- | --- |
| `API_VERSION` | `latest` | Image tag to run. |
| `API_BIND_IP` | `127.0.0.1` | Host address the port is published on. |
| `API_PORT` | `8080` | Host port, published to MobyGuard's port 8080. |
| `ALLOWED_HOSTS` | `localhost;mobyguard` | Accepted host names, separated by semicolons. Add your domain and keep `mobyguard;localhost`, which the health check and registry events use. |
| `CERTS_DIR` | `./certs` | Directory containing the signing key and certificate. |
| `SQLITE_CONN_STRING` | `Data Source=/app/data/mobyguard.db` | SQLite connection string. |
| `REGISTRY_URL` | `http://registry:5000` | Address MobyGuard uses to reach the registry. |
| `REGISTRY_WEBHOOK_SECRET` | empty | Shared secret for registry events. Events are refused while it is empty. |
| `PASSWORD_PEPPER` | empty | Secret added to every stored password hash, at least 32 characters. See [Password pepper](#password-pepper) before setting it. |

MobyGuard listens on port 8080, the ASP.NET Core default in containers. Set `ASPNETCORE_HTTP_PORTS` to change it.
To run MobyGuard without Docker Compose, start from [`appsettings.example.json`](MobyGuard/appsettings.example.json).

### Upgrading from v2.2.0 or older

On its first start, this version converts the stored password hashes to the
[PHC string format](https://github.com/P-H-C/phc-string-format/blob/master/phc-sf-spec.md), which records how each hash
was made. Nobody has to change a password. The exception is an account whose password was last set with v1.0.x: it
could not sign in since v1.1.0 already, and an administrator has to reset its password.

Older versions cannot read the converted hashes. Back up the database before upgrading: to go back to an older version,
you have to restore that backup.

### Password pepper

Passwords are stored as salted PBKDF2 hashes. With a pepper, a secret kept outside the database, somebody who gets
only a copy of the database cannot test password guesses against it. Generate one and add it to `.env`:

```bash
echo "PASSWORD_PEPPER=$(openssl rand -hex 32)" >> .env
```

On the next start MobyGuard adds the pepper to all existing accounts. Nobody has to change a password.

- **Back it up, separately from the database.** Without the pepper no password can be checked and nobody can sign in.
- **It cannot be changed or removed afterwards.** MobyGuard refuses to start when the pepper is missing or different.
- Database backups from before contain hashes without the pepper. Delete them once you no longer need them.

## Reverse proxy and TLS

`docker login` sends credentials with HTTP Basic authentication, so in production serve MobyGuard and the registry
over HTTPS through a reverse proxy.

MobyGuard takes the client's address and scheme from the proxy's `X-Forwarded-For` and `X-Forwarded-Proto` headers
when the proxy connects from loopback or a private network (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` or
`fc00::/7`), such as a Docker network shared with MobyGuard. Nothing needs to be configured. The headers are ignored
from other addresses, so a client that reaches MobyGuard directly cannot choose the address recorded for it. If the
proxy connects from a public address, audit entries and sign-in lockouts record the proxy's address instead of the
client's, so all clients share one limit for failed sign-ins. Session cookies are then not marked `Secure`, and
MobyGuard logs a warning.

The following Nginx configuration serves the registry and MobyGuard on one domain: requests under `/v2/` go to the
registry and everything else goes to MobyGuard.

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

## Reclaiming storage

Deleting an image, by hand or through a retention policy, removes only its manifest. The disk space is freed when
the registry's garbage collector runs:

```bash
# registry:3
docker exec registry /bin/registry garbage-collect /etc/distribution/config.yml

# registry:2
docker exec registry /bin/registry garbage-collect /etc/docker/registry/config.yml
```

- Stop pushes while it runs, either by stopping the registry and running the collector in a one-off container, or
  by setting `REGISTRY_STORAGE_MAINTENANCE_READONLY='{"enabled":true}'` and restarting the registry. Images pushed
  during a collection can be left incomplete.
- Do not add `--delete-untagged`. It is not needed to free what MobyGuard deletes, it also removes signatures and
  SBOMs, and on `registry:2` it removes the platform images of multi-platform tags, which breaks pulls of them.
- Add `--dry-run` to preview the result. After a collection, select **Mark as done** in the disk-space notice on the
  Images page, which administrators see while deleted images still take up space.

## License

Released under the [MIT License](LICENSE).
