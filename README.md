<p align="center">
  <img src="src/web/public/logo.svg" width="112" alt="MobyGuard logo" />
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
  <img src="docs/dashboard.gif" width="838" alt="MobyGuard dashboard: browsing images and multi-platform layers, previewing retention policies, and managing notifications, access policies, users and the audit log" />
</p>

## Features

- **Permissions.** Pull, push and delete rights per account, for one repository, a namespace or the whole registry.
- **Dashboard.** Repositories, tags, multi-platform manifests and pull counts.
- **Retention.** Scheduled removal of old images by count or age, with protected tags, a choice of which tags count
  (for example releases but not release candidates) and a dry run.
- **Notifications.** Push, delete and retention events in Slack, Discord or Microsoft Teams.
- **Audit log.** Sign-ins, registry activity and administrative changes, kept for 90 days.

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

**2. Start MobyGuard and the registry.** `compose.yml` runs MobyGuard next to a `registry:3` that trusts its tokens.

```bash
curl -fsSLO https://raw.githubusercontent.com/sbairamis/MobyGuard/master/compose.yml
curl -fsSL https://raw.githubusercontent.com/sbairamis/MobyGuard/master/.env.example -o .env

docker compose up -d
```

**3. Create the administrator.** Open `http://localhost:8080` and enter the setup token from the log. Docker then signs
in with the same account:

```bash
docker compose logs mobyguard
docker login localhost:5000
```

For production, continue with [Deployment](docs/deployment.md). It covers HTTPS, registry events (which pull counts,
push notifications and the audit of pushes and pulls depend on) and using a registry you already run.

## Configuration

Settings are read from `.env`.

| Variable | Default | Description |
| --- | --- | --- |
| `API_VERSION` | `latest` | Image tag to run. Pin a release in production. |
| `API_BIND_IP` | `127.0.0.1` | Host address on which the port is published. |
| `API_PORT` | `8080` | Host port. |
| `ALLOWED_HOSTS` | `localhost;mobyguard` | Accepted host names, separated by semicolons. Add your domain; `localhost` and `mobyguard` are always accepted. |
| `CERTS_DIR` | `./certs` | Directory with the signing key and certificate. |
| `SQLITE_CONN_STRING` | `Data Source=/app/data/mobyguard.db` | SQLite connection string. |
| `REGISTRY_BIND_IP` | `127.0.0.1` | Host address on which the registry's port is published. |
| `REGISTRY_PORT` | `5000` | Host port of the registry. |
| `REGISTRY_TOKEN_REALM` | `http://localhost:8080/api/v1/Token` | Where Docker clients get their tokens. Set it to your domain in production. |
| `REGISTRY_URL` | `http://registry:5000` | Address at which MobyGuard reaches the registry. |
| `REGISTRY_WEBHOOK_SECRET` | empty | Shared secret for [registry events](docs/deployment.md#registry-events), which are refused while it is empty. |
| `PASSWORD_PEPPER` | empty | Optional [password pepper](docs/operations.md#password-pepper). It cannot be changed once set. |

## Documentation

- [Deployment](docs/deployment.md): reverse proxy and HTTPS, registry events, your own registry, container settings
- [Operations](docs/operations.md): password pepper, sign-in lockouts, resetting the administrator's password, reclaiming
  storage
- [Security policy](SECURITY.md): supported versions and how to report a vulnerability

## License

MobyGuard is released under the [MIT License](LICENSE).
