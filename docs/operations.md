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

## Reclaiming storage

Deleting an image, by hand or through a retention policy, removes only its manifest. The registry's garbage collector
frees the disk space. Replace the first `registry` with the name of your registry container:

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
