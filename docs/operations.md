# Operations

## Password pepper

Passwords are stored as salted PBKDF2 hashes. A pepper is an additional secret kept outside the database. With it,
somebody who obtains only a copy of the database cannot test password guesses against it.

```bash
echo "PASSWORD_PEPPER=$(openssl rand -hex 32)" >> .env
docker compose up -d
```

MobyGuard adds the pepper to all existing accounts at the next start, and passwords stay valid.

- **Back it up, separately from the database.** Without the pepper nobody can sign in.
- **It cannot be changed or removed.** MobyGuard refuses to start when the pepper is missing or different.
- **Delete older database backups** once you no longer need them. They contain hashes without the pepper.

## Sign-in lockouts

MobyGuard counts failed sign-ins per account, whatever address they come from. The fifth failure locks the account for one
second, and each further failure doubles the time, up to 30 minutes. The count is forgotten after one hour without
failures. Sending the same wrong password again does not count.

Clients that signed in to the account during the last 30 days have their own count, so that somebody else's failures do
not lock them out:

- A browser is recognized by a cookie, also after its address changed.
- `docker login`, `docker pull` and `docker push` are recognized by their network: the /24 range of an IPv4 address or the
  /64 range of an IPv6 address.

A new client has to wait while the account is locked, even with the correct password. An administrator can lift the
lockout by saving the account or resetting its password.

Independently of the account, an address with 50 failed sign-ins is refused for 30 minutes.

## Resetting the administrator's password

If the first administrator cannot sign in any more, give the account a new random password on the server:

```bash
docker compose exec mobyguard dotnet MobyGuard.dll reset-admin-password
docker compose restart mobyguard
```

The first command prints the username and the new password. The restart ends all sessions, including those opened with
the old password. Then sign in and change the password. The passwords of all other accounts can be reset in the
dashboard.

## Reclaiming storage

Deleting an image, by hand or through a retention policy, removes only its manifest. The registry's garbage collector
frees the disk space. `registry` is the container's name in `compose.yml`; replace the first one if yours differs:

```bash
# registry:3
docker exec registry /bin/registry garbage-collect /etc/distribution/config.yml

# registry:2
docker exec registry /bin/registry garbage-collect /etc/docker/registry/config.yml
```

- **Prevent pushes while it runs**, because images pushed during a collection can be left incomplete. Either stop the
  registry and run the collector in a one-off container, or set
  `REGISTRY_STORAGE_MAINTENANCE_READONLY='{"enabled":true}'` and restart the registry.
- **Do not add `--delete-untagged`.** It is not needed to free what MobyGuard deletes. It also removes signatures and
  SBOMs, and on `registry:2` the platform images of multi-platform tags, which breaks pulls of them.
- **Preview the result** with `--dry-run`.

Afterwards, select **Mark as done** in the disk-space notice on the Images page.

## Audit log

MobyGuard keeps audit log entries for 365 days and deletes older ones every hour. `AUDIT_LOG_RETENTION_DAYS` changes
the period; `0` keeps every entry. Compliance rules such as PCI DSS ask for a year.

**Export as CSV** on the Audit log page downloads every entry the current search matches, newest first, with times in
UTC. A value that a spreadsheet would run as a formula, one starting with `=`, `+`, `-` or `@`, begins with an
apostrophe in the file. Each export is recorded in the audit log with its search and number of entries.
