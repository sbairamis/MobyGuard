<p align="center">
  <img src="web/public/logo.png" width="120" alt="MobyGuard Logo" style="border-radius: 24px;" />
</p>

<h1 align="center">MobyGuard</h1>

<p align="center">
  <b>Lightweight, self-hosted Docker and OCI Registry Control Plane.</b><br />
  Fine-grained repository access control, ECDSA token authentication, automated tag retention, Slack/Discord/Teams notifications, and management dashboard for Docker Distribution.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/10.0-512BD4?logo=dotnet&logoColor=white" alt=".NET 10" />
  <img src="https://img.shields.io/badge/React-19-61DAFB?logo=react&logoColor=black" alt="React 19" />
  <img src="https://img.shields.io/badge/Docker-Registry_v2%2Fv3-2496ED?logo=docker&logoColor=white" alt="Docker Registry" />
  <img src="https://img.shields.io/badge/SQLite-3-003B57?logo=sqlite&logoColor=white" alt="SQLite" />
  <img src="https://img.shields.io/badge/coverage-86.85%25-brightgreen" alt="Code Coverage" />
  <img src="https://img.shields.io/badge/License-MIT-green.svg" alt="License" />
</p>

<p align="center">
  <img src="docs/screenshots/v1.0.8/repositories.png" width="900" alt="MobyGuard Dashboard" style="border-radius: 8px;" />
</p>

---

## Why MobyGuard?

Organizations deploying private Docker registries typically face two limitations:

* **Docker Registry & CNCF Distribution (`registry:2` / `registry:3`) Limitations**:
  * Relies on basic `htpasswd` authentication, granting all-or-nothing access to all images.
  * Lacks repository-level authorization and cannot restrict user permissions by namespace.
  * Does not provide a web management interface, automated tag cleanup policies, or webhook notifications.

* **Enterprise Registry Suites (e.g., Harbor) Overhead**:
  * Requires substantial server resources (6 to 8 containers, 4GB to 8GB+ RAM).
  * Involves complex deployment charts and operational maintenance overhead.

**MobyGuard provides a focused solution**: A lightweight, single-appliance control plane (~80MB RAM) that adds native Docker Registry v2 token authentication, fine-grained access control lists, scheduled tag retention, multi-platform notifications, and an administrative dashboard directly on top of vanilla Docker Distribution.

---

## Features

* **Docker v2 and OCI Token Authentication**:
  * Fully compliant with the [Docker Registry v2 Bearer Token Specification](https://distribution.github.io/distribution/spec/auth/token/).
  * Compatible with standard `docker login`, `docker pull`, and `docker push` workflows.
  * Asymmetric ECDSA P-256 (`ES256`) token signing with a public JWKS endpoint (`/api/v1/Token/jwks`).

* **Repository Access Control (ACL)**:
  * Per-user policy scoping supporting exact matches (`team-a/backend`), namespace wildcards (`team-a/*`), or global access (`*`).
  * Granular action control with independent toggles for **Pull**, **Push**, and **Delete** capabilities.

* **Multi-Arch Web Management Dashboard & GC Tracking**:
  * Single-flight catalog discovery with 15-second caching, RFC 5988 pagination, live search, and force refresh.
  * OCI & Docker v2 manifest inspection with multi-architecture index platform switching (`linux/amd64`, `linux/arm64`, etc.), Buildx attestation classification, container configuration details, and layer breakdown.
  * Pending Garbage Collection tracking banner with one-click copyable CLI cleanup command and admin GC acknowledgment.
  * **Pull counters** per repository and per tag, counted from registry notifications the way Docker Hub counts them: one pull per GET of an image manifest, so a pull that finds the image up to date (a `HEAD` only) and update checkers are not counted. Requires the registry notification endpoint below.

* **Automated Tag & Repository Retention Policies**:
  * Pattern-scoped policies (`*`, `namespace/*`, exact repo) with configurable `Keep Last N` counts, `Max Age (Days)` thresholds, and comma-separated protected tag globs (e.g., `latest,v*,prod-*`).
  * **Shared-Digest Safety**: Refuses to delete any manifest digest still referenced by a kept or protected tag.
  * Interactive **Dry Run** previews plus a background scheduler supporting **Manual Only**, **Hourly**, **Daily**, **Weekly**, and **Monthly** intervals.

* **Inbound Registry Events & Outbound Webhooks**:
  * **Inbound Registry Webhook Receiver** (`POST /api/v1/Registry/events`): Ingests Docker Distribution notifications with required constant-time `WebhookSecret` verification (the endpoint is disabled and returns `401` until a secret is configured), records CLI `push` / `pull` / `delete` events with client IPs, and invalidates cached catalog/tags.
  * **Outbound Webhook Notifications**: Delivers formatted notifications for **Slack** (Block Kit), **Discord** (rich embeds), and **Microsoft Teams** (Workflows Adaptive Cards) filtered by repository pattern and trigger (`Push`, `Delete`, `Retention`), with built-in test delivery status tracking.

* **User, Service Account & Root Admin Governance**:
  * Dedicated human (`Admin`, `User`) and headless CI/CD (`Service`) accounts, with bootstrap **Root Admin (`Id == 1`) protection** blocking deletion, demotion, deactivation, or modification by secondary admins.
  * Two-step initial administrator onboarding protected by a **one-time setup token** printed to container logs on first boot.
  * `220,000`-iteration `PBKDF2-HMAC-SHA512` password hashing, strict 8–64 character password complexity + **UK NCSC Top 100k** breached password blacklist, **ASP.NET Core `HttpOnly; SameSite=Strict` session cookies** with instant server-side revocation, and IP brute-force lockouts.
  * Unified dropdown filter bars across Users, Policies, Retention Policies, Webhooks, and Audit Logs, plus light/dark themes.

* **Audit Logging**:
  * Searchable audit trail recording token issuances, manifest pushes/pulls/deletes, user & policy mutations, retention executions, and GC acknowledgments.

---

## Screenshots

### Images & Manifest Inspector
Browse catalog repositories, inspect multi-arch OCI and Docker v2 manifests, examine layers and container config settings, and track pending garbage collection:

<p align="center">
  <img src="docs/screenshots/v1.0.8/repositories.png" alt="Images & Manifests" />
</p>

### Retention Policies & Scheduler
Configure namespace-scoped tag cleanup rules, protect release tags, preview changes with Dry Run, and automate runs Hourly, Daily, Weekly, or Monthly:

<p align="center">
  <img src="docs/screenshots/v1.0.8/retention-policies.png" alt="Retention Policies" />
</p>

### Outbound Webhooks (Slack, Discord & Microsoft Teams)
Route repository `push`, `delete`, and `retention` notifications to Slack, Discord, or Microsoft Teams with live delivery testing:

<p align="center">
  <img src="docs/screenshots/v1.0.8/webhooks.png" alt="Outbound Webhooks" />
</p>

### Access Control Policies
Manage per-user repository authorization rules with exact or wildcard (`namespace/*`) patterns, dropdown filtering, and granular Pull, Push, and Delete toggles:

<p align="center">
  <img src="docs/screenshots/v1.0.8/policies.png" alt="Repository Access Control" />
</p>

### User & Service Account Management
Provision human operator accounts with Root Admin protection and dedicated headless service accounts for CI/CD automation pipelines:

<p align="center">
  <img src="docs/screenshots/v1.0.8/users.png" alt="User Management" />
</p>

### Audit Trail
Monitor token issuances, CLI image pushes/pulls/deletes, retention runs, and administrative actions with client IP addresses and timestamps:

<p align="center">
  <img src="docs/screenshots/v1.0.8/audit-logs.png" alt="Audit Logs" />
</p>

### Authentication Interface
Clean sign-in interface with ECDSA token authentication and initial admin onboarding:

<p align="center">
  <img src="docs/screenshots/v1.0.8/login.png" alt="Sign In" />
</p>

---

## Architecture

```
                             ┌───────────────────────────────┐
                             │      Docker CLI / Kaniko      │
                             │  (docker push / docker pull)  │
                             └──────────┬─────────▲──────────┘
                                        │         │
                     1. Basic Auth      │         │ 2. Issue Signed JWT
                     GET /api/v1/Token  │         │    (Bearer Token)
                                        ▼         │
                     ┌────────────────────────────┴──┐
                     │    Reverse Proxy / Gateway    │
                     └───────┬───────────────┬───────┘
                             │               │
            /api/* (Control) │               │ 3. Stream Layers /v2/*
                             ▼               ▼    (Bearer Token Auth)
                   ┌───────────────────┐   ┌───────────────────┐
                   │     MobyGuard     │◄──┤  Docker Registry  │
                   │  (Auth & Web UI)  │   │ (registry:2 / v3) │
                   └────┬─────────┬────┘   └─────────┬─────────┘
                        │         │ (Events /v1)     │
                        │         ▼                  ▼
                        │   ┌───────────┐      ┌───────────┐
                        │   │  Slack /  │      │  Storage  │
                        │   │  Discord  │      │  Volume   │
                        │   │  / Teams  │      └───────────┘
                        │   └───────────┘
                        ▼
                  ┌───────────┐
                  │  SQLite   │
                  │(Database) │
                  └───────────┘
```

* **Step 1 (Token Request)**: The Docker client requests an access token from MobyGuard (`/api/v1/Token`) using HTTP Basic authentication.
* **Step 2 (Token Issuance)**: MobyGuard evaluates the user's repository permissions in SQLite and returns a cryptographically signed ECDSA `ES256` Bearer JWT.
* **Step 3 (Layer Streaming & Notifications)**: The Docker client presents the Bearer token directly to Docker Registry (`/v2/`), which verifies the signature and streams image layer blobs directly to storage. Optional Distribution notifications forward push/pull/delete events to MobyGuard (`POST /api/v1/Registry/events`), triggering audit logs, cache invalidation, and Slack/Discord/Teams alerts.

---

## Quick Start

Deploy MobyGuard with Docker Compose without needing to clone the source repository.

### 1. Create Working Directory and Generate Certificates
Create a project folder and generate the ECDSA P-256 (`ES256`) keypair used for Docker Registry token authentication:

```bash
mkdir -p mobyguard/certs && cd mobyguard

openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -sha256 -nodes \
  -keyout certs/registry-auth.key \
  -out certs/registry-auth.crt \
  -days 3650 \
  -subj "/CN=mobyguard-token-issuer"

# Restrict the private key to MobyGuard's container user (UID 10001); only the public cert is readable by Registry
sudo chown 10001:10001 certs/registry-auth.key
chmod 600 certs/registry-auth.key
chmod 644 certs/registry-auth.crt
```

#### Certificate Roles and Trust Relationship
* **Asymmetric ECDSA (`ES256`)**: MobyGuard implements the [Docker Registry v2 Bearer Token Specification](https://distribution.github.io/distribution/spec/auth/token/). Token generation uses elliptic curve cryptography (`prime256v1`), delivering the security strength of 3072-bit RSA with smaller token payload sizes and faster verification.
* **`certs/registry-auth.key` (Private Key)**:
  * Kept strictly confidential by MobyGuard.
  * Mounted into the MobyGuard container at `/app/certs/registry-auth.key`.
  * Used exclusively by MobyGuard's `/api/v1/Token` endpoint to sign outgoing Bearer JWTs granted to Docker CLI clients.
* **`certs/registry-auth.crt` (Public Certificate)**:
  * Contains the public key and issuer identity (`CN=mobyguard-token-issuer`).
  * Mounted into both MobyGuard and the Docker Registry container.
  * Docker Registry uses this certificate as its root trust bundle to verify the signature of incoming Bearer tokens without requiring access to the private key.

#### Upstream Docker Registry Configuration
To configure Docker Registry (or CNCF Distribution) to authenticate via MobyGuard using this certificate, apply the following settings to your registry container:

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

*(Optional — Recommended for real-time audit logs, cache invalidation, GC tracking, and Slack/Discord/Teams push alerts)*: Configure Docker Distribution's webhook notifications to forward events to MobyGuard.

> [!IMPORTANT]
> `POST /api/v1/Registry/events` is **disabled until `REGISTRY_WEBHOOK_SECRET` is set**. With no secret configured, MobyGuard logs a startup warning and the endpoint always returns `401 Unauthorized`. Generate a secret and set the same value in `.env` and the registry `config.yml`:
>
> ```bash
> openssl rand -hex 32
> ```

```yaml
notifications:
  endpoints:
    - name: mobyguard
      url: http://mobyguard:5090/api/v1/Registry/events
      headers:
        X-Registry-Webhook-Secret:
          - <value of REGISTRY_WEBHOOK_SECRET>
      timeout: 2s
      threshold: 3
      backoff: 1s
```

### 2. Configure `compose.yml`
Save the following configuration as `compose.yml` *(binds `127.0.0.1` by default so external callers cannot bypass reverse proxy headers; behind a reverse proxy, set `TRUSTED_PROXIES` as described in [Reverse Proxy & TLS Termination](#reverse-proxy--tls-termination-recommended))*:

```yaml
services:
  mobyguard:
    image: ghcr.io/sbairamis/mobyguard:${API_VERSION:-latest}
    restart: unless-stopped
    container_name: mobyguard
    ports:
      - "${API_BIND_IP:-127.0.0.1}:${API_PORT:-5090}:5090"
    volumes:
      - ${CERTS_DIR:-./certs}:/app/certs:ro
      - sqlite-data:/app/data
    environment:
      ConnectionStrings__DefaultConnection: ${SQLITE_CONN_STRING:-Data Source=/app/data/mobyguard.db}
      RegistryTokenOptions__RegistryUrl: ${REGISTRY_URL:-http://registry:5000}
      RegistryTokenOptions__WebhookSecret: ${REGISTRY_WEBHOOK_SECRET:-}
      HostingOptions__TrustedProxies: ${TRUSTED_PROXIES:-}
      AllowedHosts: ${ALLOWED_HOSTS:-localhost;mobyguard}
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:5090/api/v1/health"]
      interval: 10s
      timeout: 5s
      retries: 5
      start_period: 10s
    networks:
      - default
      - registry-net

volumes:
  sqlite-data:

networks:
  registry-net:
    external: true
```

### 3. Configure Environment Variables & `appsettings.json`
Create a `.env` file in the same directory (or copy from [`.env.example`](.env.example)):

```bash
cat << 'EOF' > .env
# Application Image Tag, Host Bind/Port & Allowed Hosts
API_VERSION=latest
API_BIND_IP=127.0.0.1
API_PORT=5090
ALLOWED_HOSTS=localhost;mobyguard
TRUSTED_PROXIES=
CERTS_DIR=./certs

# Database Connection String (SQLite)
SQLITE_CONN_STRING=Data Source=/app/data/mobyguard.db

# Upstream Docker Registry / CNCF Distribution URL
REGISTRY_URL=http://registry:5000

# Optional shared secret for inbound Registry events (POST /api/v1/Registry/events)
REGISTRY_WEBHOOK_SECRET=
EOF
```

* **`ALLOWED_HOSTS`**: Semicolon-delimited hostnames allowed by ASP.NET Core (defaults to `localhost;mobyguard`; set to your domain such as `registry.example.com;mobyguard;localhost` in production so the Docker healthcheck and internal Registry webhook calls pass).
* **`SQLITE_CONN_STRING`**: Connection string used by MobyGuard for its embedded SQLite database (stored in the `sqlite-data` volume at `/app/data/mobyguard.db`).
* **`REGISTRY_URL`**: URL of your Docker Registry or CNCF Distribution instance.
* **`REGISTRY_WEBHOOK_SECRET`**: Shared secret required by `POST /api/v1/Registry/events` (`X-Registry-Webhook-Secret` header or `Authorization: Bearer`). When empty, the events endpoint is disabled and always returns `401 Unauthorized`. Generate one with `openssl rand -hex 32`.

For standalone or custom deployments, MobyGuard's [`appsettings.example.json`](MobyGuard/appsettings.example.json) template is structured as follows:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "MobyGuard": "Information"
    }
  },
  "RegistryTokenOptions": {
    "Issuer": "mobyguard-token-issuer",
    "Service": "registry",
    "CertificatePath": "/app/certs/registry-auth.crt",
    "PrivateKeyPath": "/app/certs/registry-auth.key",
    "TokenExpiryMinutes": 15,
    "RegistryUrl": "http://registry:5000",
    "WebhookSecret": ""
  },
  "ConnectionStrings": {
    "DefaultConnection": "Data Source=data/mobyguard.db"
  },
  "HostingOptions": {
    "Scheme": "http",
    "Ip": "0.0.0.0",
    "Port": 5090,
    "TrustedProxies": ""
  },
  "AllowedHosts": "localhost;mobyguard"
}
```

### 4. Deploy the Services
Ensure the shared Docker bridge network exists and start the containers:

```bash
docker network create registry-net 2>/dev/null || true
docker compose up -d
```

### 5. Initialize the Administrator Account
1. Retrieve the one-time setup token printed to the container logs on first startup:
   ```bash
   docker compose logs mobyguard
   ```
2. Navigate to `http://localhost:5090` (or your HTTPS reverse-proxy URL) in your browser.
3. Paste the **One-Time Setup Token** to unlock setup, then create the primary Root Administrator account (`Id == 1`).

---

## Reverse Proxy & TLS Termination (Recommended)

Because `docker login` transmits credentials using HTTP Basic authentication (`GET /api/v1/Token`) and the web dashboard uses `HttpOnly; SameSite=Strict` session cookies, **running MobyGuard and Docker Registry behind a TLS-terminating reverse proxy over HTTPS is strongly recommended in production**.

When placing MobyGuard behind a reverse proxy on the same host, bind MobyGuard's port to loopback (`127.0.0.1:5090:5090`) or keep it on an internal Docker network so external clients must pass through the proxy.

Set `TRUSTED_PROXIES` to the proxy's IP or subnet. Inside Docker the proxy never connects from loopback (a host proxy reaching a `127.0.0.1`-bound port arrives from the bridge gateway), so without it MobyGuard ignores `X-Forwarded-For` and `X-Forwarded-Proto`: every client appears with the proxy's IP in audit logs and login lockouts, and session cookies are not marked `Secure`. MobyGuard logs a warning when this happens. To find the subnet:

```bash
docker network inspect registry-net -f '{{range .IPAM.Config}}{{.Subnet}} {{end}}'
```

### Option A: Caddy (`Caddyfile`) — Single Domain for Registry + MobyGuard
Caddy provisions and renews Let's Encrypt TLS certificates automatically. This example routes `/v2/*` image traffic to Docker Registry and all `/api/*` + Web UI traffic to MobyGuard on a single domain:

```caddyfile
registry.example.com {
    # Docker Registry v2/v3 OCI API
    handle /v2* {
        reverse_proxy registry:5000
    }

    # MobyGuard Token Auth (/api/v1/Token) & Web Dashboard
    handle {
        reverse_proxy mobyguard:5090
    }
}
```

### Option B: Nginx
```nginx
server {
    listen 443 ssl http2;
    server_name registry.example.com;

    ssl_certificate     /etc/letsencrypt/live/registry.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/registry.example.com/privkey.pem;

    # Allow large container layer uploads
    client_max_body_size 0;
    chunked_transfer_encoding on;

    # Docker Registry v2/v3 OCI endpoints
    location /v2/ {
        proxy_pass                          http://registry:5000;
        proxy_set_header  Host              $http_host;
        proxy_set_header  X-Real-IP         $remote_addr;
        proxy_set_header  X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header  X-Forwarded-Proto $scheme;
        proxy_read_timeout                  900;
    }

    # MobyGuard Control Plane API & Web Dashboard
    location / {
        proxy_pass                          http://mobyguard:5090;
        proxy_set_header  Host              $http_host;
        proxy_set_header  X-Real-IP         $remote_addr;
        proxy_set_header  X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header  X-Forwarded-Proto $scheme;
    }
}
```

---

## Reclaiming Storage (Garbage Collection)

Deleting images in MobyGuard (by hand or through retention policies) only unlinks their manifests. The registry frees the disk space when you run its garbage collector:

```bash
# registry:3 (CNCF Distribution v3)
docker exec registry /bin/registry garbage-collect /etc/distribution/config.yml

# registry:2
docker exec registry /bin/registry garbage-collect /etc/docker/registry/config.yml
```

* **Pause pushes while it runs.** Either stop the registry and run the collector in a one-off container with the same volume and config, or put the registry in read-only mode by setting `REGISTRY_STORAGE_MAINTENANCE_READONLY='{"enabled":true}'` and restarting it. Blobs uploaded during a collection can be deleted, which leaves the pushed images broken.
* **Leave out `--delete-untagged`.** Plain collection already frees everything MobyGuard deletes. The flag also deletes untagged OCI referrers such as signatures and SBOMs. On `registry:2` it additionally deletes the platform manifests of every multi-arch image, so pulls of those tags fail afterwards (verified against `registry:2.8.3`; `registry:3.1.4` keeps them).
* Add `--dry-run` to list what would be removed without deleting anything, then click **Mark GC Completed** in the Images page once the collection has run.

---

## License

This project is licensed under the [MIT License](LICENSE).
