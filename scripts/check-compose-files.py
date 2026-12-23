#!/usr/bin/env python3
"""Checks that compose.mobyguard-only.yml runs MobyGuard the same way as compose.yml.

The two files define the mobyguard service twice. They may differ only where one of them has the registry and the
other joins an existing one: the registry's address, the webhook secret, and the networks.
"""
import json
import subprocess
import sys

ALLOWED_ENVIRONMENT = {"RegistryTokenOptions__RegistryUrl", "RegistryTokenOptions__WebhookSecret"}
ALLOWED_KEYS = {"networks"}


def service(path):
    out = subprocess.run(
        ["docker", "compose", "-f", path, "config", "--no-interpolate", "--format", "json"],
        check=True, capture_output=True, text=True).stdout
    config = json.loads(out)
    mobyguard = config["services"]["mobyguard"]
    volumes = sorted(config.get("volumes", {}))
    return mobyguard, volumes


def main():
    full, full_volumes = service("compose.yml")
    only, only_volumes = service("compose.mobyguard-only.yml")
    problems = []

    for key in sorted((set(full) | set(only)) - ALLOWED_KEYS):
        if key == "environment":
            continue
        if full.get(key) != only.get(key):
            problems.append(f"mobyguard.{key} differs")

    full_env, only_env = full.get("environment", {}), only.get("environment", {})
    for name in sorted((set(full_env) | set(only_env)) - ALLOWED_ENVIRONMENT):
        if full_env.get(name) != only_env.get(name):
            problems.append(f"mobyguard.environment.{name} differs")
    for name in sorted(ALLOWED_ENVIRONMENT - set(only_env)):
        problems.append(f"mobyguard.environment.{name} is missing from compose.mobyguard-only.yml")

    used = {v["source"] for v in only.get("volumes", []) if v.get("type") == "volume"}
    if set(only_volumes) != used or not used <= set(full_volumes):
        problems.append(f"volumes differ: compose.mobyguard-only.yml declares {only_volumes}, its service uses {sorted(used)}")

    if problems:
        print("compose.mobyguard-only.yml has drifted from compose.yml:")
        for problem in problems:
            print(f"  - {problem}")
        print("Change the mobyguard service in both files.")
        return 1

    print("compose.yml and compose.mobyguard-only.yml run MobyGuard the same way.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
