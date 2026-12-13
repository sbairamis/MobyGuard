# Security policy

## Supported versions

Security fixes are released in a new version. Only the [latest release](https://github.com/sbairamis/MobyGuard/releases/latest)
is supported; older versions do not receive fixes.

## Reporting a vulnerability

Please do not report vulnerabilities in public issues, discussions or pull requests.

[Report them privately on GitHub](https://github.com/sbairamis/MobyGuard/security/advisories/new) instead. Only the
maintainers can read the report. Include, as far as you can:

- the MobyGuard version, the registry version and the relevant settings, without passwords, keys or tokens
- the steps to reproduce the problem
- what an attacker could achieve with it, and which access they need first

The report is also where you can follow its progress and ask questions. Once a fixed version is available, the
vulnerability is published as a security advisory that credits you, unless you prefer otherwise. Please keep the
details private until then.

## Scope

In scope is everything in this repository and the published image `ghcr.io/sbairamis/mobyguard`, for example:

- signing in or obtaining a registry token without valid credentials
- pulling, pushing or deleting images without the required permission
- carrying out administrative actions as an ordinary user or a service account
- reading passwords, keys or other secrets

Out of scope are:

- actions that require access to the host, the container, its volumes or the signing key
- installations without HTTPS, which the [deployment guide](docs/deployment.md#reverse-proxy-and-https) requires for
  production
- vulnerabilities in the registry itself, which belong to the
  [Distribution project](https://github.com/distribution/distribution/security/policy)

## Securing an installation

- Serve MobyGuard and the registry over HTTPS only.
- Keep `registry-auth.key` readable only by MobyGuard. Anybody who has it can create tokens for every repository.
- Give CI pipelines service accounts with only the permissions they need.
- Consider a [password pepper](docs/operations.md#password-pepper), and store its backup apart from the database.
- Update to new releases promptly.
