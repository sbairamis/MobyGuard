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
embedded SQLite database, for teams that have outgrown `htpasswd` but do not need a platform such as Harbor. In use
it takes 100–150 MiB of memory ([resource usage](docs/deployment.md#resource-usage)).

<p align="center">
  <img src="docs/dashboard.gif" width="838" alt="MobyGuard dashboard: browsing a repository's tags and opening an image's platforms and layers, previewing retention policies, and managing notifications, access policies, users and the audit log" />
</p>

## Features

- **Permissions.** Pull, push and delete rights per account, for one repository, a namespace or the whole registry.
- **Dashboard.** Repositories, tags, multi-platform manifests and pull counts.
- **Retention.** Scheduled removal of old images by count or age, with protected tags, a choice of which tags count
  (for example releases but not release candidates) and a dry run.
- **Notifications.** Push, delete and retention events in Slack, Discord or Microsoft Teams.
- **Audit log.** Sign-ins, registry activity and administrative changes, kept for a year by default and exportable
  as CSV.

MobyGuard implements the registry's [token authentication](https://distribution.github.io/distribution/spec/auth/token/):
it checks the account and signs a short-lived token, which the registry verifies. `docker login`, `push` and `pull` work
unchanged, and image data never passes through MobyGuard.

## Quick start

**1. Start MobyGuard and the registry.** `compose.yml` runs MobyGuard next to a `registry:3` that trusts its tokens.
On first start MobyGuard creates the key it signs them with.

```bash
mkdir mobyguard && cd mobyguard
curl -fsSLO https://raw.githubusercontent.com/sbairamis/MobyGuard/master/compose.yml
curl -fsSL https://raw.githubusercontent.com/sbairamis/MobyGuard/master/.env.example -o .env
echo "REGISTRY_WEBHOOK_SECRET=$(openssl rand -hex 32)" >> .env

docker compose up -d
```

**2. Create the administrator.** Open `http://localhost:8080` and enter the setup token from the log. Docker then signs
in with the same account:

```bash
docker compose logs mobyguard | grep -A1 "Setup token"
docker login localhost:5000
```

For production, continue with [Deployment](docs/deployment.md): HTTPS takes two settings and
`docker compose --profile https up -d`. A server that already runs a registry uses
[`compose.mobyguard-only.yml`](docs/deployment.md#your-own-registry) instead.

## Configuration

Settings are read from `.env`.

| Variable | Default | Description |
| --- | --- | --- |
| `API_VERSION` | `latest` | Image tag to run. Pin a release in production. |
| `API_BIND_IP` | `127.0.0.1` | Host address on which the port is published. |
| `API_PORT` | `8080` | Host port. |
| `DOMAIN` | empty | Name clients use, for [HTTPS through Caddy](docs/deployment.md#reverse-proxy-and-https). |
| `ALLOWED_HOSTS` | `DOMAIN` | Accepted host names, separated by semicolons; `localhost` and `mobyguard` are always accepted. |
| `SQLITE_CONN_STRING` | `Data Source=/app/data/mobyguard.db` | SQLite connection string. |
| `AUDIT_LOG_RETENTION_DAYS` | `365` | Days an audit log entry is kept; `0` keeps every entry. |
| `REGISTRY_BIND_IP` | `127.0.0.1` | Host address on which the registry's port is published. |
| `REGISTRY_PORT` | `5000` | Host port of the registry. |
| `REGISTRY_TOKEN_REALM` | `http://localhost:8080/api/v1/Token` | Where Docker clients get their tokens. Set it to your domain in production. |
| `REGISTRY_URL` | `http://registry:5000` | Address at which MobyGuard reaches the registry. |
| `REGISTRY_NETWORK` | `registry-net` | With [your own registry](docs/deployment.md#your-own-registry): the network it is on. |
| `REGISTRY_WEBHOOK_SECRET` | required | Shared secret for [registry events](docs/deployment.md#registry-events); optional with `compose.mobyguard-only.yml`. |
| `PASSWORD_PEPPER` | empty | Optional [password pepper](docs/operations.md#password-pepper). It cannot be changed once set. |

## Documentation

- [Deployment](docs/deployment.md): reverse proxy and HTTPS, registry events, your own registry, signing key, container
  settings, resource usage
- [Operations](docs/operations.md): password pepper, sign-in lockouts, resetting the administrator's password, reclaiming
  storage, audit log
- [Security policy](SECURITY.md): supported versions and how to report a vulnerability

## License

MobyGuard is released under the [MIT License](LICENSE).
