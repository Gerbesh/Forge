"""Artifacts that belong to one local user and must not ship in templates or releases."""


def is_local_report(path):
    name = str(path).lower().replace("\\", "/").rsplit("/", 1)[-1]
    return (name.endswith((".dmp", ".dmp.part", ".crash.json", ".telemetry.json")) or
            (name.endswith(".tmp") and (".crash.json." in name or ".telemetry.json." in name)))
