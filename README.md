<p align="center">
  <img src="web/public/logo.svg" width="112" alt="MobyGuard logo" />
</p>

<h1 align="center">MobyGuard</h1>

<p align="center">
  Access control and a web dashboard for self-hosted Docker registries.
</p>

<p align="center">
  <a href="https://github.com/sbairamis/MobyGuard/releases"><img src="https://img.shields.io/github/v/release/sbairamis/MobyGuard" alt="Latest release" /></a>
  <a href="https://github.com/sbairamis/MobyGuard/actions/workflows/ghcr-publish.yml"><img src="https://github.com/sbairamis/MobyGuard/actions/workflows/ghcr-publish.yml/badge.svg?branch=master" alt="Build status" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/sbairamis/MobyGuard" alt="MIT License" /></a>
</p>

MobyGuard runs next to the official Docker registry (`registry:2` or `registry:3`) and adds what the registry leaves
out: accounts, permissions per repository, retention policies and an audit log. It is a single container with an
embedded SQLite database, for teams that have outgrown `htpasswd` but do not need a platform such as Harbor.

<p align="center">
  <a href="docs/dashboard.gif"><img src="docs/dashboard.png" width="100%" alt="MobyGuard dashboard: browsing images and multi-platform layers, previewing retention policies, and managing notifications, access policies, users and the audit log" /></a>
  <br />
  <sub><a href="docs/dashboard.gif">Open full-size animated walkthrough</a></sub>
</p>

## Features

- **Permissions.** Pull, push and delete rights per account, for one repository, a namespace or the whole registry.
- **Dashboard.** Repositories, tags, multi-platform manifests and pull counts.
- **Retention.** Scheduled removal of old images by count or age, with protected tags and a dry run.
- **Notifications.** Push, delete and retention events in Slack, Discord or Microsoft Teams.
- **Audit log.** Sign-ins, registry activity and administrative changes.

MobyGuard implements the registry's [token authentication](https://distribution.github.io/distribution/spec/auth/token/):
it checks the account and signs a short-lived token, which the registry verifies. `docker login`, `push` and `pull` work
unchanged, and image data never passes through MobyGuard.

## Quick start

**1. Create a signing key.** MobyGuard signs tokens with the key, and the registry verifies them with the certificate.

```bash
mkdir -p mobyguard/certs && cd mobyguard

openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -sha256 -nodes \
  -keyout certs/registry-auth.key -out certs/registry-auth.crt \
  -days 3650 -subj "/CN=mobyguard-token-issuer"

# The container runs as user 10001.
sudo chown 10001:10001 certs/registry-auth.key
sudo chmod 600 certs/registry-auth.key
```

**2. Start MobyGuard.**

```bash
curl -fsSLO https://raw.githubusercontent.com/sbairamis/MobyGuard/master/compose.yml
curl -fsSL https://raw.githubusercontent.com/sbairamis/MobyGuard/master/.env.example -o .env

docker network create registry-net
docker compose up -d
```

**3. Connect the registry.** Add these settings to its service and restart it. The realm is the address at which Docker
clients reach MobyGuard.

```yaml
services:
  registry:
    image: registry:3
    environment:
      REGISTRY_STORAGE_DELETE_ENABLED: "true"
      REGISTRY_AUTH: token
      REGISTRY_AUTH_TOKEN_REALM: https://registry.example.com/api/v1/Token
      REGISTRY_AUTH_TOKEN_SERVICE: registry
      REGISTRY_AUTH_TOKEN_ISSUER: mobyguard-token-issuer
      REGISTRY_AUTH_TOKEN_ROOTCERTBUNDLE: /certs/registry-auth.crt
    volumes:
      - ./certs/registry-auth.crt:/certs/registry-auth.crt:ro
    networks:
      - registry-net

networks:
  registry-net:
    external: true
```

**4. Create the administrator.** Open `http://localhost:8080` and enter the setup token from the log:

```bash
docker compose logs mobyguard
```

For production, continue with [Deployment](docs/deployment.md). It covers HTTPS and registry events, which pull counts,
push notifications and the audit of pushes and pulls depend on.

## Configuration

Settings are read from `.env`.

| Variable | Default | Description |
| --- | --- | --- |
| `API_VERSION` | `latest` | Image tag to run. |
| `API_BIND_IP` | `127.0.0.1` | Host address on which the port is published. |
| `API_PORT` | `8080` | Host port. |
| `ALLOWED_HOSTS` | `localhost;mobyguard` | Accepted host names, separated by semicolons. Add your domain and keep the defaults. |
| `CERTS_DIR` | `./certs` | Directory with the signing key and certificate. |
| `SQLITE_CONN_STRING` | `Data Source=/app/data/mobyguard.db` | SQLite connection string. |
| `REGISTRY_URL` | `http://registry:5000` | Address at which MobyGuard reaches the registry. |
| `REGISTRY_WEBHOOK_SECRET` | empty | Shared secret for [registry events](docs/deployment.md#registry-events), which are refused while it is empty. |
| `PASSWORD_PEPPER` | empty | Optional [password pepper](docs/operations.md#password-pepper). It cannot be changed once set. |

## Documentation

- [Deployment](docs/deployment.md): reverse proxy and HTTPS, registry events, container settings
- [Operations](docs/operations.md): password pepper, sign-in lockouts, resetting the administrator's password, reclaiming
  storage
- [Security policy](SECURITY.md): supported versions and how to report a vulnerability

## License

MobyGuard is released under the [MIT License](LICENSE).
